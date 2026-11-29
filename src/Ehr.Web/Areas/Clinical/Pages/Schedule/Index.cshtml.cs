using System.Globalization;
using System.Security.Claims;
using Ehr.Domain.Scheduling;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Ehr.Web.Areas.Clinical.Pages.Schedule;

// A clinician's day (FR-17): the appointments that start on one day of the clinic's calendar, earliest first, for the signed-in clinician
// or a colleague. Read-only, so it works off-site like the chart. Each patient named is a recorded read of that
// patient (PhiReader.ScheduleAsync). Whose day and which reasons are shown are the schedule's rules (AppointmentDesk), which
// the desktop's schedule follows too. For clinicians: the page's policy (Program.cs).
public class IndexModel(AppointmentDesk desk) : PageModel
{
    // The clinician whose day it is; the signed-in one when not given.
    [BindProperty(SupportsGet = true)]
    public Guid? Clinician { get; set; }

    // The day, as year-month-day; today when not given or not a day.
    [BindProperty(SupportsGet = true)]
    public string? Day { get; set; }

    public DateOnly Date => Schedule.Date;

    public Guid Shown => Schedule.Shown;

    public IReadOnlyList<(Guid Id, string Name)> Clinicians => Schedule.Clinicians;

    public IReadOnlyList<AppointmentEntry> Appointments => Schedule.Appointments;

    public bool ShowsReason(AppointmentEntry appointment) => Schedule.ShowsReason(appointment);

    ScheduleDay Schedule { get; set; } = null!;

    public string Link(int days) => Url.Page("Index", new { clinician = Shown, day = Date.AddDays(days).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) })!;

    public async Task OnGetAsync()
    {
        Response.Headers.CacheControl = "no-store";
        Schedule = await desk.DayAsync(Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!), Clinician, Day, HttpContext.RequestAborted);
    }
}
