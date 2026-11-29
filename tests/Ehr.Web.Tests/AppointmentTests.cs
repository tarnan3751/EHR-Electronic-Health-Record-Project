using System.Globalization;
using Ehr.Data.Accounts;
using Xunit;
using static Ehr.Web.Tests.Browser;

namespace Ehr.Web.Tests;

// Appointments (FR-17; the expansion plan's step 4): helpers for the test cases in TestCases/UC16 (scheduling) and
// TestCases/UC6 (the portal's list). What the database refuses whatever the app does is in Ehr.Security.Tests
// (AppointmentSecurityTests).
static class AppointmentTests
{
    // A day well ahead, so no test's time has passed; each test takes its own day so bookings don't collide.
    public static string Day(int offset) => DateTime.UtcNow.Date.AddDays(30 + offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    // The clinic's day (UTC unless the class sets a zone) on the app's clock, with an offset: an appointment to check in
    // today, or one whose day has passed.
    public static string Today(WebApps apps, int offset = 0) =>
        apps.Clock.GetUtcNow().UtcDateTime.Date.AddDays(offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    // A day and time as the forms take them, in UTC.
    public static DateTimeOffset At(string day, string time) =>
        DateTimeOffset.ParseExact($"{day} {time}", "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    // The app's clock set to a moment, as when the patient arrives (check-in is on the appointment's day) or doesn't (a
    // no-show once its start has passed). Forward or back: each test of a class sets it for its own appointment. Only
    // the app's rules of time read it, not the database; sessions signed in before have ended by then: sign in again.
    public static void SetClock(WebApps apps, DateTimeOffset moment) => apps.Clock.Pass(moment - apps.Clock.GetUtcNow());

    public static string NewPath(Guid patient) => $"/patients/{patient}/appointments/new";

    public static async Task<(StaffAccount Clinician, Guid Patient, Session Session)> ClinicianAsync(WebApps apps, string name)
    {
        var clinician = await apps.CreateStaffAsync(name, StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", "Booked");
        await apps.AssignAsync(clinician, patient);
        return (clinician, patient, await SignInAsync(apps.OnPrem, clinician));
    }

    // "Book appointment", as the form posts it.
    public static Task<HttpResponseMessage> BookAsync(HttpClient client, Guid patient, Guid clinician, string day, string time, string reason, int minutes = 20) =>
        PostFormAsync(client, NewPath(patient), NewPath(patient),
            ("Clinician", clinician), ("Day", day), ("Time", time), ("Minutes", minutes), ("Reason", reason));

    public static Task<List<string>> RowsAsync(WebApps apps, Guid patient, string expression = "status") =>
        apps.PatientRowsAsync($"SELECT {expression} FROM ehr.appointments WHERE patient_id = @patient ORDER BY starts_at, id", patient);

    // A change to an appointment, as its page's forms post it: with the version of the appointment the page showed.
    public static async Task<HttpResponseMessage> ChangeAsync(HttpClient client, Guid appointment, string handler, params (string Name, object Value)[] fields)
    {
        var page = await client.GetStringAsync($"/appointments/{appointment}", Cancel);
        var version = System.Text.RegularExpressions.Regex.Match(page, "name=\"Version\" value=\"(\\d+)\"").Groups[1].Value;
        return await client.PostAsync($"/appointments/{appointment}?handler={handler}",
            Form([("__RequestVerificationToken", Token(page)), ("Version", version), .. fields]), Cancel);
    }

    public static async Task<Guid> IdAsync(WebApps apps, Guid patient) => Guid.Parse((await RowsAsync(apps, patient, "id::text")).Single());
}
