using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Ehr.Data.Accounts;
using Ehr.Data.Audit;
using Ehr.Web.Api.Desktop;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;
using static Ehr.Web.Tests.AppointmentTests;
using static Ehr.Web.Tests.Browser;

namespace Ehr.Web.Tests;

// The desktop app's schedule (Api/Desktop/DesktopScheduleApi.cs): a clinician's day, one appointment and its four
// changes, and booking, each by the schedule pages' rules (AppointmentDesk) with their words, recording what the pages
// record; an appointment behind the chart's gate as its page is, booking only for a patient on the panel; a clinician's
// token only; and off-site, reads from the cloud's copy and writes forwarded to the clinic's server. The pages' own
// behaviour is in TestCases/UC16 and UC22.
public class DesktopScheduleApiTests(WebApps apps) : IClassFixture<WebApps>
{
    const string Reason = "Synthetic: blood pressure check";

    static string Schedule(string query = "") => "/api/desktop/schedule" + (query.Length > 0 ? "?" + query : "");

    static string Appointment(Guid patient, Guid appointment) => $"/api/desktop/patients/{patient}/appointments/{appointment}";

    static string NewForm(Guid patient) => $"/api/desktop/patients/{patient}/appointments/new";

    static string Book(Guid patient) => $"/api/desktop/patients/{patient}/appointments";

    static readonly string NotYours =
        "Not one of your patients. Break the glass to open their chart: access is audited and lasts 4 hours. The patient can see this access in the portal.";

    // The day as the schedule page shows it: its heading, its neighbours, each row's clinic-clock time, patient, reason and
    // status; every patient named one recorded read with the schedule's part, the same rows the page records.
    [Fact]
    public async Task The_day_lists_the_clinicians_appointments_and_records_what_the_page_records()
    {
        var (clinician, patient, session) = await ClinicianAsync(apps, "Dr. Desk Day");
        var other = await apps.InsertPatientAsync("Synthetic", "Dayother");
        await apps.AssignAsync(clinician, other);
        Assert.Equal(HttpStatusCode.OK, (await BookAsync(session.Client, patient, clinician.Id, Day(40), "09:30", Reason)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await BookAsync(session.Client, other, clinician.Id, Day(40), "08:00", "Synthetic: review", 30)).StatusCode);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        var before = await ScheduleReadsAsync(clinician.Id);

        var day = await ReadAsync<ScheduleAnswer>(apps.OnPrem, Schedule($"day={Day(40)}"), token);

        var date = DateOnly.ParseExact(Day(40), "yyyy-MM-dd", null);
        Assert.Equal((Day(40), date.ToString("dddd, MMMM d, yyyy", System.Globalization.CultureInfo.InvariantCulture)), (day.Day, day.Heading));
        Assert.Equal((Day(39), Day(41)), (day.PreviousDay, day.NextDay));
        Assert.Equal(clinician.Id, day.Clinician);
        Assert.Contains(day.Clinicians, c => c.Id == clinician.Id && c.Name == "Dr. Desk Day");
        Assert.Equal(
            [("08:00 to 08:30 UTC", other, "Dayother, Synthetic", "Synthetic: review", "booked", "Booked"),
                ("09:30 to 09:50 UTC", patient, "Booked, Synthetic", Reason, "booked", "Booked")],
            day.Appointments.Select(a => (a.Time, a.PatientId, a.PatientName, a.Reason, a.Status, a.StatusName)));
        Assert.Equal(WebApps.MrnOf(patient), day.Appointments[1].PatientMrn);
        Assert.Equal(("UTC", AuditSources.OnPrem), (day.ClinicTimeZone, day.Copy.Site));
        var desktopReads = (await ScheduleReadsAsync(clinician.Id)).Skip(before.Count).ToList();
        Assert.Equal(new[] { $"{other}", $"{patient}" }.Order(), desktopReads.Order());

        // The page records the same reads.
        using (var page = await session.Client.GetAsync($"/schedule?day={Day(40)}", Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        }

        Assert.Equal(desktopReads.Order(), (await ScheduleReadsAsync(clinician.Id)).Skip(before.Count + 2).Order());
    }

    // A colleague's day: their appointments, the reason left out for a patient off the signed-in clinician's panel, as
    // the page leaves it out. A clinician that isn't one shows the signed-in one's day; a day that isn't one, today.
    [Fact]
    public async Task A_colleagues_day_leaves_out_the_reason_for_a_patient_off_the_panel()
    {
        var (colleague, theirs, session) = await ClinicianAsync(apps, "Dr. Desk Colleague");
        var shared = await apps.InsertPatientAsync("Synthetic", "Deskshared");
        await apps.AssignAsync(colleague, shared);
        var me = await apps.CreateStaffAsync("Dr. Desk Looking", StaffRoles.Clinician);
        await apps.AssignAsync(me, shared);
        Assert.Equal(HttpStatusCode.OK, (await BookAsync(session.Client, theirs, colleague.Id, Day(41), "09:00", "Synthetic: private")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await BookAsync(session.Client, shared, colleague.Id, Day(41), "10:00", "Synthetic: shared")).StatusCode);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, me);

        var day = await ReadAsync<ScheduleAnswer>(apps.OnPrem, Schedule($"clinician={colleague.Id}&day={Day(41)}"), token);

        Assert.Equal(colleague.Id, day.Clinician);
        Assert.Equal([(theirs, (string?)null), (shared, "Synthetic: shared")], day.Appointments.Select(a => (a.PatientId, a.Reason)));
        using (var raw = await SendAsync(apps.OnPrem, HttpMethod.Get, Schedule($"clinician={colleague.Id}&day={Day(41)}"), token))
        {
            var first = (await raw.Content.ReadFromJsonAsync<JsonElement>(JsonSerializerOptions.Web, Cancel)).GetProperty("appointments")[0];
            Assert.False(first.TryGetProperty("reason", out _));
        }

        var mine = await ReadAsync<ScheduleAnswer>(apps.OnPrem, Schedule($"clinician={Guid.NewGuid()}&day=not-a-day"), token);
        Assert.Equal(me.Id, mine.Clinician);
        Assert.Equal(DateTime.UtcNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), mine.Day);
        Assert.Empty(mine.Appointments);
    }

    // A clinician= that is no clinician one can book with (an administrator's account, a patient's ID, nobody's) is not
    // shown: the day is the caller's own, here empty, and nothing is read or recorded of the account named.
    [Fact]
    public async Task A_clinician_that_isnt_one_shows_the_callers_own_day_and_records_nothing()
    {
        var (colleague, patient, session) = await ClinicianAsync(apps, "Dr. Desk Real");
        Assert.Equal(HttpStatusCode.OK, (await BookAsync(session.Client, patient, colleague.Id, Day(50), "09:00", Reason)).StatusCode);
        var admin = await apps.CreateStaffAsync("Desk Not A Clinician", StaffRoles.Admin);
        var me = await apps.CreateStaffAsync("Dr. Desk Asking", StaffRoles.Clinician);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, me);

        foreach (var asked in new[] { admin.Id, patient, Guid.NewGuid() })
        {
            var day = await ReadAsync<ScheduleAnswer>(apps.OnPrem, Schedule($"clinician={asked}&day={Day(50)}"), token);
            Assert.Equal(me.Id, day.Clinician);
            Assert.Empty(day.Appointments);
            Assert.DoesNotContain(day.Clinicians, c => c.Id == admin.Id);
        }

        Assert.Equal(0, await apps.AuditEventsAsync(AuditActions.Read, actorId: me.Id));
    }

    // A path naming one patient with another patient's appointment is a 404 for the read and every change, whichever
    // of the two is on the caller's panel: nothing is read, changed or recorded.
    [Fact]
    public async Task An_appointment_under_another_patients_path_is_not_found_and_nothing_is_recorded()
    {
        var (clinician, theirs, session) = await ClinicianAsync(apps, "Dr. Desk Paths");
        var named = await apps.InsertPatientAsync("Synthetic", "Deskpathnamed");
        await apps.AssignAsync(clinician, named);
        Assert.Equal(HttpStatusCode.OK, (await BookAsync(session.Client, theirs, clinician.Id, Day(51), "09:00", Reason)).StatusCode);
        var id = await IdAsync(apps, theirs);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        var reads = await apps.AuditEventsAsync(AuditActions.Read, actorId: clinician.Id);
        var writes = await apps.AuditEventsAsync(AuditActions.Update, actorId: clinician.Id);

        foreach (var (method, path, body) in new (HttpMethod, string, object?)[]
        {
            (HttpMethod.Get, Appointment(named, id), null),
            (HttpMethod.Post, Appointment(named, id) + "/check-in", new { version = 1 }),
            (HttpMethod.Post, Appointment(named, id) + "/no-show", new { version = 1 }),
            (HttpMethod.Post, Appointment(named, id) + "/reschedule", new { version = 1, day = Day(51), time = "10:00", minutes = 20, reason = Reason }),
            (HttpMethod.Post, Appointment(named, id) + "/cancel", new { version = 1, cancelReason = "Synthetic: wrong path" }),
        })
        {
            using var response = await JsonAsync(apps.OnPrem, method, path, token, body);
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{method} {path}: {(int)response.StatusCode}");
        }

        // The appointment's own patient off the caller's panel, the path's on it: the same.
        var (colleague, elsewhere, colleagueSession) = await ClinicianAsync(apps, "Dr. Desk Paths Colleague");
        Assert.Equal(HttpStatusCode.OK, (await BookAsync(colleagueSession.Client, elsewhere, colleague.Id, Day(51), "11:00", Reason)).StatusCode);
        var theirId = await IdAsync(apps, elsewhere);
        foreach (var change in new[] { "/check-in", "/no-show", "/reschedule", "/cancel" })
        {
            using var response = await JsonAsync(apps.OnPrem, HttpMethod.Post, Appointment(named, theirId) + change, token,
                new { version = 1, day = Day(51), time = "12:00", minutes = 20, reason = Reason, cancelReason = "Synthetic: wrong path" });
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{change}: {(int)response.StatusCode}");
        }

        Assert.Equal(reads, await apps.AuditEventsAsync(AuditActions.Read, actorId: clinician.Id));
        Assert.Equal(writes, await apps.AuditEventsAsync(AuditActions.Update, actorId: clinician.Id));
        Assert.Equal(["booked"], await RowsAsync(apps, theirs));
        Assert.Equal(["booked"], await RowsAsync(apps, elsewhere));
        Assert.Empty(await apps.QueryAsync("SELECT id::text FROM ehr.encounters WHERE patient_id = ANY(@p)", ("p", new[] { theirs, named })));
    }

    // One appointment as its page shows it, recorded as the page records it: one read with the appointments' part.
    [Fact]
    public async Task An_appointment_is_shown_as_its_page_shows_it_and_recorded_as_the_page_records_it()
    {
        var (clinician, patient, session) = await ClinicianAsync(apps, "Dr. Desk Detail");
        await apps.InsertAllergyAsync(patient, "Penicillin");
        Assert.Equal(HttpStatusCode.OK, (await BookAsync(session.Client, patient, clinician.Id, Day(42), "14:15", Reason, 45)).StatusCode);
        var id = await IdAsync(apps, patient);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        var before = await ReadsAsync(clinician.Id, patient);

        var answer = await ReadAsync<AppointmentAnswer>(apps.OnPrem, Appointment(patient, id), token);

        var date = DateOnly.ParseExact(Day(42), "yyyy-MM-dd", null);
        var shown = answer.Appointment;
        Assert.Equal($"{date.ToString("dddd, MMMM d, yyyy", System.Globalization.CultureInfo.InvariantCulture)}, 14:15 to 15:00 UTC", shown.When);
        Assert.Equal((Day(42), "14:15", 45, Reason, "booked", "Booked", "Dr. Desk Detail"),
            (shown.Day, shown.Time, shown.Minutes, shown.Reason, shown.Status, shown.StatusName, shown.Clinician));
        Assert.Equal(("Booked", "Synthetic", WebApps.MrnOf(patient), "listed"),
            (answer.Patient.FamilyName, answer.Patient.GivenName, answer.Patient.Mrn, answer.Patient.AllergyStatus));
        Assert.Equal(["Penicillin"], answer.Patient.Allergies);
        Assert.True(answer.CanChange);
        Assert.Null(answer.Note);
        Assert.Equal([10, 15, 20, 30, 45, 60], answer.Form.Lengths);
        Assert.Equal(("Time, UTC", 200, 500), (answer.Form.TimeLabel, answer.Form.ReasonMaxLength, answer.Form.CancelReasonMaxLength));
        var desktopReads = (await ReadsAsync(clinician.Id, patient)).Skip(before.Count).ToList();
        Assert.Equal(["patients appointments"], desktopReads);

        using (var page = await session.Client.GetAsync($"/appointments/{id}", Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        }

        Assert.Equal(desktopReads, (await ReadsAsync(clinician.Id, patient)).Skip(before.Count + 1));
    }

    // The chart's gate, as the page applies it: off the panel with no emergency access, the chart's 403, reading and
    // recording nothing; an appointment of another patient's, or nobody's, a 404.
    [Fact]
    public async Task An_appointment_whose_chart_is_not_open_is_refused_as_the_chart_and_records_nothing()
    {
        var (owner, patient, session) = await ClinicianAsync(apps, "Dr. Desk Owner");
        Assert.Equal(HttpStatusCode.OK, (await BookAsync(session.Client, patient, owner.Id, Day(43), "09:00", Reason)).StatusCode);
        var id = await IdAsync(apps, patient);
        var stranger = await apps.CreateStaffAsync("Dr. Desk Stranger", StaffRoles.Clinician);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, stranger);

        foreach (var (method, path, body) in new (HttpMethod, string, object?)[]
        {
            (HttpMethod.Get, Appointment(patient, id), null),
            (HttpMethod.Post, Appointment(patient, id) + "/check-in", new { version = 0 }),
            (HttpMethod.Post, Appointment(patient, id) + "/cancel", new { version = 0, cancelReason = "Synthetic: no" }),
            (HttpMethod.Get, NewForm(patient), null),
            (HttpMethod.Post, Book(patient), new { clinician = stranger.Id, day = Day(43), time = "11:00", minutes = 20, reason = Reason }),
        })
        {
            using var refused = await JsonAsync(apps.OnPrem, method, path, token, body);
            await AssertRefusedAsync(refused, HttpStatusCode.Forbidden, NotYours, RefusalCodes.NotOnPanel);
        }

        var otherPatient = await apps.InsertPatientAsync("Synthetic", "Deskelse");
        await apps.AssignAsync(stranger, otherPatient);
        using (var wrongPatient = await SendAsync(apps.OnPrem, HttpMethod.Get, Appointment(otherPatient, id), token))
        {
            Assert.Equal(HttpStatusCode.NotFound, wrongPatient.StatusCode);
        }

        using (var nobody = await SendAsync(apps.OnPrem, HttpMethod.Get, Appointment(otherPatient, Guid.NewGuid()), token))
        {
            Assert.Equal(HttpStatusCode.NotFound, nobody.StatusCode);
        }

        Assert.Equal(0, await apps.AuditEventsAsync(AuditActions.Read, actorId: stranger.Id));
        Assert.Equal(["booked"], await RowsAsync(apps, patient));
    }

    // Under emergency access the appointment opens, as its page does, with the page's words for why it can't be
    // changed; a change and a booking are refused with them, saving nothing.
    [Fact]
    public async Task Under_emergency_access_an_appointment_opens_but_only_the_panel_may_change_or_book()
    {
        var access = await EmergencyAccessFlows.GrantAsync(apps, "Dr. Desk Glass");
        var owner = await apps.CreateStaffAsync("Dr. Desk Glass Owner", StaffRoles.Clinician);
        await apps.AssignAsync(owner, access.Patient);
        var ownerSession = await SignInAsync(apps.OnPrem, owner);
        Assert.Equal(HttpStatusCode.OK, (await BookAsync(ownerSession.Client, access.Patient, owner.Id, Day(44), "09:00", Reason)).StatusCode);
        var id = await IdAsync(apps, access.Patient);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, access.Clinician);

        var answer = await ReadAsync<AppointmentAnswer>(apps.OnPrem, Appointment(access.Patient, id), token);
        Assert.False(answer.CanChange);
        Assert.Equal("To change this appointment, add this patient to My patients.", answer.Note);
        Assert.Equal(["patients appointments"], (await ReadsAsync(access.Clinician.Id, access.Patient)).Where(r => r.EndsWith(" appointments", StringComparison.Ordinal)));

        var events = await apps.AuditEventsAsync(AuditActions.Read, actorId: access.Clinician.Id) + await apps.AuditEventsAsync(AuditActions.Insert, actorId: access.Clinician.Id);
        using (var change = await JsonAsync(apps.OnPrem, HttpMethod.Post, Appointment(access.Patient, id) + "/no-show", token, new { version = answer.Appointment.Version }))
        {
            await AssertRefusedAsync(change, HttpStatusCode.Forbidden, "To change this appointment, add this patient to My patients.", ScheduleRefusalCodes.PanelOnly);
        }

        using (var form = await SendAsync(apps.OnPrem, HttpMethod.Get, NewForm(access.Patient), token))
        {
            await AssertRefusedAsync(form, HttpStatusCode.Forbidden, "To book an appointment, add this patient to My patients.", ScheduleRefusalCodes.PanelOnly);
        }

        using (var book = await JsonAsync(apps.OnPrem, HttpMethod.Post, Book(access.Patient), token,
            new { clinician = access.Clinician.Id, day = Day(44), time = "11:00", minutes = 20, reason = Reason }))
        {
            await AssertRefusedAsync(book, HttpStatusCode.Forbidden, "To book an appointment, add this patient to My patients.", ScheduleRefusalCodes.PanelOnly);
        }

        // The refusals recorded nothing: no read, no write.
        Assert.Equal(events, await apps.AuditEventsAsync(AuditActions.Read, actorId: access.Clinician.Id) + await apps.AuditEventsAsync(AuditActions.Insert, actorId: access.Clinician.Id));
        Assert.Equal(0, await apps.AuditEventsAsync(AuditActions.Update, actorId: access.Clinician.Id));

        Assert.Equal(["booked"], await RowsAsync(apps, access.Patient));
    }

    // Checking in through the desktop leaves the rows checking in on the page leaves: the read, the appointment's update
    // and the visit's insert, and the read of the appointment as it now is (the page's redirect); the answer is that
    // appointment, with the page's words.
    [Fact]
    public async Task Checking_in_records_what_the_page_records_and_answers_the_appointment_as_it_now_is()
    {
        var (clinician, viaPage, session) = await ClinicianAsync(apps, "Dr. Desk Arrival");
        var viaDesktop = await apps.InsertPatientAsync("Synthetic", "Deskarrival");
        await apps.AssignAsync(clinician, viaDesktop);
        Assert.Equal(HttpStatusCode.OK, (await BookAsync(session.Client, viaPage, clinician.Id, Day(45), "09:00", Reason)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await BookAsync(session.Client, viaDesktop, clinician.Id, Day(45), "10:00", Reason)).StatusCode);
        var pageId = await IdAsync(apps, viaPage);
        var desktopId = await IdAsync(apps, viaDesktop);
        // The patients arrive on the appointments' day, the only one they can be checked in on.
        SetClock(apps, At(Day(45), "08:50"));
        session = await SignInAsync(apps.OnPrem, clinician);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        // As the page's form is read first, then posted.
        var since = DateTimeOffset.UtcNow;
        var shown = await ReadAsync<AppointmentAnswer>(apps.OnPrem, Appointment(viaDesktop, desktopId), token);

        var saved = await AnswerAsync<AppointmentSaved>(await JsonAsync(
            apps.OnPrem, HttpMethod.Post, Appointment(viaDesktop, desktopId) + "/check-in", token, new { version = shown.Appointment.Version }));

        Assert.Equal("Checked in.", saved.Message);
        Assert.Equal(("fulfilled", "Checked in", false, (string?)null),
            (saved.Appointment!.Appointment.Status, saved.Appointment!.Appointment.StatusName, saved.Appointment!.CanChange, saved.Appointment!.Note));
        Assert.Equal(["fulfilled in-progress"], await RowsAsync(apps, viaDesktop,
            "status || ' ' || (SELECT e.status FROM ehr.encounters e WHERE e.id = encounter_id)"));

        var pageSince = DateTimeOffset.UtcNow;
        using (var page = await ChangeAsync(session.Client, pageId, "CheckIn"))
        {
            Assert.Contains("Checked in.", Words(await Browser.ReadAsync(page)));
        }

        Assert.Equal(await EventsSinceAsync(clinician.Id, viaPage, pageSince), await EventsSinceAsync(clinician.Id, viaDesktop, since));
        Assert.Contains("insert encounters", await EventsSinceAsync(clinician.Id, viaDesktop, since));
    }

    // The reschedule form's rules with the page's words, by field; the page's 409 for a time the clinician is already
    // booked for; and an appointment someone changed first is not changed again. Nothing is saved for any of them.
    [Fact]
    public async Task Rescheduling_is_held_to_the_forms_rules_and_the_version_shown()
    {
        var (clinician, patient, session) = await ClinicianAsync(apps, "Dr. Desk Moves");
        var other = await apps.InsertPatientAsync("Synthetic", "Deskblocking");
        await apps.AssignAsync(clinician, other);
        Assert.Equal(HttpStatusCode.OK, (await BookAsync(session.Client, patient, clinician.Id, Day(46), "09:00", Reason)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await BookAsync(session.Client, other, clinician.Id, Day(46), "11:00", Reason)).StatusCode);
        var id = await IdAsync(apps, patient);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        var version = (await ReadAsync<AppointmentAnswer>(apps.OnPrem, Appointment(patient, id), token)).Appointment.Version;
        var path = Appointment(patient, id) + "/reschedule";

        await AssertFieldsAsync(await JsonAsync(apps.OnPrem, HttpMethod.Post, path, token, new { version, day = "next week", time = "09:00", minutes = 20, reason = Reason }),
            HttpStatusCode.BadRequest, ("day", "Day must be a date in the form year-month-day."));
        await AssertFieldsAsync(await JsonAsync(apps.OnPrem, HttpMethod.Post, path, token, new { version, day = Day(46), time = "9am", minutes = 3, reason = " " }),
            HttpStatusCode.BadRequest, ("time", "Time must be hours and minutes on the 24-hour clock."), ("minutes", "Length is required."), ("reason", "Reason is required."));
        await AssertFieldsAsync(await JsonAsync(apps.OnPrem, HttpMethod.Post, path, token, new { version, day = "2020-01-01", time = "09:00", minutes = 20, reason = Reason }),
            HttpStatusCode.BadRequest, ("day", "Day and time must be in the future."));
        await AssertFieldsAsync(await JsonAsync(apps.OnPrem, HttpMethod.Post, path, token, new { version, day = Day(46), time = "11:10", minutes = 20, reason = Reason }),
            HttpStatusCode.Conflict, ("time", "This clinician is already booked at that time."));
        Assert.Equal([$"{Day(46)} 09:00"], await RowsAsync(apps, patient, "to_char(starts_at AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI')"));

        var moved = await AnswerAsync<AppointmentSaved>(await JsonAsync(
            apps.OnPrem, HttpMethod.Post, path, token, new { version, day = Day(46), time = "13:00", minutes = 30, reason = "Synthetic: moved" }));
        Assert.Equal("Appointment rescheduled.", moved.Message);
        Assert.Equal(("13:00", 30, "Synthetic: moved"), (moved.Appointment!.Appointment.Time, moved.Appointment!.Appointment.Minutes, moved.Appointment!.Appointment.Reason));

        // The version shown before the move: someone else's change came first.
        using var stale = await JsonAsync(apps.OnPrem, HttpMethod.Post, Appointment(patient, id) + "/no-show", token, new { version });
        await AssertRefusedAsync(stale, HttpStatusCode.Conflict, "This appointment changed while the page was open.", ScheduleRefusalCodes.Changed);
        Assert.Equal(["booked"], await RowsAsync(apps, patient));
    }

    // Cancelling needs a reason, as the page's form does; then it is cancelled, with it.
    [Fact]
    public async Task Cancelling_needs_a_reason_and_keeps_it()
    {
        var (clinician, patient, session) = await ClinicianAsync(apps, "Dr. Desk Cancels");
        Assert.Equal(HttpStatusCode.OK, (await BookAsync(session.Client, patient, clinician.Id, Day(47), "09:00", Reason)).StatusCode);
        var id = await IdAsync(apps, patient);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        var version = (await ReadAsync<AppointmentAnswer>(apps.OnPrem, Appointment(patient, id), token)).Appointment.Version;
        var path = Appointment(patient, id) + "/cancel";

        await AssertFieldsAsync(await JsonAsync(apps.OnPrem, HttpMethod.Post, path, token, new { version, cancelReason = "   " }),
            HttpStatusCode.BadRequest, ("cancelReason", "Reason for cancelling is required."));
        await AssertFieldsAsync(await JsonAsync(apps.OnPrem, HttpMethod.Post, path, token, new { version, cancelReason = new string('a', 501) }),
            HttpStatusCode.BadRequest, ("cancelReason", "Reason for cancelling must be 500 characters or fewer."));
        Assert.Equal(["booked"], await RowsAsync(apps, patient));

        var cancelled = await AnswerAsync<AppointmentSaved>(await JsonAsync(apps.OnPrem, HttpMethod.Post, path, token, new { version, cancelReason = "  Synthetic: unwell  " }));
        Assert.Equal(("Appointment cancelled.", "Cancelled", "Synthetic: unwell"),
            (cancelled.Message, cancelled.Appointment!.Appointment.StatusName, cancelled.Appointment!.Appointment.CancelReason));
        Assert.Equal(["cancelled Synthetic: unwell"], await RowsAsync(apps, patient, "status || ' ' || cancel_reason"));
    }

    // The booking form as its page opens, recorded as the page records it; a booking through the desktop leaves the
    // rows the page's leaves; the form's rules with their words; and the page's 409 for a time already booked.
    [Fact]
    public async Task Booking_opens_and_saves_as_the_page_does()
    {
        var (clinician, viaPage, session) = await ClinicianAsync(apps, "Dr. Desk Books");
        var viaDesktop = await apps.InsertPatientAsync("Synthetic", "Deskbooking");
        await apps.AssignAsync(clinician, viaDesktop);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        await AssertFieldsAsync(await JsonAsync(apps.OnPrem, HttpMethod.Post, Book(viaDesktop), token,
                new { clinician = Guid.NewGuid(), day = Day(48), time = "09:00", minutes = 20, reason = new string('a', 201) }),
            HttpStatusCode.BadRequest, ("clinician", "Clinician is required."), ("reason", "Reason must be 200 characters or fewer."));
        Assert.Empty(await RowsAsync(apps, viaDesktop));
        var since = DateTimeOffset.UtcNow;

        var form = await ReadAsync<BookingForm>(apps.OnPrem, NewForm(viaDesktop), token);
        Assert.Equal((clinician.Id, DateTime.UtcNow.Date.AddDays(1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), 20),
            (form.Clinician, form.Day, form.Minutes));
        Assert.Contains(form.Clinicians, c => c.Id == clinician.Id && c.Name == "Dr. Desk Books");
        Assert.Equal(("Deskbooking", "Time, UTC"), (form.Patient.FamilyName, form.Form.TimeLabel));


        var booked = await AnswerAsync<AppointmentBooked>(await JsonAsync(apps.OnPrem, HttpMethod.Post, Book(viaDesktop), token,
            new { clinician = clinician.Id, day = Day(48), time = "09:00", minutes = 20, reason = Reason }));
        Assert.Equal("Appointment booked.", booked.Message);
        Assert.Equal([$"booked {clinician.Id} 20 {Reason}"], await RowsAsync(apps, viaDesktop, "status || ' ' || booked_by_id || ' ' || minutes || ' ' || reason"));

        // The page's form is read, then posted (BookAsync).
        var pageSince = DateTimeOffset.UtcNow;
        Assert.Equal(HttpStatusCode.OK, (await BookAsync(session.Client, viaPage, clinician.Id, Day(48), "10:00", Reason)).StatusCode);
        // The page's post redirects to the chart, reads of the chart's own; the rest are the same rows.
        var pageEvents = await EventsSinceAsync(clinician.Id, viaPage, pageSince);
        Assert.Equal(
            pageEvents.Where(e => !e.StartsWith("read ", StringComparison.Ordinal) || e.EndsWith(" appointments", StringComparison.Ordinal)),
            await EventsSinceAsync(clinician.Id, viaDesktop, since));
        Assert.Equal(["insert appointments", "read patients appointments", "read patients appointments"], await EventsSinceAsync(clinician.Id, viaDesktop, since));

        await AssertFieldsAsync(await JsonAsync(apps.OnPrem, HttpMethod.Post, Book(viaDesktop), token,
                new { clinician = clinician.Id, day = Day(48), time = "10:10", minutes = 20, reason = Reason }),
            HttpStatusCode.Conflict, ("time", "This clinician is already booked at that time."));
        Assert.Single(await RowsAsync(apps, viaDesktop));
    }

    // An administrator's token gets the data group's 403 before anything here runs.
    [Fact]
    public async Task An_administrators_token_is_refused()
    {
        var admin = await apps.CreateStaffAsync("Desk Schedule Admin", StaffRoles.Admin);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, admin);
        var patient = await apps.InsertPatientAsync("Synthetic", "Deskadmin");

        foreach (var path in new[] { Schedule(), NewForm(patient), Appointment(patient, Guid.NewGuid()) })
        {
            using var refused = await SendAsync(apps.OnPrem, HttpMethod.Get, path, token);
            Assert.True(refused.StatusCode == HttpStatusCode.Forbidden, $"{path}: {(int)refused.StatusCode}");
        }

        using var anonymous = await CreateClient(apps.OnPrem).GetAsync(Schedule(), Cancel);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    // Off-site the cloud app answers the reads from its copy, naming it, and forwards the writes to the clinic's server;
    // cut off from it, a write is refused with its 503, saving nothing.
    [Fact]
    public async Task Off_site_reads_come_from_the_cloud_and_writes_are_forwarded_or_refused()
    {
        var (clinician, patient, session) = await ClinicianAsync(apps, "Dr. Desk Away");
        Assert.Equal(HttpStatusCode.OK, (await BookAsync(session.Client, patient, clinician.Id, Day(49), "09:00", Reason)).StatusCode);
        var id = await IdAsync(apps, patient);
        // Past the start, so the no-show can be marked.
        SetClock(apps, At(Day(49), "09:05"));
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        var forwarded = apps.Forwarded.Count;

        var day = await ReadAsync<ScheduleAnswer>(apps.Cloud, Schedule($"day={Day(49)}"), token);
        var shown = await ReadAsync<AppointmentAnswer>(apps.Cloud, Appointment(patient, id), token);
        Assert.Equal((AuditSources.Cloud, AuditSources.Cloud), (day.Copy.Site, shown.Copy!.Site));
        Assert.Equal(id, Assert.Single(day.Appointments).Id);
        Assert.True(shown.CanChange && shown.CanNoShow);

        using (var cutOff = await JsonAsync(apps.CloudCutOff, HttpMethod.Post, Appointment(patient, id) + "/no-show", token, new { version = shown.Appointment.Version }))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, cutOff.StatusCode);
            Assert.Equal("Not saved. The clinic's server can't be reached.",
                (await cutOff.Content.ReadFromJsonAsync<Refusal>(JsonSerializerOptions.Web, Cancel))!.Problem);
        }

        var cutOffShown = await ReadAsync<AppointmentAnswer>(apps.CloudCutOff, Appointment(patient, id), token);
        Assert.Equal((false, "Changing an appointment needs the clinic's server."), (cutOffShown.CanChange, cutOffShown.Note));
        Assert.False(cutOffShown.CanCheckIn || cutOffShown.CanNoShow);
        Assert.Equal(["booked"], await RowsAsync(apps, patient));

        var saved = await AnswerAsync<AppointmentSaved>(await JsonAsync(
            apps.Cloud, HttpMethod.Post, Appointment(patient, id) + "/no-show", token, new { version = shown.Appointment.Version }));
        Assert.Equal("Marked as a no-show.", saved.Message);
        Assert.Contains($"POST {Appointment(patient, id)}/no-show", apps.Forwarded.Skip(forwarded));
        Assert.Equal(["noshow"], await RowsAsync(apps, patient));
    }

    // The API in a clinic west of UTC: a booking late in the clinic's evening is on the clinic's day, and its day, time
    // and words are on the clinic's clock; the booking form opens on the clinic's tomorrow; a missing day is the clinic's
    // today; an hour the clocks skip is refused with the page's words.
    [Fact]
    public async Task In_a_clinic_west_of_UTC_every_day_and_time_is_the_clinics()
    {
        var clock = ClinicTimeTests.ChicagoClock;
        using var chicago = ClinicTimeTests.Chicago(apps);
        var (clinician, patient, _) = await ClinicianAsync(apps, "Dr. Desk Central");
        var token = await apps.DesktopSignInAsync(chicago, clinician);
        var day = DateOnly.ParseExact(Day(52), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var label = clock.Label(clock.From(day.ToDateTime(new TimeOnly(23, 30)))!.Value);

        var form = await ReadAsync<BookingForm>(chicago, NewForm(patient), token);
        Assert.Equal(clock.Today.AddDays(1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), form.Day);
        Assert.Equal("Time, clinic time", form.Form.TimeLabel);
        await AnswerAsync<AppointmentBooked>(await JsonAsync(chicago, HttpMethod.Post, Book(patient), token,
            new { clinician = clinician.Id, day = Day(52), time = "23:30", minutes = 20, reason = Reason }));

        var listed = await ReadAsync<ScheduleAnswer>(chicago, Schedule($"day={Day(52)}"), token);
        Assert.Equal("America/Chicago", listed.ClinicTimeZone);
        var row = Assert.Single(listed.Appointments);
        Assert.Equal($"23:30 to 23:50 {label}", row.Time);
        var shown = await ReadAsync<AppointmentAnswer>(chicago, Appointment(patient, row.Id), token);
        Assert.Equal((Day(52), "23:30"), (shown.Appointment.Day, shown.Appointment.Time));
        Assert.Equal($"{day.ToString("dddd, MMMM d, yyyy", System.Globalization.CultureInfo.InvariantCulture)}, 23:30 to 23:50 {label}", shown.Appointment.When);
        Assert.Empty((await ReadAsync<ScheduleAnswer>(chicago, Schedule($"day={day.AddDays(1):yyyy-MM-dd}"), token)).Appointments);

        var today = await ReadAsync<ScheduleAnswer>(chicago, Schedule(), token);
        Assert.Equal(clock.Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), today.Day);

        // The second Sunday of March next year: 02:30 doesn't happen in Chicago.
        var march = new DateOnly(DateTime.UtcNow.Year + 1, 3, 1);
        var springForward = march.AddDays(((7 - (int)march.DayOfWeek) % 7) + 7);
        await AssertFieldsAsync(await JsonAsync(chicago, HttpMethod.Post, Book(patient), token,
                new { clinician = clinician.Id, day = springForward.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), time = "02:30", minutes = 20, reason = Reason }),
            HttpStatusCode.BadRequest, ("time", "The clocks go forward that day, so that time doesn't exist. Enter another time."));
        Assert.Single(await RowsAsync(apps, patient));
    }

    // Days too far from today to be a calendar's: the schedule shows the clinic's today, as for a day that isn't one, and
    // a form says the page's words for a day out of range, in a clinic west of UTC too, before anything is saved.
    [Fact]
    public async Task Days_at_the_ends_of_the_calendar_are_refused_or_today_never_an_error()
    {
        using var chicago = ClinicTimeTests.Chicago(apps);
        var (clinician, patient, session) = await ClinicianAsync(apps, "Dr. Desk Extremes");
        Assert.Equal(HttpStatusCode.OK, (await BookAsync(session.Client, patient, clinician.Id, Day(53), "09:00", Reason)).StatusCode);
        var id = await IdAsync(apps, patient);
        var token = await apps.DesktopSignInAsync(chicago, clinician);
        var today = ClinicTimeTests.ChicagoClock.Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

        foreach (var day in new[] { "9999-12-31", "0001-01-01", "not-a-day" })
        {
            Assert.Equal(today, (await ReadAsync<ScheduleAnswer>(chicago, Schedule($"day={day}&clinician=not-a-guid"), token)).Day);
        }

        var version = (await ReadAsync<AppointmentAnswer>(chicago, Appointment(patient, id), token)).Appointment.Version;
        foreach (var (day, problem) in new[] { ("9999-12-31", "Day must be within the next two years."), ("0001-01-01", "Day and time must be in the future.") })
        {
            await AssertFieldsAsync(await JsonAsync(chicago, HttpMethod.Post, Book(patient), token,
                new { clinician = clinician.Id, day, time = "23:00", minutes = 20, reason = Reason }), HttpStatusCode.BadRequest, ("day", problem));
            await AssertFieldsAsync(await JsonAsync(chicago, HttpMethod.Post, Appointment(patient, id) + "/reschedule", token,
                new { version, day, time = "23:00", minutes = 20, reason = Reason }), HttpStatusCode.BadRequest, ("day", problem));
        }

        // The page, with the same rules.
        using var page = await session.Client.GetAsync("/schedule?day=9999-12-31", Cancel);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal([$"{Day(53)} 09:00"], await RowsAsync(apps, patient, "to_char(starts_at AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI')"));
    }

    // The schedule's rule of time, through the desktop as on the page (TC-UC16-08), in a clinic west of UTC with an
    // appointment at 00:10 clinic time: check-in on that calendar day only, early or late; a no-show from its start on,
    // that day or later. The answer says which it allows now; a refusal is a 409 in the page's words, saving nothing.
    [Fact]
    public async Task Check_in_is_on_the_appointments_clinic_day_and_a_no_show_after_its_start()
    {
        using var chicago = ClinicTimeTests.Chicago(apps);
        var clock = ClinicTimeTests.ChicagoClock;
        var day = DateOnly.ParseExact(Day(56), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        DateTimeOffset On(DateOnly date, int hour, int minute) => clock.From(date.ToDateTime(new TimeOnly(hour, minute)))!.Value;
        var start = On(day, 0, 10);
        var booked = new List<(StaffAccount Clinician, Guid Patient, Guid Id)>();
        foreach (var name in new[] { "Dr. Desk Arrives", "Dr. Desk Early", "Dr. Desk Late" })
        {
            var (clinician, patient, _) = await ClinicianAsync(apps, name);
            var bookingToken = await apps.DesktopSignInAsync(chicago, clinician);
            await AnswerAsync<AppointmentBooked>(await JsonAsync(chicago, HttpMethod.Post, Book(patient), bookingToken,
                new { clinician = clinician.Id, day = Day(56), time = "00:10", minutes = 20, reason = Reason }));
            booked.Add((clinician, patient, await IdAsync(apps, patient)));
        }

        var (_, patientOne, id) = booked[0];
        string token = "";
        async Task<AppointmentAnswer> AtAsync(DateTimeOffset moment, (StaffAccount Clinician, Guid Patient, Guid Id) whose)
        {
            SetClock(apps, moment);
            token = await apps.DesktopSignInAsync(chicago, whose.Clinician);
            return await ReadAsync<AppointmentAnswer>(chicago, Appointment(whose.Patient, whose.Id), token);
        }

        async Task RefusedAsync(string change, string reason, int version)
        {
            await AssertRefusedAsync(await JsonAsync(chicago, HttpMethod.Post, Appointment(patientOne, id) + change, token, new { version }),
                HttpStatusCode.Conflict, $"Not saved. {reason}", ScheduleRefusalCodes.NotNow);
            Assert.Equal(["booked"], await RowsAsync(apps, patientOne));
        }

        // The day before on the clinic's clock (already the appointment's day in UTC): neither.
        var shown = await AtAsync(On(day.AddDays(-1), 23, 59), booked[0]);
        Assert.Equal((true, false, false), (shown.CanChange, shown.CanCheckIn, shown.CanNoShow));
        await RefusedAsync("/check-in", "Check-in opens on the day of the appointment.", shown.Appointment.Version);
        await RefusedAsync("/no-show", "A no-show can be marked after the appointment's start time.", shown.Appointment.Version);

        // That day before the start, to a minute before it: check-in only.
        foreach (var moment in new[] { On(day, 0, 0), start.AddMinutes(-1) })
        {
            shown = await AtAsync(moment, booked[0]);
            Assert.Equal((true, false), (shown.CanCheckIn, shown.CanNoShow));
        }

        await RefusedAsync("/no-show", "A no-show can be marked after the appointment's start time.", shown.Appointment.Version);

        // From the start to the day's end: both.
        foreach (var moment in new[] { start, On(day, 23, 59) })
        {
            shown = await AtAsync(moment, booked[0]);
            Assert.Equal((true, true), (shown.CanCheckIn, shown.CanNoShow));
        }

        // The next day on the clinic's clock: no-show only; check-in refused.
        shown = await AtAsync(On(day.AddDays(1), 0, 0), booked[0]);
        Assert.Equal((false, true), (shown.CanCheckIn, shown.CanNoShow));
        await RefusedAsync("/check-in", "This appointment's day has passed.", shown.Appointment.Version);

        // Days later, the no-show is saved, and the appointment as it now is offers neither.
        shown = await AtAsync(start.AddDays(3), booked[0]);
        Assert.Equal((false, true), (shown.CanCheckIn, shown.CanNoShow));
        var saved = await AnswerAsync<AppointmentSaved>(await JsonAsync(
            chicago, HttpMethod.Post, Appointment(patientOne, id) + "/no-show", token, new { version = shown.Appointment.Version }));
        Assert.Equal("Marked as a no-show.", saved.Message);
        Assert.False(saved.Appointment!.CanCheckIn || saved.Appointment.CanNoShow);
        Assert.Equal(["noshow"], await RowsAsync(apps, patientOne));

        // Checked in early on the day, before the start, and late on it, after.
        foreach (var (whose, moment) in new[] { (booked[1], On(day, 0, 0)), (booked[2], On(day, 23, 59)) })
        {
            shown = await AtAsync(moment, whose);
            Assert.True(shown.CanCheckIn);
            Assert.Equal("Checked in.", (await AnswerAsync<AppointmentSaved>(await JsonAsync(
                chicago, HttpMethod.Post, Appointment(whose.Patient, whose.Id) + "/check-in", token, new { version = shown.Appointment.Version }))).Message);
            Assert.Equal(["fulfilled"], await RowsAsync(apps, whose.Patient));
        }

    }

    // An appointment no longer booked takes no change, even with its current version: a 409, nothing saved, no second
    // visit.
    [Fact]
    public async Task An_appointment_no_longer_booked_takes_no_change()
    {
        var (clinician, patient, session) = await ClinicianAsync(apps, "Dr. Desk Final");
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        var ends = new[] { ("/cancel", "cancelled", "09:00"), ("/check-in", "fulfilled", "10:00"), ("/no-show", "noshow", "11:00") };
        foreach (var (_, _, time) in ends)
        {
            Assert.Equal(HttpStatusCode.OK, (await BookAsync(session.Client, patient, clinician.Id, Day(54), time, Reason)).StatusCode);
        }

        var ids = (await RowsAsync(apps, patient, "id::text")).Select(Guid.Parse).ToList();
        // On their day, at the last one's start: each can be checked in and marked a no-show.
        SetClock(apps, At(Day(54), "11:00"));
        token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        for (var i = 0; i < ends.Length; i++)
        {
            await AnswerAsync<AppointmentSaved>(await JsonAsync(apps.OnPrem, HttpMethod.Post, Appointment(patient, ids[i]) + ends[i].Item1, token,
                new { version = 1, cancelReason = "Synthetic: ended" }));
        }

        var updates = await apps.AuditEventsAsync(AuditActions.Update, actorId: clinician.Id);
        foreach (var id in ids)
        {
            var version = (await ReadAsync<AppointmentAnswer>(apps.OnPrem, Appointment(patient, id), token)).Appointment.Version;
            foreach (var change in new[] { "/check-in", "/no-show", "/reschedule", "/cancel" })
            {
                using var refused = await JsonAsync(apps.OnPrem, HttpMethod.Post, Appointment(patient, id) + change, token,
                    new { version, day = Day(55), time = "15:00", minutes = 20, reason = Reason, cancelReason = "Synthetic: again" });
                await AssertRefusedAsync(refused, HttpStatusCode.Conflict, "This appointment changed while the page was open.", ScheduleRefusalCodes.Changed);
            }
        }

        Assert.Equal(["cancelled", "fulfilled", "noshow"], await RowsAsync(apps, patient));
        Assert.Single(await apps.QueryAsync("SELECT id::text FROM ehr.encounters WHERE patient_id = @p", ("p", patient)));
        Assert.Equal(updates, await apps.AuditEventsAsync(AuditActions.Update, actorId: clinician.Id));
    }

    // Booking with a colleague: the appointment is the colleague's, booked by the caller, as on the page.
    [Fact]
    public async Task A_clinician_books_with_a_colleague()
    {
        var (clinician, patient, _) = await ClinicianAsync(apps, "Dr. Desk Booker");
        var colleague = await apps.CreateStaffAsync("Dr. Desk Bookee", StaffRoles.Clinician);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);

        await AnswerAsync<AppointmentBooked>(await JsonAsync(apps.OnPrem, HttpMethod.Post, Book(patient), token,
            new { clinician = colleague.Id, day = Day(56), time = "09:00", minutes = 15, reason = Reason }));

        Assert.Equal([$"{colleague.Id} {clinician.Id} 15"], await RowsAsync(apps, patient, "clinician_id || ' ' || booked_by_id || ' ' || minutes"));
        var colleagueToken = await apps.DesktopSignInAsync(apps.OnPrem, colleague);
        Assert.Single((await ReadAsync<ScheduleAnswer>(apps.OnPrem, Schedule($"day={Day(56)}"), colleagueToken)).Appointments);
    }

    // Off-site, the day's and an appointment's reads reach the clinic's audit log from the cloud, once each; a refused
    // read records none.
    [Fact]
    public async Task Off_site_reads_are_recorded_once_from_the_cloud_and_a_refused_one_not_at_all()
    {
        var (clinician, patient, session) = await ClinicianAsync(apps, "Dr. Desk Cloud Audit");
        Assert.Equal(HttpStatusCode.OK, (await BookAsync(session.Client, patient, clinician.Id, Day(57), "09:00", Reason)).StatusCode);
        var id = await IdAsync(apps, patient);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        var stranger = await apps.CreateStaffAsync("Dr. Desk Cloud Stranger", StaffRoles.Clinician);
        var strangerToken = await apps.DesktopSignInAsync(apps.OnPrem, stranger);

        await ReadAsync<ScheduleAnswer>(apps.Cloud, Schedule($"day={Day(57)}"), token);
        await ReadAsync<AppointmentAnswer>(apps.Cloud, Appointment(patient, id), token);
        using (var refused = await SendAsync(apps.Cloud, HttpMethod.Get, Appointment(patient, id), strangerToken))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }

        await apps.ShipCloudAuditAsync();

        Assert.Equal(["patients appointments cloud", "patients schedule cloud"], await apps.QueryAsync(
            "SELECT table_name || ' ' || part || ' ' || source FROM ehr.audit_events WHERE actor_id = @a AND patient_id = @p AND action = ANY(@reads) AND source = @cloud ORDER BY 1",
            ("a", clinician.Id), ("p", patient), ("reads", AuditActions.Reads), ("cloud", AuditSources.Cloud)));
        Assert.Equal(0, await apps.AuditEventsAsync(AuditActions.Read, actorId: stranger.Id));
    }

    // "action table part" for each event by the account about the patient since a moment, sorted.
    async Task<List<string>> EventsSinceAsync(Guid actor, Guid patient, DateTimeOffset since) => await apps.QueryAsync(
        "SELECT action || ' ' || coalesce(table_name, '-') || coalesce(' ' || part, '') FROM ehr.audit_events WHERE actor_id = @a AND patient_id = @p AND occurred_at >= @since ORDER BY 1",
        ("a", actor), ("p", patient), ("since", since));

    // "table part" for each read of the patient by the account, oldest first.
    async Task<List<string>> ReadsAsync(Guid actor, Guid patient) => await apps.QueryAsync(
        "SELECT table_name || ' ' || coalesce(part, 'none') FROM ehr.audit_events WHERE actor_id = @a AND patient_id = @p AND action = ANY(@reads) ORDER BY occurred_at, id",
        ("a", actor), ("p", patient), ("reads", AuditActions.Reads));

    // The patients the account read with the schedule's part, oldest first.
    async Task<List<string>> ScheduleReadsAsync(Guid actor) => await apps.QueryAsync(
        "SELECT patient_id::text FROM ehr.audit_events WHERE actor_id = @a AND action = ANY(@reads) AND part = @part ORDER BY occurred_at, id",
        ("a", actor), ("reads", AuditActions.Reads), ("part", AuditParts.Schedule));

    static async Task AssertRefusedAsync(HttpResponseMessage response, HttpStatusCode status, string problem, string code)
    {
        Assert.True(response.StatusCode == status, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Cancel)}");
        var refusal = (await response.Content.ReadFromJsonAsync<Refusal>(JsonSerializerOptions.Web, Cancel))!;
        Assert.Equal((problem, code), (refusal.Problem, refusal.Code));
    }

    static async Task AssertFieldsAsync(HttpResponseMessage response, HttpStatusCode status, params (string Field, string Problem)[] expected)
    {
        using (response)
        {
            Assert.True(response.StatusCode == status, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Cancel)}");
            var errors = (await response.Content.ReadFromJsonAsync<JsonElement>(JsonSerializerOptions.Web, Cancel)).GetProperty("errors");
            Assert.Equal(
                expected.Select(e => (e.Field, e.Problem)).OrderBy(e => e.Field),
                errors.EnumerateObject().Select(p => (p.Name, Assert.Single(p.Value.EnumerateArray()).GetString()!)).OrderBy(e => e.Name));
        }
    }

    static Task<T> ReadAsync<T>(WebApplicationFactory<Program> app, string path, string token) => DesktopPatientsApiTests.ReadAsync<T>(app, path, token);

    static Task<HttpResponseMessage> SendAsync(WebApplicationFactory<Program> app, HttpMethod method, string path, string token) =>
        DesktopPatientsApiTests.SendAsync(app, method, path, token);

    static async Task<HttpResponseMessage> JsonAsync(WebApplicationFactory<Program> app, HttpMethod method, string path, string token, object? body)
    {
        using var request = new HttpRequestMessage(method, path)
        {
            Content = body is null ? null : JsonContent.Create(body, options: JsonSerializerOptions.Web),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await CreateClient(app).SendAsync(request, Cancel);
    }

    static async Task<T> AnswerAsync<T>(HttpResponseMessage response)
    {
        using (response)
        {
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Cancel)}");
            return (await response.Content.ReadFromJsonAsync<T>(JsonSerializerOptions.Web, Cancel))!;
        }
    }
}
