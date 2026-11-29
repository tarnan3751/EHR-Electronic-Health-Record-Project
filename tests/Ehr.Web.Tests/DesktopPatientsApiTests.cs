using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ehr.Data.Accounts;
using Ehr.Data.Audit;
using Ehr.Domain.Authorization;
using Ehr.Domain.Patients;
using Ehr.Web.Api.Desktop;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Ehr.Web.Tests.Browser;
using static Ehr.Web.Tests.DesktopHttp;

namespace Ehr.Web.Tests;

// The desktop app's patients (Api/Desktop/DesktopPatientsApi.cs): the panel, a search and one chart, each read recorded
// as the web pages record the same read; the chart only when it is open to the clinician, refused alike when it isn't
// and for nobody; only with a clinician's desktop token; answered by the cloud app from its copy, the clinic cut off or
// not, each answer naming its copy. Emergency access, the chart under it, and adding and removing a patient are in
// DesktopEmergencyAccessApiTests. What the cloud app answers during an outage is in OffSiteOutageTests too; the 12-hour
// and revoked tokens in TC-UC8-07 and TC-UC8-09; old builds in TC-UC8-10.
[Collection(DesktopCollections.Patients)]
public class DesktopPatientsApiTests(WebApps apps)
{
    const string Panel = "/api/desktop/patients/panel";

    static string Search(string query) => "/api/desktop/patients/search?" + query;

    static string Chart(Guid patient) => $"/api/desktop/patients/{patient}/chart";

    [Fact]
    public async Task The_panel_lists_the_clinicians_patients_each_recorded_as_a_panel_read()
    {
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Panel", StaffRoles.Clinician);
        var family = Unique("Panelled");
        var mine = new[] { await apps.InsertPatientAsync("Ada", family), await apps.InsertPatientAsync("Bo", family) };
        var other = await apps.InsertPatientAsync("Cy", family);
        foreach (var patient in mine)
        {
            await apps.AssignAsync(clinician, patient);
        }

        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);

        var list = await ReadAsync<PatientList>(apps.OnPrem, Panel, token);

        Assert.Equal(mine, list.Patients.Select(p => p.Id));
        Assert.All(list.Patients, p => Assert.True(p.OnPanel));
        Assert.Equal(["Ada", "Bo"], list.Patients.Select(p => p.GivenName));
        Assert.Equal(WebApps.MrnOf(mine[0]), list.Patients[0].Mrn);
        Assert.False(list.More);
        foreach (var patient in mine)
        {
            Assert.Equal(["patients panel"], await ReadsAsync(clinician.Id, patient));
        }

        Assert.Empty(await ReadsAsync(clinician.Id, other));
    }

    [Fact]
    public async Task A_search_lists_matches_marks_the_panel_and_records_each_as_a_search_read()
    {
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Search", StaffRoles.Clinician);
        var family = Unique("Searchable");
        var mine = await apps.InsertPatientAsync("Ada", family, new DateOnly(1970, 3, 4));
        var notMine = await apps.InsertPatientAsync("Bo", family, new DateOnly(1970, 3, 4));
        var otherBirthday = await apps.InsertPatientAsync("Cy", family, new DateOnly(1971, 3, 4));
        await apps.AssignAsync(clinician, mine);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);

        var list = await ReadAsync<PatientList>(apps.OnPrem, Search($"name={family.ToLowerInvariant()}&birthdate=1970-03-04"), token);

        Assert.Equal([(mine, true), (notMine, false)], list.Patients.Select(p => (p.Id, p.OnPanel)));
        Assert.Equal(new DateOnly(1970, 3, 4), list.Patients[0].BirthDate);
        Assert.False(list.More);
        Assert.Equal(["patients search"], await ReadsAsync(clinician.Id, mine));
        Assert.Equal(["patients search"], await ReadsAsync(clinician.Id, notMine));
        Assert.Empty(await ReadsAsync(clinician.Id, otherBirthday));

        var byMrn = await ReadAsync<PatientList>(apps.OnPrem, Search($"mrn={WebApps.MrnOf(notMine)}&live=true"), token);
        Assert.Equal(notMine, Assert.Single(byMrn.Patients).Id);
    }

    // The limit comes from the live flag alone: 20 as the clinician types, 50 for a search submitted.
    [Fact]
    public async Task A_live_search_lists_at_most_20_and_a_submitted_one_50()
    {
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Crowd", StaffRoles.Clinician);
        var family = Unique("Crowdeddesk");
        for (var i = 0; i <= PatientSearchCriteria.Limit; i++)
        {
            await apps.InsertPatientAsync($"Given{i:D3}", family);
        }

        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);

        var live = await ReadAsync<PatientList>(apps.OnPrem, Search($"name={family}&live=true"), token);
        Assert.Equal(20, live.Patients.Count);
        Assert.True(live.More);
        Assert.Equal(20, await apps.AuditEventsAsync(AuditActions.Read, actorId: clinician.Id));

        var submitted = await ReadAsync<PatientList>(apps.OnPrem, Search($"name={family}&live=false"), token);
        Assert.Equal(50, submitted.Patients.Count);
        Assert.True(submitted.More);
        var unsaid = await ReadAsync<PatientList>(apps.OnPrem, Search($"name={family}"), token);
        Assert.Equal(50, unsaid.Patients.Count);
        Assert.Equal(120, await apps.AuditEventsAsync(AuditActions.Read, actorId: clinician.Id));
    }

    // The search page's rules (PatientSearchCriteria), with its words: refused before the database is asked, nothing
    // recorded.
    [Theory]
    [InlineData("", "criteria", "Enter a name, date of birth or MRN.")]
    [InlineData("name=%20&mrn=%20", "criteria", "Enter a name, date of birth or MRN.")]
    [InlineData("name=Q", "name", "Name must be at least 2 letters.")]
    [InlineData("name=TOOLONG", "name", "Name must be 100 characters or fewer.")]
    [InlineData("name=ab%09cd", "name", "Name contains an unsupported character.")]
    [InlineData("name=ab%00cd", "name", "Name contains an unsupported character.")]
    [InlineData("name=Ada&birthdate=1980-02-30", "birthdate", "Date of birth must be a full date, such as 1980-05-02.")]
    [InlineData("birthdate=02/03/1980", "birthdate", "Date of birth must be a full date, such as 1980-05-02.")]
    [InlineData("birthdate=2999-01-01", "birthdate", "Date of birth must be in the past.")]
    [InlineData("mrn=777777777777777777777", "mrn", "MRN must be 20 characters or fewer.")]
    [InlineData("mrn=12%0045", "mrn", "MRN contains an unsupported character.")]
    public async Task A_search_that_cannot_run_is_refused_and_records_nothing(string query, string field, string problem)
    {
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Mistyped", StaffRoles.Clinician);
        await apps.InsertPatientAsync("Ada", "Q" + Unique("uick"));
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);

        using var response = await SendAsync(apps.OnPrem, HttpMethod.Get, Search(query.Replace("TOOLONG", new string('a', 101), StringComparison.Ordinal)), token);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var errors = (await response.Content.ReadFromJsonAsync<JsonElement>(JsonSerializerOptions.Web, Cancel)).GetProperty("errors");
        Assert.Equal([problem], errors.GetProperty(field).EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(0, await apps.AuditEventsAsync(AuditActions.Read, actorId: clinician.Id));
    }

    // The chart as the offline copy holds it, with the newest vital signs as the web chart shows them; recorded once: a
    // read of the patient, and one of each signed note whose text is sent, both with the offline copy's part.
    [Fact]
    public async Task A_chart_on_the_panel_is_returned_and_recorded_once()
    {
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Chart", StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", "Deskchart", new DateOnly(1975, 6, 7));
        await apps.AssignAsync(clinician, patient);
        await apps.InsertAllergyAsync(patient, "Penicillin", reaction: "Hives");
        await apps.InsertMedicationAsync(patient, "lisinopril 10 MG Oral Tablet", dosage: "Once a day");
        await apps.InsertConditionAsync(patient, "Essential hypertension", onset: new DateOnly(2020, 1, 1));
        await apps.InsertVisitAsync(patient, DateTimeOffset.UtcNow.AddDays(-30), reason: "Check-up", systolic: 124, diastolic: 78, heartRate: 70);
        await apps.InsertVisitAsync(patient, DateTimeOffset.UtcNow.AddDays(-1), reason: "Follow-up", systolic: 150, diastolic: 95, heartRate: 72);
        var session = await SignInAsync(apps.OnPrem, clinician);
        var note = await NoteAddendumTests.SignedNoteAsync(session.Client, patient);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        var before = await ReadsAsync(clinician.Id, patient);

        var answer = await ReadAsync<ChartAnswer>(apps.OnPrem, Chart(patient), token);

        var chart = answer.Chart;
        Assert.Equal((patient, "Synthetic Deskchart", WebApps.MrnOf(patient), new DateOnly(1975, 6, 7)), (chart.Id, chart.Name, chart.Mrn, chart.BirthDate));
        Assert.Equal("Penicillin", Assert.Single(chart.Allergies).Display);
        Assert.Equal("lisinopril 10 MG Oral Tablet", Assert.Single(chart.Medications).Display);
        Assert.Equal("Essential hypertension", Assert.Single(chart.Conditions).Display);
        Assert.Equal(["Follow-up", "Check-up"], chart.Visits.Select(v => v.Reason));
        Assert.Equal(NoteAddendumTests.Subjective, Assert.Single(chart.Notes!).Subjective);
        Assert.Equal(0, chart.SensitiveNotKept);
        var pressure = Assert.Single(chart.LatestVitals!, v => v.Display == "Blood pressure");
        Assert.Equal(("150/95", "mmHg", "up", "124/78"), (pressure.Shown, pressure.Unit, pressure.Direction, pressure.PreviousShown));
        Assert.Equal(["High"], pressure.Flags);
        var heart = Assert.Single(chart.LatestVitals!, v => v.Code == "8867-4");
        Assert.Equal(("Heart rate", "72", "per minute"), (heart.Display, heart.Shown, heart.Unit));
        Assert.Empty(heart.Flags);
        var after = await ReadsAsync(clinician.Id, patient);
        Assert.Equal(["clinical_notes offline", "patients offline"], after.Skip(before.Count).Order(StringComparer.Ordinal));
        Assert.Equal([$"clinical_notes offline {note}"], (await ReadRowsAsync(clinician.Id, patient)).Where(r => r.StartsWith("clinical_notes offline", StringComparison.Ordinal)));
    }

    // One answer for a patient off the panel and for an ID that is nobody's, so the route can't tell who is a patient: the
    // chart's refusal, with its code, saying emergency access can be started.
    [Fact]
    public async Task A_chart_off_the_panel_and_a_chart_for_nobody_are_refused_alike_and_record_nothing()
    {
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Off Panel", StaffRoles.Clinician);
        var colleague = await apps.CreateStaffAsync("Dr. Desktop Colleague", StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", "Notyoursdesk");
        await apps.AssignAsync(colleague, patient);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);

        // Alike but for the copy that refused, whose watermark and position move with the clinic's other work.
        var answers = new List<(HttpStatusCode, Refusal)>();
        foreach (var id in new[] { patient, Guid.NewGuid() })
        {
            using var refused = await SendAsync(apps.OnPrem, HttpMethod.Get, Chart(id), token);
            var refusal = JsonSerializer.Deserialize<Refusal>(await refused.Content.ReadAsStringAsync(Cancel), JsonSerializerOptions.Web)!;
            Assert.Equal(AuditSources.OnPrem, refusal.Copy!.Site);
            answers.Add((refused.StatusCode, refusal with { Copy = null }));
        }

        Assert.Equal(HttpStatusCode.Forbidden, answers[0].Item1);
        Assert.Equal(answers[0], answers[1]);
        Assert.Equal(new Refusal(
                "Not one of your patients. Break the glass to open their chart: access is audited and lasts 4 hours. The patient can see this access in the portal.",
                RefusalCodes.NotOnPanel),
            answers[0].Item2);
        Assert.Equal(0, await apps.AuditEventsAsync(AuditActions.Read, actorId: clinician.Id));
        Assert.Equal(0, await apps.AuditEventsAsync(AuditActions.ReadSensitive, actorId: clinician.Id));
    }

    // An assignment ended takes the patient off the panel route and closes their chart, reading nothing.
    [Fact]
    public async Task An_ended_assignment_closes_the_chart_and_leaves_the_panel()
    {
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Ended", StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", "Endeddesk");
        await apps.AssignAsync(clinician, patient);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        await ReadAsync<ChartAnswer>(apps.OnPrem, Chart(patient), token);
        await apps.QueryAsync("UPDATE ehr.patient_assignments SET ended_at = now() WHERE patient_id = @p RETURNING id", ("p", patient));
        var reads = await ReadsAsync(clinician.Id, patient);

        using var refused = await SendAsync(apps.OnPrem, HttpMethod.Get, Chart(patient), token);
        var panel = await ReadAsync<PatientList>(apps.OnPrem, Panel, token);

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal(RefusalCodes.NotOnPanel, (await refused.Content.ReadFromJsonAsync<Refusal>(JsonSerializerOptions.Web, Cancel))!.Code);
        Assert.DoesNotContain(patient, panel.Patients.Select(p => p.Id));
        Assert.Equal(reads, await ReadsAsync(clinician.Id, patient));
    }

    // Off-site the chart is refused as on-site, naming the cloud's copy, and reads nothing; a chart with signed notes is
    // answered with them, its reads (the patient's and each note's) reaching the clinic's log from the cloud's queue.
    [Fact]
    public async Task Off_site_a_chart_off_the_panel_is_refused_and_one_with_notes_is_read_through_the_queue()
    {
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Cloud Notes", StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", "Cloudnotesdesk");
        var other = await apps.InsertPatientAsync("Synthetic", "Cloudotherdesk");
        await apps.AssignAsync(clinician, patient);
        var note = await NoteAddendumTests.SignedNoteAsync((await SignInAsync(apps.OnPrem, clinician)).Client, patient);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);

        using var refused = await SendAsync(apps.Cloud, HttpMethod.Get, Chart(other), token);
        var refusal = (await refused.Content.ReadFromJsonAsync<Refusal>(JsonSerializerOptions.Web, Cancel))!;
        var chart = await ReadAsync<ChartAnswer>(apps.Cloud, Chart(patient), token);
        await apps.ShipCloudAuditAsync();

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal((RefusalCodes.NotOnPanel, AuditSources.Cloud), (refusal.Code, refusal.Copy!.Site));
        Assert.Empty(await ReadsAsync(clinician.Id, other));
        Assert.Equal(NoteAddendumTests.Subjective, Assert.Single(chart.Chart.Notes!).Subjective);
        Assert.Equal([$"clinical_notes offline cloud {note}", $"patients offline cloud {patient}"], await apps.QueryAsync(
            "SELECT table_name || ' ' || part || ' ' || source || ' ' || row_id FROM ehr.audit_events WHERE actor_id = @a AND patient_id = @p AND action = 'read' AND source = 'cloud' ORDER BY 1",
            ("a", clinician.Id), ("p", patient)));
    }

    // The two shapes stay apart: the offline copy's charts have no newest vital signs, which the patients route's has.
    [Fact]
    public async Task The_offline_copy_has_no_latest_vitals()
    {
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Two Shapes", StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", "Twoshapesdesk");
        await apps.AssignAsync(clinician, patient);
        await apps.InsertVisitAsync(patient, DateTimeOffset.UtcNow.AddDays(-1), reason: "Check-up", systolic: 124, diastolic: 78, heartRate: 70);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);

        using var offline = await DesktopHttp.PostAsync(apps.OnPrem, "/api/desktop/offline-panel", token);
        var kept = Assert.Single(System.Text.Json.Nodes.JsonNode.Parse(await offline.Content.ReadAsStringAsync(Cancel))!.AsArray())!.AsObject();
        var chart = await ReadAsync<ChartAnswer>(apps.OnPrem, Chart(patient), token);

        Assert.False(kept.ContainsKey("latestVitals"));
        Assert.NotEmpty(chart.Chart.LatestVitals!);
    }

    // Left out and counted, as the offline copy leaves them out: a sensitive medication and a sensitive signed note.
    [Fact]
    public async Task The_chart_leaves_out_sensitive_items_and_counts_them()
    {
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Sensitive", StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", "Sensitivedesk");
        await apps.AssignAsync(clinician, patient);
        await apps.InsertMedicationAsync(patient, "sertraline 50 MG Oral Tablet");
        await apps.InsertMedicationAsync(patient, "lisinopril 10 MG Oral Tablet");
        await apps.QueryAsync("UPDATE ehr.medication_statements SET sensitive = true WHERE patient_id = @patient AND display LIKE 'sertraline%' RETURNING id",
            ("patient", patient));
        var session = await SignInAsync(apps.OnPrem, clinician);
        await NoteAddendumTests.SignedNoteAsync(session.Client, patient);
        await NoteAddendumTests.SignedNoteAsync(session.Client, patient, sensitive: true, subjective: "Synthetic subjective: private matter.");
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);

        using var response = await SendAsync(apps.OnPrem, HttpMethod.Get, Chart(patient), token);

        var body = await response.Content.ReadAsStringAsync(Cancel);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("sertraline", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private matter", body, StringComparison.OrdinalIgnoreCase);
        var chart = JsonSerializer.Deserialize<ChartAnswer>(body, JsonSerializerOptions.Web)!.Chart;
        Assert.Equal("lisinopril 10 MG Oral Tablet", Assert.Single(chart.Medications).Display);
        Assert.Single(chart.Notes!);
        Assert.Equal(2, chart.SensitiveNotKept);
        Assert.Equal(0, await apps.AuditEventsAsync(AuditActions.ReadSensitive, actorId: clinician.Id, patientId: patient));
    }

    // A clinician's desktop token, and nothing else. Each refusal is a 401 with no redirect, the desktop's answer for a
    // token refused.
    [Fact]
    public async Task Every_patient_route_takes_a_clinicians_desktop_token_and_nothing_else()
    {
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Door", StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", "Doordesk");
        await apps.AssignAsync(clinician, patient);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        var staff = await SignInAsync(apps.OnPrem, clinician);
        var (portal, _) = await PortalResultsTests.SignInPatientAsync(apps, apps.OnPrem, patient);

        foreach (var path in new[] { Panel, Search("name=Doordesk"), Chart(patient) })
        {
            using (var accepted = await SendAsync(apps.OnPrem, HttpMethod.Get, path, token))
            {
                Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
                Assert.True(accepted.Headers.CacheControl?.NoStore, $"{path} is not no-store.");
            }

            foreach (var (refused, what) in new[]
            {
                (await CreateClient(apps.OnPrem).GetAsync(path, Cancel), "no token"),
                (await SendAsync(apps.OnPrem, HttpMethod.Get, path, "not-a-token"), "a bad token"),
                (await Client(apps.OnPrem, staff.Jar, followRedirects: false).GetAsync(path, Cancel), "a staff cookie"),
                (await portal.GetAsync(path, Cancel), "a portal cookie"),
            })
            {
                using (refused)
                {
                    Assert.True(refused.StatusCode == HttpStatusCode.Unauthorized, $"{path} with {what}: {(int)refused.StatusCode}.");
                    Assert.Null(refused.Headers.Location);
                }
            }
        }
    }

    // An administrator may sign in to the desktop app, for quick text, but the patients are a clinician's
    // (DesktopClinician): 403 on each route, nothing read and nothing recorded.
    [Fact]
    public async Task An_administrators_desktop_token_is_refused_at_every_patient_route_and_reads_nothing()
    {
        var admin = await apps.CreateStaffAsync("Desktop Patients Admin", StaffRoles.Admin);
        var patient = await apps.InsertPatientAsync("Synthetic", "Admindesk");
        var token = await apps.DesktopSignInAsync(apps.OnPrem, admin);

        foreach (var app in new[] { apps.OnPrem, apps.Cloud })
        {
            foreach (var path in new[] { Panel, Search("name=Admindesk"), Search($"mrn={WebApps.MrnOf(patient)}"), Chart(patient) })
            {
                using var refused = await SendAsync(app, HttpMethod.Get, path, token);
                Assert.True(refused.StatusCode == HttpStatusCode.Forbidden, $"{path}: {(int)refused.StatusCode}.");
                Assert.DoesNotContain("Admindesk", await refused.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
            }
        }

        await apps.ShipCloudAuditAsync();
        foreach (var action in AuditActions.Reads)
        {
            Assert.Equal(0, await apps.AuditEventsAsync(action, actorId: admin.Id));
        }
    }

    // Every route an administrator's token can't pass (DesktopClinician), as the app maps them, refuses it with the data
    // group's 403 before anything runs: the orders, notes, lists, schedule, inbox, offline copy, drafts and dictation
    // alike. Anonymous, it is a 401; a clinician's answer is never cached.
    [Fact]
    public async Task An_administrators_token_is_refused_at_every_clinician_route()
    {
        var admin = await apps.CreateStaffAsync("Desktop Routes Admin", StaffRoles.Admin);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, admin);
        var patient = await apps.InsertPatientAsync("Synthetic", "Adminroutes");
        var routes = apps.OnPrem.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(route => route.Metadata.GetOrderedMetadata<IAuthorizeData>().Any(data => data.Policy == EhrPolicies.DesktopClinician))
            .SelectMany(route => route.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Select(method => (Method: method, Route: route.RoutePattern.RawText!.TrimEnd('/'))))
            .ToList();
        // Among them, those each area's own test once walked.
        string[] known = ["/api/desktop/offline-panel", Panel, "/api/desktop/patients/{id:guid}/lists", "/api/desktop/patients/codes",
                "/api/desktop/patients/{id:guid}/vitals", "/api/desktop/patients/{id:guid}/notes", "/api/desktop/patients/{id:guid}/orders",
                "/api/desktop/patients/{id:guid}/orders/catalog", "/api/desktop/schedule", "/api/desktop/patients/{patientId:guid}/appointments/new",
                "/api/desktop/patients/{patientId:guid}/appointments/{id:guid}", "/api/desktop/inbox"];
        Assert.Empty(known.Except(routes.Select(route => route.Route)));

        foreach (var (method, route) in routes)
        {
            // Each parameter a value it takes: the patient's ID for theirs, another ID for any other, a list's name.
            var path = System.Text.RegularExpressions.Regex.Replace(route, @"\{(\w+)[^}]*\}", parameter => parameter.Groups[1].Value switch
            {
                "id" or "patientId" => patient.ToString(),
                "list" => "allergies",
                _ => Guid.NewGuid().ToString(),
            });
            using var refused = await SendAsync(apps.OnPrem, new HttpMethod(method), path, token, method == HttpMethods.Post ? new { } : null);
            Assert.True(refused.StatusCode == HttpStatusCode.Forbidden, $"{method} {path}: {(int)refused.StatusCode}");
        }

        using var anonymous = await CreateClient(apps.OnPrem).GetAsync("/api/desktop/schedule", Cancel);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var answered = await SendAsync(apps.OnPrem, HttpMethod.Get, $"/api/desktop/patients/{Guid.NewGuid()}/notes", await apps.DesktopTokenAsync());
        Assert.Equal("no-store", answered.Headers.CacheControl?.ToString());
    }

    // Read-only: any other method is refused.
    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task Another_method_on_a_patient_route_is_405(string method)
    {
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Method", StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", "Methoddesk");
        await apps.AssignAsync(clinician, patient);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);

        foreach (var path in new[] { Panel, Search("name=Methoddesk"), Chart(patient) })
        {
            using var refused = await SendAsync(apps.OnPrem, new HttpMethod(method), path, token);
            Assert.True(refused.StatusCode == HttpStatusCode.MethodNotAllowed, $"{method} {path}: {(int)refused.StatusCode}.");
        }

        Assert.Equal(0, await apps.AuditEventsAsync(AuditActions.Read, actorId: clinician.Id));
    }

    // Off-site the cloud app answers from its copy, naming it, and its reads reach the clinic's log from the cloud.
    [Fact]
    public async Task The_cloud_app_answers_from_its_copy_and_its_reads_reach_the_clinics_log()
    {
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Away", StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", Unique("Clouddesk"));
        await apps.AssignAsync(clinician, patient);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        var family = (await apps.QueryAsync("SELECT family_name FROM ehr.patients WHERE id = @id", ("id", patient))).Single();
        var forwarded = apps.Forwarded.Count;

        var panel = await ReadAsync<PatientList>(apps.Cloud, Panel, token);
        var search = await ReadAsync<PatientList>(apps.Cloud, Search($"name={family}"), token);
        var chart = await ReadAsync<ChartAnswer>(apps.Cloud, Chart(patient), token);
        await apps.ShipCloudAuditAsync();

        Assert.DoesNotContain(apps.Forwarded.Skip(forwarded), request => request.Contains("/api/desktop/patients", StringComparison.Ordinal));
        Assert.Equal(patient, Assert.Single(panel.Patients).Id);
        Assert.Equal(patient, Assert.Single(search.Patients).Id);
        Assert.Equal(patient, chart.Chart.Id);
        foreach (var copy in new[] { panel.Copy, search.Copy, chart.Copy })
        {
            Assert.Equal(AuditSources.Cloud, copy.Site);
            Assert.True(ulong.Parse(copy.Watermark, NumberStyles.None, CultureInfo.InvariantCulture) > 0);
        }

        Assert.Equal(["patients offline cloud", "patients panel cloud", "patients search cloud"],
            await apps.QueryAsync(
                "SELECT DISTINCT table_name || ' ' || part || ' ' || source FROM ehr.audit_events WHERE actor_id = @actor AND patient_id = @patient ORDER BY 1",
                ("actor", clinician.Id), ("patient", patient)));
    }

    // Each answer names the copy that answered and its snapshot's watermark, which doesn't go back.
    [Fact]
    public async Task Each_answer_names_the_site_and_a_watermark()
    {
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Watermark", StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", "Watermarkdesk");
        await apps.AssignAsync(clinician, patient);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);

        var first = await ReadAsync<PatientList>(apps.OnPrem, Panel, token);
        var search = await ReadAsync<PatientList>(apps.OnPrem, Search("name=Watermarkdesk"), token);
        var chart = await ReadAsync<ChartAnswer>(apps.OnPrem, Chart(patient), token);

        var watermarks = new[] { first.Copy, search.Copy, chart.Copy }.Select(copy =>
        {
            Assert.Equal(AuditSources.OnPrem, copy.Site);
            return ulong.Parse(copy.Watermark, NumberStyles.None, CultureInfo.InvariantCulture);
        }).ToList();
        Assert.True(watermarks[0] > 0);
        Assert.Equal(watermarks.Order(), watermarks);
    }

    static string Unique(string stem) => stem + Guid.NewGuid().ToString("N")[..8];

    // "table part" for each read of the patient by the account, as the audit log holds them, oldest first.
    Task<List<string>> ReadsAsync(Guid actor, Guid patient) =>
        apps.AuditAsync("table_name || ' ' || coalesce(part, 'none')", patient, actor, kind: Audited.Reads, order: "occurred_at, id");

    // The same with the row read.
    Task<List<string>> ReadRowsAsync(Guid actor, Guid patient) =>
        apps.AuditAsync("table_name || ' ' || coalesce(part, 'none') || ' ' || row_id", patient, actor, kind: Audited.Reads, order: null);
}
