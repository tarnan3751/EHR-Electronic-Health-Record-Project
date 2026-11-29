using Ehr.Domain.Phi;
using Ehr.Domain.Scheduling;
using Ehr.Web.Forwarding;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Ehr.Web.Areas.Clinical.Pages.Schedule;

// One appointment (FR-17): who, when and why, and, while it is still booked and the patient is on the clinician's
// panel, the four things that can happen to it: reschedule, cancel (with a reason), check the patient in, which starts
// their visit, or mark a no-show. Open to whoever the chart is open to; the read is one recorded read of the patient.
// The database holds each change to those moves and refuses anything else (db/policies/80-appointments.sql). An
// appointment that someone else changed first isn't changed again: the page says so. Who may open and change it, and
// what is wrong with a form, are the schedule's rules (AppointmentDesk), which the desktop's schedule follows too.
[ShownIfNotSaved(nameof(Reason), nameof(CancelReason))]
public class AppointmentModel(AppointmentDesk desk, Ehr.Domain.Time.ClinicTime clinic) : PageModel
{
    [BindProperty]
    public string? Day { get; set; }

    [BindProperty]
    public string? Time { get; set; }

    [BindProperty]
    public int Minutes { get; set; }

    [BindProperty]
    public string? Reason { get; set; }

    [BindProperty]
    public string? CancelReason { get; set; }

    // The version of the appointment the page showed, sent back with every change (Appointment.Version).
    [BindProperty]
    public int Version { get; set; }

    public AppointmentDetail Detail { get; private set; } = null!;

    public bool OnPanel { get; private set; }

    public bool CanChange => OnPanel && Detail.Appointment.Status == Ehr.Data.Scheduling.AppointmentStatus.Booked;

    // Whether "Check in" and "Mark as a no-show" are offered: only when they can be saved now, by the schedule's rule
    // (AppointmentDesk.CanCheckIn, CanNoShow). Otherwise the button is simply not there.
    public bool CanCheckIn => CanChange && desk.CanCheckIn(Detail.Appointment);

    public bool CanNoShow => CanChange && desk.CanNoShow(Detail.Appointment);

    public IReadOnlyDictionary<string, string> Errors { get; private set; } = new Dictionary<string, string>();

    // What just happened, for the notice at the top.
    [BindProperty(SupportsGet = true)]
    public string? Saved { get; set; }

    // Set when the appointment was changed by someone else first.
    public bool Gone { get; private set; }

    // Why a check-in or no-show wasn't saved at this time (AppointmentChange.Refused), said after "Not saved.".
    public string? NotNow { get; private set; }

    public async Task<IActionResult> OnGetAsync(Guid appointmentId)
    {
        if (await LoadAsync(appointmentId) is { } refused)
        {
            return refused;
        }

        Fill();
        return Page();
    }

    public async Task<IActionResult> OnPostRescheduleAsync(Guid appointmentId)
    {
        if (await LoadAsync(appointmentId, changing: true) is { } refused)
        {
            return refused;
        }

        var change = await desk.RescheduleAsync(appointmentId, Version, Day, Time, Minutes, Reason, HttpContext.RequestAborted);
        if (change.Errors.Count == 0)
        {
            return Done(change.Result!.Value, appointmentId, "rescheduled");
        }

        Response.StatusCode = change.Result == AppointmentResult.Overlap ? StatusCodes.Status409Conflict : StatusCodes.Status422UnprocessableEntity;
        Errors = change.Errors;
        return Page();
    }

    public async Task<IActionResult> OnPostCancelAsync(Guid appointmentId)
    {
        if (await LoadAsync(appointmentId, changing: true) is { } refused)
        {
            return refused;
        }

        var change = await desk.CancelAsync(appointmentId, Version, CancelReason, HttpContext.RequestAborted);
        if (change.Errors.Count > 0)
        {
            Errors = change.Errors;
            Fill();
            Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
            return Page();
        }

        return Done(change.Result!.Value, appointmentId, "cancelled");
    }

    public async Task<IActionResult> OnPostCheckInAsync(Guid appointmentId) =>
        await LoadAsync(appointmentId, changing: true) ?? Done(await desk.CheckInAsync(Detail, Version, HttpContext.RequestAborted), appointmentId, "checked-in");

    public async Task<IActionResult> OnPostNoShowAsync(Guid appointmentId) =>
        await LoadAsync(appointmentId, changing: true) ?? Done(await desk.NoShowAsync(Detail, Version, HttpContext.RequestAborted), appointmentId, "no-show");

    // A check-in or no-show the rule refuses at this time: the page again, with why, and nothing saved.
    IActionResult Done(AppointmentChange change, Guid appointmentId, string saved)
    {
        if (change.Refused is { } reason)
        {
            NotNow = reason;
            Fill();
            Response.StatusCode = StatusCodes.Status409Conflict;
            return Page();
        }

        return Done(change.Result!.Value, appointmentId, saved);
    }

    IActionResult Done(AppointmentResult result, Guid appointmentId, string saved)
    {
        if (result == AppointmentResult.Saved)
        {
            return RedirectToPage(new { appointmentId, saved });
        }

        Gone = true;
        Errors = new Dictionary<string, string>();
        Fill();
        Response.StatusCode = StatusCodes.Status409Conflict;
        return Page();
    }

    // The reschedule form opens with the appointment as it is, unless the clinician is fixing what they entered.
    void Fill()
    {
        if (Errors.ContainsKey("Day") || Errors.ContainsKey("Time") || Errors.ContainsKey("Reason") || Errors.ContainsKey("Minutes"))
        {
            // The form keeps what was entered; the version it began from stays the one posted.
            return;
        }

        var appointment = Detail.Appointment;
        Day = clinic.Day(appointment.StartsAt);
        Time = clinic.Plain(appointment.StartsAt, "HH:mm");
        Minutes = appointment.Minutes;
        Reason = appointment.Reason;
        Version = appointment.Version;
    }

    // The gate, then the one recorded read (AppointmentDesk.OpenAsync). Null when the page may be shown. A change needs
    // the patient on the panel; a chart not open to the clinician sends them to it, which asks for emergency access.
    async Task<IActionResult?> LoadAsync(Guid appointmentId, bool changing = false)
    {
        Response.Headers.CacheControl = "no-store";
        var opening = await desk.OpenAsync(appointmentId, changing, patient: null, HttpContext.RequestAborted);
        switch (opening.Access)
        {
            case AppointmentAccess.Missing:
                return NotFound();
            case AppointmentAccess.Closed or AppointmentAccess.PanelOnly:
                return RedirectToPage("/Patients/Chart", new { id = opening.Patient });
        }

        OnPanel = opening.OnPanel;
        Detail = opening.Detail!;
        return null;
    }
}
