using System.Data;
using System.Globalization;
using System.Text.Json;
using Ehr.Data;
using Ehr.Data.Patients;
using Ehr.Data.Scheduling;
using Ehr.Domain.Audit;
using Ehr.Domain.Phi;
using Ehr.Domain.Scheduling;
using Ehr.Domain.Time;
using Ehr.Web.Forwarding;
using Microsoft.EntityFrameworkCore;

namespace Ehr.Web.Api.Desktop;

// The desktop app's schedule: what the web's schedule pages offer a clinician (Areas/Clinical/Pages/Schedule: the day,
// one appointment and its changes, and booking), for the desktop to draw as its own screens. Every rule is the
// schedule's domain service's, the one those pages call (AppointmentDesk): whose day and which reasons are shown, who may
// open and change an appointment and book one, and what is wrong with a form, in the pages' words. The JSON is in
// DesktopScheduleContract.cs.
//
//   GET  /api/desktop/schedule?clinician=&day=                              a clinician's day (the schedule page)
//   GET  /api/desktop/patients/{patientId}/appointments/{id}                one appointment (its page)
//   POST /api/desktop/patients/{patientId}/appointments/{id}/check-in       Check in
//   POST /api/desktop/patients/{patientId}/appointments/{id}/no-show        Mark as a no-show
//   POST /api/desktop/patients/{patientId}/appointments/{id}/reschedule     Save new time
//   POST /api/desktop/patients/{patientId}/appointments/{id}/cancel         Cancel appointment
//   GET  /api/desktop/patients/{patientId}/appointments/new                 the booking form (Book appointment)
//   POST /api/desktop/patients/{patientId}/appointments                     Book appointment
//
// The day has no gate, as its page has none: each patient it names is a recorded read with the schedule's part
// (PhiReader.ScheduleAsync), and a reason for a colleague's patient off the clinician's panel is left out. An appointment
// is behind the chart's gate, as its page is (AppointmentDesk.OpenAsync, ChartAccess), before anything about it is read:
// viewing needs the chart open (the patient on the panel, or the clinician's emergency access in force), and a chart not
// open gets the chart's 403 (DesktopPatientsApi.NotOpen's body), reading and recording nothing; a change needs the
// patient on the panel, and under emergency access alone gets a 403 with the page's words for that (PanelOnly). Booking
// needs the patient on the panel, as its page does, the chart's 403 for a chart not open and PanelOnly under emergency
// access. An appointment that isn't the patient's in the path, or nobody's, is a 404, as the page's unknown appointment.
//
// What is recorded is what the pages record: the appointment's GET one read of the patient with the appointments' part;
// each change that read (the page's post reads it first), the write the trigger records, and the read of the
// appointment as it now is, which the answer carries (the page's redirect reads it again); the booking form's GET and
// POST the patient's header read with the appointments' part, and the POST the booking's write.
//
// Reads are GETs, each in one repeatable-read snapshot whose copy it names (CopyOf), so the cloud app answers them from
// its copy while the clinic can't be reached, as it answers the pages' reads. Writes are POSTs in one transaction, which
// the cloud app forwards to the clinic's server, the one that can save, and refuses with a 503 Refusal while it can't
// (CloudForwardingMiddleware covers everything under /api/desktop/patients). Field errors are a 400 ValidationProblem by
// the form's field names in camelCase; a time the clinician is already booked for is the same with a 409, as the page
// answers it; a change to an appointment someone else changed first is a 409 Refusal (ScheduleRefusalCodes.Changed),
// and nothing is saved. Nothing is cached. All of it is under the desktop's data group (DesktopApi): the Desktop and
// DesktopClinician policies, so a clinician's token only, and the minimum version.
public static class DesktopScheduleApi
{
    public const string Path = "/api/desktop/schedule";

    static readonly string NotYours =
        $"Not one of your patients. Break the glass to open their chart: access is audited and lasts {Ehr.Domain.Patients.BreakGlass.Duration.TotalHours} hours. The patient can see this access in the portal.";

    const string NotYoursNotNow = "Not one of your patients. Breaking the glass needs the clinic's server.";

    public static void MapDesktopSchedule(this RouteGroupBuilder data)
    {
        var schedule = data.MapGroup("/schedule").AddEndpointFilter(IdentifyAsync);
        schedule.MapGet("", DayAsync);
        var appointments = data.MapGroup("/patients/{patientId:guid}/appointments").AddEndpointFilter(IdentifyAsync);
        appointments.MapGet("/new", BookingFormAsync);
        appointments.MapPost("", BookAsync);
        appointments.MapGet("/{id:guid}", AppointmentAsync);
        appointments.MapPost("/{id:guid}/check-in", CheckInAsync);
        appointments.MapPost("/{id:guid}/no-show", NoShowAsync);
        appointments.MapPost("/{id:guid}/reschedule", RescheduleAsync);
        appointments.MapPost("/{id:guid}/cancel", CancelAsync);
    }

    // Never cached, and only for a signed-in clinician, whom UserContextMiddleware has already handed to the database
    // (as DesktopPatientsApi's IdentifyAsync).
    static async ValueTask<object?> IdentifyAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        return context.HttpContext.RequestServices.GetRequiredService<UserContext>().UserId is null
            ? Results.StatusCode(StatusCodes.Status403Forbidden)
            : await next(context);
    }

    static Task<IResult> DayAsync(
        Guid? clinician, string? day, EhrDbContext db, AppointmentDesk desk, UserContext user, AuditSource site, ClinicTime clinic,
        CancellationToken cancellationToken) =>
        InSnapshotAsync(db, site, async copy =>
        {
            var shown = await desk.DayAsync(user.UserId!.Value, clinician, day, cancellationToken);
            return Results.Ok(new ScheduleAnswer(
                Day(shown.Date), shown.Date.ToString("dddd, MMMM d, yyyy", CultureInfo.InvariantCulture), Day(shown.Date.AddDays(-1)), Day(shown.Date.AddDays(1)),
                shown.Shown, [.. shown.Clinicians.Select(c => new ScheduleClinician(c.Id, c.Name))],
                [.. shown.Appointments.Select(a => new ScheduledAppointment(
                    a.Id, a.PatientId, a.PatientName ?? "", a.PatientMrn ?? "", a.StartsAt, a.Minutes, AppointmentForm.Time(clinic, a),
                    shown.ShowsReason(a) ? a.Reason : null, a.Status, AppointmentStatus.Names[a.Status]))],
                copy, clinic.Id));
        }, cancellationToken);

    static Task<IResult> AppointmentAsync(
        Guid patientId, Guid id, EhrDbContext db, AppointmentDesk desk, AuditSource site, ClinicTime clinic, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        InSnapshotAsync(db, site, async copy =>
        {
            var opening = await desk.OpenAsync(id, changing: false, patientId, cancellationToken);
            return opening.Access == AppointmentAccess.Open
                ? Results.Ok(Describe(opening, copy, clinic, onPrem))
                : Refused(opening.Access, onPrem, AppointmentDesk.ChangingNeedsThePanel);
        }, cancellationToken);

    static Task<IResult> CheckInAsync(
        Guid patientId, Guid id, VersionRequest request, EhrDbContext db, AppointmentDesk desk, AuditSource site, ClinicTime clinic, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        ChangeAsync(patientId, id, "checked-in", db, desk, site, clinic, onPrem, detail => desk.CheckInAsync(detail, request.Version, cancellationToken),
            cancellationToken);

    static Task<IResult> NoShowAsync(
        Guid patientId, Guid id, VersionRequest request, EhrDbContext db, AppointmentDesk desk, AuditSource site, ClinicTime clinic, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        ChangeAsync(patientId, id, "no-show", db, desk, site, clinic, onPrem, _ => desk.NoShowAsync(id, request.Version, cancellationToken), cancellationToken);

    static Task<IResult> RescheduleAsync(
        Guid patientId, Guid id, RescheduleRequest request, EhrDbContext db, AppointmentDesk desk, AuditSource site, ClinicTime clinic, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        ChangeAsync(patientId, id, "rescheduled", db, desk, site, clinic, onPrem,
            _ => desk.RescheduleAsync(id, request.Version, request.Day, request.Time, request.Minutes ?? 0, request.Reason, cancellationToken), cancellationToken);

    static Task<IResult> CancelAsync(
        Guid patientId, Guid id, CancelRequest request, EhrDbContext db, AppointmentDesk desk, AuditSource site, ClinicTime clinic, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        ChangeAsync(patientId, id, "cancelled", db, desk, site, clinic, onPrem, _ => desk.CancelAsync(id, request.Version, request.CancelReason, cancellationToken),
            cancellationToken);

    // A change, as the page's post makes it: the gate and the read (OpenAsync, changing), the change, and then, saved,
    // the appointment read again as it now is.
    static Task<IResult> ChangeAsync(
        Guid patientId, Guid id, string saved, EhrDbContext db, AppointmentDesk desk, AuditSource site, ClinicTime clinic, OnPremStatus onPrem,
        Func<AppointmentDetail, Task<AppointmentChange>> change, CancellationToken cancellationToken) =>
        InTransactionAsync(db, async () =>
        {
            var opening = await desk.OpenAsync(id, changing: true, patientId, cancellationToken);
            if (opening.Access != AppointmentAccess.Open)
            {
                return Refused(opening.Access, onPrem, AppointmentDesk.ChangingNeedsThePanel);
            }

            var done = await change(opening.Detail!);
            if (done.Errors.Count > 0)
            {
                return Problems(done);
            }

            if (done.Result != AppointmentResult.Saved)
            {
                return Results.Json(new Refusal(AppointmentDesk.Changed, ScheduleRefusalCodes.Changed), statusCode: StatusCodes.Status409Conflict);
            }

            // Read after the change, in its transaction: the copy is the one that holds it.
            var now = await desk.OpenAsync(id, changing: false, patientId, cancellationToken);
            return Results.Ok(new AppointmentSaved(AppointmentDesk.SavedWords[saved], Describe(now, await CopyAsync(db, site, cancellationToken), clinic, onPrem)));
        }, cancellationToken);

    static Task<IResult> BookingFormAsync(
        Guid patientId, EhrDbContext db, AppointmentDesk desk, UserContext user, AuditSource site, ClinicTime clinic, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        InSnapshotAsync(db, site, async copy =>
        {
            var opening = await desk.OpenBookingAsync(patientId, cancellationToken);
            if (opening.Access != AppointmentAccess.Open)
            {
                return Refused(opening.Access, onPrem, AppointmentDesk.BookingNeedsThePanel);
            }

            // As the page opens: the signed-in clinician, the clinic's tomorrow, 20 minutes.
            return Results.Ok(new BookingForm(
                Banner(opening.Header!.Patient, opening.Header.Allergies), [.. opening.Clinicians.Select(c => new ScheduleClinician(c.Id, c.Name))],
                user.UserId!.Value, Day(clinic.Today.AddDays(1)), 20, Form(clinic), copy, clinic.Id));
        }, cancellationToken);

    static Task<IResult> BookAsync(
        Guid patientId, BookingRequest request, EhrDbContext db, AppointmentDesk desk, OnPremStatus onPrem, CancellationToken cancellationToken) =>
        InTransactionAsync(db, async () =>
        {
            var opening = await desk.OpenBookingAsync(patientId, cancellationToken);
            if (opening.Access != AppointmentAccess.Open)
            {
                return Refused(opening.Access, onPrem, AppointmentDesk.BookingNeedsThePanel);
            }

            var done = await desk.BookAsync(
                patientId, opening.Clinicians, request.Clinician, request.Day, request.Time, request.Minutes ?? 0, request.Reason, cancellationToken);
            return done.Errors.Count > 0
                ? Problems(done)
                : done.Result == AppointmentResult.Saved
                    ? Results.Ok(new AppointmentBooked(AppointmentDesk.Booked))
                    // The page sends the clinician back to the chart: the database refused, as it does for a patient no
                    // longer on the panel.
                    : Refused(AppointmentAccess.PanelOnly, onPrem, AppointmentDesk.BookingNeedsThePanel);
        }, cancellationToken);

    static AppointmentAnswer Describe(AppointmentOpening opening, CopyOf copy, ClinicTime clinic, OnPremStatus onPrem)
    {
        var (appointment, patient) = (opening.Detail!.Appointment, opening.Detail.Patient);
        var booked = appointment.Status == AppointmentStatus.Booked;
        // As the page decides what to show below the appointment.
        var note = opening.CanChange && onPrem.IsReachable ? null
            : booked && !onPrem.IsReachable ? AppointmentDesk.ChangingNeedsTheClinic
            : booked ? AppointmentDesk.ChangingNeedsThePanel
            : null;
        return new AppointmentAnswer(
            new AppointmentShown(
                appointment.Id, appointment.PatientId, appointment.ClinicianId, appointment.Clinician, appointment.StartsAt, appointment.Minutes,
                $"{clinic.Plain(appointment.StartsAt, "dddd, MMMM d, yyyy")}, {AppointmentForm.Time(clinic, appointment)}",
                clinic.Day(appointment.StartsAt), clinic.Plain(appointment.StartsAt, "HH:mm"), appointment.Reason, appointment.Status,
                AppointmentStatus.Names[appointment.Status], appointment.CancelReason, appointment.Version),
            Banner(patient, opening.Detail.Allergies), opening.CanChange && onPrem.IsReachable, note, Form(clinic), copy, clinic.Id);
    }

    static AppointmentPatient Banner(Patient patient, IReadOnlyList<AllergyIntolerance> allergies) => new(
        patient.Id, patient.FamilyName, patient.GivenName, patient.Mrn, patient.BirthDate,
        [.. allergies.Where(a => a.Code != AllergyIntolerance.NoKnownAllergy).Select(a => a.Display)],
        allergies.Any(a => a.Code != AllergyIntolerance.NoKnownAllergy) ? "listed" : allergies.Count > 0 ? "none-known" : "not-recorded");

    static WhenForm Form(ClinicTime clinic) =>
        new(Appointments.Lengths, $"Time, {clinic.ClockName}", Appointments.MaximumLength, Appointments.MaximumReasonLength);

    static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    // The form's field errors by their names in camelCase; an overlap with a 409, as the page answers it.
    static IResult Problems(AppointmentChange change) =>
        Results.ValidationProblem(
            change.Errors.ToDictionary(e => JsonNamingPolicy.CamelCase.ConvertName(e.Key), e => new[] { e.Value }),
            statusCode: change.Result == AppointmentResult.Overlap ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest);

    // Missing: a 404, as the page's. Closed: the chart's refusal, as the patients API answers it. PanelOnly: the
    // page's words for changing (or booking) an appointment of a patient off the panel.
    static IResult Refused(AppointmentAccess access, OnPremStatus onPrem, string panelOnly) => access switch
    {
        AppointmentAccess.Missing => Results.NotFound(),
        AppointmentAccess.PanelOnly => Results.Json(new Refusal(panelOnly, ScheduleRefusalCodes.PanelOnly), statusCode: StatusCodes.Status403Forbidden),
        _ => Results.Json(new Refusal(onPrem.IsReachable ? NotYours : NotYoursNotNow, RefusalCodes.NotOnPanel), statusCode: StatusCodes.Status403Forbidden),
    };

    // One snapshot for the watermark and the reads, committed before the answer is written, so the reads' audit events
    // are saved with them, as a page's are (DesktopPatientsApi.InSnapshotAsync). Not cancellable once done.
    static async Task<IResult> InSnapshotAsync(EhrDbContext db, AuditSource site, Func<CopyOf, Task<IResult>> read, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var result = await read(await CopyAsync(db, site, cancellationToken));
        await transaction.CommitAsync(CancellationToken.None);
        return result;
    }

    // A write's one transaction, as a page's post has (DatabaseTransactionFilter), committed when the handler returns.
    static async Task<IResult> InTransactionAsync(EhrDbContext db, Func<Task<IResult>> write, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var result = await write();
        await transaction.CommitAsync(CancellationToken.None);
        return result;
    }

    // Which copy answers, and its snapshot's watermark (ChangeLog.WatermarkAsync).
    static async Task<CopyOf> CopyAsync(EhrDbContext db, AuditSource site, CancellationToken cancellationToken) =>
        new(site.Name, (await ChangeLog.WatermarkAsync(db, cancellationToken)).ToString(CultureInfo.InvariantCulture));
}
