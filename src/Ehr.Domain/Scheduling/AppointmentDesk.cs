using System.Globalization;
using Ehr.Data.Audit;
using Ehr.Data.Scheduling;
using Ehr.Domain.Patients;
using Ehr.Domain.Phi;
using Ehr.Domain.Time;
using Microsoft.Extensions.DependencyInjection;

namespace Ehr.Domain.Scheduling;

// The schedule's rules (FR-17), which the web's schedule pages (Ehr.Web's Areas/Clinical/Pages/Schedule) and the
// desktop's schedule API both follow, so neither decides them alone: whose day is shown and which reasons it shows; who
// may open an appointment and who may change it; who may book; and what is wrong with a form, in the pages' words. Each
// read is PhiReader's, recorded as it records it; each write is Appointments', inside the caller's transaction.
//
// When a patient can be checked in or marked a no-show is the schedule's rule too, checked here before the database is
// asked (it holds only the moves between states, db/policies/80-appointments.sql), on the application's clock (Clock):
// checking in is for a patient who has arrived, so only on the appointment's own calendar day on the clinic's clock,
// early or late; marking a no-show is for one who didn't come, so only once the appointment's start has passed, that
// day or any later one.
public sealed class AppointmentDesk(
    PhiReader phi, Appointments appointments, PatientAssignments assignments, ChartAccess access, ClinicTime clinic,
    [FromKeyedServices(AppointmentDesk.Clock)] TimeProvider time)
{
    // The key of the application's clock (TimeProvider) in the services: the system's, and in the tests a shifted one.
    public const string Clock = "ehr-clock";

    // Why a check-in or a no-show isn't saved, after the state ("Not saved."), as the guide writes a failure.
    public const string NotSaved = "Not saved.";

    public const string CheckInNotYet = "Check-in opens on the day of the appointment.";

    public const string CheckInDayPassed = "This appointment's day has passed.";

    public const string NoShowNotYet = "A no-show can be marked after the appointment's start time.";

    public const string Overlap = "This clinician is already booked at that time.";

    public const string ClinicianRequired = "Clinician is required.";

    public const string CancelReasonRequired = "Reason for cancelling is required.";

    public static readonly string CancelReasonTooLong = $"Reason for cancelling must be {Appointments.MaximumReasonLength} characters or fewer.";

    // What the appointment page says: once a change is saved, by what was done; when someone else changed it first; and,
    // for one still booked that this clinician can't change now, why.
    public static readonly IReadOnlyDictionary<string, string> SavedWords = new Dictionary<string, string>
    {
        ["rescheduled"] = "Appointment rescheduled.",
        ["cancelled"] = "Appointment cancelled.",
        ["checked-in"] = "Checked in.",
        ["no-show"] = "Marked as a no-show.",
    };

    public const string Changed = "This appointment changed while the page was open.";

    public const string ChangingNeedsTheClinic = "Changing an appointment needs the clinic's server.";

    public const string ChangingNeedsThePanel = "To change this appointment, add this patient to My patients.";

    // The desktop's words, where the web has a link it leaves out instead: booking for a patient off the panel, and a
    // booking saved, after which the web shows the chart's appointments.
    public const string BookingNeedsThePanel = "To book an appointment, add this patient to My patients.";

    public const string Booked = "Appointment booked.";

    // A clinician's day: the clinician asked for when they are one that can be booked, the signed-in one (me) otherwise;
    // the day asked for, as year-month-day on the clinic's calendar, today's when not given or not a day (one too far
    // from today for a calendar's day to be worked out, such as 9999-12-31, is not one). Each patient
    // named is a recorded read (PhiReader.ScheduleAsync).
    public async Task<ScheduleDay> DayAsync(Guid me, Guid? clinician, string? day, CancellationToken cancellationToken)
    {
        var date = DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var asked)
            && AppointmentForm.Plausible(asked)
            ? asked
            : clinic.Today;
        var clinicians = await appointments.CliniciansAsync(cancellationToken);
        var shown = clinician is { } wanted && clinicians.Any(c => c.Id == wanted) ? wanted : me;
        var panel = shown == me ? [] : await assignments.PanelIdsAsync(cancellationToken);
        // The clinic's calendar day (step 10d): from its midnight to the next.
        var (from, to) = clinic.DayBounds(date);
        return new ScheduleDay(date, shown, me, clinicians, await phi.ScheduleAsync(shown, from, to, cancellationToken), panel);
    }

    // One appointment, behind the chart's gate (ChartAccess) before anything about it is read: whose it is, then whether
    // the chart is open to the clinician, and only then the one recorded read. Viewing needs the chart open (the patient
    // on the panel, or emergency access in force); changing needs the patient on the panel. Patient: when given, an
    // appointment of another patient's is Missing, as one of nobody's is.
    public async Task<AppointmentOpening> OpenAsync(Guid appointmentId, bool changing, Guid? patient, CancellationToken cancellationToken)
    {
        if (await phi.AppointmentPatientAsync(appointmentId, cancellationToken) is not { } whose || (patient is { } expected && expected != whose))
        {
            return new AppointmentOpening(AppointmentAccess.Missing, null, null, false);
        }

        var gate = await access.GateAsync(whose, cancellationToken);
        if (!gate.Open)
        {
            return new AppointmentOpening(AppointmentAccess.Closed, whose, null, false);
        }

        if (changing && !gate.OnPanel)
        {
            return new AppointmentOpening(AppointmentAccess.PanelOnly, whose, null, false);
        }

        return await phi.AppointmentAsync(appointmentId, cancellationToken) is { } detail
            ? new AppointmentOpening(AppointmentAccess.Open, whose, detail, gate.OnPanel)
            : new AppointmentOpening(AppointmentAccess.Missing, null, null, false);
    }

    // The booking form's gate: only for a patient on the clinician's panel, checked before anything is read; then the
    // one recorded read (the patient's header, with the appointments' part) and the clinicians one can book with.
    public async Task<BookingOpening> OpenBookingAsync(Guid patient, CancellationToken cancellationToken)
    {
        var gate = await access.GateAsync(patient, cancellationToken);
        if (!gate.OnPanel)
        {
            return new BookingOpening(gate.Open ? AppointmentAccess.PanelOnly : AppointmentAccess.Closed, null, []);
        }

        return await phi.HeaderAsync(patient, AuditParts.Appointments, cancellationToken) is { } header
            ? new BookingOpening(AppointmentAccess.Open, header, await appointments.CliniciansAsync(cancellationToken))
            : new BookingOpening(AppointmentAccess.Missing, null, []);
    }

    // A booking, held to the form's rules; the database refuses a time the clinician is already booked for.
    public async Task<AppointmentChange> BookAsync(
        Guid patient, IReadOnlyList<(Guid Id, string Name)> clinicians, Guid? clinician, string? day, string? time, int minutes, string? reason,
        CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string>();
        if (clinician is not { } chosen || clinicians.All(c => c.Id != chosen))
        {
            errors["Clinician"] = ClinicianRequired;
        }

        var start = AppointmentForm.Check(clinic, day, time, minutes, reason, errors);
        return errors.Count > 0
            ? AppointmentChange.Invalid(errors)
            : Said(await appointments.BookAsync(patient, clinician!.Value, start!.Value, minutes, reason!, cancellationToken));
    }

    public async Task<AppointmentChange> RescheduleAsync(
        Guid appointment, int version, string? day, string? time, int minutes, string? reason, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string>();
        var start = AppointmentForm.Check(clinic, day, time, minutes, reason, errors);
        return errors.Count > 0
            ? AppointmentChange.Invalid(errors)
            : Said(await appointments.RescheduleAsync(appointment, version, start!.Value, minutes, reason!, cancellationToken));
    }

    // Cancelling needs a reason, trimmed, of at most Appointments.MaximumReasonLength.
    public async Task<AppointmentChange> CancelAsync(Guid appointment, int version, string? cancelReason, CancellationToken cancellationToken)
    {
        var reason = cancelReason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > Appointments.MaximumReasonLength)
        {
            return AppointmentChange.Invalid(new Dictionary<string, string>
            {
                ["CancelReason"] = string.IsNullOrEmpty(reason) ? CancelReasonRequired : CancelReasonTooLong,
            });
        }

        return new AppointmentChange(await appointments.CancelAsync(appointment, version, reason, cancellationToken), Empty);
    }

    // Checking in starts the patient's visit, for the appointment's reason: only on the appointment's day (CheckInRefusal).
    public async Task<AppointmentChange> CheckInAsync(AppointmentDetail detail, int version, CancellationToken cancellationToken) =>
        Timed(detail, version, CheckInRefusal(detail.Appointment)) is { } refused
            ? refused
            : new(await appointments.CheckInAsync(detail.Appointment.Id, version, detail.Patient.Id, detail.Appointment.Reason, cancellationToken), Empty);

    // Marking a no-show: only once the appointment's start has passed (NoShowRefusal).
    public async Task<AppointmentChange> NoShowAsync(AppointmentDetail detail, int version, CancellationToken cancellationToken) =>
        Timed(detail, version, NoShowRefusal(detail.Appointment)) is { } refused
            ? refused
            : new(await appointments.NoShowAsync(detail.Appointment.Id, version, cancellationToken), Empty);

    // Whether a booked appointment can be checked in, or marked a no-show, now: what the pages offer. False for one not
    // booked, whose state the database holds.
    public bool CanCheckIn(AppointmentEntry appointment) => appointment.Status == AppointmentStatus.Booked && CheckInRefusal(appointment) is null;

    public bool CanNoShow(AppointmentEntry appointment) => appointment.Status == AppointmentStatus.Booked && NoShowRefusal(appointment) is null;

    // The appointment's day and today are calendar days on the clinic's clock, from its midnight to the next; the day of
    // the start is the one that counts, however long the appointment.
    string? CheckInRefusal(AppointmentEntry appointment)
    {
        var (today, day) = (DayOf(time.GetUtcNow()), DayOf(appointment.StartsAt));
        return today < day ? CheckInNotYet : today > day ? CheckInDayPassed : null;
    }

    // An instant, the same on every clock: from the start itself on.
    string? NoShowRefusal(AppointmentEntry appointment) => time.GetUtcNow() < appointment.StartsAt ? NoShowNotYet : null;

    DateOnly DayOf(DateTimeOffset moment) => DateOnly.FromDateTime(clinic.At(moment).DateTime);

    // The time's refusal, for the appointment as the page showed it and still booked: one changed since, or no longer
    // booked, is the database's to answer (Changed), as before.
    static AppointmentChange? Timed(AppointmentDetail detail, int version, string? refusal) =>
        refusal is not null && detail.Appointment.Version == version && detail.Appointment.Status == AppointmentStatus.Booked
            ? AppointmentChange.NotNow(refusal)
            : null;

    // An overlap is said on the time, as the forms say it.
    static AppointmentChange Said(AppointmentResult result) =>
        result == AppointmentResult.Overlap
            ? new AppointmentChange(result, new Dictionary<string, string> { ["Time"] = Overlap })
            : new AppointmentChange(result, Empty);

    static readonly IReadOnlyDictionary<string, string> Empty = new Dictionary<string, string>();
}

// A day of the schedule. Panel: the signed-in clinician's patients, read only for a colleague's day.
public sealed record ScheduleDay(
    DateOnly Date, Guid Shown, Guid Me, IReadOnlyList<(Guid Id, string Name)> Clinicians, IReadOnlyList<AppointmentEntry> Appointments, HashSet<Guid> Panel)
{
    // The reason for a visit is clinical: it is shown on the signed-in clinician's own day and for patients on their
    // panel, and left out of a colleague's day otherwise, as a chart off the panel would ask for a reason first.
    public bool ShowsReason(AppointmentEntry appointment) => Shown == Me || Panel.Contains(appointment.PatientId);
}

public enum AppointmentAccess
{
    Open,

    // No such appointment or patient (or, by the API's path, not that patient's appointment).
    Missing,

    // The chart isn't open to the clinician.
    Closed,

    // The chart is open under emergency access, but changing or booking needs the patient on the panel.
    PanelOnly,
}

// The appointment page's gate: whose appointment it is once found, and Detail when open. OnPanel: the patient is on the clinician's panel, so it may be changed.
public sealed record AppointmentOpening(AppointmentAccess Access, Guid? Patient, AppointmentDetail? Detail, bool OnPanel)
{
    public bool CanChange => OnPanel && Detail?.Appointment.Status == AppointmentStatus.Booked;
}

// The booking form's gate: the patient's header and the clinicians one can book with, when open.
public sealed record BookingOpening(AppointmentAccess Access, PatientHeader? Header, IReadOnlyList<(Guid Id, string Name)> Clinicians);

// A booking or change: what the database did (null when the form was refused first), and what is wrong, by field (the
// forms' names: Clinician, Day, Time, Minutes, Reason, CancelReason). An overlap is Result Overlap with its words on Time.
// Refused: a check-in or no-show not allowed at this time, the one reason (AppointmentDesk.CheckInNotYet and the others),
// said after "Not saved."; nothing was asked of the database.
public sealed record AppointmentChange(AppointmentResult? Result, IReadOnlyDictionary<string, string> Errors, string? Refused = null)
{
    public static AppointmentChange Invalid(Dictionary<string, string> errors) => new(null, errors);

    public static AppointmentChange NotNow(string reason) => new(null, new Dictionary<string, string>(), reason);
}
