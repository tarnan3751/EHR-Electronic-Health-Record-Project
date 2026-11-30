using System.Text.Json.Serialization;

namespace Ehr.Web.Api.Desktop;

// The JSON that DesktopScheduleApi receives and sends (camelCase on the wire): what the web's schedule pages show, field
// for field, with their words, so the desktop's schedule reads the same. Times are UTC, with the clinic's time zone
// beside them; what the pages write on the clinic's clock (a day, a time range) is written by the server, never worked
// out on the computer, whose zone may differ.

// A clinician's day, as the schedule page shows it. Day: the clinic's calendar day, year-month-day; Heading: as the page
// writes it ("Sunday, November 29, 2026"); PreviousDay and NextDay: the days its buttons go to. Clinician: whose day it
// is, one of Clinicians (every clinician one can book with), the signed-in one unless another was asked for.
public sealed record ScheduleAnswer(
    string Day, string Heading, string PreviousDay, string NextDay, Guid Clinician, IReadOnlyList<ScheduleClinician> Clinicians,
    IReadOnlyList<ScheduledAppointment> Appointments, CopyOf Copy, string ClinicTimeZone);

public sealed record ScheduleClinician(Guid Id, string Name);

// One row of the day. PatientName: "Family, Given", as the page lists it. Time: the clinic's clock, labeled ("09:30 to
// 09:50 CST"). Reason: absent on a colleague's day for a patient off the signed-in clinician's panel, where the page says
// "Not one of your patients" in its place. Status: one of booked, cancelled, fulfilled, noshow; StatusName: the page's
// word for it.
public sealed record ScheduledAppointment(
    Guid Id, Guid PatientId, string PatientName, string PatientMrn, DateTimeOffset StartsAt, int Minutes, string Time,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason, string Status, string StatusName);

// One appointment, as its page shows it. Patient: the banner's. CanChange: the page's forms are offered (the patient on
// the clinician's panel, the appointment booked, and the clinic's server reachable); Note: the page's words when they
// aren't, for an appointment still booked ("Changing an appointment needs the clinic's server.", "To change this
// appointment, add this patient to My patients."); absent otherwise. Form: what the reschedule form offers. Copy: the
// copy that answered a read; absent from a change's answer, which the clinic's server always gives. CanCheckIn and
// CanNoShow: whether the page offers "Check in" (on the appointment's calendar day on the clinic's clock) and "Mark as a
// no-show" (once its start has passed), each only where CanChange is true; when false the button isn't offered.
public sealed record AppointmentAnswer(
    AppointmentShown Appointment, AppointmentPatient Patient, bool CanChange,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note, WhenForm Form,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CopyOf? Copy, string ClinicTimeZone)
{
    public bool CanCheckIn { get; init; }

    public bool CanNoShow { get; init; }
}

// When: as the page writes it ("Sunday, November 29, 2026, 09:30 to 09:50 UTC"). Day and Time: its start on the clinic's
// clock, as the reschedule form opens with them, and Day for "Back to schedule". Version: sent back with every change.
public sealed record AppointmentShown(
    Guid Id, Guid PatientId, Guid ClinicianId, string Clinician, DateTimeOffset StartsAt, int Minutes, string When, string Day, string Time,
    string Reason, string Status, string StatusName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CancelReason, int Version);

// The patient as the page's banner names them. AllergyStatus: "listed", "none-known" or "not-recorded", as the chart's.
public sealed record AppointmentPatient(
    Guid Id, string FamilyName, string GivenName, string Mrn, DateOnly BirthDate, IReadOnlyList<string> Allergies, string AllergyStatus);

// The day, time, length and reason fields the forms share: the lengths offered, in minutes; the time's label ("Time
// (clinic time)"); the longest reason, and the longest reason for cancelling.
public sealed record WhenForm(IReadOnlyList<int> Lengths, string TimeLabel, int ReasonMaxLength, int CancelReasonMaxLength);

// The booking page's form: the clinicians one can book with, and what it opens with: the signed-in clinician, the
// clinic's tomorrow, 20 minutes.
public sealed record BookingForm(
    AppointmentPatient Patient, IReadOnlyList<ScheduleClinician> Clinicians, Guid Clinician, string Day, int Minutes, WhenForm Form, CopyOf Copy,
    string ClinicTimeZone);

// A booking, as the booking page posts it.
public sealed record BookingRequest(Guid? Clinician, string? Day, string? Time, int? Minutes, string? Reason);

// A reschedule, with the version of the appointment shown.
public sealed record RescheduleRequest(int Version, string? Day, string? Time, int? Minutes, string? Reason);

public sealed record CancelRequest(int Version, string? CancelReason);

// Checking in or marking a no-show, with the version of the appointment shown.
public sealed record VersionRequest(int Version);

// A change saved: the page's words for it ("Appointment rescheduled.") and the appointment as it now is, read after the
// change; absent when it can no longer be read by the caller (their chart closed meanwhile), as the change still stands.
public sealed record AppointmentSaved(
    string Message, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AppointmentAnswer? Appointment);

// A booking saved, and the page's words for it.
public sealed record AppointmentBooked(string Message);

public static class ScheduleRefusalCodes
{
    // The chart is open under emergency access, but changing or booking needs the patient on the clinician's panel
    // ("Add to my patients").
    public const string PanelOnly = "panel-only";

    // Someone else changed the appointment first: nothing was saved, and the appointment should be read again.
    public const string Changed = "appointment-changed";

    // A check-in before or after the appointment's day, or a no-show before its start: nothing was saved, and the
    // problem says why ("Not saved. Check-in opens on the day of the appointment.").
    public const string NotNow = "not-now";
}
