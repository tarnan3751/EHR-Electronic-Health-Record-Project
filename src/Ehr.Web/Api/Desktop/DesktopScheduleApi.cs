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
using static Ehr.Web.Api.Desktop.DesktopAnswers;

namespace Ehr.Web.Api.Desktop;

// The desktop app's schedule: what the web's schedule pages offer a clinician (Areas/Clinical/Pages/Schedule: the day,
// one appointment and its changes, and booking), by the rules DesktopApi says every route shares and the schedule's
// domain service's (AppointmentDesk). The JSON is in DesktopScheduleContract.cs.
//
// The day has no gate, as its page has none: each patient it names is a recorded read with the schedule's part, and a
// reason for a colleague's patient off the clinician's panel is left out. Viewing an appointment needs the chart open; a
// change or a booking needs the patient on the panel, and under emergency access alone gets a 403 in the page's words.
// An appointment that isn't the patient's in the path, or nobody's, is a 404. Each change records the page post's read,
// its write and the read of the appointment as it now is, which the answer carries (the page's redirect reads it again).
// A time the clinician is already booked for is a ValidationProblem with a 409, as the page answers it; a change to an
// appointment someone else changed first is a 409 Refusal (ScheduleRefusalCodes.Changed), and nothing is saved.
// A check-in off the appointment's clinic day, or a no-show before its start, is a 409 Refusal in the page's words
// (ScheduleRefusalCodes.NotNow), and nothing is saved; the appointment's answer says which it allows now (canCheckIn,
// canNoShow).
public static class DesktopScheduleApi
{
    public const string Path = "/api/desktop/schedule";

    public static void MapDesktopSchedule(this RouteGroupBuilder data)
    {
        var schedule = data.MapGroup("/schedule").AddEndpointFilter(DesktopPatientsApi.IdentifyAsync);
        schedule.MapGet("", DayAsync);
        var appointments = data.MapGroup("/patients/{patientId:guid}/appointments").AddEndpointFilter(DesktopPatientsApi.IdentifyAsync);
        appointments.MapGet("/new", BookingFormAsync);
        appointments.MapPost("", BookAsync);
        appointments.MapGet("/{id:guid}", AppointmentAsync);
        appointments.MapPost("/{id:guid}/check-in", CheckInAsync);
        appointments.MapPost("/{id:guid}/no-show", NoShowAsync);
        appointments.MapPost("/{id:guid}/reschedule", RescheduleAsync);
        appointments.MapPost("/{id:guid}/cancel", CancelAsync);
    }

    static Task<IResult> DayAsync(
        string? clinician, string? day, EhrDbContext db, PhiReader phi, AppointmentDesk desk, UserContext user, AuditSource site, ClinicTime clinic,
        CancellationToken cancellationToken) =>
        DesktopPatientsApi.InSnapshotAsync(db, site, phi, async () =>
        {
            // A clinician that isn't an ID is none asked for, as the page binds it.
            var shown = await desk.DayAsync(user.UserId!.Value, Guid.TryParse(clinician, out var asked) ? asked : null, day, cancellationToken);
            return copy => Results.Ok(new ScheduleAnswer(
                Day(shown.Date), shown.Date.ToString("dddd, MMMM d, yyyy", CultureInfo.InvariantCulture), Day(shown.Date.AddDays(-1)), Day(shown.Date.AddDays(1)),
                shown.Shown, [.. shown.Clinicians.Select(c => new ScheduleClinician(c.Id, c.Name))],
                [.. shown.Appointments.Select(a => new ScheduledAppointment(
                    a.Id, a.PatientId, a.PatientName ?? "", a.PatientMrn ?? "", a.StartsAt, a.Minutes, AppointmentForm.Time(clinic, a),
                    shown.ShowsReason(a) ? a.Reason : null, a.Status, AppointmentStatus.Names[a.Status]))],
                copy, clinic.Id));
        }, cancellationToken);

    static Task<IResult> AppointmentAsync(
        Guid patientId, Guid id, EhrDbContext db, PhiReader phi, AppointmentDesk desk, AuditSource site, ClinicTime clinic, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        DesktopPatientsApi.InSnapshotAsync(db, site, phi, async () =>
        {
            var opening = await desk.OpenAsync(id, changing: false, patientId, cancellationToken);
            return copy => opening.Access == AppointmentAccess.Open
                ? Results.Ok(Describe(opening, copy, clinic, onPrem, desk))
                : Refused(opening.Access, onPrem, AppointmentDesk.ChangingNeedsThePanel, copy);
        }, cancellationToken);

    static Task<IResult> CheckInAsync(
        Guid patientId, Guid id, VersionRequest request, EhrDbContext db, AppointmentDesk desk, AuditSource site, ClinicTime clinic, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        ChangeAsync(patientId, id, "checked-in", db, desk, site, clinic, onPrem, detail => desk.CheckInAsync(detail, request.Version, cancellationToken),
            cancellationToken);

    static Task<IResult> NoShowAsync(
        Guid patientId, Guid id, VersionRequest request, EhrDbContext db, AppointmentDesk desk, AuditSource site, ClinicTime clinic, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        ChangeAsync(patientId, id, "no-show", db, desk, site, clinic, onPrem, detail => desk.NoShowAsync(detail, request.Version, cancellationToken), cancellationToken);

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
        DesktopPatientsApi.InTransactionAsync(db, async () =>
        {
            var opening = await desk.OpenAsync(id, changing: true, patientId, cancellationToken);
            if (opening.Access != AppointmentAccess.Open)
            {
                return Refused(opening.Access, onPrem, AppointmentDesk.ChangingNeedsThePanel);
            }

            var done = await change(opening.Detail!);
            if (done.Refused is { } reason)
            {
                return Refusing(StatusCodes.Status409Conflict, $"{AppointmentDesk.NotSaved} {reason}", ScheduleRefusalCodes.NotNow);
            }

            if (done.Errors.Count > 0)
            {
                return Problems(done);
            }

            if (done.Result != AppointmentResult.Saved)
            {
                return Refusing(StatusCodes.Status409Conflict, AppointmentDesk.Changed, ScheduleRefusalCodes.Changed);
            }

            // Read after the change, in its transaction, as the page's redirect reads it. Saved, the change stands even if
            // the chart closed to the caller meanwhile: then only the words.
            var now = await desk.OpenAsync(id, changing: false, patientId, cancellationToken);
            return Results.Ok(new AppointmentSaved(
                AppointmentDesk.SavedWords[saved], now.Access == AppointmentAccess.Open ? Describe(now, null, clinic, onPrem, desk) : null));
        }, cancellationToken);

    static Task<IResult> BookingFormAsync(
        Guid patientId, EhrDbContext db, PhiReader phi, AppointmentDesk desk, UserContext user, AuditSource site, ClinicTime clinic, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        DesktopPatientsApi.InSnapshotAsync(db, site, phi, async () =>
        {
            var opening = await desk.OpenBookingAsync(patientId, cancellationToken);
            if (opening.Access != AppointmentAccess.Open)
            {
                return copy => Refused(opening.Access, onPrem, AppointmentDesk.BookingNeedsThePanel, copy);
            }

            // As the page opens: the signed-in clinician, the clinic's tomorrow, 20 minutes.
            return copy => Results.Ok(new BookingForm(
                Banner(opening.Header!.Patient, opening.Header.Allergies), [.. opening.Clinicians.Select(c => new ScheduleClinician(c.Id, c.Name))],
                user.UserId!.Value, Day(clinic.Today.AddDays(1)), 20, Form(clinic), copy, clinic.Id));
        }, cancellationToken);

    static Task<IResult> BookAsync(
        Guid patientId, BookingRequest request, EhrDbContext db, AppointmentDesk desk, OnPremStatus onPrem, CancellationToken cancellationToken) =>
        DesktopPatientsApi.InTransactionAsync(db, async () =>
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

    static AppointmentAnswer Describe(AppointmentOpening opening, CopyOf? copy, ClinicTime clinic, OnPremStatus onPrem, AppointmentDesk desk)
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
            Banner(patient, opening.Detail.Allergies), opening.CanChange && onPrem.IsReachable, note, Form(clinic), copy, clinic.Id)
        {
            // As the page offers its two buttons: only where it offers its forms, and only when the rule allows each now.
            CanCheckIn = opening.CanChange && onPrem.IsReachable && desk.CanCheckIn(appointment),
            CanNoShow = opening.CanChange && onPrem.IsReachable && desk.CanNoShow(appointment),
        };
    }

    static AppointmentPatient Banner(Patient patient, IReadOnlyList<AllergyIntolerance> allergies) => new(
        patient.Id, patient.FamilyName, patient.GivenName, patient.Mrn, patient.BirthDate,
        [.. allergies.Where(a => a.Code != AllergyIntolerance.NoKnownAllergy).Select(a => a.Display)],
        allergies.Any(a => a.Code != AllergyIntolerance.NoKnownAllergy) ? "listed" : allergies.Count > 0 ? "none-known" : "not-recorded");

    static WhenForm Form(ClinicTime clinic) =>
        new(Appointments.Lengths, $"Time ({clinic.ClockName})", Appointments.MaximumLength, Appointments.MaximumReasonLength);

    static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    // The form's field errors by their names in camelCase; an overlap with a 409, as the page answers it.
    static IResult Problems(AppointmentChange change) =>
        Results.ValidationProblem(
            change.Errors.ToDictionary(e => JsonNamingPolicy.CamelCase.ConvertName(e.Key), e => new[] { e.Value }),
            statusCode: change.Result == AppointmentResult.Overlap ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest);

    // Missing: a 404, as the page's. Closed: the chart's refusal, as the patients API answers it. PanelOnly: the
    // page's words for changing (or booking) an appointment of a patient off the panel.
    // A read names the copy that refused (copy), a write none.
    static IResult Refused(AppointmentAccess access, OnPremStatus onPrem, string panelOnly, CopyOf? copy = null) => access switch
    {
        AppointmentAccess.Missing => Results.NotFound(),
        AppointmentAccess.PanelOnly => Refusing(StatusCodes.Status403Forbidden, panelOnly, ScheduleRefusalCodes.PanelOnly, copy),
        _ => DesktopPatientsApi.NotOpen(onPrem, copy),
    };
}
