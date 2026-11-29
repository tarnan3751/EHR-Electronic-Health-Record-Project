using System.Globalization;
using Ehr.Data;
using Ehr.Data.Audit;
using Ehr.Data.Proxies;
using Ehr.Data.Scheduling;
using Ehr.Domain.Accounts;
using Ehr.Domain.Audit;
using Ehr.Domain.Forms;
using Ehr.Domain.Patients;
using Ehr.Domain.Phi;
using Ehr.Domain.Proxies;
using Ehr.Domain.Results;
using Ehr.Domain.Time;
using Ehr.Web.Accounts;
using Ehr.Web.Forwarding;
using Microsoft.Extensions.Options;

namespace Ehr.Web.Api.Desktop;

// What the web chart's "Patient portal" panel opens, for the desktop app to draw as its own screens: a patient's pre-visit
// forms and one form's answers (Areas/Clinical/Pages/Patients/Forms), the people who can see the record
// (Patients/Proxies), and the portal enrollment code (the chart's Enroll handler). The JSON is in
// DesktopChartAccessContract.cs. Under the patients group (DesktopPatientsApi), so a clinician's token only, the
// minimum version, and never cached.
//
// Every route asks the chart's gate first (ChartAccess.GateAsync), before anything is read or recorded, and answers the
// chart's own 403 refusal when the chart isn't open to the clinician, or the ID is nobody's (DesktopPatientsApi.NotOpen).
// The reads are open to whoever the chart is open to, on the panel or under emergency access, as the pages are
// (MessagePage's gate); asking for a form and giving or removing access need the patient on the clinician's panel, as
// the pages' posts do, and are otherwise a 403 Refusal in the page's words. Every rule is a domain service's, the one
// the page calls (PreVisitForms, ClinicProxyGrants, PatientEnrollments), and each route records what the page records:
// the forms list as a read, or a view of sensitive items when they are shown, with the forms' part; one form's answers as
// a view of sensitive items; the proxies list as a read with the access part; the enrollment code's issue event. The one
// difference: the Response page also opens to a clinician who holds the inbox's open item for that answer, whose chart
// isn't open to them; this route keeps the chart's gate, so the desktop never reads past it.
//
//   GET  /{id}/forms?sensitive=true|false        the forms page
//   POST /{id}/forms                             "Ask for form": {appointmentId, questionnaire}; answers the page's notice
//   GET  /{id}/forms/{responseId}                one form's answers
//   GET  /{id}/proxies                           "People who can see this record"
//   POST /{id}/proxies                           "Give access": {email, scope, days}
//   POST /{id}/proxies/{grantId}/revoke          "Remove access"
//   POST /{id}/enrollment-code                   "Issue an enrollment code": the code, shown only once; on the panel only
//
// Reads are GETs in one repeatable-read snapshot that names the copy (CopyOf), which the cloud app answers from its copy
// when the clinic can't be reached, as it answers the pages; writes are POSTs in one transaction, which it forwards to
// the clinic's server and refuses with a 503 while it can't reach it (Forwarding/).
static class DesktopChartAccessApi
{
    // As the chart says it: "Single use, valid for 14 days." The database sets the fourteen days (45-codes.sql).
    const int EnrollmentDays = 14;

    const string AskNotOnPanel = "To ask for a pre-visit form, add this patient to My patients.";

    const string ChangeNotOnPanel = "To give or remove access, add this patient to My patients.";

    // Stricter than the chart's handler on purpose: a code lets whoever holds it register the patient's portal account,
    // so the desktop issues one only for a patient on the clinician's panel, never under emergency access alone.
    const string EnrollNotOnPanel = "To issue an enrollment code, add this patient to My patients.";

    const string NotFound = "Not found. The form may have been removed, or isn't this patient's.";

    public static void MapDesktopChartAccess(this RouteGroupBuilder patients)
    {
        patients.MapGet("/{id:guid}/forms", FormsAsync);
        patients.MapPost("/{id:guid}/forms", AskAsync);
        patients.MapGet("/{id:guid}/forms/{responseId:guid}", AnswersAsync);
        patients.MapGet("/{id:guid}/proxies", ProxiesAsync);
        patients.MapPost("/{id:guid}/proxies", GiveAsync);
        patients.MapPost("/{id:guid}/proxies/{grantId:guid}/revoke", RevokeAsync);
        patients.MapPost("/{id:guid}/enrollment-code", EnrollAsync);
    }

    static Task<IResult> FormsAsync(
        Guid id, bool? sensitive, EhrDbContext db, PhiReader phi, ChartAccess access, PreVisitForms forms, AuditSource site, ClinicTime clinic,
        OnPremStatus onPrem, CancellationToken cancellationToken) =>
        DesktopPatientsApi.InSnapshotAsync(db, site, async () =>
        {
            var gate = await access.GateAsync(id, cancellationToken);
            if (!gate.Open || await phi.FormsAsync(id, sensitive == true, cancellationToken) is not { } read)
            {
                return copy => DesktopPatientsApi.NotOpen(onPrem, copy);
            }

            var questionnaires = gate.OnPanel ? await forms.QuestionnairesAsync(cancellationToken) : [];
            var ask = !gate.OnPanel ? FormAsk.NotOnPanel
                : !onPrem.IsReachable ? FormAsk.NeedsServer
                : read.Upcoming.Count == 0 ? FormAsk.NoAppointments
                : FormAsk.Yes;
            var now = DateTimeOffset.UtcNow;
            return copy => Results.Ok(new DesktopPatientForms(
                gate.OnPanel, read.SensitiveShown, read.Hidden, ask,
                // The form's choices only where the page offers the form: on the panel.
                gate.OnPanel ? [.. read.Upcoming.Select(a => new DesktopUpcomingAppointment(a.Id, a.StartsAt, a.Clinician))] : [],
                gate.OnPanel ? [.. questionnaires.Select(q => new DesktopQuestionnaire(q.Code, q.Title))] : [],
                [.. read.Forms.Select(form => Form(form, now))],
                [.. PreVisitForms.Trends(read.Forms).Select(trend => Drawn(trend, clinic))],
                clinic.Id, copy));
        }, cancellationToken);

    static async Task<IResult> AskAsync(
        Guid id, AskForFormRequest request, EhrDbContext db, PhiReader phi, ChartAccess access, PreVisitForms forms, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        await DesktopPatientsApi.InTransactionAsync(db, async () =>
        {
            var gate = await access.GateAsync(id, cancellationToken);
            if (!gate.Open)
            {
                return DesktopPatientsApi.NotOpen(onPrem);
            }

            if (!gate.OnPanel)
            {
                return Results.Json(new Refusal(AskNotOnPanel), statusCode: StatusCodes.Status403Forbidden);
            }

            // The page reads the forms first, as a plain read, for its upcoming appointments; so does this.
            if (await phi.FormsAsync(id, sensitive: false, cancellationToken) is not { } read)
            {
                return DesktopPatientsApi.NotOpen(onPrem);
            }

            var outcome = await forms.AskCheckedAsync(id, read.Upcoming, request.AppointmentId ?? Guid.Empty, request.Questionnaire, cancellationToken);
            return outcome switch
            {
                AskOutcome.Asked => Results.Ok(new ChartAccessDone("Form asked for.")),
                // The page's one notice for the form, said of both fields.
                AskOutcome.Missing => Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["appointmentId"] = [PreVisitForms.AskProblem(outcome)],
                    ["questionnaire"] = [PreVisitForms.AskProblem(outcome)],
                }),
                _ => Results.Json(new Refusal(PreVisitForms.AskProblem(outcome)), statusCode: StatusCodes.Status409Conflict),
            };
        }, cancellationToken);

    static Task<IResult> AnswersAsync(
        Guid id, Guid responseId, EhrDbContext db, PhiReader phi, ChartAccess access, AuditSource site, ClinicTime clinic, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        DesktopPatientsApi.InSnapshotAsync(db, site, async () =>
        {
            if (!(await access.GateAsync(id, cancellationToken)).Open)
            {
                return copy => DesktopPatientsApi.NotOpen(onPrem, copy);
            }

            if (await phi.FormAnswersAsync(id, responseId, heldInInbox: false, cancellationToken) is not { } read)
            {
                // Named by the copy that didn't find it, as the chart's refusal is, so a lagging copy's can be told apart.
                return copy => Results.Json(new Refusal(NotFound, Copy: copy), statusCode: StatusCodes.Status404NotFound);
            }

            var form = read.Form;
            var answered = form.Response!;
            var definition = form.Definition;
            return copy => Results.Ok(new DesktopFormAnswers(
                answered.Id, form.Title, form.AppointmentStartsAt, form.AppointmentClinician, answered.AnsweredAt, AnsweredBy(answered),
                answered.Score, definition.Max, answered.Band, answered.FollowUp,
                answered.Alert ? [.. definition.NeedingReview(answered.Answers).Select(q => new DesktopReviewedQuestion(q.Number, q.Item.Text))] : [],
                definition.Prompt,
                [.. definition.Items.Select(item =>
                {
                    var chosen = answered.Answers.TryGetValue(item.Code, out var code) ? definition.AnswersTo(item).FirstOrDefault(answer => answer.Code == code) : null;
                    return new DesktopFormAnswer(item.Text, chosen?.Text ?? "Not answered", item.Scored ? chosen?.Score : null);
                })],
                definition.Attribution, clinic.Id, copy));
        }, cancellationToken);

    static Task<IResult> ProxiesAsync(
        Guid id, EhrDbContext db, PhiReader phi, ChartAccess access, AuditSource site, ClinicTime clinic, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        DesktopPatientsApi.InSnapshotAsync(db, site, async () =>
        {
            var gate = await access.GateAsync(id, cancellationToken);
            if (!gate.Open || await phi.ProxyGrantsAsync(id, asPatient: false, cancellationToken) is not { } read)
            {
                return copy => DesktopPatientsApi.NotOpen(onPrem, copy);
            }

            return copy => Results.Ok(new DesktopProxies(
                gate.OnPanel,
                !gate.OnPanel ? ProxyChange.NotOnPanel : !onPrem.IsReachable ? ProxyChange.NeedsServer : ProxyChange.Yes,
                [.. read.Grants.Select(g => new DesktopProxyGrant(
                    g.Id, g.Email, g.Scope, ProxyAccess.ScopeLabel(g.Scope), g.IncludeSensitive, g.ByClinic, g.GrantedAt, g.ExpiresAt, g.RevokedAt,
                    g.InForce ? "in-force" : g.RevokedAt is not null ? "removed" : "expired"))],
                [.. ProxyScope.All.Select(scope => new DesktopChoice(scope, ProxyAccess.ScopeLabel(scope)))],
                [.. ProxyAccess.Durations.Select(d => new DesktopDuration(d.Days, d.Label))],
                clinic.Id, copy));
        }, cancellationToken);

    static Task<IResult> GiveAsync(
        Guid id, GiveProxyAccessRequest request, EhrDbContext db, PhiReader phi, ChartAccess access, ClinicProxyGrants proxies,
        IOptions<SiteAddresses> addresses, OnPremStatus onPrem, CancellationToken cancellationToken) =>
        DesktopPatientsApi.InTransactionAsync(db, async () =>
        {
            var (refused, grants) = await GrantsToChangeAsync(id, phi, access, onPrem, cancellationToken);
            if (refused is not null)
            {
                return refused;
            }

            var errors = await proxies.GiveAsync(id, grants, request.Email, request.Scope, request.Days ?? 0,
                path => Links.Build(addresses.Value.PortalBaseUrl, path), cancellationToken);
            // The page's fields' words, by field: email, scope, days.
            return errors.Count == 0
                ? Results.Ok(new ChartAccessDone("Access given."))
                : Results.ValidationProblem(errors.ToDictionary(e => e.Key.ToLowerInvariant(), e => new[] { e.Value }));
        }, cancellationToken);

    static Task<IResult> RevokeAsync(
        Guid id, Guid grantId, EhrDbContext db, PhiReader phi, ChartAccess access, ClinicProxyGrants proxies, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        DesktopPatientsApi.InTransactionAsync(db, async () =>
        {
            var (refused, grants) = await GrantsToChangeAsync(id, phi, access, onPrem, cancellationToken);
            if (refused is not null)
            {
                return refused;
            }

            // As the page's: a grant that isn't this patient's and in force is not found.
            return await proxies.RevokeAsync(grants, grantId, cancellationToken) ? Results.Ok(new ChartAccessDone("Access removed.")) : Results.NotFound();
        }, cancellationToken);

    // The chart's gate, and the panel, as the proxies page's posts ask them; then its list, read as the page reads it
    // before a change. The refusal, or the grants.
    static async Task<(IResult? Refused, IReadOnlyList<ProxyGrantEntry> Grants)> GrantsToChangeAsync(
        Guid id, PhiReader phi, ChartAccess access, OnPremStatus onPrem, CancellationToken cancellationToken)
    {
        var gate = await access.GateAsync(id, cancellationToken);
        if (!gate.Open)
        {
            return (DesktopPatientsApi.NotOpen(onPrem), []);
        }

        if (!gate.OnPanel)
        {
            return (Results.Json(new Refusal(ChangeNotOnPanel), statusCode: StatusCodes.Status403Forbidden), []);
        }

        return await phi.ProxyGrantsAsync(id, asPatient: false, cancellationToken) is { } read ? (null, read.Grants) : (DesktopPatientsApi.NotOpen(onPrem), []);
    }

    // The chart's "Issue an enrollment code", for a patient on the clinician's panel only (EnrollNotOnPanel): the chart's
    // gate first, then the panel. The code is answered once and never kept; its issue is recorded (PatientEnrollments).
    static Task<IResult> EnrollAsync(Guid id, EhrDbContext db, ChartAccess access, PatientEnrollments enrollments, OnPremStatus onPrem, CancellationToken cancellationToken) =>
        DesktopPatientsApi.InTransactionAsync(db, async () =>
        {
            var gate = await access.GateAsync(id, cancellationToken);
            if (!gate.Open)
            {
                return DesktopPatientsApi.NotOpen(onPrem);
            }

            return gate.OnPanel
                ? Results.Ok(new EnrollmentCode(await enrollments.IssueAsync(id, cancellationToken), EnrollmentDays))
                : Results.Json(new Refusal(EnrollNotOnPanel), statusCode: StatusCodes.Status403Forbidden);
        }, cancellationToken);

    // A trend as _Trend.cshtml draws it: every coordinate, the sentence and the table's rows, on the clinic's clock.
    static FormTrend Drawn(Trend trend, ClinicTime clinic) =>
        new(trend.Code, trend.Title, Trend.Width, Trend.Height,
            trend.HasRange ? new FormTrendBand(trend.Band.Y, trend.Band.Height) : null,
            trend.Line,
            [.. trend.Points.Select((point, i) => new FormTrendMark(Trend.Number(trend.X(i)), Trend.Number(trend.Y(point.Value)), point.IsOutside))],
            clinic.IsUtc ? trend.Summary : trend.SummaryIn(clinic),
            trend.HasRange
                ? trend.IsScreening ? "Values at or above the shaded band need follow-up and are diamonds." : "Values outside the shaded reference range are diamonds."
                : null,
            clinic.ClockName,
            [.. trend.Points.Reverse().Select(point => new FormTrendRow(
                clinic.IsUtc ? point.At.UtcDateTime.ToString("MMM d, yyyy HH:mm", CultureInfo.InvariantCulture) : clinic.Format(point.At),
                point.Value.ToString("0.####", CultureInfo.InvariantCulture)
                    + (point.Flag is null ? "" : point.Flag == VitalFlag.FollowUp ? ", needs follow-up" : ", outside the range")))]);

    static DesktopForm Form(FormEntry form, DateTimeOffset now) =>
        new(form.Id, form.AppointmentId, form.AppointmentStartsAt, form.AppointmentClinician, AppointmentStatus.Names[form.AppointmentStatus],
            form.QuestionnaireCode, form.Title,
            form.Response is not null ? "answered" : form.ClosedAt(now) ? "closed" : "open",
            form.OpensAt, form.ClosesAt, form.VisitUnderWay, form.RequestedBy, form.RequestedAt,
            form.Response is { } answered
                ? new DesktopFormResponse(answered.Id, answered.Score, form.Definition.Max, answered.Band, answered.FollowUp,
                    answered.Alert ? [.. form.Definition.NeedingReview(answered.Answers).Select(q => q.Number)] : [], answered.AnsweredAt, AnsweredBy(answered))
                : null);

    // As the pages say who sent the answers.
    static string AnsweredBy(FormResponse answered) => answered.ByProxy ? $"{answered.Proxy}, not the patient" : "the patient";
}
