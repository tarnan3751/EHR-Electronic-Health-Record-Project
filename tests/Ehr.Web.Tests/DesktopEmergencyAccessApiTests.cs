using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ehr.Data.Accounts;
using Ehr.Data.Audit;
using Ehr.Data.Patients;
using Ehr.Domain.Patients;
using Ehr.Web.Api.Desktop;
using Ehr.Web.CloudAudit;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Ehr.Web.Tests.Browser;

namespace Ehr.Web.Tests;

// What the desktop's patients API offers for a chart off the clinician's panel and for the panel itself
// (Api/Desktop/DesktopPatientsApi.cs): starting emergency access with a reason, the chart under it, shown and never
// kept, and "Add to my patients" and "Remove from my patients", each by the web's rules (BreakGlass, ChartAccess), with
// its words and its audit rows; and the chart's new optional fields. The panel, search and panel chart themselves are in
// DesktopPatientsApiTests.
public class DesktopEmergencyAccessApiTests(WebApps apps) : IClassFixture<WebApps>
{
    const string Reason = EmergencyAccessFlows.Reason;

    static string Chart(Guid patient) => $"/api/desktop/patients/{patient}/chart";

    static string Start(Guid patient) => $"/api/desktop/patients/{patient}/emergency-access";

    static string Assign(Guid patient) => $"/api/desktop/patients/{patient}/assign";

    static string Unassign(Guid patient) => $"/api/desktop/patients/{patient}/unassign";

    static readonly string NotYours =
        "Not one of your patients. Break the glass to open their chart: access is audited and lasts 4 hours. The patient can see this access in the portal.";

    // One access started on the web's Reason page and one through the API leave the same audit rows, by the same
    // clinician, and the same item in each administrator's inbox; the API answers until when it lasts.
    [Fact]
    public async Task Starting_emergency_access_records_what_the_reason_page_records()
    {
        await apps.CreateStaffAsync("Desktop Reviewer", StaffRoles.Admin);
        var web = await EmergencyAccessFlows.GrantAsync(apps, "Dr. Desktop Glass");
        var patient = await apps.InsertPatientAsync("Synthetic", "Deskglass");
        var token = await apps.DesktopSignInAsync(apps.OnPrem, web.Clinician);
        var before = DateTimeOffset.UtcNow;

        var started = await AnswerAsync<EmergencyAccessStarted>(await PostAsync(apps.OnPrem, Start(patient), token, new { reason = Reason }));

        Assert.InRange(started.Until, before + BreakGlass.Duration, DateTimeOffset.UtcNow + BreakGlass.Duration);
        Assert.Equal("UTC", started.ClinicTimeZone);
        var access = Guid.Parse((await apps.QueryAsync(
            "SELECT id::text FROM ehr.break_glass_accesses WHERE patient_id = @p AND clinician_id = @c", ("p", patient), ("c", web.Clinician.Id))).Single());
        var webItems = await EmergencyAccessFlows.ItemsAsync(apps, web.Id);
        Assert.True(webItems.Count >= 2);
        // The access with its reason, the trigger's record of its row, and the trigger's of each administrator's item.
        Assert.Equal(await WritesAsync(web.Clinician.Id, web.Patient), await WritesAsync(web.Clinician.Id, patient));
        Assert.Equal(["break_glass break_glass_accesses", "insert break_glass_accesses", .. Enumerable.Repeat("insert inbox_items", webItems.Count)],
            await WritesAsync(web.Clinician.Id, patient));
        Assert.Equal([Reason], await apps.ReasonsAsync(AuditActions.BreakGlass, web.Clinician.Id, patient));
        Assert.Equal(webItems, await EmergencyAccessFlows.ItemsAsync(apps, access));
        Assert.Equal(await ItemShapesAsync(web.Id), await ItemShapesAsync(access));
        // No read: starting it reads nothing of the chart.
        Assert.Empty(await ReadsAsync(web.Clinician.Id, patient));
    }

    // The Reason page's rules, with its words, the reason trimmed first; nothing recorded.
    [Theory]
    [InlineData(null, "Reason is required.")]
    [InlineData("", "Reason is required.")]
    [InlineData("    ", "Reason is required.")]
    [InlineData("ER", "Reason must be 10 to 500 characters.")]
    [InlineData("     ER     ", "Reason must be 10 to 500 characters.")]
    [InlineData("TOOLONG", "Reason must be 10 to 500 characters.")]
    public async Task A_reason_the_page_refuses_is_refused_with_its_words_and_nothing_is_recorded(string? reason, string problem)
    {
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Brief", StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", "Briefdesk");
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);

        using var response = await PostAsync(apps.OnPrem, Start(patient), token,
            new { reason = reason == "TOOLONG" ? new string('a', BreakGlass.MaximumReasonLength + 1) : reason });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var errors = (await response.Content.ReadFromJsonAsync<JsonElement>(JsonSerializerOptions.Web, Cancel)).GetProperty("errors");
        Assert.Equal([problem], errors.GetProperty("reason").EnumerateArray().Select(e => e.GetString()));
        Assert.Empty(await WritesAsync(clinician.Id, patient));
        Assert.Empty(await apps.QueryAsync("SELECT id::text FROM ehr.break_glass_accesses WHERE patient_id = @p", ("p", patient)));
    }

    // As the page's post: an ID that is no patient's is not found, and nothing is recorded.
    [Fact]
    public async Task Emergency_access_to_nobody_is_not_found_and_records_nothing()
    {
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Nobody", StaffRoles.Clinician);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);

        using var response = await PostAsync(apps.OnPrem, Start(Guid.NewGuid()), token, new { reason = Reason });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(0, await apps.AuditEventsAsync(AuditActions.BreakGlass, actorId: clinician.Id));
        Assert.Equal(0, await apps.AuditEventsAsync(AuditActions.Insert, actorId: clinician.Id));
    }

    // The page's post doesn't ask whether the patient is on the panel, and records the access all the same; nor does
    // the API. The chart stays a panel chart.
    [Fact]
    public async Task Emergency_access_to_a_patient_on_the_panel_is_recorded_as_the_page_records_it()
    {
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Already", StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", "Alreadydesk");
        await apps.AssignAsync(clinician, patient);
        var session = await SignInAsync(apps.OnPrem, clinician);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);

        using (var page = await PostFormAsync(session.Client, $"/patients/{patient}/reason", $"/patients/{patient}/reason", ("Reason", Reason)))
        {
            Assert.Equal($"/patients/{patient}", PathOf(page));
        }

        await AnswerAsync<EmergencyAccessStarted>(await PostAsync(apps.OnPrem, Start(patient), token, new { reason = Reason }));

        Assert.Equal(2, await apps.AuditEventsAsync(AuditActions.BreakGlass, actorId: clinician.Id, patientId: patient));
        var chart = await DesktopPatientsApiTests.ReadAsync<ChartAnswer>(apps.OnPrem, Chart(patient), token);
        Assert.Null(chart.EmergencyAccess);
    }

    // The chart under emergency access: returned, marked with the access's end, and its reads recorded as the web chart
    // records them under one, which the portal's "Who viewed my record" marks as emergency access; refused again, alike,
    // once the access has ended.
    [Fact]
    public async Task A_chart_under_emergency_access_is_shown_marked_and_recorded_as_the_web_records_it()
    {
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Covering", StaffRoles.Clinician);
        var owner = await apps.CreateStaffAsync("Dr. Desktop Owner", StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", "Coveringdesk");
        await apps.AssignAsync(owner, patient);
        await apps.InsertConditionAsync(patient, "Allergic rhinitis due to pollen", code: "J30.2");
        await NoteAddendumTests.SignedNoteAsync((await SignInAsync(apps.OnPrem, owner)).Client, patient);
        var session = await SignInAsync(apps.OnPrem, clinician);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        var started = await AnswerAsync<EmergencyAccessStarted>(await PostAsync(apps.OnPrem, Start(patient), token, new { reason = Reason }));

        var since = DateTimeOffset.UtcNow;
        using var response = await DesktopPatientsApiTests.SendAsync(apps.OnPrem, HttpMethod.Get, Chart(patient), token);
        var body = await response.Content.ReadAsStringAsync(Cancel);
        var desktopReads = await ReadsSinceAsync(clinician.Id, patient, since);
        since = DateTimeOffset.UtcNow;
        Assert.Equal(HttpStatusCode.OK, (await session.Client.GetAsync($"/patients/{patient}", Cancel)).StatusCode);
        var webReads = await ReadsSinceAsync(clinician.Id, patient, since);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var answer = JsonSerializer.Deserialize<ChartAnswer>(body, JsonSerializerOptions.Web)!;
        Assert.Equal(patient, answer.Chart.Id);
        Assert.Single(answer.Chart.Notes!);
        Assert.InRange(answer.EmergencyAccess!.Until, started.Until.AddMilliseconds(-1), started.Until.AddMilliseconds(1));
        Assert.Equal(["clinical_notes chart", "patients chart"], desktopReads);
        Assert.Equal(webReads, desktopReads);
        Assert.Equal(["chart"], await apps.QueryAsync(
            "SELECT DISTINCT part FROM ehr.audit_events WHERE actor_id = @a AND patient_id = @p AND action = 'read'",
            ("a", clinician.Id), ("p", patient)));

        // Ended, by the database's clock as four hours would have it: the chart's refusal, and nothing more read.
        var access = Guid.Parse((await apps.QueryAsync("SELECT id::text FROM ehr.break_glass_accesses WHERE patient_id = @p", ("p", patient))).Single());
        await EmergencyAccessFlows.EndAsync(apps, access);
        var reads = await apps.AuditEventsAsync(AuditActions.Read, actorId: clinician.Id, patientId: patient);
        using var ended = await DesktopPatientsApiTests.SendAsync(apps.OnPrem, HttpMethod.Get, Chart(patient), token);
        await AssertNotYoursAsync(ended, NotYours);
        Assert.Equal(reads, await apps.AuditEventsAsync(AuditActions.Read, actorId: clinician.Id, patientId: patient));
    }

    // An emergency access is its clinician's: another clinician's opens nothing for this one, and reads nothing.
    [Fact]
    public async Task Another_clinicians_emergency_access_opens_nothing()
    {
        var access = await EmergencyAccessFlows.GrantAsync(apps, "Dr. Desktop Theirs");
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Not Theirs", StaffRoles.Clinician);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);

        foreach (var path in new[] { Chart(access.Patient), Assign(access.Patient), Unassign(access.Patient) })
        {
            using var refused = await SendAsync(apps.OnPrem, path.EndsWith("/chart", StringComparison.Ordinal) ? HttpMethod.Get : HttpMethod.Post, path, token, null);
            await AssertNotYoursAsync(refused, NotYours);
        }

        Assert.Empty(await ReadsAsync(clinician.Id, access.Patient));
        Assert.Empty(await WritesAsync(clinician.Id, access.Patient));
    }

    // The offline copy holds the panel alone: a patient open only under emergency access never enters it, until they
    // are added to the panel.
    [Fact]
    public async Task The_offline_copy_never_holds_a_patient_only_under_emergency_access()
    {
        var access = await EmergencyAccessFlows.GrantAsync(apps, "Dr. Desktop Offline Glass");
        var token = await apps.DesktopSignInAsync(apps.OnPrem, access.Clinician);
        await DesktopPatientsApiTests.ReadAsync<ChartAnswer>(apps.OnPrem, Chart(access.Patient), token);

        Assert.DoesNotContain(access.Patient, await OfflinePanelAsync(token));

        await AnswerAsync<PanelChange>(await PostAsync(apps.OnPrem, Assign(access.Patient), token, null));
        Assert.Contains(access.Patient, await OfflinePanelAsync(token));
    }

    // "Add to my patients" and "Remove from my patients" as the chart's buttons: only for a chart open to the clinician,
    // the same audit rows as the page's, and their effect on the panel and the chart. An emergency access in force
    // stays as it is when the patient is added: the chart is a panel chart, kept, while they are on the panel, and opens
    // under the access again when they are taken off it, until it ends.
    [Fact]
    public async Task Adding_and_removing_a_patient_follows_the_charts_rules_and_records_what_the_page_records()
    {
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Assign", StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", "Assigndesk");
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);

        // Off the panel with no emergency access: refused, as the chart sends the clinician to the Reason page.
        foreach (var path in new[] { Assign(patient), Unassign(patient), Assign(Guid.NewGuid()) })
        {
            using var refused = await PostAsync(apps.OnPrem, path, token, null);
            await AssertNotYoursAsync(refused, NotYours);
        }

        Assert.Empty(await WritesAsync(clinician.Id, patient));

        var started = await AnswerAsync<EmergencyAccessStarted>(await PostAsync(apps.OnPrem, Start(patient), token, new { reason = Reason }));
        var added = await AnswerAsync<PanelChange>(await PostAsync(apps.OnPrem, Assign(patient), token, null));
        Assert.Equal(new PanelChange(true), added);
        // Again: nothing changes, as on the page.
        Assert.Equal(new PanelChange(true), await AnswerAsync<PanelChange>(await PostAsync(apps.OnPrem, Assign(patient), token, null)));
        Assert.Equal(1, await apps.AuditEventsAsync(AuditActions.Insert, actorId: clinician.Id, patientId: patient, table: "patient_assignments"));
        Assert.Contains(patient, (await DesktopPatientsApiTests.ReadAsync<PatientList>(apps.OnPrem, "/api/desktop/patients/panel", token)).Patients.Select(p => p.Id));
        var since = DateTimeOffset.UtcNow;
        var panelChart = await DesktopPatientsApiTests.ReadAsync<ChartAnswer>(apps.OnPrem, Chart(patient), token);
        Assert.Null(panelChart.EmergencyAccess);
        Assert.Equal(["patients offline"], await ReadsSinceAsync(clinician.Id, patient, since));
        // The access is still recorded, and still in force.
        Assert.Single(await apps.QueryAsync("SELECT id::text FROM ehr.break_glass_accesses WHERE patient_id = @p AND expires_at > now()", ("p", patient)));

        var removed = await AnswerAsync<PanelChange>(await PostAsync(apps.OnPrem, Unassign(patient), token, null));
        Assert.False(removed.OnPanel);
        Assert.InRange(removed.EmergencyAccess!.Until, started.Until.AddMilliseconds(-1), started.Until.AddMilliseconds(1));
        Assert.Equal(1, await apps.AuditEventsAsync(AuditActions.Update, actorId: clinician.Id, patientId: patient, table: "patient_assignments"));
        Assert.DoesNotContain(patient, (await DesktopPatientsApiTests.ReadAsync<PatientList>(apps.OnPrem, "/api/desktop/patients/panel", token)).Patients.Select(p => p.Id));
        Assert.NotNull((await DesktopPatientsApiTests.ReadAsync<ChartAnswer>(apps.OnPrem, Chart(patient), token)).EmergencyAccess);

        // The same rows as the page's buttons leave, besides the reads the page's chart makes as it loads.
        var web = await EmergencyAccessFlows.GrantAsync(apps, "Dr. Web Assign");
        foreach (var handler in new[] { "Assign", "Unassign" })
        {
            using var posted = await PostFormAsync(web.Session.Client, $"/patients/{web.Patient}?handler={handler}", $"/patients/{web.Patient}");
            Assert.Equal($"/patients/{web.Patient}", PathOf(posted));
        }

        Assert.Equal(await WritesAsync(web.Clinician.Id, web.Patient), await WritesAsync(clinician.Id, patient));

        // Once the access has ended, off the panel: refused again, and nothing changes.
        var access = Guid.Parse((await apps.QueryAsync("SELECT id::text FROM ehr.break_glass_accesses WHERE patient_id = @p", ("p", patient))).Single());
        await EmergencyAccessFlows.EndAsync(apps, access);
        foreach (var path in new[] { Assign(patient), Unassign(patient) })
        {
            using var refused = await PostAsync(apps.OnPrem, path, token, null);
            await AssertNotYoursAsync(refused, NotYours);
        }

        Assert.Equal(1, await apps.AuditEventsAsync(AuditActions.Insert, actorId: clinician.Id, patientId: patient, table: "patient_assignments"));
    }

    // A clinician's desktop token only: an administrator's is refused at each new route with a 403, and records nothing;
    // no token, a staff cookie and a portal cookie get a 401, never a redirect.
    [Fact]
    public async Task The_new_routes_take_a_clinicians_desktop_token_and_nothing_else()
    {
        var admin = await apps.CreateStaffAsync("Desktop Glass Admin", StaffRoles.Admin);
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Glass Door", StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", "Glassdoordesk");
        var adminToken = await apps.DesktopSignInAsync(apps.OnPrem, admin);
        var staff = await SignInAsync(apps.OnPrem, clinician);
        var (portal, _) = await PortalResultsTests.SignInPatientAsync(apps, apps.OnPrem, patient);
        var paths = new[] { Start(patient), Assign(patient), Unassign(patient) };

        foreach (var app in new[] { apps.OnPrem, apps.Cloud })
        {
            foreach (var path in paths)
            {
                using var refused = await PostAsync(app, path, adminToken, new { reason = Reason });
                Assert.True(refused.StatusCode == HttpStatusCode.Forbidden, $"{path}: {(int)refused.StatusCode}.");
            }
        }

        using (var chart = await DesktopPatientsApiTests.SendAsync(apps.OnPrem, HttpMethod.Get, Chart(patient), adminToken))
        {
            Assert.Equal(HttpStatusCode.Forbidden, chart.StatusCode);
        }

        foreach (var path in paths)
        {
            foreach (var (refused, what) in new[]
            {
                (await CreateClient(apps.OnPrem).PostAsJsonAsync(path, new { reason = Reason }, Cancel), "no token"),
                (await Client(apps.OnPrem, staff.Jar, followRedirects: false).PostAsJsonAsync(path, new { reason = Reason }, Cancel), "a staff cookie"),
                (await portal.PostAsJsonAsync(path, new { reason = Reason }, Cancel), "a portal cookie"),
            })
            {
                using (refused)
                {
                    Assert.True(refused.StatusCode == HttpStatusCode.Unauthorized, $"{path} with {what}: {(int)refused.StatusCode}.");
                    Assert.Null(refused.Headers.Location);
                }
            }
        }

        await apps.ShipCloudAuditAsync();
        Assert.Empty(await WritesAsync(admin.Id, patient));
        Assert.Empty(await WritesAsync(clinician.Id, patient));
        Assert.Empty(await apps.QueryAsync("SELECT id::text FROM ehr.break_glass_accesses WHERE patient_id = @p", ("p", patient)));
        foreach (var action in AuditActions.Reads)
        {
            Assert.Equal(0, await apps.AuditEventsAsync(action, actorId: admin.Id));
        }
    }

    // The chart's refusal carries its code, whichever route gives it; every other refusal is as it was.
    [Fact]
    public async Task The_charts_refusal_carries_its_code_and_other_refusals_are_unchanged()
    {
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Code", StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", "Codedesk");
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);

        using var refused = await DesktopPatientsApiTests.SendAsync(apps.OnPrem, HttpMethod.Get, Chart(patient), token);
        Assert.Equal(
            $$"""{"problem":{{JsonSerializer.Serialize(NotYours)}},"code":"not-on-panel"}""",
            await refused.Content.ReadAsStringAsync(Cancel));

        using var wrong = await apps.DesktopSignInResponseAsync(apps.OnPrem, clinician, "000000");
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal("""{"problem":"Wrong email, password or code."}""", await wrong.Content.ReadAsStringAsync(Cancel));
    }

    // Off-site: the writes are forwarded to the clinic's server and the chart is then read from the cloud's copy, its
    // reads reaching the clinic's log. With the clinic cut off, a write is refused as the desktop administration's are,
    // nothing saved; a chart under an access already in force is shown, as the web chart shows it then; and the refusal
    // says what the Reason page says then.
    [Fact]
    public async Task Off_site_the_writes_are_forwarded_and_with_the_clinic_cut_off_refused()
    {
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Off-site Glass", StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", "Offsiteglassdesk");
        var other = await apps.InsertPatientAsync("Synthetic", "Offsiteotherdesk");
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        var forwarded = apps.Forwarded.Count;

        var started = await AnswerAsync<EmergencyAccessStarted>(await PostAsync(apps.Cloud, Start(patient), token, new { reason = Reason }));
        var chart = await DesktopPatientsApiTests.ReadAsync<ChartAnswer>(apps.Cloud, Chart(patient), token);
        await apps.ShipCloudAuditAsync();

        Assert.Contains($"POST {Start(patient)}", apps.Forwarded.Skip(forwarded));
        Assert.Equal(AuditSources.Cloud, chart.Copy.Site);
        Assert.NotNull(chart.EmergencyAccess);
        Assert.Equal(["patients chart cloud"], await apps.QueryAsync(
            "SELECT table_name || ' ' || part || ' ' || source FROM ehr.audit_events WHERE actor_id = @a AND patient_id = @p AND action = 'read'",
            ("a", clinician.Id), ("p", patient)));
        Assert.Equal(1, await apps.AuditEventsAsync(AuditActions.BreakGlass, actorId: clinician.Id, patientId: patient, source: AuditSources.OnPrem));

        // The clinic cut off: the cloud app finds out within a couple of seconds; this is that check, now.
        Assert.False(await apps.CloudCutOff.Services.GetRequiredService<CloudAuditShipper>().ShipAsync(Cancel));
        foreach (var (path, body) in new (string, object?)[] { (Start(other), new { reason = Reason }), (Assign(patient), null), (Unassign(patient), null) })
        {
            using var refused = await PostAsync(apps.CloudCutOff, path, token, body);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            Assert.Equal("""{"problem":"Not saved. The clinic's server can't be reached."}""", await refused.Content.ReadAsStringAsync(Cancel));
        }

        var shown = await DesktopPatientsApiTests.ReadAsync<ChartAnswer>(apps.CloudCutOff, Chart(patient), token);
        Assert.InRange(shown.EmergencyAccess!.Until, started.Until.AddMilliseconds(-1), started.Until.AddMilliseconds(1));
        using var notNow = await DesktopPatientsApiTests.SendAsync(apps.CloudCutOff, HttpMethod.Get, Chart(other), token);
        await AssertNotYoursAsync(notNow, "Not one of your patients. Breaking the glass needs the clinic's server.");
        Assert.Empty(await apps.QueryAsync("SELECT id::text FROM ehr.break_glass_accesses WHERE patient_id = @p", ("p", other)));
        Assert.Equal(0, await apps.AuditEventsAsync(AuditActions.Insert, actorId: clinician.Id, patientId: patient, table: "patient_assignments"));

        // Reachable again: "Add to my patients" is forwarded, and the cloud's copy then has the patient on the panel.
        await AnswerAsync<PanelChange>(await PostAsync(apps.Cloud, Assign(patient), token, null));
        Assert.Contains($"POST {Assign(patient)}", apps.Forwarded.Skip(forwarded));
        Assert.Null((await DesktopPatientsApiTests.ReadAsync<ChartAnswer>(apps.Cloud, Chart(patient), token)).EmergencyAccess);
    }

    // The new optional fields: a diagnosis's code, "No known allergies" with when and by whom, the names apart, and the
    // clinic's time zone on the lists; each absent when there is nothing to say, so a plain panel chart's answer is as it
    // was but for the names.
    [Fact]
    public async Task The_new_fields_appear_when_there_is_something_to_say_and_are_absent_otherwise()
    {
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Fields", StaffRoles.Clinician);
        var recorded = await apps.InsertPatientAsync("Ada", "Fieldsdesk");
        var seeded = await apps.InsertPatientAsync("Bo", "Fieldsdesk");
        var plain = await apps.InsertPatientAsync("Cy", "Fieldsdesk");
        foreach (var patient in new[] { recorded, seeded, plain })
        {
            await apps.AssignAsync(clinician, patient);
        }

        await apps.InsertConditionAsync(recorded, "Allergic rhinitis due to pollen", code: "J30.2");
        await apps.InsertAllergyAsync(seeded, "No known allergies", code: AllergyIntolerance.NoKnownAllergy);
        await apps.InsertAllergyAsync(plain, "Penicillin");
        await apps.InsertConditionAsync(plain, "Essential hypertension");
        var session = await SignInAsync(apps.OnPrem, clinician);
        using (var none = await PostFormAsync(session.Client, $"/patients/{recorded}?handler=NoKnownAllergies", $"/patients/{recorded}"))
        {
            Assert.Contains("No known allergies", await ReadAsync(none));
        }

        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);

        var first = (await DesktopPatientsApiTests.ReadAsync<ChartAnswer>(apps.OnPrem, Chart(recorded), token)).Chart;
        Assert.Equal(("Fieldsdesk", "Ada", "Ada Fieldsdesk"), (first.FamilyName, first.GivenName, first.Name));
        Assert.Equal("J30.2", Assert.Single(first.Conditions).Code);
        Assert.Equal("none-known", first.AllergyStatus);
        Assert.Equal("Dr. Desktop Fields", first.NoKnownAllergiesRecordedBy);
        Assert.InRange(first.NoKnownAllergiesRecordedAt!.Value, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(1));

        var second = (await DesktopPatientsApiTests.ReadAsync<ChartAnswer>(apps.OnPrem, Chart(seeded), token)).Chart;
        Assert.Equal(new DateTimeOffset(2025, 3, 4, 10, 0, 0, TimeSpan.Zero), second.NoKnownAllergiesRecordedAt);
        Assert.Null(second.NoKnownAllergiesRecordedBy);

        // The plain chart, as JSON: the fields it always had, the names, and nothing else new.
        using var response = await DesktopPatientsApiTests.SendAsync(apps.OnPrem, HttpMethod.Get, Chart(plain), token);
        var answer = JsonNode.Parse(await response.Content.ReadAsStringAsync(Cancel))!.AsObject();
        Assert.Equal(["chart", "copy"], answer.Select(p => p.Key));
        var chart = answer["chart"]!.AsObject();
        Assert.Equal(
            ["id", "name", "mrn", "birthDate", "gender", "allergies", "medications", "conditions", "visits", "sensitiveNotKept", "allergyStatus", "notes",
                "clinicTimeZone", "latestVitals", "familyName", "givenName"],
            chart.Select(p => p.Key));
        Assert.Equal(["display", "onsetDate"], chart["conditions"]![0]!.AsObject().Select(p => p.Key));

        // The lists name the clinic's time zone.
        var panel = await DesktopPatientsApiTests.ReadAsync<PatientList>(apps.OnPrem, "/api/desktop/patients/panel", token);
        var search = await DesktopPatientsApiTests.ReadAsync<PatientList>(apps.OnPrem, "/api/desktop/patients/search?name=Fieldsdesk", token);
        Assert.Equal(("UTC", "UTC"), (panel.ClinicTimeZone, search.ClinicTimeZone));
    }

    async Task AssertNotYoursAsync(HttpResponseMessage response, string problem)
    {
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var refusal = (await response.Content.ReadFromJsonAsync<Refusal>(JsonSerializerOptions.Web, Cancel))!;
        Assert.Equal((problem, RefusalCodes.NotOnPanel), (refusal.Problem, refusal.Code));
    }

    async Task<List<Guid>> OfflinePanelAsync(string token)
    {
        using var response = await DesktopSignInTests.PostAsync(apps.OnPrem, "/api/desktop/offline-panel", token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return [.. (await response.Content.ReadFromJsonAsync<List<CachedChart>>(JsonSerializerOptions.Web, Cancel))!.Select(c => c.Id)];
    }

    // "action table" for each event by the account about the patient that isn't a read, sorted.
    async Task<List<string>> WritesAsync(Guid actor, Guid patient) => await apps.QueryAsync(
        "SELECT action || ' ' || coalesce(table_name, '-') FROM ehr.audit_events WHERE actor_id = @a AND patient_id = @p AND NOT action = ANY(@reads) ORDER BY 1",
        ("a", actor), ("p", patient), ("reads", AuditActions.Reads));

    async Task<List<string>> ReadsAsync(Guid actor, Guid patient) => await ReadsSinceAsync(actor, patient, DateTimeOffset.MinValue);

    // "table part" for each read of the patient by the account since the moment given, sorted.
    async Task<List<string>> ReadsSinceAsync(Guid actor, Guid patient, DateTimeOffset since) => await apps.QueryAsync(
        """
        SELECT table_name || ' ' || coalesce(part, 'none') FROM ehr.audit_events
        WHERE actor_id = @a AND patient_id = @p AND action = ANY(@reads) AND occurred_at >= @since ORDER BY 1
        """,
        ("a", actor), ("p", patient), ("reads", AuditActions.Reads), ("since", since));

    // Each administrator's inbox item for an access, without its IDs: its kind, summary and whether it is done.
    async Task<List<string>> ItemShapesAsync(Guid access) => await apps.QueryAsync(
        "SELECT recipient_id::text || ' ' || kind || ' ' || coalesce(summary, '') || ' ' || (done_at IS NOT NULL)::text FROM ehr.inbox_items WHERE source_id = @a ORDER BY 1",
        ("a", access));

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
        using (response)
        {
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Cancel)}");
            return (await response.Content.ReadFromJsonAsync<T>(JsonSerializerOptions.Web, Cancel))!;
        }
    }
}
