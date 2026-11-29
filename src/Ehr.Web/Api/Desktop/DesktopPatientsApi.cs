using System.Data;
using System.Globalization;
using System.Security.Claims;
using Ehr.Data;
using Ehr.Data.Audit;
using Ehr.Data.Patients;
using Ehr.Domain.Audit;
using Ehr.Domain.Patients;
using Ehr.Domain.Phi;
using Ehr.Domain.Results;
using Ehr.Domain.Time;
using Ehr.Web.Forwarding;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Ehr.Web.Api.Desktop;

// The desktop app's patients: the clinician's panel, a search across the clinic, one chart, and what the web chart offers
// for a patient off the panel and for the panel itself (emergency access, "Add to my patients", "Remove from my
// patients"). The desktop draws its own screens from these answers and keeps the panel and its charts in its encrypted
// store, which it shows when no server answers. The JSON is in DesktopApiContract.cs. Every rule here is a domain
// service's, the one the web's pages call: who may open a chart and change the panel (ChartAccess), and emergency access
// with its reason (BreakGlass).
//
// Panel, GET /api/desktop/patients/panel: the patients on the clinician's panel, up to PatientSearchCriteria.PanelLimit,
// as the clinic's home lists them, each a recorded read with the panel's part. The answer names the clinic's time zone,
// as the search's does, for the desktop to write times in.
//
// Search, GET /api/desktop/patients/search?name=&birthdate=&mrn=&live=true|false: the patients matching every criterion
// given, by the clinic's search page's rules (PatientSearchCriteria), up to 20 as the clinician types (live=true) and
// 50 otherwise: the limit comes from the flag alone, never a number from the client. Each patient listed is a recorded
// read with the search's part, and says whether they are on the panel; a patient off it is listed, as the web search
// lists one as restricted. Criteria that can't be searched are a 400 ValidationProblem, before the database is asked,
// recording nothing.
//
// Chart, GET /api/desktop/patients/{id}/chart?emergencyAccess=true|false: one chart, as the offline copy holds it
// (PhiReader.DesktopChartAsync), with the newest vital signs as the web chart shows them. Only when the chart is open to
// the clinician, as the web chart's is (ChartAccess): the patient on their panel, or, only when the request says it will
// show the chart and never keep it (emergencyAccess=true), their emergency access to it in force. A desktop build that
// doesn't send it keeps every chart it is answered, so without it emergency access isn't asked about and opens nothing.
// That is checked before anything is read, and the reader checks it again in its own statement: row-level security lets
// a clinician read every patient, so this check is all that stands between a clinician and a chart here. A chart not
// open to them and an ID that is nobody's get the same 403, reading and recording nothing, so the route can't tell anyone
// who is a patient; the refusal carries a code (not-on-panel) and the copy that refused (so a lagging copy's refusal
// doesn't make the desktop drop a chart a newer one would open), and its words say emergency access can be started, or,
// off-site with the clinic's server unreachable, that it needs that server, as the Reason page says then. Sensitive
// items are left out and counted, as the offline copy leaves them. A chart on the panel is kept on the desktop, so its
// reads are recorded with the offline copy's part, whatever the parameter says. A chart open under emergency access is
// shown and never kept (ChartAnswer.EmergencyAccess says so, with the access's end), so its reads are recorded as the web
// chart records them under one: reads with the chart's part, which the portal's "Who viewed my record" marks as made
// under emergency access.
//
// Emergency access, POST /api/desktop/patients/{id}/emergency-access with {"reason"}: the Reason page's post. The
// reason's rules and words (BreakGlass.ReasonProblem) are checked first, a 400 ValidationProblem recording nothing; then
// BreakGlass.GrantAsync records the access and its break_glass audit event, the write-audit trigger records the access's
// row, and the database puts it in the administrators' inboxes to review, as for the page. Answers until when it lasts,
// with the clinic's time zone. An ID that is no patient's is a 404, as the page's, and records nothing. As the page's
// post, it doesn't ask whether the patient is on the panel: the desktop offers it only for a chart refused as not open.
//
// Add to my patients and Remove from my patients, POST /api/desktop/patients/{id}/assign and /unassign: the chart's
// buttons (ChartAccess.AssignAsync and UnassignAsync), only for a chart open to the clinician, so adding a patient off
// the panel needs emergency access in force first; otherwise the chart's 403. The write-audit trigger records the
// assignment and its end, as for the page. Answers whether the patient is on the panel now and, off it, the emergency
// access still in force (PanelChange).
//
// The reads are GETs, so the cloud app answers them from its copy when the clinic can't be reached, as it answers the
// FHIR API's and the pages' reads, recording them in its audit queue (CloudAuditFlushMiddleware). The writes are POSTs,
// which it forwards to the clinic's server, the one that can save (Forwarding/); while it can't reach it, a write is a
// 503 with a Refusal ("Not saved. The clinic's server can't be reached."), as the desktop administration's are. Each
// read names the copy that answered, its snapshot's watermark and its WAL position (CopyOf, DesktopApi's position
// rule), and is read in one repeatable-read transaction, so the watermark and the data are one snapshot; each write runs
// in one transaction, as a page's post does. A read off-site just after a forwarded write that doesn't send the write's
// Ehr-Last-Save back (Forwarding/LastSaveCookie.cs) may come from a copy that hasn't replayed the write yet; the
// position says so. Nothing is cached. The routes are one group of their own, under the desktop's data group (DesktopApi), and so a
// clinician's only: the Desktop policy, DesktopClinician beside it, which refuses an administrator's token with a 403
// before anything here runs, and the minimum version (DesktopVersionFilter).
static class DesktopPatientsApi
{
    // As many visits as the offline copy holds.
    const int Visits = 5;

    // Under the desktop group (DesktopApi).
    public const string Path = "/api/desktop/patients";

    // The chart not open to the clinician: the Reason page's words, and what can be done, or, while the clinic's server
    // can't be reached, the page's words for that.
    static readonly string NotYours =
        $"Not one of your patients. Break the glass to open their chart: access is audited and lasts {BreakGlass.Duration.TotalHours} hours. The patient can see this access in the portal.";

    const string NotYoursNotNow = "Not one of your patients. Breaking the glass needs the clinic's server.";

    public static RouteGroupBuilder MapDesktopPatients(this RouteGroupBuilder data)
    {
        var patients = data.MapGroup("/patients").AddEndpointFilter(IdentifyAsync);
        patients.MapGet("/panel", PanelAsync);
        patients.MapGet("/search", SearchAsync);
        patients.MapGet("/{id:guid}/chart", ChartAsync);
        patients.MapPost("/{id:guid}/emergency-access", StartEmergencyAccessAsync);
        patients.MapPost("/{id:guid}/assign", AssignAsync);
        patients.MapPost("/{id:guid}/unassign", UnassignAsync);
        patients.MapDesktopNotes();
        // Pre-visit forms, proxies and the portal enrollment code (DesktopChartAccessApi).
        patients.MapDesktopChartAccess();
        patients.MapDesktopMessages();
        // Vital signs and the chart's lists (DesktopChartEditingApi.cs).
        patients.MapDesktopChartEditing();
        return patients;
    }

    // Never cached, and only for a signed-in clinician. The Desktop policy's token is the default scheme under /api
    // (AccountSchemes.Select), so UserContextMiddleware has already handed the account to the database from the default
    // authentication. The account is taken again here from the principal the policy authorized, and the two must be the
    // same account: a mismatch is refused, never silently read as the other one. Nothing has opened a transaction yet,
    // so the user context set here is the one every transaction of the request starts with.
    internal static async ValueTask<object?> IdentifyAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        http.Response.Headers.CacheControl = "no-store";
        var user = http.RequestServices.GetRequiredService<UserContext>();
        if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var account) || (user.UserId is { } set && set != account))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        user.UserId = account;
        return await next(context);
    }

    static Task<IResult> PanelAsync(EhrDbContext db, PhiReader phi, AuditSource site, ClinicTime clinic, CancellationToken cancellationToken) =>
        InSnapshotAsync(db, site, async () =>
        {
            var panel = await phi.PanelAsync(PatientSearchCriteria.PanelLimit, cancellationToken);
            return copy => Results.Ok(new PatientList([.. panel.Patients.Select(p => Listed(p, onPanel: true))], panel.More, copy, clinic.Id));
        }, cancellationToken);

    static async Task<IResult> SearchAsync(
        string? name, string? birthdate, string? mrn, bool? live, EhrDbContext db, PhiReader phi, PatientAssignments assignments, AuditSource site,
        ClinicTime clinic, CancellationToken cancellationToken)
    {
        var (criteria, problems) = PatientSearchCriteria.Check(name, birthdate, mrn);
        if (criteria is null)
        {
            return Results.ValidationProblem(problems.GroupBy(p => p.Field).ToDictionary(g => g.Key, g => g.Select(p => p.Message).ToArray()));
        }

        return await InSnapshotAsync(db, site, async () =>
        {
            var found = await phi.SearchPatientsAsync(
                criteria.Name, criteria.BirthDate, criteria.Mrn, live == true ? PatientSearchCriteria.LiveLimit : PatientSearchCriteria.Limit, cancellationToken);
            var panel = await assignments.PanelIdsAsync(cancellationToken);
            return copy => Results.Ok(new PatientList([.. found.Patients.Select(p => Listed(p, panel.Contains(p.Id)))], found.More, copy, clinic.Id));
        }, cancellationToken);
    }

    static Task<IResult> ChartAsync(
        Guid id, bool? emergencyAccess, EhrDbContext db, PhiReader phi, ChartAccess access, AuditSource site, ClinicTime clinic, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        InSnapshotAsync(db, site, async () =>
        {
            // The chart's gate first, before anything about the patient is read. Not open, or nobody's ID: one answer.
            // On the panel, the chart is the one the desktop keeps; open only under emergency access, the one it shows,
            // and only when the request says it will (emergencyAccess=true).
            var gate = await access.GateAsync(id, emergencyAccess == true, cancellationToken);
            if (!gate.Open || await phi.DesktopChartAsync(id, Visits, emergencyAccess: !gate.OnPanel, cancellationToken) is not { } chart)
            {
                return copy => NotOpen(onPrem, copy);
            }

            return copy => Results.Ok(new ChartAnswer(
                DesktopApi.Cached(chart, clinic.Id) with { LatestVitals = [.. chart.LatestVitals.Select(Vital)] }, copy,
                gate.EmergencyUntil is { } until ? new EmergencyAccess(until) : null));
        }, cancellationToken);

    // The Reason page's post: its rules for the reason, then the same grant (BreakGlass), and nothing recorded when either
    // refuses.
    static async Task<IResult> StartEmergencyAccessAsync(
        Guid id, EmergencyAccessRequest request, EhrDbContext db, BreakGlass breakGlass, ClinicTime clinic, CancellationToken cancellationToken)
    {
        if (BreakGlass.ReasonProblem(request.Reason) is { } problem)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["reason"] = [problem] });
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        DateTimeOffset until;
        try
        {
            until = await breakGlass.GrantAsync(id, request.Reason!, cancellationToken);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation })
        {
            // No patient has this ID, as the page finds it. The transaction is rolled back.
            return Results.NotFound();
        }

        await transaction.CommitAsync(CancellationToken.None);
        return Results.Ok(new EmergencyAccessStarted(until, clinic.Id));
    }

    static Task<IResult> AssignAsync(Guid id, EhrDbContext db, ChartAccess access, OnPremStatus onPrem, CancellationToken cancellationToken) =>
        InTransactionAsync(db, async () => Changed(await access.AssignAsync(id, cancellationToken), onPrem), cancellationToken);

    static Task<IResult> UnassignAsync(Guid id, EhrDbContext db, ChartAccess access, OnPremStatus onPrem, CancellationToken cancellationToken) =>
        InTransactionAsync(db, async () => Changed(await access.UnassignAsync(id, cancellationToken), onPrem), cancellationToken);

    // The panel's change as the chart's gate now has it, or the chart's refusal when it wasn't open to the clinician.
    static IResult Changed(ChartGate? gate, OnPremStatus onPrem) =>
        gate is null
            ? NotOpen(onPrem)
            : Results.Ok(new PanelChange(gate.OnPanel, gate.EmergencyUntil is { } until ? new EmergencyAccess(until) : null));

    // Copy: the copy that refused, for the chart's refusal (not the writes', which the clinic's server always answers).
    internal static IResult NotOpen(OnPremStatus onPrem, CopyOf? copy = null) =>
        Results.Json(new Refusal(onPrem.IsReachable ? NotYours : NotYoursNotNow, RefusalCodes.NotOnPanel, copy), statusCode: StatusCodes.Status403Forbidden);

    // One transaction for a write, committed when the handler returns, as a page's post is (DatabaseTransactionFilter).
    internal static async Task<IResult> InTransactionAsync(EhrDbContext db, Func<Task<IResult>> write, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var result = await write();
        await transaction.CommitAsync(CancellationToken.None);
        return result;
    }

    // One snapshot for the watermark and the reads (ChangeLog.WatermarkAsync), committed before the answer is written,
    // so the reads' audit events are saved with them, as a page's are. Not cancellable once done (DatabaseTransactionFilter).
    // The WAL position by DesktopApi's rule: on the cloud's copy before the snapshot, on the clinic's server after the
    // reads, so `read` answers with a function of the copy, made once the position is known.
    internal static async Task<IResult> InSnapshotAsync(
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

    static ListedPatient Listed(Patient patient, bool onPanel) =>
        new(patient.Id, patient.FamilyName, patient.GivenName, patient.Mrn, patient.BirthDate, onPanel);

    // A vital sign as the web chart shows it (Chart.cshtml): its short name, a blood pressure as one reading, the value
    // and unit as shown, its flags, and up or down against the reading before.
    static CachedVital Vital(LatestVital vital) =>
        new(vital.Code, vital.Diastolic is null ? VitalSigns.Name(vital.Code, vital.Display) : "Blood pressure", vital.Shown, Units.Shown(vital.Unit),
            vital.TakenAt, vital.Flags, vital.Direction, vital.Previous is null ? null : vital.PreviousShown);
}
