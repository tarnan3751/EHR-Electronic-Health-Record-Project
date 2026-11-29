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
using static Ehr.Web.Api.Desktop.DesktopAnswers;

namespace Ehr.Web.Api.Desktop;

// The desktop app's patients: the clinician's panel, a search across the clinic, one chart, emergency access and the
// panel itself ("Add to my patients", "Remove from my patients"), by the rules DesktopApi says every route shares. The
// JSON is in DesktopApiContract.cs.
//
// The panel and the search list each patient as a recorded read with their part; the search's limit comes from its
// live flag alone, never a number from the client, and criteria that can't be searched are a 400 before the database is
// asked. The chart is the offline copy's (PhiReader.DesktopChartAsync), open on the panel or, only when the request says
// it will show the chart and never keep it (emergencyAccess=true), under the clinician's emergency access. Row-level
// security lets a clinician read every patient, so the gate, checked again in the reader's own statement, is all that
// stands between a clinician and a chart; its refusal carries a code and the copy that refused, so a lagging copy's
// refusal doesn't make the desktop drop a chart a newer one would open. A chart on the panel is kept on the desktop, so
// its reads are recorded with the offline copy's part; one open under emergency access is shown and never kept, and
// recorded with the chart's part, as the web chart records it. Emergency access is the Reason page's post, which, like
// the page, doesn't ask whether the patient is on the panel: the desktop offers it only for a chart refused as not open.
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
        InSnapshotAsync(db, site, phi, async () =>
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

        return await InSnapshotAsync(db, site, phi, async () =>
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
        InSnapshotAsync(db, site, phi, async () =>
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
            return FieldProblem("reason", problem);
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
        Refusing(StatusCodes.Status403Forbidden, onPrem.IsReachable ? NotYours : NotYoursNotNow, RefusalCodes.NotOnPanel, copy);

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
    // The WAL position by DesktopApi's rule: on the cloud's copy before the snapshot; on the clinic's server once the
    // snapshot is taken, in the watermark's statement (ChangeLog.WatermarkAndPositionAsync). `read` answers with a function
    // of the copy. The reads' audit events are written together when `read` returns, one statement for the answer however
    // many reads it made (PhiReader.TogetherAsync).
    internal static async Task<IResult> InSnapshotAsync(
        EhrDbContext db, AuditSource site, PhiReader phi, Func<Task<Func<CopyOf, IResult>>> read, CancellationToken cancellationToken)
    {
        var before = await DesktopApi.PositionBeforeSnapshotAsync(db, site, cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var (watermark, position) = site.Name == AuditSources.Cloud
            ? (await ChangeLog.WatermarkAsync(db, cancellationToken), before)
            : await ChangeLog.WatermarkAndPositionAsync(db, cancellationToken);
        var answer = await phi.TogetherAsync(read, cancellationToken);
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
