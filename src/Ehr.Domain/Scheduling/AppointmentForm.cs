using System.Globalization;
using Ehr.Data.Scheduling;
using Ehr.Domain.Time;

namespace Ehr.Domain.Scheduling;

// What the booking and rescheduling forms have in common: a day, a time (the clinic's clock, step 10d; stored in UTC), a length and
// a reason, and what is wrong with them. The web's schedule pages and the desktop's schedule API (AppointmentDesk) both
// hold a form to these rules, with these words.
public static class AppointmentForm
{
    // The start, or null with the fields' messages added to errors.
    public static DateTimeOffset? Check(ClinicTime clinic, string? day, string? time, int minutes, string? reason, Dictionary<string, string> errors)
    {
        DateTimeOffset? start = null;
        if (!DateOnly.TryParseExact(day?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            errors["Day"] = "Day must be a date in the form year-month-day.";
        }
        else if (string.IsNullOrWhiteSpace(time))
        {
            errors["Time"] = "Time is required.";
        }
        else if (!TimeOnly.TryParseExact(time.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var clock))
        {
            errors["Time"] = "Time must be hours and minutes on the 24-hour clock.";
        }
        else if (date < DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-2))
        {
            // Days before yesterday, worked out without the clock's moment, which a day such as 0001-01-01 has none of.
            errors["Day"] = "Day and time must be in the future.";
        }
        else if (date > DateOnly.FromDateTime(DateTime.UtcNow).AddYears(3))
        {
            // The same for days after the next two years, 9999-12-31 among them.
            errors["Day"] = "Day must be within the next two years.";
        }
        else
        {
            // The day and time are the clinic's (step 10d). An hour the clocks skip that day names no moment.
            start = clinic.From(date.ToDateTime(clock));
            if (start is null)
            {
                errors["Time"] = "The clocks go forward that day, so that time doesn't exist. Enter another time.";
            }
            else if (start < DateTimeOffset.UtcNow.AddMinutes(-5))
            {
                errors["Day"] = "Day and time must be in the future.";
            }
            else if (start > DateTimeOffset.UtcNow.AddYears(2))
            {
                errors["Day"] = "Day must be within the next two years.";
            }
        }

        if (minutes is < AppointmentConfiguration.ShortestMinutes or > AppointmentConfiguration.LongestMinutes)
        {
            errors["Minutes"] = "Length is required.";
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            errors["Reason"] = "Reason is required.";
        }
        else if (reason.Trim().Length > Appointments.MaximumLength)
        {
            errors["Reason"] = $"Reason must be {Appointments.MaximumLength} characters or fewer.";
        }

        return errors.Count == 0 ? start : null;
    }

    // Whether a day is near enough to today for the schedule to show it, with the days either side: a hundred years
    // either way, so a calendar's bounds can always be worked out.
    public static bool Plausible(DateOnly day) =>
        day.Year > DateTime.UtcNow.Year - 100 && day.Year < DateTime.UtcNow.Year + 100;

    // "09:30 to 09:50 CST": the clinic's clock, labeled.
    public static string Time(ClinicTime clinic, AppointmentEntry appointment) =>
        clinic.Range(appointment.StartsAt, appointment.StartsAt.AddMinutes(appointment.Minutes));
}
