using System.Data;
using System.Globalization;
using Ehr.Data;
using Ehr.Data.Audit;
using Ehr.Data.Inbox;
using Ehr.Data.Messaging;
using Ehr.Domain.Accounts;
using Ehr.Domain.Audit;
using Ehr.Domain.Inbox;
using Ehr.Domain.Messaging;
using Ehr.Domain.Patients;
using Ehr.Domain.Phi;
using Ehr.Domain.Time;
using Ehr.Web.Accounts;
using Ehr.Web.Forwarding;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using InboxModel = Ehr.Web.Areas.Clinical.Pages.Inbox.IndexModel;

namespace Ehr.Web.Api.Desktop;

// The desktop app's inbox and messages for a clinician: what the web's inbox page (Areas/Clinical/Pages/Inbox) offers a
// clinician, and a clinician's conversations with a patient (Areas/Clinical/Pages/Patients/Messages), for the desktop
// app to draw as its own screens. The JSON is in DesktopInboxContract.cs. Every rule is a domain service's, the one the
// pages call: which items are marked done in the inbox and where each opens (InboxActions), marking one done
// (StaffInbox), who may read and write a conversation and what sending does (ClinicianMessages, with the chart's gate,
// ChartAccess). Each route records what its page records, as the same clinician.
//
// Inbox, under /api/desktop/inbox, a group of its own under the desktop's data group (DesktopApi), and so a clinician's
// only (DesktopClinician) and refused to a build older than the minimum:
//   GET  /inbox?done=true      the clinician's items, what needs action or what was done (ClinicianInbox); an
//                              administrator's kinds are the administration's (DesktopAdminApi), so an account with both
//                              roles has every item once. Each patient named is a recorded read with the inbox's part.
//   POST /inbox/{id}/done      "Mark done": 200 with the item's ID, or a 409 Refusal in the page's words when there was nothing to mark,
//                              the item done already or not this person's, which the page says alike.
//
// Messages, under the patients group (DesktopPatientsApi), so the same policies: the chart's gate first, before anything
// about the patient is read or recorded. A chart not open to the clinician gets the chart's 403 (DesktopPatientsApi.NotOpen).
// Reading needs the chart open; writing needs the patient on the clinician's panel, else a 403 Refusal in the
// conversation page's words.
//   GET  /patients/{id}/messages                    the chart's Messages section: the latest conversations, latest first
//   GET  /patients/{id}/messages/{thread}           one conversation, a recorded read of it; for the care team on the
//                                                   on-site app, the patient's messages in it marked read, as the page does
//   POST /patients/{id}/messages                    a new conversation {subject, body}: 200 with its ID, or a 400
//                                                   ValidationProblem with the page's words by field
//   POST /patients/{id}/messages/{thread}/reply     a reply {body}, the same way
// Sending tells the patient by email that there is a message, with a link to the portal and nothing else, as the pages do.
//
// The reads are GETs in one repeatable-read snapshot, naming the copy that answered (CopyOf); the cloud app answers them
// from its copy. The writes are POSTs in one transaction, which the cloud app forwards to the clinic's server; while it
// can't reach it, they are a 503 with a Refusal ("Not saved. The clinic's server can't be reached."). Nothing is cached.
public static class DesktopInboxApi
{
    public const string Path = "/api/desktop/inbox";

    // As many conversations as the chart's Messages section lists.
    const int ChartThreads = 5;

    // The inbox page's words.
    const string MarkingNeedsTheClinic = "Marking an item done needs the clinic's server.";

    const string NothingToMark = "Nothing to mark. That item may already be done.";

    const string OpenFromTheChart = "Open from the patient's chart.";

    const string AnswersFromTheChart = "Once done, the answers open only from the chart.";

    // The conversation page's words.
    const string AddToReply = "To reply, add this patient to My patients.";

    const string CantSendNow = "Messages can't be sent until the clinic's server is back.";

    // Under the desktop's data group (DesktopApi): the clinician's inbox.
    public static RouteGroupBuilder MapDesktopInbox(this RouteGroupBuilder data)
    {
        var inbox = data.MapGroup("/inbox").AddEndpointFilter(IdentifyAsync);
        inbox.MapGet("", InboxAsync);
        inbox.MapPost("/{id:guid}/done", DoneAsync);
        return inbox;
    }

    // Under the patients group (DesktopPatientsApi), whose filter has already made the answers uncacheable and the
    // clinician known.
    public static RouteGroupBuilder MapDesktopMessages(this RouteGroupBuilder patients)
    {
        patients.MapGet("/{id:guid}/messages", ConversationsAsync);
        patients.MapGet("/{id:guid}/messages/{thread:guid}", ConversationAsync);
        patients.MapPost("/{id:guid}/messages", StartAsync);
        patients.MapPost("/{id:guid}/messages/{thread:guid}/reply", ReplyAsync);
        return patients;
    }

    // Never cached, and only for a signed-in clinician, as the patients group's filter. The Desktop policy's token is the
    // default scheme under /api, so UserContextMiddleware has already handed the clinician to the database.
    static async ValueTask<object?> IdentifyAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        return context.HttpContext.RequestServices.GetRequiredService<UserContext>().UserId is null
            ? Results.StatusCode(StatusCodes.Status403Forbidden)
            : await next(context);
    }

    static Task<IResult> InboxAsync(
        bool? done, EhrDbContext db, PhiReader phi, PatientAssignments assignments, AuditSource site, ClinicTime clinic, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        InSnapshotAsync(db, site, async () =>
        {
            var page = await phi.ClinicianInboxAsync(done ?? false, InboxModel.Limit, cancellationToken);
            // Step 13e: a done pre-visit form item opens nowhere; the page says the chart opens it for a patient on the panel.
            var panel = done == true && page.Items.Any(item => item.Kind == InboxItemKind.FormAlert)
                ? await assignments.PanelIdsAsync(cancellationToken)
                : new HashSet<Guid>();
            return copy => Results.Ok(new ClinicianInbox(
                [.. page.Items.Select(item => Item(item, done == true, onPrem.IsReachable, panel))], page.More, InboxModel.Limit,
                done != true && !onPrem.IsReachable ? MarkingNeedsTheClinic : null, copy, clinic.Id));
        }, cancellationToken);

    static ClinicianInboxItem Item(InboxEntry item, bool done, bool reachable, IReadOnlySet<Guid> panel)
    {
        var markDone = !done && reachable && InboxActions.MarkedHere(item);
        var formAnswers = item.Kind == InboxItemKind.FormAlert && item.SourceTable == "questionnaire_responses" && item.PatientId is not null;
        var note = formAnswers && item.DoneAt is not null && panel.Contains(item.PatientId!.Value) ? OpenFromTheChart
            : markDone && item.Kind == InboxItemKind.FormAlert ? AnswersFromTheChart
            : null;
        return new ClinicianInboxItem(
            item.Id, item.Kind, InboxItemKind.Names.GetValueOrDefault(item.Kind, item.Kind), item.Summary, item.CreatedAt, item.DoneAt, item.PatientId,
            item.PatientName, item.PatientMrn, item.Abnormal, item.Kind == InboxItemKind.FormAlert, markDone,
            InboxActions.ClinicianLink(item) is { } link ? new InboxOpens(link.Target, item.PatientId!.Value, link.Source, link.Words, link.Fragment) : null,
            note);
    }

    // The page's "Mark done" (IndexModel.OnPostDoneAsync).
    static Task<IResult> DoneAsync(Guid id, EhrDbContext db, StaffInbox inbox, CancellationToken cancellationToken) =>
        InTransactionAsync(db, async () => await inbox.CompleteAsync(id, cancellationToken)
            ? Results.Ok(new InboxItemDone(id))
            : Results.Json(new Refusal(NothingToMark), statusCode: StatusCodes.Status409Conflict), cancellationToken);

    // The chart's Messages section: read as one view of the patient's conversations (PhiReader.ThreadsAsync), a recorded
    // read of the patient with the conversations' part.
    static Task<IResult> ConversationsAsync(
        Guid id, EhrDbContext db, PhiReader phi, ClinicianMessages messages, AuditSource site, ClinicTime clinic, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        InSnapshotAsync(db, site, async () =>
        {
            var gate = await messages.GateAsync(id, cancellationToken);
            if (!ClinicianMessages.Opens(gate, writing: false)
                || await phi.ThreadsAsync(id, asPatient: false, ChartThreads, cancellationToken) is not { } threads)
            {
                return copy => DesktopPatientsApi.NotOpen(onPrem, copy);
            }

            return copy => Results.Ok(new PatientConversations(
                id, Named(threads.Patient), threads.Patient.Mrn,
                [.. threads.Threads.Select(t => new ConversationListed(t.Id, t.Subject, t.LastMessageAt, t.Unread > 0))],
                gate.OnPanel && onPrem.IsReachable, copy, clinic.Id));
        }, cancellationToken);

    // The conversation page's GET.
    static Task<IResult> ConversationAsync(
        Guid id, Guid thread, EhrDbContext db, PhiReader phi, ClinicianMessages messages, AuditSource site, SiteKind kind, ClinicTime clinic,
        OnPremStatus onPrem, CancellationToken cancellationToken) =>
        InSnapshotAsync(db, site, async () =>
        {
            var gate = await messages.GateAsync(id, cancellationToken);
            if (!ClinicianMessages.Opens(gate, writing: false))
            {
                return copy => DesktopPatientsApi.NotOpen(onPrem, copy);
            }

            if (await phi.ThreadAsync(thread, id, asPatient: false, cancellationToken) is not { } detail)
            {
                return _ => Results.NotFound();
            }

            await messages.MarkOpenedAsync(detail, gate, kind.TakesWrites, cancellationToken);
            return copy => Results.Ok(new Conversation(
                detail.Id, id, Named(detail.Patient), detail.Patient.Mrn, detail.Subject,
                [.. detail.Messages.Select(m => new ConversationMessage(m.Id, m.SenderKind, m.From, m.Body, m.SentAt, m.SenderKind == MessageSender.Staff))],
                gate.OnPanel && onPrem.IsReachable, !gate.OnPanel ? AddToReply : !onPrem.IsReachable ? CantSendNow : null, copy, clinic.Id));
        }, cancellationToken);

    // The New message page's post: the gate, its read of the patient for the banner (PhiReader.HeaderAsync), then sending.
    static Task<IResult> StartAsync(
        Guid id, NewConversation request, EhrDbContext db, PhiReader phi, ClinicianMessages messages, OnPremStatus onPrem, IOptions<SiteAddresses> addresses,
        CancellationToken cancellationToken) =>
        InTransactionAsync(db, async () =>
        {
            if (await WriteRefusalAsync(id, messages, onPrem, cancellationToken) is { } refused)
            {
                return refused;
            }

            if (await phi.HeaderAsync(id, AuditParts.Conversations, cancellationToken) is null)
            {
                return Results.NotFound();
            }

            var sent = await messages.StartAsync(id, request.Subject, request.Body, PortalMessages(addresses), cancellationToken);
            return sent.Errors.Count > 0 ? Problems(sent.Errors)
                : sent.Sent ? Results.Ok(new ConversationSent(sent.Thread!.Value))
                : DesktopPatientsApi.NotOpen(onPrem);
        }, cancellationToken);

    // The conversation page's post: the gate, its read of the conversation (PhiReader.ThreadAsync), then sending. A
    // reply the database refuses is answered as the page answers it, on the reply's field.
    static Task<IResult> ReplyAsync(
        Guid id, Guid thread, ConversationReply request, EhrDbContext db, PhiReader phi, ClinicianMessages messages, OnPremStatus onPrem,
        IOptions<SiteAddresses> addresses, CancellationToken cancellationToken) =>
        InTransactionAsync(db, async () =>
        {
            if (await WriteRefusalAsync(id, messages, onPrem, cancellationToken) is { } refused)
            {
                return refused;
            }

            if (await phi.ThreadAsync(thread, id, asPatient: false, cancellationToken) is null)
            {
                return Results.NotFound();
            }

            var sent = await messages.ReplyAsync(id, thread, request.Body, PortalMessages(addresses), cancellationToken);
            return sent.Sent
                ? Results.Ok(new ConversationSent(thread))
                : Problems(sent.Errors.Count > 0 ? sent.Errors : new Dictionary<string, string> { ["Body"] = ClinicianMessages.ReloadAndTryAgain });
        }, cancellationToken);

    // Writing: the chart's refusal when it isn't open to the clinician at all; the page's words when it is open only under
    // emergency access, which lets them read but not write.
    static async Task<IResult?> WriteRefusalAsync(Guid id, ClinicianMessages messages, OnPremStatus onPrem, CancellationToken cancellationToken)
    {
        var gate = await messages.GateAsync(id, cancellationToken);
        return ClinicianMessages.Opens(gate, writing: true) ? null
            : gate.Open ? Results.Json(new Refusal(AddToReply), statusCode: StatusCodes.Status403Forbidden)
            : DesktopPatientsApi.NotOpen(onPrem);
    }

    static string PortalMessages(IOptions<SiteAddresses> addresses) => Links.Build(addresses.Value.PortalBaseUrl, "/portal/messages");

    static string Named(Ehr.Data.Patients.Patient patient) => $"{patient.FamilyName}, {patient.GivenName}";

    // The pages' field names ("Subject", "Body") as the JSON's ("subject", "body").
    static IResult Problems(IReadOnlyDictionary<string, string> errors) =>
        Results.ValidationProblem(errors.ToDictionary(e => System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(e.Key), e => new[] { e.Value }));

    // One transaction for a write, committed when the handler returns, as a page's post is (DatabaseTransactionFilter).
    static async Task<IResult> InTransactionAsync(EhrDbContext db, Func<Task<IResult>> write, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var result = await write();
        await transaction.CommitAsync(CancellationToken.None);
        return result;
    }

    // One snapshot for the watermark and the reads, committed before the answer is written, with the WAL position by
    // DesktopApi's rule, as DesktopPatientsApi's: `read` answers with a function of the copy, made once it is known.
    static async Task<IResult> InSnapshotAsync(
        EhrDbContext db, AuditSource site, Func<Task<Func<CopyOf, IResult>>> read, CancellationToken cancellationToken)
    {
        var before = await DesktopApi.PositionBeforeSnapshotAsync(db, site, cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var watermark = await ChangeLog.WatermarkAsync(db, cancellationToken);
        var answer = await read();
        var position = await DesktopApi.PositionAfterReadsAsync(db, site, before, cancellationToken);
        await transaction.CommitAsync(CancellationToken.None);
        return answer(new CopyOf(site.Name, watermark.ToString(CultureInfo.InvariantCulture), position));
    }
}
