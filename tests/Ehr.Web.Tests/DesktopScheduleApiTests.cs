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

        Assert.Equal(reads, await apps.AuditEventsAsync(AuditActions.Read, actorId: clinician.Id));
        Assert.Equal(writes, await apps.AuditEventsAsync(AuditActions.Update, actorId: clinician.Id));
        Assert.Equal(["booked"], await RowsAsync(apps, theirs));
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

        using (var change = await JsonAsync(apps.OnPrem, HttpMethod.Post, Appointment(access.Patient, id) + "/no-show", token, new { version = answer.Appointment.Version }))
        {
            await AssertRefusedAsync(change, HttpStatusCode.Forbidden, "To change this appointment, add this patient to My patients.", ScheduleRefusalCodes.PanelOnly);
        }

        using (var form = await SendAsync(apps.OnPrem, HttpMethod.Get, NewForm(access.Patient), token))
        {
            await AssertRefusedAsync(form, HttpStatusCode.Forbidden, "To book an appointment, add this patient to My patients.", ScheduleRefusalCodes.PanelOnly);
        }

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
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        // As the page's form is read first, then posted.
        var since = DateTimeOffset.UtcNow;
        var shown = await ReadAsync<AppointmentAnswer>(apps.OnPrem, Appointment(viaDesktop, desktopId), token);

        var saved = await AnswerAsync<AppointmentSaved>(await JsonAsync(
            apps.OnPrem, HttpMethod.Post, Appointment(viaDesktop, desktopId) + "/check-in", token, new { version = shown.Appointment.Version }));

        Assert.Equal("Checked in.", saved.Message);
        Assert.Equal(("fulfilled", "Checked in", false, (string?)null),
            (saved.Appointment.Appointment.Status, saved.Appointment.Appointment.StatusName, saved.Appointment.CanChange, saved.Appointment.Note));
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
        Assert.Equal(("13:00", 30, "Synthetic: moved"), (moved.Appointment.Appointment.Time, moved.Appointment.Appointment.Minutes, moved.Appointment.Appointment.Reason));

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
            (cancelled.Message, cancelled.Appointment.Appointment.StatusName, cancelled.Appointment.Appointment.CancelReason));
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
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        var forwarded = apps.Forwarded.Count;

        var day = await ReadAsync<ScheduleAnswer>(apps.Cloud, Schedule($"day={Day(49)}"), token);
        var shown = await ReadAsync<AppointmentAnswer>(apps.Cloud, Appointment(patient, id), token);
        Assert.Equal((AuditSources.Cloud, AuditSources.Cloud), (day.Copy.Site, shown.Copy.Site));
        Assert.Equal(id, Assert.Single(day.Appointments).Id);
        Assert.True(shown.CanChange);

        using (var cutOff = await JsonAsync(apps.CloudCutOff, HttpMethod.Post, Appointment(patient, id) + "/no-show", token, new { version = shown.Appointment.Version }))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, cutOff.StatusCode);
            Assert.Equal("Not saved. The clinic's server can't be reached.",
                (await cutOff.Content.ReadFromJsonAsync<Refusal>(JsonSerializerOptions.Web, Cancel))!.Problem);
        }

        var cutOffShown = await ReadAsync<AppointmentAnswer>(apps.CloudCutOff, Appointment(patient, id), token);
        Assert.Equal((false, "Changing an appointment needs the clinic's server."), (cutOffShown.CanChange, cutOffShown.Note));
        Assert.Equal(["booked"], await RowsAsync(apps, patient));

        var saved = await AnswerAsync<AppointmentSaved>(await JsonAsync(
            apps.Cloud, HttpMethod.Post, Appointment(patient, id) + "/no-show", token, new { version = shown.Appointment.Version }));
        Assert.Equal("Marked as a no-show.", saved.Message);
        Assert.Contains($"POST {Appointment(patient, id)}/no-show", apps.Forwarded.Skip(forwarded));
        Assert.Equal(["noshow"], await RowsAsync(apps, patient));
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
