using System.Data;
using System.Globalization;
using Ehr.Data;
using Ehr.Data.Patients;
using Ehr.Domain.Audit;
using Ehr.Domain.Patients;
using Ehr.Domain.Phi;
using Ehr.Domain.Results;
using Ehr.Domain.Time;
using Microsoft.EntityFrameworkCore;

namespace Ehr.Web.Api.Desktop;

// The desktop app's patients, read-only (the native client's first slice): the clinician's panel, a search across the
// clinic, and one chart on the panel. The desktop draws its own screens from these answers and keeps them in its
// encrypted store, which it shows when no server answers. The JSON is in DesktopApiContract.cs.
//
// Panel, GET /api/desktop/patients/panel: the patients on the clinician's panel, up to PatientSearchCriteria.PanelLimit,
// as the clinic's home lists them, each a recorded read with the panel's part.
//
// Search, GET /api/desktop/patients/search?name=&birthdate=&mrn=&live=true|false: the patients matching every criterion
// given, by the clinic's search page's rules (PatientSearchCriteria), up to 20 as the clinician types (live=true) and
// 50 otherwise: the limit comes from the flag alone, never a number from the client. Each patient listed is a recorded
// read with the search's part, and says whether they are on the panel; a patient off it is listed, as the web search
// lists one as restricted. Criteria that can't be searched are a 400 ValidationProblem, before the database is asked,
// recording nothing.
//
// Chart, GET /api/desktop/patients/{id}/chart: one chart, as the offline copy holds it (PhiReader.DesktopChartAsync),
// with the newest vital signs as the web chart shows them. Only for a patient on the clinician's panel, checked before
// anything is read: row-level security lets a clinician read every patient, so this check is all that stands between
// a clinician and a chart off their panel here. A patient off the panel and an ID that is nobody's get the same 403,
// reading and recording nothing, so the route can't tell anyone who is a patient. Emergency access in force doesn't
// open a chart here: it is started and used in the web app. The chart is kept on the desktop, so its reads are recorded
// with the offline copy's part, and sensitive items are left out and counted, as the offline copy leaves them.
//
// GETs, so the cloud app answers them from its copy when the clinic can't be reached, as it answers the FHIR API's and
// the pages' reads, recording them in its audit queue (CloudAuditFlushMiddleware); any other method is 405 (off-site,
// forwarded to the clinic's server, which answers it). Each answer names the copy that answered and its snapshot's
// watermark (CopyOf), is never cached, and is read in one repeatable-read transaction, so the watermark and the data
// are one snapshot. The routes are one group of their own, under the desktop's data group (DesktopApi), and so a
// clinician's only: the Desktop policy, DesktopClinician beside it, which refuses an administrator's token with a 403
// before anything here runs, and the minimum version (DesktopVersionFilter).
static class DesktopPatientsApi
{
    // As many visits as the offline copy holds.
    const int Visits = 5;

    const string NotYours = "Not one of your patients. Open their chart in the web app, where emergency access can be started.";

    public static RouteGroupBuilder MapDesktopPatients(this RouteGroupBuilder data)
    {
        var patients = data.MapGroup("/patients").AddEndpointFilter(IdentifyAsync);
        patients.MapGet("/panel", PanelAsync);
        patients.MapGet("/search", SearchAsync);
        patients.MapGet("/{id:guid}/chart", ChartAsync);
        return patients;
    }

    // Never cached, and only for a signed-in clinician. The Desktop policy's token is the default scheme under /api
    // (AccountSchemes.Select), so UserContextMiddleware has already handed the clinician to the database: nothing here
    // sets it by hand.
    static async ValueTask<object?> IdentifyAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        return context.HttpContext.RequestServices.GetRequiredService<UserContext>().UserId is null
            ? Results.StatusCode(StatusCodes.Status403Forbidden)
            : await next(context);
    }

    static Task<IResult> PanelAsync(EhrDbContext db, PhiReader phi, AuditSource site, CancellationToken cancellationToken) =>
        InSnapshotAsync(db, site, async copy =>
        {
            var panel = await phi.PanelAsync(PatientSearchCriteria.PanelLimit, cancellationToken);
            return Results.Ok(new PatientList([.. panel.Patients.Select(p => Listed(p, onPanel: true))], panel.More, copy));
        }, cancellationToken);

    static async Task<IResult> SearchAsync(
        string? name, string? birthdate, string? mrn, bool? live, EhrDbContext db, PhiReader phi, PatientAssignments assignments, AuditSource site,
        CancellationToken cancellationToken)
    {
        var (criteria, problems) = PatientSearchCriteria.Check(name, birthdate, mrn);
        if (criteria is null)
        {
            return Results.ValidationProblem(problems.GroupBy(p => p.Field).ToDictionary(g => g.Key, g => g.Select(p => p.Message).ToArray()));
        }

        return await InSnapshotAsync(db, site, async copy =>
        {
            var found = await phi.SearchPatientsAsync(
                criteria.Name, criteria.BirthDate, criteria.Mrn, live == true ? PatientSearchCriteria.LiveLimit : PatientSearchCriteria.Limit, cancellationToken);
            var panel = await assignments.PanelIdsAsync(cancellationToken);
            return Results.Ok(new PatientList([.. found.Patients.Select(p => Listed(p, panel.Contains(p.Id)))], found.More, copy));
        }, cancellationToken);
    }

    static Task<IResult> ChartAsync(
        Guid id, EhrDbContext db, PhiReader phi, PatientAssignments assignments, AuditSource site, ClinicTime clinic, CancellationToken cancellationToken) =>
        InSnapshotAsync(db, site, async copy =>
        {
            // The panel first, before anything about the patient is read. Off the panel, or nobody's ID: one answer.
            if (!await assignments.IsOnPanelAsync(id, cancellationToken) || await phi.DesktopChartAsync(id, Visits, cancellationToken) is not { } chart)
            {
                return Results.Json(new Refusal(NotYours), statusCode: StatusCodes.Status403Forbidden);
            }

            return Results.Ok(new ChartAnswer(DesktopApi.Cached(chart, clinic.Id) with { LatestVitals = [.. chart.LatestVitals.Select(Vital)] }, copy));
        }, cancellationToken);

    // One snapshot for the watermark and the reads (ChangeLog.WatermarkAsync), committed before the answer is written,
    // so the reads' audit events are saved with them, as a page's are. Not cancellable once done (DatabaseTransactionFilter).
    static async Task<IResult> InSnapshotAsync(EhrDbContext db, AuditSource site, Func<CopyOf, Task<IResult>> read, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var watermark = await ChangeLog.WatermarkAsync(db, cancellationToken);
        var result = await read(new CopyOf(site.Name, watermark.ToString(CultureInfo.InvariantCulture)));
        await transaction.CommitAsync(CancellationToken.None);
        return result;
    }

    static ListedPatient Listed(Patient patient, bool onPanel) =>
        new(patient.Id, patient.FamilyName, patient.GivenName, patient.Mrn, patient.BirthDate, onPanel);

    // A vital sign as the web chart shows it (Chart.cshtml): its short name, a blood pressure as one reading, the value
    // and unit as shown, its flags, and up or down against the reading before.
    static CachedVital Vital(LatestVital vital) =>
        new(vital.Code, vital.Diastolic is null ? VitalSigns.Name(vital.Code, vital.Display) : "Blood pressure", vital.Shown, Units.Shown(vital.Unit),
            vital.TakenAt, vital.Flags, vital.Direction, vital.Previous is null ? null : vital.PreviousShown);
}
