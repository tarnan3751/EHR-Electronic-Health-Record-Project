using System.Globalization;
using Ehr.Data;
using Ehr.Data.Orders;
using Ehr.Data.Patients;
using Ehr.Domain.Accounts;
using Ehr.Domain.Audit;
using Ehr.Domain.Orders;
using Ehr.Domain.Patients;
using Ehr.Domain.Phi;
using Ehr.Domain.Refills;
using Ehr.Domain.Results;
using Ehr.Domain.Time;
using Ehr.Web.Accounts;
using Ehr.Web.Forwarding;
using Microsoft.Extensions.Options;

namespace Ehr.Web.Api.Desktop;

// The desktop app's orders, results and refill requests: what the web's order pages offer a clinician
// (Areas/Clinical/Pages/Patients/Orders/New, Discontinue, Discontinued and Results, and Refills/Review), for the desktop to
// draw as its own screens. The JSON is in DesktopOrdersContract.cs. Every rule is a domain service's, the one the pages
// call: who may open the chart (ChartAccess), what "Sign order" holds an order to (ClinicalOrders.CheckAsync and
// OrderSigning), the reason for discontinuing (ClinicalOrders.DiscontinueReasonProblem), the results typed
// (LabResults.CheckEntry) and their acknowledgment (OrderResults.Acknowledgeable), and a refill's decline
// (RefillRequests). Every read goes through the PHI reader and records what the page's read records; every write
// records what the page's post records, as the same clinician, the token's: no route takes a clinician from the request.
//
// Each route calls the chart's gate first (ChartAccess.GateAsync), and answers the chart's 403 (DesktopPatientsApi.NotOpen)
// when the chart isn't open to the clinician, before anything about the patient is read or recorded. The lists and the
// results are open to whoever the chart is open to, under emergency access too, as their pages are; the order form,
// every write and the refill request need the patient on the clinician's panel, as those pages do, and answer a 403
// Refusal (OrderRefusalCodes.NotOnPanel) to a chart open only under emergency access, reading nothing.
//
//   GET  /patients/{id}/orders                               active orders and results (the chart's Orders and Results)
//   GET  /patients/{id}/orders/discontinued                  the discontinued orders
//   GET  /patients/{id}/orders/form?type=&item=&replaces=&refill=&proposal=   the order form; with an item, its
//                                                            duplicates and warnings; with a proposal, the dictation's words
//   GET  /patients/{id}/orders/catalog?type=&q=              the items matching what was typed
//   POST /patients/{id}/orders                               "Sign order": a new order, a change, or a refill's approval
//   POST /patients/{id}/orders/{orderId}/discontinue         "Discontinue order", with the reason
//   GET  /patients/{id}/orders/{orderId}/results             an order's results
//   POST /patients/{id}/orders/{orderId}/results             "File results"
//   POST /patients/{id}/orders/{orderId}/results/acknowledge "Acknowledge results"
//   GET  /patients/{id}/refills/{requestId}                  a refill request
//   POST /patients/{id}/refills/{requestId}/decline          "Decline request", with the message
//
// Signing answers 400 with a ValidationProblem by field ("item", a detail's name, "duplicateReason", "safetyReason",
// "changeReason") in the form's words, nothing saved; the desktop then asks for the form with the item, which carries
// the duplicates and warnings to show, as the page shows them with its errors. Warnings that don't stop the order and
// haven't been shown are a 409 Refusal (OrderRefusalCodes.Notes), nothing saved, as the page shows them once first.
// Reads are GETs in one repeatable-read snapshot naming the copy (DesktopPatientsApi.InSnapshotAsync); writes are POSTs
// in one transaction, which the cloud app forwards to the clinic's server or refuses with a 503 while it can't reach it
// (Forwarding/, which covers /api/desktop/patients). Nothing is cached. Under the desktop's data group (DesktopApi): the
// Desktop policy, DesktopClinician and the minimum version.
static class DesktopOrdersApi
{
    // As the chart's Results panel lists them.
    const int Resulted = 8;

    const string NeedsPanel = "To place an order, add this patient to My patients.";

    public static RouteGroupBuilder MapDesktopOrders(this RouteGroupBuilder data)
    {
        var patient = data.MapGroup("/patients/{id:guid}").AddEndpointFilter(DesktopPatientsApi.IdentifyAsync);
        patient.MapGet("/orders", OrdersAsync);
        patient.MapGet("/orders/discontinued", DiscontinuedAsync);
        patient.MapGet("/orders/form", FormAsync);
        patient.MapGet("/orders/catalog", CatalogAsync);
        patient.MapPost("/orders", SignAsync);
        patient.MapPost("/orders/{orderId:guid}/discontinue", DiscontinueAsync);
        patient.MapGet("/orders/{orderId:guid}/results", ResultsAsync);
        patient.MapPost("/orders/{orderId:guid}/results", FileResultsAsync);
        patient.MapPost("/orders/{orderId:guid}/results/acknowledge", AcknowledgeAsync);
        patient.MapGet("/refills/{requestId:guid}", RefillAsync);
        patient.MapPost("/refills/{requestId:guid}/decline", DeclineAsync);
        return patient;
    }

    // The chart's gate: null when the chart is open (and, when `panel`, the patient on the clinician's panel); the
    // refusal otherwise.
    static async Task<IResult?> GateAsync(Guid id, bool panel, ChartAccess access, OnPremStatus onPrem, CancellationToken cancellationToken)
    {
        var gate = await access.GateAsync(id, cancellationToken);
        return !gate.Open
            ? DesktopPatientsApi.NotOpen(onPrem)
            : panel && !gate.OnPanel
            ? Results.Json(new Refusal(NeedsPanel, OrderRefusalCodes.NotOnPanel), statusCode: StatusCodes.Status403Forbidden)
            : null;
    }

    static IResult Conflict(string problem, string code) => Results.Json(new Refusal(problem, code), statusCode: StatusCodes.Status409Conflict);

    static IResult Problems(Dictionary<string, string> errors) =>
        Results.ValidationProblem(errors.ToDictionary(error => Field(error.Key), error => new[] { error.Value }));

    // A page's field as the JSON names it: "Item" is "item", "DuplicateReason" "duplicateReason"; a detail's name and a
    // test's code are as they are.
    static string Field(string name) => name switch
    {
        "" => "values",
        _ when char.IsUpper(name[0]) => char.ToLowerInvariant(name[0]) + name[1..],
        _ => name,
    };

    static Task<IResult> OrdersAsync(
        Guid id, EhrDbContext db, PhiReader phi, ChartAccess access, AuditSource site, ClinicTime clinic, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        DesktopPatientsApi.InSnapshotAsync(db, site, async () =>
        {
            var gate = await access.GateAsync(id, cancellationToken);
            if (!gate.Open || await phi.OrdersAsync(id, Resulted, cancellationToken) is not { } orders)
            {
                return copy => DesktopPatientsApi.NotOpen(onPrem, copy);
            }

            return copy => Results.Ok(new OrdersAnswer(
                [.. orders.Active.Select(Listed)],
                [.. orders.Resulted.Select(r => new ResultedListed(r.Id, TestNames.Short(null, r.Display), TestNames.Full(null, r.Display), r.ResultedAt,
                    r.Abnormal, r.Acknowledged))],
                gate.OnPanel, gate.OnPanel && onPrem.IsReachable, copy, clinic.Id));
        }, cancellationToken);

    static Task<IResult> DiscontinuedAsync(
        Guid id, EhrDbContext db, PhiReader phi, ChartAccess access, AuditSource site, ClinicTime clinic, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        DesktopPatientsApi.InSnapshotAsync(db, site, async () =>
        {
            const int limit = Areas.Clinical.Pages.Patients.Orders.DiscontinuedModel.Limit;
            if (await GateAsync(id, panel: false, access, onPrem, cancellationToken) is { } refused)
            {
                return _ => refused;
            }

            if (await phi.DiscontinuedOrdersAsync(id, limit, cancellationToken) is not { } discontinued)
            {
                return copy => DesktopPatientsApi.NotOpen(onPrem, copy);
            }

            return copy => Results.Ok(new DiscontinuedAnswer(
                [.. discontinued.Orders.Select(o => new DiscontinuedEntry(o.Id, o.Type, OrderForms.TypeNames[o.Type], o.Display, OrderForms.Summary(o.Type, o.Details),
                    o.SignedAt, o.DiscontinuedAt, o.DiscontinuedBy, o.Reason, o.Replaced))],
                discontinued.More, limit, copy, clinic.Id));
        }, cancellationToken);

    // The order form's GET: the page's gate and checks of what the address asks for, then its one recorded read. With an
    // item, the read is the one the page's post makes for it, so its duplicates and warnings are the page's.
    static Task<IResult> FormAsync(
        Guid id, string? type, string? item, Guid? replaces, Guid? refill, Guid? proposal, EhrDbContext db, PhiReader phi, ChartAccess access,
        ClinicalOrders orders,
        AuditSource site, ClinicTime clinic, OnPremStatus onPrem, CancellationToken cancellationToken) =>
        DesktopPatientsApi.InSnapshotAsync(db, site, async () =>
        {
            if (await GateAsync(id, panel: true, access, onPrem, cancellationToken) is { } refused)
            {
                return _ => refused;
            }

            if (refill is not null && (replaces is not null || (type ?? OrderType.Medication) != OrderType.Medication))
            {
                return _ => Results.BadRequest(new Refusal("A refill request is approved by a new medication order."));
            }

            if (proposal is not null && (replaces is not null || refill is not null))
            {
                return _ => Results.BadRequest(new Refusal("An order a dictation proposed is a new order of its own."));
            }

            var known = refill is not null ? OrderType.Medication : type is not null && OrderForms.Fields.ContainsKey(type) ? type : null;
            // The item, under the type asked for; for a change, whose type is the replaced order's whatever the address
            // says, under each type in turn, the type asked for first, so its duplicates and warnings are read with the
            // form (the one read) whichever type the address names. Checked against the replaced order's type below.
            OrderCatalogItem? found = null;
            if (!string.IsNullOrWhiteSpace(item))
            {
                string[] types = known is null ? [] : [known];
                foreach (var each in replaces is null ? types : [.. types, .. OrderType.All.Where(t => t != known)])
                {
                    if ((found = (await orders.CheckAsync(each, item, new Dictionary<string, string?>(), cancellationToken)).Item) is not null)
                    {
                        break;
                    }
                }
            }

            if (await phi.OrderFormAsync(id, found?.Code, replaces, cancellationToken, refill, proposal) is not { } form)
            {
                return copy => DesktopPatientsApi.NotOpen(onPrem, copy);
            }

            if (refill is not null && RefillClosed(form) is { } closed)
            {
                return _ => closed;
            }

            if (proposal is not null && ProposalClosed(form) is { } decided)
            {
                return _ => decided;
            }

            var proposed = proposal is null ? null : Areas.Clinical.Pages.Patients.Notes.ProposedFromDictation.From(form.Proposal!);

            if (replaces is not null && form.Replaced is null)
            {
                return _ => Conflict("This order is no longer active.", OrderRefusalCodes.Gone);
            }

            // A change keeps the order's type, and an item of another type is no item of its form.
            known = form.Replaced?.Type ?? known;
            if (form.Replaced is not null && found?.Type != known)
            {
                found = null;
            }

            var details = form.Replaced is { } replaced ? OrderForms.Values(replaced.Details) : [];
            var catalog = known is null ? [] : await orders.CatalogAsync(known, cancellationToken);
            return copy => Results.Ok(new OrderFormAnswer(
                known,
                form.Replaced is null && form.Refill is null ? [.. OrderForms.TypeNames.Select(t => new OrderTypeChoice(t.Key, t.Value))] : [],
                known is null ? [] : [.. OrderForms.Fields[known].Select(f => new OrderFieldShown(f.Name, f.Label, f.Required))],
                [.. catalog.Select(i => i.Display)],
                form.Refill?.CatalogItem ?? form.Replaced?.Display,
                details.Where(d => d.Value is not null).ToDictionary(d => d.Key, d => d.Value!),
                form.Refill is not null,
                form.Replaced is { } old ? new ReplacedOrder(old.Id, old.Display, OrderForms.Summary(old.Type, old.Details), old.SignedAt) : null,
                form.Refill is { } asked
                    ? new RefillShown(asked.Id, asked.MedicationDisplay, asked.Sensitive, asked.AskedBy, asked.RequestedAt, OnChart(asked.Medication), asked.Note)
                    : null,
                found is null ? null : Check(found, form),
                OrderForms.MaximumLength, OrderForms.MaximumReasonLength, copy, clinic.Id, proposed is null ? null : Proposed(proposed)));
        }, cancellationToken);

    static Task<IResult> CatalogAsync(
        Guid id, string? type, string? q, EhrDbContext db, ChartAccess access, ClinicalOrders orders, AuditSource site, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        DesktopPatientsApi.InSnapshotAsync(db, site, async () =>
        {
            if (await GateAsync(id, panel: true, access, onPrem, cancellationToken) is { } refused)
            {
                return _ => refused;
            }

            // Reference data, not PHI: nothing about the patient is read, so nothing is recorded.
            var found = type is null ? [] : await orders.SearchAsync(type, q, cancellationToken);
            return _ => Results.Ok(new CatalogMatches([.. found.Select(i => i.Display)]));
        }, cancellationToken);

    // The order form's post (New.cshtml.cs OnPostAsync), its rules OrderSigning's.
    static Task<IResult> SignAsync(
        Guid id, OrderRequest request, EhrDbContext db, PhiReader phi, ChartAccess access, ClinicalOrders orders, RefillRequests refills,
        IOptions<SiteAddresses> addresses, OnPremStatus onPrem, CancellationToken cancellationToken) =>
        DesktopPatientsApi.InTransactionAsync(db, async () =>
        {
            if (await GateAsync(id, panel: true, access, onPrem, cancellationToken) is { } refused)
            {
                return refused;
            }

            var type = request.Refill is not null && request.Type is null ? OrderType.Medication : request.Type;
            if (type is null || !OrderForms.Fields.ContainsKey(type))
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["type"] = ["Select an order type."] });
            }

            if (request.Refill is not null && (request.Replaces is not null || type != OrderType.Medication))
            {
                return Results.BadRequest(new Refusal("A refill request is approved by a new medication order."));
            }

            if (request.Proposal is not null && (request.Replaces is not null || request.Refill is not null))
            {
                return Results.BadRequest(new Refusal("An order a dictation proposed is a new order of its own."));
            }

            var entry = new OrderEntry(type, request.Item, request.Details ?? [], request.DuplicateReason, request.SafetyReason, request.SafetySeen,
                request.ChangeReason);
            var (item, errors) = await orders.CheckAsync(type, entry.Item, entry.Details, cancellationToken);
            if (await phi.OrderFormAsync(id, item?.Code, request.Replaces, cancellationToken, request.Refill, request.Proposal) is not { } form)
            {
                return DesktopPatientsApi.NotOpen(onPrem);
            }

            if (request.Refill is not null && RefillClosed(form) is { } closed)
            {
                return closed;
            }

            if (request.Proposal is not null && ProposalClosed(form) is { } decided)
            {
                return decided;
            }

            if (request.Replaces is not null && form.Replaced is null)
            {
                return Conflict("Not saved. This order is no longer active.", OrderRefusalCodes.Gone);
            }

            if (form.Replaced is { } replaced && replaced.Type != type)
            {
                return Results.BadRequest(new Refusal("A change keeps the order's type."));
            }

            OrderSigning.Check(form, entry, errors);
            if (errors.Count > 0)
            {
                return Problems(errors);
            }

            if (OrderSigning.ShowsNotesFirst(form, entry))
            {
                return Conflict("Not signed. These don't stop the order. Sign again to continue.", OrderRefusalCodes.Notes);
            }

            var (order, refusal) = await OrderSigning.SignAsync(orders, id, item!, form, entry, request.Replaces, request.Refill, request.Proposal, cancellationToken);
            switch (refusal)
            {
                case SignRefusal.Gone:
                    return Conflict("Not saved. This order is no longer active.", OrderRefusalCodes.Gone);
                case SignRefusal.Answered or SignRefusal.NotRenewable:
                    return Conflict($"Not saved. {RefillWords(refusal.Value)}", OrderRefusalCodes.RefillClosed);
                case SignRefusal.ProposalDecided:
                    return Conflict(ProposalDecidedWords, OrderRefusalCodes.ProposalDecided);
                case SignRefusal.Unsafe or SignRefusal.Duplicate:
                    // Something against the order appeared after the form was read: read it again, as the page does, so
                    // the form the desktop asks for next shows it.
                    await phi.OrderFormAsync(id, item!.Code, request.Replaces, cancellationToken, request.Refill, request.Proposal);
                    return Problems(OrderSigning.AfterRefusal(refusal.Value));
            }

            if (request.Refill is not null)
            {
                // The link is the configured portal's home, never built from this request (step 6c), and names nothing.
                await refills.NotifyAnsweredAsync(id, Links.Build(addresses.Value.PortalBaseUrl, "/portal"), cancellationToken);
            }

            return Results.Ok(new OrderSigned(order!.Id, item!.Display, request.Replaces is not null, request.Refill is not null, request.Proposal is not null));
        }, cancellationToken);

    // The discontinue page's post: its gate and read, then its rule for the reason.
    static Task<IResult> DiscontinueAsync(
        Guid id, Guid orderId, DiscontinueRequest request, EhrDbContext db, PhiReader phi, ChartAccess access, ClinicalOrders orders, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        DesktopPatientsApi.InTransactionAsync(db, async () =>
        {
            if (await GateAsync(id, panel: true, access, onPrem, cancellationToken) is { } refused)
            {
                return refused;
            }

            if (await phi.OrderFormAsync(id, catalogCode: null, replaces: orderId, cancellationToken) is not { } form)
            {
                return DesktopPatientsApi.NotOpen(onPrem);
            }

            if (form.Replaced is not { } order)
            {
                return Conflict("Not saved. This order is no longer active.", OrderRefusalCodes.Gone);
            }

            if (ClinicalOrders.DiscontinueReasonProblem(request.Reason) is { } problem)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["reason"] = [problem] });
            }

            return await orders.DiscontinueAsync(orderId, id, order.Type, request.Reason!.Trim(), cancellationToken)
                ? Results.Ok(new OrderDiscontinued(orderId))
                : Conflict("Not saved. This order is no longer active.", OrderRefusalCodes.Gone);
        }, cancellationToken);

    static Task<IResult> ResultsAsync(
        Guid id, Guid orderId, EhrDbContext db, PhiReader phi, ChartAccess access, LabResults results, AuditSource site, ClinicTime clinic,
        OnPremStatus onPrem, CancellationToken cancellationToken) =>
        DesktopPatientsApi.InSnapshotAsync(db, site, async () =>
        {
            var gate = await access.GateAsync(id, cancellationToken);
            if (!gate.Open)
            {
                return copy => DesktopPatientsApi.NotOpen(onPrem, copy);
            }

            if (await phi.OrderResultsAsync(id, orderId, cancellationToken) is not { } order)
            {
                return _ => Results.NotFound(new Refusal("No such order for this patient."));
            }

            var connected = order.OpenToResults && await results.LabConnectedAsync(cancellationToken);
            return copy => Results.Ok(Shown(order, gate.OnPanel, gate.OnPanel && onPrem.IsReachable, connected, clinic, copy));
        }, cancellationToken);

    // The results page's post: its gate and read, then the values typed (LabResults.CheckEntry), filed only while the order
    // still takes them.
    static Task<IResult> FileResultsAsync(
        Guid id, Guid orderId, FileResultsRequest request, EhrDbContext db, PhiReader phi, ChartAccess access, LabResults results, ClinicTime clinic,
        OnPremStatus onPrem, CancellationToken cancellationToken) =>
        DesktopPatientsApi.InTransactionAsync(db, async () =>
        {
            if (await GateAsync(id, panel: true, access, onPrem, cancellationToken) is { } refused)
            {
                return refused;
            }

            if (await phi.OrderResultsAsync(id, orderId, cancellationToken) is not { } order)
            {
                return Results.NotFound(new Refusal("No such order for this patient."));
            }

            var errors = LabResults.CheckEntry(order, request.Values ?? [], request.CollectedAt, clinic, out var values, out var collected);
            if (errors.Count > 0)
            {
                return Problems(errors);
            }

            if (order.OpenToResults && await results.FileAsync(id, orderId, values, collected!.Value, cancellationToken))
            {
                return Results.Ok(new ResultsSaved("filed"));
            }

            // Someone else got there first: the page reads the order again to show how it stands.
            await phi.OrderResultsAsync(id, orderId, cancellationToken);
            return Conflict("Not saved. This order changed while the page was open.", OrderRefusalCodes.Stale);
        }, cancellationToken);

    // The results page's "Acknowledge results": only what the screen showed (OrderResults.Acknowledgeable).
    static Task<IResult> AcknowledgeAsync(
        Guid id, Guid orderId, AcknowledgeRequest request, EhrDbContext db, PhiReader phi, ChartAccess access, LabResults results, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        DesktopPatientsApi.InTransactionAsync(db, async () =>
        {
            if (await GateAsync(id, panel: true, access, onPrem, cancellationToken) is { } refused)
            {
                return refused;
            }

            if (await phi.OrderResultsAsync(id, orderId, cancellationToken) is not { } order)
            {
                return Results.NotFound(new Refusal("No such order for this patient."));
            }

            if (order.Acknowledgeable(request.Seen) && await results.AcknowledgeAsync(id, orderId, cancellationToken))
            {
                return Results.Ok(new ResultsSaved("acknowledged"));
            }

            // Already acknowledged, or a result arrived since: as the page, read again when what was shown is still so.
            if (request.Seen == order.Seen)
            {
                await phi.OrderResultsAsync(id, orderId, cancellationToken);
            }

            return Conflict("Not saved. This order changed while the page was open.", OrderRefusalCodes.Stale);
        }, cancellationToken);

    static Task<IResult> RefillAsync(
        Guid id, Guid requestId, EhrDbContext db, PhiReader phi, ChartAccess access, AuditSource site, ClinicTime clinic, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        DesktopPatientsApi.InSnapshotAsync(db, site, async () =>
        {
            if (await GateAsync(id, panel: true, access, onPrem, cancellationToken) is { } refused)
            {
                return _ => refused;
            }

            var refill = await phi.RefillRequestAsync(id, requestId, cancellationToken);
            return copy => refill is null
                ? Results.NotFound(new Refusal("No such refill request for this patient."))
                : Results.Ok(Shown(refill, onPrem.IsReachable, copy, clinic.Id));
        }, cancellationToken);

    // The request page's "Decline request": its gate and read, then RefillRequests' rules for the message.
    static Task<IResult> DeclineAsync(
        Guid id, Guid requestId, DeclineRequest request, EhrDbContext db, PhiReader phi, ChartAccess access, RefillRequests refills,
        IOptions<SiteAddresses> addresses, OnPremStatus onPrem, CancellationToken cancellationToken) =>
        DesktopPatientsApi.InTransactionAsync(db, async () =>
        {
            if (await GateAsync(id, panel: true, access, onPrem, cancellationToken) is { } refused)
            {
                return refused;
            }

            if (await phi.RefillRequestAsync(id, requestId, cancellationToken) is null)
            {
                return Results.NotFound(new Refusal("No such refill request for this patient."));
            }

            switch (await refills.DeclineAsync(id, requestId, request.Message, cancellationToken))
            {
                case RefillDeclined.Declined:
                    await refills.NotifyAnsweredAsync(id, Links.Build(addresses.Value.PortalBaseUrl, "/portal"), cancellationToken);
                    return Results.Ok(new RefillDeclinedAnswer(requestId));
                case RefillDeclined.AlreadyAnswered:
                    // As the page, which shows the request again with its answer.
                    await phi.RefillRequestAsync(id, requestId, cancellationToken);
                    return Conflict("Not saved. Someone answered this request first.", OrderRefusalCodes.RefillClosed);
                case RefillDeclined.NotAllowed:
                    return Results.Json(new Refusal(NeedsPanel, OrderRefusalCodes.NotOnPanel), statusCode: StatusCodes.Status403Forbidden);
                case var outcome:
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["message"] = [RefillRequests.DeclineProblem(outcome)!] });
            }
        }, cancellationToken);

    // A refill request the form can't approve: not this patient's, or answered or no longer renewable.
    static IResult? RefillClosed(OrderForm form) =>
        form.Refill is not { } refill
            ? Results.NotFound(new Refusal("No such refill request for this patient."))
            : !refill.Renewable
            ? Conflict($"Not saved. {RefillWords(refill.Waiting ? SignRefusal.NotRenewable : SignRefusal.Answered)}", OrderRefusalCodes.RefillClosed)
            : null;

    const string ProposalDecidedWords = "Not saved. This proposal was already decided.";

    // A dictation's proposal the form can't order: not an order proposed from this clinician's dictation of this patient,
    // or decided already, as the page finds them.
    static IResult? ProposalClosed(OrderForm form) =>
        form.Proposal is null || Areas.Clinical.Pages.Patients.Notes.ProposedFromDictation.From(form.Proposal) is not { } proposed
            ? Results.NotFound(new Refusal("No such proposal for this patient."))
            : !proposed.Waiting
            ? Conflict(ProposalDecidedWords, OrderRefusalCodes.ProposalDecided)
            : null;

    static ProposedShown Proposed(Areas.Clinical.Pages.Patients.Notes.ProposedFromDictation proposed) =>
        new(proposed.Row.Id, proposed.DraftId, proposed.Row.ReviewId, proposed.Before, proposed.Words, proposed.After, proposed.HeardAfter,
            [.. proposed.Warnings.Select(w => $"Check. {Areas.Clinical.Pages.Patients.Notes.ProposedFromDictation.WarningWords(w.Code)} “{w.Said}”")],
            proposed.DictatedAt);

    // The order form's words for a refill it can't approve.
    static string RefillWords(SignRefusal why) => why == SignRefusal.Answered
        ? "This refill request was already answered."
        : "This refill request can't be approved. The medication is no longer active or doesn't match.";

    static ListedOrder Listed(ActiveOrder order) =>
        new(order.Id, order.Type, OrderForms.TypeNames[order.Type], order.Display, OrderForms.Summary(order.Type, order.Details), order.SignedAt);

    static string OnChart(RefillMedication medication) => medication.Dosage is { } dosage ? $"{medication.Display}, {dosage}" : medication.Display;

    // The duplicates and warnings, in the form's order and words.
    static OrderCheck Check(OrderCatalogItem item, OrderForm form) =>
        new(item.Display,
            [.. form.Duplicates.Select(d => new DuplicateShown(d.Display, d.SignedAt))],
            [.. OrderSafetyText.Ordered(form.Warnings).Select(w => new WarningShown(
                w.Kind, w.Source, OrderSafetyText.Heading(w), OrderSafetyText.SeverityName(w.Severity), OrderSafetyText.Advice(w), w.Detail,
                $"Source: {OrderSafetyText.SourceName(w.Source)}{(w.Citation is null ? "." : $". {w.Citation}")}", OrderSafetyText.NeedsReason(w),
                w.Source == Ehr.Data.Reference.DrugInteractionSource.DdInter ? OrderSafetyText.DdInterChecker : null))],
            OrderSigning.Stops(form));

    static ResultsAnswer Shown(OrderResults order, bool onPanel, bool writable, bool labConnected, ClinicTime clinic, CopyOf copy)
    {
        var filed = order.Tests.Where(test => test.Value is not null).ToList();
        var waiting = order.Tests.Where(test => test.Value is null).ToList();
        return new ResultsAnswer(
            order.OrderId, order.Display, order.Type, order.Status, order.SignedBy, order.SignedAt,
            [.. filed.Select(test => new ResultShown(test.Code, TestNames.Short(test.Code, test.Display), TestNames.Full(test.Code, test.Display),
                $"{test.Value!.Value.ToString("0.####", CultureInfo.InvariantCulture)} {Units.Shown(test.Unit)}".TrimEnd(), test.Flag,
                test.Range.Length > 0 ? $"{test.Range} {Units.Shown(test.Unit)}".TrimEnd() : "", test.CollectedAt!.Value))],
            [.. waiting.Select(test => new WaitingTest(test.Code, TestNames.Short(test.Code, test.Display), TestNames.Full(test.Code, test.Display),
                $"({(string.IsNullOrEmpty(test.Unit) ? "no unit" : Units.Shown(test.Unit))}{(test.Range.Length > 0 ? $"; reference {test.Range}" : null)})"))],
            filed.Count(test => test.Flag is not null), order.AcknowledgedBy, order.AcknowledgedAt, order.Seen, onPanel,
            writable && order.HasResults && order.AcknowledgedAt is null,
            order.OpenToResults, writable && order.OpenToResults, labConnected, clinic.ClockName,
            clinic.Now.ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture), copy, clinic.Id, [.. order.Trends.Select(trend => Shown(trend, clinic))]);
    }

    // A trend as _Trend.cshtml draws it, with its words and numbers.
    static TrendShown Shown(Trend trend, ClinicTime clinic) =>
        new(trend.Code, trend.Title, trend.Unit, Trend.Width, Trend.Height,
            trend.HasRange ? new TrendBand(trend.Band.Y, trend.Band.Height) : null, trend.Line,
            [.. trend.Points.Select((point, i) => new TrendMark(Trend.Number(trend.X(i)), Trend.Number(trend.Y(point.Value)), point.IsOutside))],
            clinic.IsUtc ? trend.Summary : trend.SummaryIn(clinic),
            !trend.HasRange ? null : trend.IsScreening
                ? "Values at or above the shaded band need follow-up and are diamonds."
                : "Values outside the shaded reference range are diamonds.",
            clinic.ClockName,
            [.. trend.Points.Reverse().Select(point => new TrendRow(
                clinic.IsUtc ? point.At.UtcDateTime.ToString("MMM d, yyyy HH:mm", CultureInfo.InvariantCulture) : clinic.Format(point.At),
                $"{point.Value.ToString("0.####", CultureInfo.InvariantCulture)}{(point.Flag is null ? "" : point.Flag == VitalFlag.FollowUp ? ", needs follow-up" : ", outside the range")}"))]);

    static RefillAnswer Shown(RefillReview refill, bool writable, CopyOf copy, string clinicTimeZone) =>
        new(refill.Id, refill.MedicationDisplay, refill.Sensitive, $"{OnChart(refill.Medication)} · {refill.Medication.StatusSaid}", refill.AskedBy,
            refill.RequestedAt, refill.Note,
            refill.Status switch { RefillRequestStatus.Completed => "approved", RefillRequestStatus.Rejected => "declined", _ => "waiting" },
            refill.DecidedBy, refill.DecidedAt, refill.OrderedDisplay, refill.DeclineMessage, refill.Renewable, refill.NotRenewable,
            RefillRequests.MaxDeclineLength, writable, copy, clinicTimeZone);
}
