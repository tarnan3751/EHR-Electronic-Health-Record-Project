using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Ehr.Data.Accounts;
using Ehr.Data.Audit;
using Ehr.Domain.Audit;
using Ehr.Web.Api.Desktop;
using Ehr.Web.CloudAudit;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Ehr.Web.Tests.Browser;
using static Ehr.Web.Tests.PreVisitFormTests;

namespace Ehr.Web.Tests;

// What the web chart's "Patient portal" panel opens, through the desktop's API (Api/Desktop/DesktopChartAccessApi.cs):
// pre-visit forms and one form's answers, the people who can see the record, and the portal enrollment code. Each by the
// page's rules and words, behind the chart's gate, recording what the page records.
public class DesktopChartAccessApiTests(WebApps apps) : IClassFixture<WebApps>
{
    static string Forms(Guid patient, bool sensitive = false) => $"/api/desktop/patients/{patient}/forms" + (sensitive ? "?sensitive=true" : "");

    static string Answers(Guid patient, Guid response) => $"/api/desktop/patients/{patient}/forms/{response}";

    static string Proxies(Guid patient) => $"/api/desktop/patients/{patient}/proxies";

    static string Revoke(Guid patient, Guid grant) => $"/api/desktop/patients/{patient}/proxies/{grant}/revoke";

    static string Enroll(Guid patient) => $"/api/desktop/patients/{patient}/enrollment-code";

    // The forms list hides every form until asked, then shows them by visit with their scores and trends; each read is
    // recorded as the page's same read is: a plain read, then a view of sensitive items, with the forms' part.
    [Fact]
    public async Task The_forms_list_hides_forms_until_asked_and_records_what_the_page_records()
    {
        var visit = await VisitAsync(apps, "Dr. Desktop Forms");
        var later = await BookAsync(apps, visit, 4, "15:00");
        foreach (var (appointment, scores) in new[] { (visit.Appointment, new[] { 1, 1, 1, 1, 1, 1, 1, 1, 0 }), (later, [3, 3, 3, 3, 2, 2, 2, 2, 1]) })
        {
            using var asked = await AskAsync(visit.Session.Client, visit.Patient, appointment, Phq9);
            Assert.Equal(HttpStatusCode.OK, asked.StatusCode);
            await PreVisitFormTests.AnswerAsync(apps, visit.Account, await RequestAsync(apps, appointment, Phq9), PreVisitFormTests.Answers(PhqItems, scores));
        }

        var token = await apps.DesktopSignInAsync(apps.OnPrem, visit.Clinician);

        var since = await apps.Database.NowAsync();
        var hidden = await ReadAsync<DesktopPatientForms>(apps.OnPrem, Forms(visit.Patient), token);
        Assert.Equal((false, 2, FormAsk.Yes, true), (hidden.SensitiveShown, hidden.Hidden, hidden.Ask, hidden.OnPanel));
        Assert.Empty(hidden.Forms);
        Assert.Empty(hidden.Trends);
        Assert.Equal([visit.Appointment, later], hidden.Upcoming.Select(a => a.Id));
        Assert.Equal("Dr. Desktop Forms", hidden.Upcoming[0].Clinician);
        Assert.Contains(hidden.Questionnaires, q => q.Code == Phq9 && q.Title == "Patient Health Questionnaire-9 (PHQ-9)");
        Assert.Equal((AuditSources.OnPrem, "UTC"), (hidden.Copy.Site, hidden.ClinicTimeZone));

        var shown = await ReadAsync<DesktopPatientForms>(apps.OnPrem, Forms(visit.Patient, sensitive: true), token);
        Assert.Equal((true, 0), (shown.SensitiveShown, shown.Hidden));
        Assert.Equal([later, visit.Appointment], shown.Forms.Select(f => f.AppointmentId));
        var newest = shown.Forms[0];
        Assert.Equal(("answered", "Booked", "Dr. Desktop Forms"), (newest.State, newest.AppointmentStatus, newest.RequestedBy));
        Assert.Equal((21, 27, "Severe", true), (newest.Response!.Score, newest.Response.Max, newest.Response.Band, newest.Response.FollowUp));
        Assert.Equal([9], newest.Response.NeedsReview);
        Assert.Equal("the patient", newest.Response.AnsweredBy);
        Assert.Empty(shown.Forms[1].Response!.NeedsReview);
        var trend = Assert.Single(shown.Trends);
        Assert.Equal("Patient Health Questionnaire-9 (PHQ-9): total score", trend.Title);
        Assert.Equal([false, true], trend.Points.Select(p => p.Outside));
        Assert.Equal(["21, needs follow-up", "8"], trend.Rows.Select(r => r.Value));
        Assert.Equal(("UTC", "Values at or above the shaded band need follow-up and are diamonds."), (trend.ClockName, trend.Note));
        var api = await ReadsSinceAsync(visit.Clinician.Id, visit.Patient, since);

        since = await apps.Database.NowAsync();
        await visit.Session.Client.GetStringAsync(FormsPath(visit.Patient), Cancel);
        var page = await visit.Session.Client.GetStringAsync(FormsPath(visit.Patient) + "?sensitive=true", Cancel);
        // The trend as the page draws it: the same line, band and points, and the same sentence.
        Assert.Contains($"points=\"{trend.Line}\"", page);
        Assert.Contains($"y=\"{trend.Band!.Y}\" width=\"{trend.Width}\" height=\"{trend.Band.Height}\"", page);
        Assert.Contains(System.Net.WebUtility.HtmlEncode(trend.Summary), page);
        foreach (var point in trend.Points.Where(p => !p.Outside))
        {
            Assert.Contains($"cx=\"{point.X}\" cy=\"{point.Y}\"", page);
        }
        var web = await ReadsSinceAsync(visit.Clinician.Id, visit.Patient, since);
        Assert.Equal(["read patients forms", "read_sensitive patients forms"], api);
        Assert.Equal(web, api);
    }

    // "Ask for form": the page's rules and words, and the page's same row and audit.
    [Fact]
    public async Task Asking_for_a_form_follows_the_page_and_records_what_it_records()
    {
        var visit = await VisitAsync(apps, "Dr. Desktop Asks");
        var second = await BookAsync(apps, visit, 3, "15:00");
        var token = await apps.DesktopSignInAsync(apps.OnPrem, visit.Clinician);

        var since = await apps.Database.NowAsync();
        using (var asked = await PostAsync(apps.OnPrem, Forms(visit.Patient), token, new { appointmentId = visit.Appointment, questionnaire = Phq9 }))
        {
            Assert.Equal("Form asked for.", (await AnswerAsync<ChartAccessDone>(asked)).Message);
        }

        var api = await WritesSinceAsync(visit.Clinician.Id, visit.Patient, since);
        Assert.Equal(["insert questionnaire_requests"], api);
        since = await apps.Database.NowAsync();
        using (var asked = await AskAsync(visit.Session.Client, visit.Patient, second, Phq9))
        {
            Assert.Equal(HttpStatusCode.OK, asked.StatusCode);
        }

        Assert.Equal(api, await WritesSinceAsync(visit.Clinician.Id, visit.Patient, since));

        using (var again = await PostAsync(apps.OnPrem, Forms(visit.Patient), token, new { appointmentId = visit.Appointment, questionnaire = Phq9 }))
        {
            await AssertRefusedAsync(again, HttpStatusCode.Conflict, "That questionnaire is already asked for at that appointment.");
        }

        foreach (var body in new object[]
        {
            new { appointmentId = visit.Appointment, questionnaire = "no-such" },
            new { appointmentId = Guid.NewGuid(), questionnaire = Gad7 },
            new { questionnaire = Gad7 },
        })
        {
            using var missing = await PostAsync(apps.OnPrem, Forms(visit.Patient), token, body);
            var errors = await ErrorsAsync(missing);
            Assert.Equal(["Appointment and questionnaire are required."], errors["appointmentId"]);
            Assert.Equal(["Appointment and questionnaire are required."], errors["questionnaire"]);
        }

        Assert.Equal(2, (await QueryAsync(apps, "SELECT id::text FROM ehr.questionnaire_requests WHERE patient_id = @p", ("p", visit.Patient))).Count);
    }

    // One form's answers, as the Response page shows them, recorded as a view of sensitive items, as the page records it;
    // a response that isn't this patient's is not found.
    [Fact]
    public async Task A_forms_answers_are_shown_as_the_page_shows_them()
    {
        var visit = await VisitAsync(apps, "Dr. Desktop Answers");
        using (var asked = await AskAsync(visit.Session.Client, visit.Patient, visit.Appointment, Phq9))
        {
            Assert.Equal(HttpStatusCode.OK, asked.StatusCode);
        }

        var response = await PreVisitFormTests.AnswerAsync(apps, visit.Account, await RequestAsync(apps, visit.Appointment, Phq9), PreVisitFormTests.Answers(PhqItems, 0, 1, 2, 3, 0, 1, 2, 3, 2));
        var token = await apps.DesktopSignInAsync(apps.OnPrem, visit.Clinician);

        var since = await apps.Database.NowAsync();
        var answers = await ReadAsync<DesktopFormAnswers>(apps.OnPrem, Answers(visit.Patient, response), token);
        Assert.Equal(("Patient Health Questionnaire-9 (PHQ-9)", 14, 27, "Moderate", true), (answers.Title, answers.Score, answers.Max, answers.Band, answers.FollowUp));
        Assert.Equal(("the patient", "Dr. Desktop Answers"), (answers.AnsweredBy, answers.AppointmentClinician));
        Assert.Equal(9, Assert.Single(answers.NeedsReview).Number);
        // The nine scored questions and the unscored tenth, unanswered here.
        Assert.Equal(10, answers.Answers.Count);
        Assert.Equal(("Not answered", null), (answers.Answers[9].Answer, answers.Answers[9].Score));
        Assert.Equal(("Not at all", 0), (answers.Answers[0].Answer, answers.Answers[0].Score));
        Assert.Equal(("Nearly every day", 3), (answers.Answers[3].Answer, answers.Answers[3].Score));
        Assert.StartsWith("Over the last 2 weeks", answers.Prompt);
        var api = await ReadsSinceAsync(visit.Clinician.Id, visit.Patient, since);

        since = await apps.Database.NowAsync();
        var page = await visit.Session.Client.GetStringAsync($"/patients/{visit.Patient}/forms/{response}", Cancel);
        Assert.Contains("Nearly every day", page);
        Assert.Equal(["read_sensitive patients forms"], api);
        Assert.Equal(await ReadsSinceAsync(visit.Clinician.Id, visit.Patient, since), api);

        using var nobody = await SendAsync(apps.OnPrem, HttpMethod.Get, Answers(visit.Patient, Guid.NewGuid()), token, null);
        Assert.Equal(HttpStatusCode.NotFound, nobody.StatusCode);
    }

    // Every route asks the chart's gate first: a clinician the chart isn't open to, and an ID that is nobody's, get the
    // chart's refusal, and nothing is read or recorded.
    [Fact]
    public async Task A_chart_not_open_is_refused_on_every_route_and_nothing_is_recorded()
    {
        var visit = await VisitAsync(apps, "Dr. Desktop Owner Forms");
        using (var asked = await AskAsync(visit.Session.Client, visit.Patient, visit.Appointment, Phq9))
        {
            Assert.Equal(HttpStatusCode.OK, asked.StatusCode);
        }

        var response = await PreVisitFormTests.AnswerAsync(apps, visit.Account, await RequestAsync(apps, visit.Appointment, Phq9), PreVisitFormTests.Answers(PhqItems, 0, 0, 0, 0, 0, 0, 0, 0, 0));
        var grant = await GrantAsync(apps, visit.Account, visit.Patient, "desktop.gate@example.com", sensitive: false);
        var stranger = await apps.CreateStaffAsync("Dr. Desktop Stranger", StaffRoles.Clinician);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, stranger);

        foreach (var patient in new[] { visit.Patient, Guid.NewGuid() })
        {
            foreach (var (method, path, body) in new (HttpMethod, string, object?)[]
            {
                (HttpMethod.Get, Forms(patient), null),
                (HttpMethod.Get, Forms(patient, sensitive: true), null),
                (HttpMethod.Post, Forms(patient), new { appointmentId = visit.Appointment, questionnaire = Gad7 }),
                (HttpMethod.Get, Answers(patient, response), null),
                (HttpMethod.Get, Proxies(patient), null),
                (HttpMethod.Post, Proxies(patient), new { email = "someone@example.com", scope = "record", days = 90 }),
                (HttpMethod.Post, Revoke(patient, grant), null),
                (HttpMethod.Post, Enroll(patient), null),
            })
            {
                using var refused = await SendAsync(apps.OnPrem, method, path, token, body);
                Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
                Assert.Equal("no-store", refused.Headers.CacheControl?.ToString());
                var refusal = (await refused.Content.ReadFromJsonAsync<Refusal>(JsonSerializerOptions.Web, Cancel))!;
                Assert.Equal(RefusalCodes.NotOnPanel, refusal.Code);
                Assert.StartsWith("Not one of your patients. Break the glass", refusal.Problem);
            }
        }

        Assert.Empty(await apps.QueryAsync("SELECT action FROM ehr.audit_events WHERE actor_id = @a AND patient_id IS NOT NULL", ("a", stranger.Id)));
        Assert.Single(await QueryAsync(apps, "SELECT id::text FROM ehr.questionnaire_requests WHERE patient_id = @p", ("p", visit.Patient)));
        Assert.Equal(["true"], await QueryAsync(apps, "SELECT (revoked_at IS NULL)::text FROM ehr.proxy_grants WHERE id = @g", ("g", grant)));
    }

    // Under emergency access the reads open, as the pages do, without the form's choices; asking, changing access and an
    // enrollment code need the panel, in the pages' words (the code stricter than the chart's handler, on purpose).
    [Fact]
    public async Task Under_emergency_access_reads_open_and_changes_and_codes_need_the_panel()
    {
        var visit = await VisitAsync(apps, "Dr. Desktop Panel Owner");
        var covering = await apps.CreateStaffAsync("Dr. Desktop Covering Forms", StaffRoles.Clinician);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, covering);
        using (var started = await PostAsync(apps.OnPrem, $"/api/desktop/patients/{visit.Patient}/emergency-access", token, new { reason = EmergencyAccessFlows.Reason }))
        {
            Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        }

        var forms = await ReadAsync<DesktopPatientForms>(apps.OnPrem, Forms(visit.Patient), token);
        Assert.Equal((false, FormAsk.NotOnPanel), (forms.OnPanel, forms.Ask));
        // The page shows only "add this patient" then: none of the form's choices.
        Assert.Empty(forms.Upcoming);
        Assert.Empty(forms.Questionnaires);
        var proxies = await ReadAsync<DesktopProxies>(apps.OnPrem, Proxies(visit.Patient), token);
        Assert.Equal((false, ProxyChange.NotOnPanel), (proxies.OnPanel, proxies.Change));

        using (var ask = await PostAsync(apps.OnPrem, Forms(visit.Patient), token, new { appointmentId = visit.Appointment, questionnaire = Phq9 }))
        {
            await AssertRefusedAsync(ask, HttpStatusCode.Forbidden, "To ask for a pre-visit form, add this patient to My patients.");
        }

        using (var give = await PostAsync(apps.OnPrem, Proxies(visit.Patient), token, new { email = "covering@example.com", scope = "record", days = 90 }))
        {
            await AssertRefusedAsync(give, HttpStatusCode.Forbidden, "To give or remove access, add this patient to My patients.");
        }

        // Stricter than the chart's handler on purpose: no enrollment code under emergency access alone.
        using (var enroll = await PostAsync(apps.OnPrem, Enroll(visit.Patient), token, null))
        {
            await AssertRefusedAsync(enroll, HttpStatusCode.Forbidden, "To issue an enrollment code, add this patient to My patients.");
        }

        // Removing access needs the panel too, and an answer read under the access is a recorded view of sensitive items.
        var grant = await GrantAsync(apps, visit.Account, visit.Patient, "covering.grant@example.com", sensitive: false);
        using (var revoke = await PostAsync(apps.OnPrem, Revoke(visit.Patient, grant), token, null))
        {
            await AssertRefusedAsync(revoke, HttpStatusCode.Forbidden, "To give or remove access, add this patient to My patients.");
        }

        using (var asked = await AskAsync(visit.Session.Client, visit.Patient, visit.Appointment, Phq9))
        {
            Assert.Equal(HttpStatusCode.OK, asked.StatusCode);
        }

        var response = await PreVisitFormTests.AnswerAsync(apps, visit.Account, await RequestAsync(apps, visit.Appointment, Phq9), PreVisitFormTests.Answers(PhqItems, 0, 0, 0, 0, 0, 0, 0, 0, 0));
        var since = await apps.Database.NowAsync();
        await ReadAsync<DesktopFormAnswers>(apps.OnPrem, Answers(visit.Patient, response), token);
        Assert.Equal(["read_sensitive patients forms"], await ReadsSinceAsync(covering.Id, visit.Patient, since));

        Assert.Equal(0, await apps.AuditEventsAsync(AuditActions.EnrollmentIssued, actorId: covering.Id));
        Assert.Empty(await QueryAsync(apps, "SELECT id::text FROM ehr.patient_enrollments WHERE patient_id = @p", ("p", visit.Patient)));
        Assert.Equal(["true"], await QueryAsync(apps, "SELECT (revoked_at IS NULL)::text FROM ehr.proxy_grants WHERE id = @g", ("g", grant)));
        Assert.Single(await QueryAsync(apps, "SELECT id::text FROM ehr.questionnaire_requests WHERE patient_id = @p", ("p", visit.Patient)));
    }

    // "Give access" and "Remove access": the page's rules and words, its email with the invitation, and its audit.
    [Fact]
    public async Task Giving_and_removing_access_follow_the_page_and_record_what_it_records()
    {
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Proxies", StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", "Proxydesk");
        var other = await apps.InsertPatientAsync("Synthetic", "Proxyweb");
        await apps.AssignAsync(clinician, patient);
        await apps.AssignAsync(clinician, other);
        var session = await SignInAsync(apps.OnPrem, clinician);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);

        var empty = await ReadAsync<DesktopProxies>(apps.OnPrem, Proxies(patient), token);
        Assert.Equal((true, ProxyChange.Yes), (empty.OnPanel, empty.Change));
        Assert.Empty(empty.Grants);
        Assert.Equal([("record", "Record, results and appointments"), ("record-and-messages", "Record, results, appointments and messages")],
            empty.Scopes.Select(s => (s.Value, s.Label)));
        Assert.Equal([30, 90, 180, 365], empty.Durations.Select(d => d.Days));
        Assert.Equal("6 months", empty.Durations[2].Label);

        foreach (var (body, field, problem) in new (object, string, string)[]
        {
            (new { email = "", scope = "record", days = 90 }, "email", "Enter the person's email address."),
            (new { email = "not an address", scope = "record", days = 90 }, "email", "Enter an email address, like name@example.com."),
            (new { email = "a@example.com", scope = "everything", days = 90 }, "scope", "Choose what they can see."),
            (new { email = "a@example.com", scope = "record", days = 7 }, "days", "Choose how long the access lasts."),
        })
        {
            using var refused = await PostAsync(apps.OnPrem, Proxies(patient), token, body);
            Assert.Equal([problem], (await ErrorsAsync(refused))[field]);
        }

        var since = await apps.Database.NowAsync();
        using (var given = await PostAsync(apps.OnPrem, Proxies(patient), token, new { email = "Desk.Proxy@example.com", scope = "record-and-messages", days = 30 }))
        {
            Assert.Equal("Access given.", (await AnswerAsync<ChartAccessDone>(given)).Message);
        }

        var api = await WritesSinceAsync(clinician.Id, patient, since);
        Assert.StartsWith("/portal/invitation?code=", ProxyTests.InvitationPath(apps, "desk.proxy@example.com"));
        since = await apps.Database.NowAsync();
        using (var page = await PostFormAsync(session.Client, Path(other), Path(other), ("Email", "web.proxy@example.com"), ("Scope", "record-and-messages"), ("Days", 30)))
        {
            Assert.Equal(Path(other), PathOf(page));
        }

        Assert.Contains("insert proxy_grants", api);
        Assert.Equal(await WritesSinceAsync(clinician.Id, other, since), api);

        var listed = await ReadAsync<DesktopProxies>(apps.OnPrem, Proxies(patient), token);
        var grant = Assert.Single(listed.Grants);
        Assert.Equal(("desk.proxy@example.com", "record-and-messages", "Record, results, appointments and messages", false, true, "in-force"),
            (grant.Email, grant.Scope, grant.ScopeLabel, grant.IncludeSensitive, grant.ByClinic, grant.Status));
        Assert.InRange(grant.ExpiresAt, DateTimeOffset.UtcNow.AddDays(29), DateTimeOffset.UtcNow.AddDays(30));

        // Given again: the earlier grant is replaced, as on the page.
        using (var again = await PostAsync(apps.OnPrem, Proxies(patient), token, new { email = "desk.proxy@example.com", scope = "record", days = 90 }))
        {
            Assert.Equal("Access given.", (await AnswerAsync<ChartAccessDone>(again)).Message);
        }

        var replaced = await ReadAsync<DesktopProxies>(apps.OnPrem, Proxies(patient), token);
        Assert.Equal(["in-force record", "removed record-and-messages"], replaced.Grants.Select(g => $"{g.Status} {g.Scope}"));

        var current = replaced.Grants[0].Id;
        since = await apps.Database.NowAsync();
        using (var removed = await PostAsync(apps.OnPrem, Revoke(patient, current), token, null))
        {
            Assert.Equal("Access removed.", (await AnswerAsync<ChartAccessDone>(removed)).Message);
        }

        var revokedApi = await WritesSinceAsync(clinician.Id, patient, since);
        Assert.Equal(["update proxy_grants"], revokedApi);
        using (var twice = await PostAsync(apps.OnPrem, Revoke(patient, current), token, null))
        {
            Assert.Equal(HttpStatusCode.NotFound, twice.StatusCode);
        }

        using (var elsewhere = await PostAsync(apps.OnPrem, Revoke(patient, Guid.NewGuid()), token, null))
        {
            Assert.Equal(HttpStatusCode.NotFound, elsewhere.StatusCode);
        }

        var webGrant = (await ReadAsync<DesktopProxies>(apps.OnPrem, Proxies(other), token)).Grants.Single().Id;
        since = await apps.Database.NowAsync();
        using (var page = await PostFormAsync(session.Client, Path(other) + "?handler=Revoke", Path(other), ("grantId", webGrant)))
        {
            Assert.Equal(Path(other), PathOf(page));
        }

        Assert.Equal(await WritesSinceAsync(clinician.Id, other, since), revokedApi);
        Assert.Equal("removed", (await ReadAsync<DesktopProxies>(apps.OnPrem, Proxies(patient), token)).Grants[0].Status);

        static string Path(Guid patient) => $"/patients/{patient}/proxies";
    }

    // The proxies list is recorded as the page's read is: with the access part.
    [Fact]
    public async Task The_proxies_list_records_what_the_page_records()
    {
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Proxy Reads", StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", "Proxyreads");
        await apps.AssignAsync(clinician, patient);
        var session = await SignInAsync(apps.OnPrem, clinician);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);

        var since = await apps.Database.NowAsync();
        await ReadAsync<DesktopProxies>(apps.OnPrem, Proxies(patient), token);
        var api = await ReadsSinceAsync(clinician.Id, patient, since);
        since = await apps.Database.NowAsync();
        await session.Client.GetStringAsync($"/patients/{patient}/proxies", Cancel);

        Assert.Equal(["read patients access"], api);
        Assert.Equal(await ReadsSinceAsync(clinician.Id, patient, since), api);
    }

    // The enrollment code: shown once, in the chart's form, its issue recorded as the chart's handler records it.
    [Fact]
    public async Task The_enrollment_code_is_issued_as_the_chart_issues_it()
    {
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Enrolls", StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", "Enrolldesk");
        await apps.AssignAsync(clinician, patient);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);

        var first = await AnswerAsync<EnrollmentCode>(await PostAsync(apps.OnPrem, Enroll(patient), token, null));
        var second = await AnswerAsync<EnrollmentCode>(await PostAsync(apps.OnPrem, Enroll(patient), token, null));

        Assert.Equal(14, first.ValidDays);
        Assert.Matches("^[A-Z0-9]{4}(-[A-Z0-9]{4})+$", first.Code);
        Assert.NotEqual(first.Code, second.Code);
        Assert.Equal(2, await apps.AuditEventsAsync(AuditActions.EnrollmentIssued, actorId: clinician.Id, patientId: patient));
        Assert.Equal(2, (await QueryAsync(apps, "SELECT id::text FROM ehr.patient_enrollments WHERE patient_id = @p", ("p", patient))).Count);
        Assert.DoesNotContain(first.Code.Replace("-", ""), string.Join(" ", await QueryAsync(apps, "SELECT code_hash FROM ehr.patient_enrollments WHERE patient_id = @p", ("p", patient))));
    }

    // Off-site with the clinic's server cut off: the reads answer from the cloud's copy, say asking and changing need the
    // server, as the pages say, and every write is refused with a 503, nothing saved.
    [Fact]
    public async Task Off_site_without_the_clinics_server_the_reads_say_so_and_writes_are_refused()
    {
        var visit = await VisitAsync(apps, "Dr. Desktop Cut Off");
        var token = await apps.DesktopSignInAsync(apps.OnPrem, visit.Clinician);
        Assert.False(await apps.CloudCutOff.Services.GetRequiredService<CloudAuditShipper>().ShipAsync(Cancel));

        var forms = await ReadAsync<DesktopPatientForms>(apps.CloudCutOff, Forms(visit.Patient), token);
        Assert.Equal((FormAsk.NeedsServer, AuditSources.Cloud), (forms.Ask, forms.Copy.Site));
        var proxies = await ReadAsync<DesktopProxies>(apps.CloudCutOff, Proxies(visit.Patient), token);
        Assert.Equal(ProxyChange.NeedsServer, proxies.Change);

        foreach (var (path, body) in new (string, object?)[]
        {
            (Forms(visit.Patient), new { appointmentId = visit.Appointment, questionnaire = Phq9 }),
            (Proxies(visit.Patient), new { email = "cut.off@example.com", scope = "record", days = 90 }),
            (Enroll(visit.Patient), null),
        })
        {
            using var refused = await PostAsync(apps.CloudCutOff, path, token, body);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        }

        Assert.Empty(await QueryAsync(apps, "SELECT id::text FROM ehr.questionnaire_requests WHERE patient_id = @p", ("p", visit.Patient)));
        Assert.Empty(await QueryAsync(apps, "SELECT id::text FROM ehr.proxy_grants WHERE patient_id = @p", ("p", visit.Patient)));
        Assert.Empty(await QueryAsync(apps, "SELECT id::text FROM ehr.patient_enrollments WHERE patient_id = @p", ("p", visit.Patient)));
    }

    // With patients A and B both on the clinician's panel, nothing of B is reached through A's routes: B's answer, B's
    // appointment and B's grant are each refused under A, and nothing of B is changed or recorded.
    [Fact]
    public async Task Another_patients_answer_appointment_or_grant_is_refused_under_this_patient()
    {
        var a = await VisitAsync(apps, "Dr. Desktop Two Patients");
        var b = await apps.InsertPatientAsync("Synthetic", "Otherdesk");
        await apps.AssignAsync(a.Clinician, b);
        var (bEmail, _) = await apps.CreatePatientAccountAsync(b);
        var bAccount = Guid.Parse((await QueryAsync(apps, "SELECT id::text FROM ehr.patient_users WHERE patient_id = @p", ("p", b))).Single());
        var bAppointment = await BookForAsync(a, b);
        using (var asked = await AskAsync(a.Session.Client, b, bAppointment, Phq9))
        {
            Assert.Equal(HttpStatusCode.OK, asked.StatusCode);
        }

        var bResponse = await PreVisitFormTests.AnswerAsync(apps, bAccount, await RequestAsync(apps, bAppointment, Phq9), PreVisitFormTests.Answers(PhqItems, 1, 1, 1, 1, 1, 1, 1, 1, 1));
        var bGrant = await GrantAsync(apps, bAccount, b, "b.proxy@example.com", sensitive: false);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, a.Clinician);
        var since = await apps.Database.NowAsync();

        using (var answers = await SendAsync(apps.OnPrem, HttpMethod.Get, Answers(a.Patient, bResponse), token, null))
        {
            Assert.Equal(HttpStatusCode.NotFound, answers.StatusCode);
            // Named by the copy that didn't find it.
            Assert.Equal(AuditSources.OnPrem, (await answers.Content.ReadFromJsonAsync<Refusal>(JsonSerializerOptions.Web, Cancel))!.Copy!.Site);
        }

        using (var ask = await PostAsync(apps.OnPrem, Forms(a.Patient), token, new { appointmentId = bAppointment, questionnaire = Gad7 }))
        {
            Assert.Equal(["Appointment and questionnaire are required."], (await ErrorsAsync(ask))["appointmentId"]);
        }

        using (var revoke = await PostAsync(apps.OnPrem, Revoke(a.Patient, bGrant), token, null))
        {
            Assert.Equal(HttpStatusCode.NotFound, revoke.StatusCode);
        }

        Assert.Empty(await apps.QueryAsync(
            "SELECT action FROM ehr.audit_events WHERE actor_id = @a AND patient_id = @p AND occurred_at >= @since", ("a", a.Clinician.Id), ("p", b), ("since", since)));
        Assert.Equal([Phq9], await QueryAsync(apps, "SELECT questionnaire_code FROM ehr.questionnaire_requests WHERE patient_id = @p", ("p", b)));
        Assert.Equal(["true"], await QueryAsync(apps, "SELECT (revoked_at IS NULL)::text FROM ehr.proxy_grants WHERE id = @g", ("g", bGrant)));
        Assert.NotNull(bEmail);
    }

    // Exactly one email per access given, to the address as typed, and none when the access is refused; a body's
    // includeSensitive is ignored (only the patient allows that); an expired grant can't be removed, and stays expired.
    [Fact]
    public async Task Giving_access_sends_one_email_ignores_sensitive_and_leaves_an_expired_grant_alone()
    {
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Emails", StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", "Emaildesk");
        await apps.AssignAsync(clinician, patient);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        int SentTo(string address) => apps.Emails.Sent.Count(m => m.To == address);

        using (var refused = await PostAsync(apps.OnPrem, Proxies(patient), token, new { email = "Typed.Proxy@example.com", scope = "everything", days = 90 }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }

        Assert.Equal(0, apps.Emails.Sent.Count(m => string.Equals(m.To, "Typed.Proxy@example.com", StringComparison.OrdinalIgnoreCase)));
        using (var given = await PostAsync(apps.OnPrem, Proxies(patient), token,
            new { email = " Typed.Proxy@example.com ", scope = "record", days = 90, includeSensitive = true }))
        {
            Assert.Equal("Access given.", (await AnswerAsync<ChartAccessDone>(given)).Message);
        }

        Assert.Equal(1, SentTo("Typed.Proxy@example.com"));
        Assert.Equal(1, apps.Emails.Sent.Count(m => string.Equals(m.To, "Typed.Proxy@example.com", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(["false"], await QueryAsync(apps, "SELECT include_sensitive::text FROM ehr.proxy_grants WHERE patient_id = @p", ("p", patient)));

        // An expired grant, as the patient gave it a year ago.
        var expired = Guid.CreateVersion7();
        await using (var connection = await apps.OpenDatabaseAsync())
        {
            await using var insert = new Npgsql.NpgsqlCommand(
                """
                ALTER TABLE ehr.proxy_grants DISABLE TRIGGER USER;
                INSERT INTO ehr.proxy_grants (id, patient_id, proxy_email, scope, include_sensitive, expires_at, granted_by, granted_at, granted_by_kind)
                VALUES (@id, @patient, 'EXPIRED@EXAMPLE.COM', 'record', false, now() - interval '1 day', gen_random_uuid(), now() - interval '31 days', 'patient');
                ALTER TABLE ehr.proxy_grants ENABLE TRIGGER USER;
                """, connection);
            insert.Parameters.AddWithValue("id", expired);
            insert.Parameters.AddWithValue("patient", patient);
            await insert.ExecuteNonQueryAsync(Cancel);
        }

        using (var revoke = await PostAsync(apps.OnPrem, Revoke(patient, expired), token, null))
        {
            Assert.Equal(HttpStatusCode.NotFound, revoke.StatusCode);
        }

        Assert.Equal(["expired"], (await ReadAsync<DesktopProxies>(apps.OnPrem, Proxies(patient), token)).Grants.Where(g => g.Id == expired).Select(g => g.Status));
        Assert.Equal(["true"], await QueryAsync(apps, "SELECT (revoked_at IS NULL AND expires_at < now())::text FROM ehr.proxy_grants WHERE id = @g", ("g", expired)));
    }

    // Through the cloud app with the clinic's server reachable: each write is forwarded once and saved by the clinic's
    // server; each read is answered by the cloud's copy and recorded once, with the cloud as its source.
    [Fact]
    public async Task Through_the_cloud_writes_are_forwarded_once_and_reads_recorded_once()
    {
        var visit = await VisitAsync(apps, "Dr. Desktop Cloud");
        var token = await apps.DesktopSignInAsync(apps.OnPrem, visit.Clinician);
        await apps.ShipCloudAuditAsync();
        var since = await apps.Database.NowAsync();

        var forms = await ReadAsync<DesktopPatientForms>(apps.Cloud, Forms(visit.Patient), token);
        Assert.Equal((AuditSources.Cloud, FormAsk.Yes), (forms.Copy.Site, forms.Ask));
        var proxies = await ReadAsync<DesktopProxies>(apps.Cloud, Proxies(visit.Patient), token);
        Assert.Equal(AuditSources.Cloud, proxies.Copy.Site);
        using (var asked = await PostAsync(apps.Cloud, Forms(visit.Patient), token, new { appointmentId = visit.Appointment, questionnaire = Phq9 }))
        {
            Assert.Equal("Form asked for.", (await AnswerAsync<ChartAccessDone>(asked)).Message);
        }

        using (var given = await PostAsync(apps.Cloud, Proxies(visit.Patient), token, new { email = "cloud.proxy@example.com", scope = "record", days = 30 }))
        {
            Assert.Equal("Access given.", (await AnswerAsync<ChartAccessDone>(given)).Message);
        }

        var code = await AnswerAsync<EnrollmentCode>(await PostAsync(apps.Cloud, Enroll(visit.Patient), token, null));
        await apps.ShipCloudAuditAsync();

        Assert.Single(await QueryAsync(apps, "SELECT id::text FROM ehr.questionnaire_requests WHERE patient_id = @p", ("p", visit.Patient)));
        Assert.Single(await QueryAsync(apps, "SELECT id::text FROM ehr.proxy_grants WHERE patient_id = @p", ("p", visit.Patient)));
        Assert.Single(await QueryAsync(apps, "SELECT id::text FROM ehr.patient_enrollments WHERE patient_id = @p", ("p", visit.Patient)));
        Assert.Equal(1, apps.Emails.Sent.Count(m => m.To == "cloud.proxy@example.com"));
        // One read each by the cloud's copy, the forms list and the proxies list; on the clinic's server, only the reads
        // the forwarded posts make before they write, as the pages' posts do.
        Assert.Equal(2, await apps.AuditEventsAsync(AuditActions.Read, actorId: visit.Clinician.Id, patientId: visit.Patient, source: AuditSources.Cloud));
        Assert.Equal(["patients access", "patients forms"], await apps.QueryAsync(
            "SELECT table_name || ' ' || part FROM ehr.audit_events WHERE actor_id = @a AND patient_id = @p AND source = @s AND action = 'read' AND occurred_at >= @since ORDER BY 1",
            ("a", visit.Clinician.Id), ("p", visit.Patient), ("s", AuditSources.OnPrem), ("since", since)));
        Assert.Equal(1, await apps.AuditEventsAsync(AuditActions.EnrollmentIssued, actorId: visit.Clinician.Id, patientId: visit.Patient, source: AuditSources.OnPrem));
        Assert.Equal(["patients access", "patients forms"], await apps.QueryAsync(
            "SELECT table_name || ' ' || part FROM ehr.audit_events WHERE actor_id = @a AND patient_id = @p AND source = @s AND action = 'read' ORDER BY 1",
            ("a", visit.Clinician.Id), ("p", visit.Patient), ("s", AuditSources.Cloud)));

        // The code itself is in no audit row, whatever the column.
        Assert.Empty(await apps.QueryAsync(
            "SELECT id::text FROM ehr.audit_events WHERE audit_events::text ILIKE @code OR audit_events::text ILIKE @bare",
            ("code", $"%{code.Code}%"), ("bare", $"%{code.Code.Replace("-", "")}%")));
    }

    // Another appointment, for patient `other`, with the visit's clinician, booked through the page.
    async Task<Guid> BookForAsync(Visit visit, Guid other)
    {
        var day = visit.Now.UtcDateTime.Date.AddDays(3).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var before = await AppointmentTests.RowsAsync(apps, other, "id::text");
        using var booked = await AppointmentTests.BookAsync(visit.Session.Client, other, visit.Clinician.Id, day, "11:00", "Synthetic: follow-up");
        Assert.Equal(HttpStatusCode.OK, booked.StatusCode);
        return Guid.Parse((await AppointmentTests.RowsAsync(apps, other, "id::text")).Except(before).Single());
    }

    // "action table part" for each read of the patient by the account since then, sorted.
    async Task<List<string>> ReadsSinceAsync(Guid actor, Guid patient, DateTimeOffset since) => await apps.QueryAsync(
        """
        SELECT action || ' ' || table_name || ' ' || coalesce(part, 'none') FROM ehr.audit_events
        WHERE actor_id = @a AND patient_id = @p AND action = ANY(@reads) AND occurred_at >= @since ORDER BY 1
        """,
        ("a", actor), ("p", patient), ("reads", AuditActions.Reads), ("since", since));

    // "action table" for each event by the account about the patient since then that isn't a read, sorted.
    async Task<List<string>> WritesSinceAsync(Guid actor, Guid patient, DateTimeOffset since) => await apps.QueryAsync(
        """
        SELECT action || ' ' || coalesce(table_name, '-') FROM ehr.audit_events
        WHERE actor_id = @a AND patient_id = @p AND NOT action = ANY(@reads) AND occurred_at >= @since ORDER BY 1
        """,
        ("a", actor), ("p", patient), ("reads", AuditActions.Reads), ("since", since));

    static async Task AssertRefusedAsync(HttpResponseMessage response, HttpStatusCode status, string problem)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(problem, (await response.Content.ReadFromJsonAsync<Refusal>(JsonSerializerOptions.Web, Cancel))!.Problem);
    }

    static async Task<Dictionary<string, string[]>> ErrorsAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(JsonSerializerOptions.Web, Cancel)).GetProperty("errors")
            .Deserialize<Dictionary<string, string[]>>(JsonSerializerOptions.Web)!;
    }

    static async Task<T> ReadAsync<T>(WebApplicationFactory<Program> app, string path, string token)
    {
        using var response = await SendAsync(app, HttpMethod.Get, path, token, null);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        return await AnswerAsync<T>(response);
    }

    static Task<HttpResponseMessage> PostAsync(WebApplicationFactory<Program> app, string path, string token, object? body) =>
        SendAsync(app, HttpMethod.Post, path, token, body);

    static async Task<HttpResponseMessage> SendAsync(WebApplicationFactory<Program> app, HttpMethod method, string path, string token, object? body)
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
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Cancel)}");
        return (await response.Content.ReadFromJsonAsync<T>(JsonSerializerOptions.Web, Cancel))!;
    }
}
