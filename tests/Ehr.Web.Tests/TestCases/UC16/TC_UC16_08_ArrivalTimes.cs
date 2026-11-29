using System.Globalization;
using System.Net;
using Ehr.Data.Accounts;
using Ehr.Domain.Scheduling;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;
using static Ehr.Web.Tests.AppointmentTests;
using static Ehr.Web.Tests.Browser;

namespace Ehr.Web.Tests.TestCases.UC16;

// Test Case ID: TC-UC16-08
// Purpose / scenario: A patient is checked in only on the appointment's own day on the clinic's clock, early or late,
//   and marked a no-show only once its start has passed, that day or later. The appointment page offers each button
//   only when it can be saved, and a post at the wrong time is refused with the reason and saves nothing.
// Type: Functional (invalid input: a check-in or no-show at the wrong time)
// Requirements: FR-17
// Use case: UC 16, Schedule an appointment
// Preconditions: The on-site app is configured with Ehr:Clinic:TimeZone America/Chicago and the abbreviations
//   "CST,CDT". Three clinicians, each with a patient on their panel. The app's clock is set to each moment below (the
//   test's shifted clock; the database's isn't moved), and the clinician signs in again at each.
// Inputs and system conditions: GET /appointments/{id}; POST /appointments/{id}?handler=CheckIn and ?handler=NoShow.
// Test data: An appointment at 00:10 clinic time, 20 minutes, on a day about two months ahead, with each clinician.
//   The moments, on the clinic's clock: 23:59 the day before; 00:00 and 00:09 that day; 00:10, the start; 23:59 that
//   day; 00:00 the next day; three days later.
// Steps:
//   1. For the first: at each moment, open the appointment; at 23:59 the day before post "Check in" and "Mark as a
//      no-show"; at 00:09 post "Mark as a no-show"; at 00:00 the next day post "Check in"; three days later post "Mark as
//      a no-show".
//   2. For the second, at 00:00 that day, before its start, post "Check in".
//   3. For the third, at 23:59 that day, after its start, post "Check in".
// Expected result: Step 1: the day before, neither button is offered (no Arrival panel), "Check in" is answered 409
//   "Not saved. Check-in opens on the day of the appointment." and "Mark as a no-show" 409 "Not saved. A no-show can be
//   marked after the appointment's start time."; at 00:00 and 00:09 only "Check in" is offered, and the no-show at 00:09
//   is refused with those words; from 00:10 to 23:59 both are offered; the next day only "Mark as a no-show", and "Check
//   in" is answered 409 "Not saved. This appointment's day has passed."; three days later the no-show is saved ("Marked
//   as a no-show."). Each refusal leaves the appointment booked. Steps 2 and 3: "Checked in.", the appointment
//   fulfilled.
// Creator: Tahseen Arnan
public class TC_UC16_08_ArrivalTimes(WebApps apps) : IClassFixture<WebApps>
{
    const string CheckInButton = "Check in</button>";

    const string NoShowButton = "Mark as a no-show</button>";

    [Fact]
    public async Task Check_in_is_on_the_appointments_clinic_day_and_a_no_show_after_its_start()
    {
        using var chicago = ClinicTimeTests.Chicago(apps);
        var clock = ClinicTimeTests.ChicagoClock;
        var day = DateOnly.ParseExact(Day(60), "yyyy-MM-dd", CultureInfo.InvariantCulture);
        DateTimeOffset On(DateOnly date, int hour, int minute) => clock.From(date.ToDateTime(new TimeOnly(hour, minute)))!.Value;
        var start = On(day, 0, 10);

        var (first, firstPatient, firstAppointment) = await BookedAsync(chicago, "Dr. Arrival One", day);
        var (second, secondPatient, secondAppointment) = await BookedAsync(chicago, "Dr. Arrival Two", day);
        var (third, thirdPatient, thirdAppointment) = await BookedAsync(chicago, "Dr. Arrival Three", day);

        // 1. The day before, on the clinic's clock (already the appointment's day in UTC): neither.
        var session = await AtAsync(chicago, first, On(day.AddDays(-1), 23, 59));
        var page = await session.Client.GetStringAsync($"/appointments/{firstAppointment}", Cancel);
        Assert.DoesNotContain(CheckInButton, page);
        Assert.DoesNotContain(NoShowButton, page);
        Assert.DoesNotContain("appointment-arrival", page);
        await RefusedAsync(session, firstAppointment, firstPatient, "CheckIn", AppointmentDesk.CheckInNotYet);
        await RefusedAsync(session, firstAppointment, firstPatient, "NoShow", AppointmentDesk.NoShowNotYet);

        // Midnight that day, and a minute before the start: check-in only.
        foreach (var moment in new[] { On(day, 0, 0), start.AddMinutes(-1) })
        {
            session = await AtAsync(chicago, first, moment);
            page = await session.Client.GetStringAsync($"/appointments/{firstAppointment}", Cancel);
            Assert.Contains(CheckInButton, page);
            Assert.DoesNotContain(NoShowButton, page);
        }

        await RefusedAsync(session, firstAppointment, firstPatient, "NoShow", AppointmentDesk.NoShowNotYet);

        // From the start to the end of that day: both.
        foreach (var moment in new[] { start, On(day, 23, 59) })
        {
            session = await AtAsync(chicago, first, moment);
            page = await session.Client.GetStringAsync($"/appointments/{firstAppointment}", Cancel);
            Assert.Contains(CheckInButton, page);
            Assert.Contains(NoShowButton, page);
        }

        // The next day on the clinic's clock (in UTC, still the same day as 23:59 was): no-show only.
        session = await AtAsync(chicago, first, On(day.AddDays(1), 0, 0));
        page = await session.Client.GetStringAsync($"/appointments/{firstAppointment}", Cancel);
        Assert.DoesNotContain(CheckInButton, page);
        Assert.Contains(NoShowButton, page);
        await RefusedAsync(session, firstAppointment, firstPatient, "CheckIn", AppointmentDesk.CheckInDayPassed);

        session = await AtAsync(chicago, first, start.AddDays(3));
        page = await session.Client.GetStringAsync($"/appointments/{firstAppointment}", Cancel);
        Assert.DoesNotContain(CheckInButton, page);
        using (var missed = await ChangeAsync(session.Client, firstAppointment, "NoShow"))
        {
            Assert.Contains("Marked as a no-show.", Words(await ReadAsync(missed)));
        }

        Assert.Equal(["noshow"], await RowsAsync(apps, firstPatient));

        // 2. and 3. Early on the day, and late on it.
        foreach (var (clinician, patient, appointment, moment) in new[]
        {
            (second, secondPatient, secondAppointment, On(day, 0, 0)), (third, thirdPatient, thirdAppointment, On(day, 23, 59)),
        })
        {
            session = await AtAsync(chicago, clinician, moment);
            using var checkedIn = await ChangeAsync(session.Client, appointment, "CheckIn");
            Assert.Contains("Checked in.", Words(await ReadAsync(checkedIn)));
            Assert.Equal(["fulfilled"], await RowsAsync(apps, patient));
        }
    }

    // A clinician with a patient on their panel and an appointment at 00:10 clinic time on the day, booked through the
    // page.
    async Task<(StaffAccount Clinician, Guid Patient, Guid Appointment)> BookedAsync(WebApplicationFactory<Program> chicago, string name, DateOnly day)
    {
        var (clinician, patient, _) = await ClinicianAsync(apps, name);
        var session = await SignInAsync(chicago, clinician);
        using var booked = await BookAsync(session.Client, patient, clinician.Id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "00:10", "Synthetic: early visit");
        Assert.Equal(HttpStatusCode.OK, booked.StatusCode);
        return (clinician, patient, await IdAsync(apps, patient));
    }

    // The app's clock at the moment, and the clinician signed in then.
    async Task<Session> AtAsync(WebApplicationFactory<Program> chicago, StaffAccount clinician, DateTimeOffset moment)
    {
        SetClock(apps, moment);
        return await SignInAsync(chicago, clinician);
    }

    // Refused with the reason, after "Not saved.", and nothing saved: the appointment still booked.
    async Task RefusedAsync(Session session, Guid appointment, Guid patient, string handler, string reason)
    {
        using var refused = await ChangeAsync(session.Client, appointment, handler);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains($"Not saved. {reason}", Words(await refused.Content.ReadAsStringAsync(Cancel)));
        Assert.Equal(["booked"], await RowsAsync(apps, patient));
    }
}
