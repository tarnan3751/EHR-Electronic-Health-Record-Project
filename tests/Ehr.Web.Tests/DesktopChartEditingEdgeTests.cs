using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Ehr.Data.Accounts;
using Ehr.Data.Audit;
using Ehr.Web.Api.Desktop;
using Ehr.Web.CloudAudit;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Ehr.Web.Tests.Browser;

namespace Ehr.Web.Tests;

// The desktop's vital signs and chart lists (DesktopChartEditingApi) where it is hardest to get right: off-site, a clinic
// on a clock that isn't UTC, a form sent twice or at once with another, the chart closing under it, and the flowsheet's
// sets. The ordinary flows are in DesktopChartEditingApiTests.
public class DesktopChartEditingEdgeTests(WebApps apps) : IClassFixture<WebApps>
{
    static string Base(Guid patient) => $"/api/desktop/patients/{patient}";

    const string NotSavedOffSite = """{"problem":"Not saved. The clinic's server can't be reached."}""";

    async Task<(StaffAccount Clinician, Guid Patient, string Token)> PanelPatientAsync(string clinicianName, string family, WebApplicationFactory<Program>? app = null)
    {
        var clinician = await apps.CreateStaffAsync(clinicianName, StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", family);
        await apps.AssignAsync(clinician, patient);
        return (clinician, patient, await apps.DesktopSignInAsync(app ?? apps.OnPrem, clinician));
    }

    // Off-site: each read answered from the cloud's copy, naming it, its read queued and recorded as the clinic's would
    // be, with the cloud as source; each write forwarded and saved on the clinic's server. Cut off: every write is a 503
    // with nothing saved, and the screens say nothing can be recorded or changed now.
    [Fact]
    public async Task Off_site_reads_come_from_the_cloud_copy_and_writes_are_forwarded_or_refused_with_nothing_saved()
    {
        var (clinician, patient, token) = await PanelPatientAsync("Dr. Desktop Away Lists", "Awaylists");
        var takenAt = (await apps.Database.NowAsync()).AddMinutes(-30).ToString("yyyy-MM-ddTHH:mm");
        var at = (await apps.Database.NowAsync()).AddMinutes(-30).ToString("yyyy-MM-ddTHH:mm:00");
        var forwarded = apps.Forwarded.Count;

        Assert.Equal("Saved.", (await AnswerAsync<VitalsRecorded>(await SendAsync(apps.Cloud, HttpMethod.Post, $"{Base(patient)}/vitals", token,
            new { values = new Dictionary<string, string> { [VitalTests.HeartRate] = "72" }, takenAt }))).Notice);
        var saved = await AnswerAsync<ChartEntrySaved>(await SendAsync(apps.Cloud, HttpMethod.Post, $"{Base(patient)}/lists/allergies/entry", token,
            new { name = "Peanut", status = "active" }));
        var reading = Assert.Single((await ReadAsync<VitalSetAnswer>(apps.Cloud, $"{Base(patient)}/vitals/set?at={at}", token)).Readings);
        Assert.Equal(1, (await AnswerAsync<MarkedInError>(await SendAsync(apps.Cloud, HttpMethod.Post, $"{Base(patient)}/vitals/set/in-error?at={at}", token,
            new { chosen = new[] { reading.Id }, reason = "Synthetic: off-site correction" }))).Marked);
        var posts = apps.Forwarded.Skip(forwarded).Where(request => request.StartsWith("POST ", StringComparison.Ordinal)).ToList();
        Assert.Equal([$"POST {Base(patient)}/vitals", $"POST {Base(patient)}/lists/allergies/entry", $"POST {Base(patient)}/vitals/set/in-error?at={at}"],
            posts.Select(post => post.Split(' ')[0] + " " + post.Split(' ')[1]));
        Assert.Equal(["8867-4 72 entered-in-error"], await VitalTests.StatesAsync(apps, patient));
        Assert.Single(await apps.QueryAsync("SELECT id::text FROM ehr.allergy_intolerances WHERE id = @id", ("id", saved.Id)));

        // What the cloud's copy has queued so far reaches the clinic's log first, so only these reads follow it.
        await apps.ShipCloudAuditAsync();
        var before = await apps.QueryAsync(
            "SELECT action || ' ' || table_name || ' ' || part FROM ehr.audit_events WHERE actor_id = @a AND patient_id = @p AND action = 'read' AND source = 'cloud'",
            ("a", clinician.Id), ("p", patient));
        var sheet = await ReadAsync<VitalsAnswer>(apps.Cloud, $"{Base(patient)}/vitals", token);
        var lists = await ReadAsync<ChartListsAnswer>(apps.Cloud, $"{Base(patient)}/lists", token);
        var form = await ReadAsync<ChartEntryAnswer>(apps.Cloud, $"{Base(patient)}/lists/allergies/entry/{saved.Id}", token);
        var history = await ReadAsync<ChartHistoryAnswer>(apps.Cloud, $"{Base(patient)}/lists/history", token);
        await apps.ShipCloudAuditAsync();
        Assert.All(new[] { sheet.Copy, lists.Copy, form.Copy, history.Copy }, copy => Assert.Equal(AuditSources.Cloud, copy.Site));
        Assert.True(sheet.CanRecord && lists.CanChange && !sheet.NeedsServer);
        Assert.Equal("Peanut", lists.Allergies.Single().Display);
        Assert.Equal(
            new[] { "read patients chart", "read patients lists", "read patients lists", "read patients vitals" }.Concat(before).Order(),
            (await apps.QueryAsync(
                "SELECT action || ' ' || table_name || ' ' || part FROM ehr.audit_events WHERE actor_id = @a AND patient_id = @p AND action = 'read' AND source = 'cloud'",
                ("a", clinician.Id), ("p", patient))).Order());

        // Cut off: the cloud app finds out within a couple of seconds; this is that check, now.
        Assert.False(await apps.CloudCutOff.Services.GetRequiredService<CloudAuditShipper>().ShipAsync(Cancel));
        var rows = await RowsAsync(patient);
        foreach (var (path, body) in new (string, object?)[]
        {
            ($"{Base(patient)}/vitals", new { values = new Dictionary<string, string> { [VitalTests.HeartRate] = "80" }, takenAt }),
            ($"{Base(patient)}/vitals/set/in-error?at={at}", new { chosen = new[] { reading.Id }, reason = "Synthetic: again" }),
            ($"{Base(patient)}/lists/medications/entry", new { name = "lisinopril 10 MG Oral Tablet", status = "active" }),
            ($"{Base(patient)}/lists/allergies/entry/{saved.Id}", new { name = "Peanut", status = "resolved" }),
            ($"{Base(patient)}/no-known-allergies", null),
        })
        {
            using var refused = await SendAsync(apps.CloudCutOff, HttpMethod.Post, path, token, body);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            Assert.Equal(NotSavedOffSite, await refused.Content.ReadAsStringAsync(Cancel));
        }

        Assert.Equal(rows, await RowsAsync(patient));
        var cut = await ReadAsync<VitalsAnswer>(apps.CloudCutOff, $"{Base(patient)}/vitals", token);
        Assert.Equal((false, true, true), (cut.CanRecord, cut.NeedsServer, cut.OnPanel));
        Assert.False((await ReadAsync<ChartListsAnswer>(apps.CloudCutOff, $"{Base(patient)}/lists", token)).CanChange);
    }

    // A clinic in Chicago: the time typed is the clinic's clock, stored as its UTC moment; the hour the clocks skip is
    // refused under takenAt, the hour they repeat is the first of the two, the future is judged by the moment, and a
    // time at the calendar's end is refused with the page's words, not a fault.
    [Fact]
    public async Task Vital_signs_are_taken_on_the_clinics_clock()
    {
        var chicago = ClinicTimeTests.Chicago(apps);
        var (_, patient, token) = await PanelPatientAsync("Dr. Desktop Chicago", "Chicagovitals", chicago);

        async Task<HttpResponseMessage> RecordAsync(string takenAt, string rate) => await SendAsync(chicago, HttpMethod.Post, $"{Base(patient)}/vitals", token,
            new { values = new Dictionary<string, string> { [VitalTests.HeartRate] = rate }, takenAt });

        await AnswerAsync<VitalsRecorded>(await RecordAsync("2026-07-04T10:30", "71"));
        await AnswerAsync<VitalsRecorded>(await RecordAsync("2025-11-02T01:30", "72"));
        Assert.Equal(["2025-11-02T06:30:00Z", "2026-07-04T15:30:00Z"], await apps.QueryAsync(
            "SELECT to_char(effective_at AT TIME ZONE 'UTC', 'YYYY-MM-DD\"T\"HH24:MI:SS\"Z\"') FROM ehr.observations WHERE patient_id = @p ORDER BY effective_at", ("p", patient)));

        Assert.Equal(["The clocks go forward that day, so that time doesn't exist. Enter another time."],
            (await ProblemsAsync(await RecordAsync("2026-03-08T02:30", "73")))["takenAt"]);
        Assert.Equal(["Taken must not be in the future."], (await ProblemsAsync(await RecordAsync("9999-12-31T23:59", "73")))["takenAt"]);
        Assert.Equal(["Taken is required."], (await ProblemsAsync(await RecordAsync("0001-01-01T00:00", "73")))["takenAt"]);
        // UTC's clock now is hours ahead of Chicago's: typed as the clinic's clock, it is in the future.
        var utcNow = (await apps.Database.NowAsync()).AddMinutes(1).ToString("yyyy-MM-ddTHH:mm");
        Assert.Equal(["Taken must not be in the future."], (await ProblemsAsync(await RecordAsync(utcNow, "74")))["takenAt"]);
        var clinicNow = ClinicTimeTests.ChicagoClock.At(DateTimeOffset.UtcNow.AddMinutes(-5)).ToString("yyyy-MM-ddTHH:mm");
        await AnswerAsync<VitalsRecorded>(await RecordAsync(clinicNow, "75"));

        var sheet = await ReadAsync<VitalsAnswer>(chicago, $"{Base(patient)}/vitals", token);
        Assert.Equal(("clinic time", ClinicTimeTests.ChicagoId), (sheet.ClockName, sheet.ClinicTimeZone));
        Assert.Equal(ClinicTimeTests.ChicagoClock.Now.ToString("yyyy-MM-ddTHH:mm")[..13], sheet.TakenAt[..13]);
    }

    // A set sent again is refused, saying so, and recorded once; one form sent three times at once saves one entry;
    // "No known allergies" and an allergy at once never stand together; and a change that doesn't send "Sensitive"
    // keeps the entry's own.
    [Fact]
    public async Task Repeats_and_races_save_once_and_never_contradict()
    {
        var (clinician, patient, token) = await PanelPatientAsync("Dr. Desktop Races", "Racesdesk");
        var takenAt = (await apps.Database.NowAsync()).AddMinutes(-10).ToString("yyyy-MM-ddTHH:mm");
        var set = new { values = new Dictionary<string, string> { [VitalTests.Systolic] = "120", [VitalTests.Diastolic] = "80" }, takenAt };
        await AnswerAsync<VitalsRecorded>(await SendAsync(apps.OnPrem, HttpMethod.Post, $"{Base(patient)}/vitals", token, set));
        Assert.Equal(["Vital signs are already recorded for that time."],
            (await ProblemsAsync(await SendAsync(apps.OnPrem, HttpMethod.Post, $"{Base(patient)}/vitals", token, set)))[""]);
        Assert.Equal(2, (await VitalTests.RecordedAsync(apps, patient)).Count);

        var form = await ReadAsync<ChartEntryAnswer>(apps.OnPrem, $"{Base(patient)}/lists/medications/entry", token);
        var body = new { name = "lisinopril 10 MG Oral Tablet", status = "active", newEntryId = form.NewEntryId };
        var answers = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => SendAsync(apps.OnPrem, HttpMethod.Post, $"{Base(patient)}/lists/medications/entry", token, body)));
        Assert.All(answers, answer => Assert.Equal(HttpStatusCode.OK, answer.StatusCode));
        Assert.Equal([form.NewEntryId!.Value.ToString()], await apps.QueryAsync("SELECT id::text FROM ehr.medication_statements WHERE patient_id = @p", ("p", patient)));

        // Sensitive: sent true on adding; not sent on a change keeps it; sent false clears it; not sent on adding is false.
        var sertraline = await AnswerAsync<ChartEntrySaved>(await SendAsync(apps.OnPrem, HttpMethod.Post, $"{Base(patient)}/lists/medications/entry", token,
            new { name = "sertraline 50 MG Oral Tablet", status = "active", sensitive = true }));
        await AnswerAsync<ChartEntrySaved>(await SendAsync(apps.OnPrem, HttpMethod.Post, $"{Base(patient)}/lists/medications/entry/{sertraline.Id}", token,
            new { name = "sertraline 50 MG Oral Tablet", status = "active", dosage = "Once a day" }));
        Assert.Equal(["true Once a day"], await apps.QueryAsync("SELECT sensitive::text || ' ' || dosage FROM ehr.medication_statements WHERE id = @id", ("id", sertraline.Id)));
        Assert.Equal(0, (await ReadAsync<ChartListsAnswer>(apps.OnPrem, $"{Base(patient)}/lists", token)).Medications.Count(m => m.Id == sertraline.Id));
        await AnswerAsync<ChartEntrySaved>(await SendAsync(apps.OnPrem, HttpMethod.Post, $"{Base(patient)}/lists/medications/entry/{sertraline.Id}", token,
            new { name = "sertraline 50 MG Oral Tablet", status = "active", sensitive = false }));
        Assert.Equal(["false"], await apps.QueryAsync("SELECT sensitive::text FROM ehr.medication_statements WHERE id = @id", ("id", sertraline.Id)));
        Assert.Equal(["false"], await apps.QueryAsync("SELECT sensitive::text FROM ehr.medication_statements WHERE id = @id", ("id", form.NewEntryId!.Value)));

        // "Not recorded" sent as the page's empty option.
        var allergy = await AnswerAsync<ChartEntrySaved>(await SendAsync(apps.OnPrem, HttpMethod.Post, $"{Base(patient)}/lists/allergies/entry", token,
            new { name = "Penicillin G", status = "inactive", severity = "", criticality = "" }));
        Assert.Equal(["- -"], await apps.QueryAsync(
            "SELECT coalesce(severity, '-') || ' ' || coalesce(criticality, '-') FROM ehr.allergy_intolerances WHERE id = @id", ("id", allergy.Id)));

        // "No known allergies" and an active allergy, at once, on a patient with none active: never both stand.
        for (var round = 0; round < 3; round++)
        {
            var other = await apps.InsertPatientAsync("Synthetic", "Racesnone");
            await apps.AssignAsync(clinician, other);
            var both = await Task.WhenAll(
                SendAsync(apps.OnPrem, HttpMethod.Post, $"{Base(other)}/lists/allergies/entry", token, new { name = "Peanut", status = "active" }),
                SendAsync(apps.OnPrem, HttpMethod.Post, $"{Base(other)}/no-known-allergies", token, null));
            Assert.Equal(HttpStatusCode.OK, both[0].StatusCode);
            Assert.Contains(both[1].StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Conflict });
            Assert.Equal(["Peanut"], await apps.QueryAsync(
                "SELECT display FROM ehr.allergy_intolerances WHERE patient_id = @p AND clinical_status = 'active'", ("p", other)));
        }
    }

    // Under emergency access the reads are recorded as the web pages record them; once the access has ended, or the
    // patient has left the panel, every route is the chart's 403, with nothing read or recorded.
    [Fact]
    public async Task Emergency_access_reads_are_recorded_as_the_pages_and_every_route_closes_when_the_chart_does()
    {
        var access = await EmergencyAccessFlows.GrantAsync(apps, "Dr. Desktop Glass Edge");
        var web = await apps.InsertPatientAsync("Synthetic", "Glassedgeweb");
        using (var opened = await PostFormAsync(access.Session.Client, $"/patients/{web}/reason", $"/patients/{web}/reason", ("Reason", EmergencyAccessFlows.Reason)))
        {
            Assert.Equal($"/patients/{web}", PathOf(opened));
        }

        var token = await apps.DesktopSignInAsync(apps.OnPrem, access.Clinician);
        var since = DateTimeOffset.UtcNow;
        await ReadAsync<VitalsAnswer>(apps.OnPrem, $"{Base(access.Patient)}/vitals", token);
        await ReadAsync<ChartHistoryAnswer>(apps.OnPrem, $"{Base(access.Patient)}/lists/history", token);
        var desktop = await ReadsSinceAsync(access.Clinician.Id, access.Patient, since);
        since = DateTimeOffset.UtcNow;
        Assert.Equal(HttpStatusCode.OK, (await access.Session.Client.GetAsync(VitalTests.Path(web), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await access.Session.Client.GetAsync($"/patients/{web}/chart-history", Cancel)).StatusCode);
        Assert.Equal(await ReadsSinceAsync(access.Clinician.Id, web, since), desktop);
        Assert.Equal(["read patients lists", "read patients vitals"], desktop);
        since = DateTimeOffset.UtcNow;
        await ReadAsync<ChartListsAnswer>(apps.OnPrem, $"{Base(access.Patient)}/lists", token);
        Assert.Equal(["read patients chart"], await ReadsSinceAsync(access.Clinician.Id, access.Patient, since));

        await EmergencyAccessFlows.EndAsync(apps, access.Id);
        await AssertEveryRouteClosedAsync(access.Clinician.Id, access.Patient, token);

        var (clinician, patient, panelToken) = await PanelPatientAsync("Dr. Desktop Left Panel", "Leftpanel");
        await ReadAsync<VitalsAnswer>(apps.OnPrem, $"{Base(patient)}/vitals", panelToken);
        await apps.QueryAsync("UPDATE ehr.patient_assignments SET ended_at = now() WHERE patient_id = @p RETURNING id", ("p", patient));
        await AssertEveryRouteClosedAsync(clinician.Id, patient, panelToken);
    }

    // A set's readings are its own: another set's of the same patient are not among them, and a reading marked once is
    // no longer one to mark.
    [Fact]
    public async Task Only_a_sets_own_standing_readings_can_be_marked_and_only_once()
    {
        var (_, patient, token) = await PanelPatientAsync("Dr. Desktop Two Sets", "Twosets");
        var now = await apps.Database.NowAsync();
        var (first, second) = (now.AddMinutes(-40), now.AddMinutes(-20));
        foreach (var (time, rate) in new[] { (first, "70"), (second, "90") })
        {
            await AnswerAsync<VitalsRecorded>(await SendAsync(apps.OnPrem, HttpMethod.Post, $"{Base(patient)}/vitals", token,
                new { values = new Dictionary<string, string> { [VitalTests.HeartRate] = rate }, takenAt = time.ToString("yyyy-MM-ddTHH:mm") }));
        }

        var (atFirst, atSecond) = (first.ToString("yyyy-MM-ddTHH:mm:00"), second.ToString("yyyy-MM-ddTHH:mm:00"));
        var reading = Assert.Single((await ReadAsync<VitalSetAnswer>(apps.OnPrem, $"{Base(patient)}/vitals/set?at={atFirst}", token)).Readings);
        Assert.Equal("70", reading.Shown);
        var mark = new { chosen = new[] { reading.Id }, reason = "Synthetic: wrong set" };
        Assert.Equal(["Select at least one reading."],
            (await ProblemsAsync(await SendAsync(apps.OnPrem, HttpMethod.Post, $"{Base(patient)}/vitals/set/in-error?at={atSecond}", token, mark)))["chosen"]);
        Assert.Equal(["8867-4 70 final", "8867-4 90 final"], await VitalTests.StatesAsync(apps, patient));

        Assert.Equal(1, (await AnswerAsync<MarkedInError>(await SendAsync(apps.OnPrem, HttpMethod.Post, $"{Base(patient)}/vitals/set/in-error?at={atFirst}", token, mark))).Marked);
        Assert.Equal(["Select at least one reading."],
            (await ProblemsAsync(await SendAsync(apps.OnPrem, HttpMethod.Post, $"{Base(patient)}/vitals/set/in-error?at={atFirst}", token, mark)))["chosen"]);
        Assert.Empty((await ReadAsync<VitalSetAnswer>(apps.OnPrem, $"{Base(patient)}/vitals/set?at={atFirst}", token)).Readings);
        Assert.Equal(["8867-4 70 entered-in-error", "8867-4 90 final"], await VitalTests.StatesAsync(apps, patient));
    }

    // Six sets side by side; "Show earlier sets" up to as many as a trend draws.
    [Fact]
    public async Task The_flowsheet_lists_six_sets_and_the_earlier_ones_when_asked()
    {
        var (_, patient, token) = await PanelPatientAsync("Dr. Desktop Many Sets", "Manysets");
        var now = await apps.Database.NowAsync();
        for (var set = 1; set <= 7; set++)
        {
            await AnswerAsync<VitalsRecorded>(await SendAsync(apps.OnPrem, HttpMethod.Post, $"{Base(patient)}/vitals", token,
                new
                {
                    values = new Dictionary<string, string> { [VitalTests.HeartRate] = (60 + set).ToString(System.Globalization.CultureInfo.InvariantCulture) },
                    takenAt = now.AddHours(-set).ToString("yyyy-MM-ddTHH:mm")
                }));
        }

        var latest = await ReadAsync<VitalsAnswer>(apps.OnPrem, $"{Base(patient)}/vitals", token);
        Assert.Equal((6, true, false, 6), (latest.Sets.Count, latest.MoreSets, latest.Earlier, latest.Columns));
        Assert.Equal(["61", "62", "63", "64", "65", "66"], latest.Rows.Single().Cells.Select(cell => cell.Shown));
        var earlier = await ReadAsync<VitalsAnswer>(apps.OnPrem, $"{Base(patient)}/vitals?earlier=true", token);
        Assert.Equal((7, false, true), (earlier.Sets.Count, earlier.MoreSets, earlier.Earlier));
        Assert.True(earlier.Sets.Zip(earlier.Sets.Skip(1)).All(pair => pair.First.TakenAt > pair.Second.TakenAt));
    }

    async Task AssertEveryRouteClosedAsync(Guid clinician, Guid patient, string token)
    {
        var reads = await apps.AuditEventsAsync(AuditActions.Read, actorId: clinician, patientId: patient);
        var rows = await RowsAsync(patient);
        foreach (var (method, path) in new[]
        {
            (HttpMethod.Get, "/vitals"), (HttpMethod.Post, "/vitals"), (HttpMethod.Get, "/vitals/set?at=2026-01-01T10:00:00"),
            (HttpMethod.Post, "/vitals/set/in-error?at=2026-01-01T10:00:00"), (HttpMethod.Get, "/lists"), (HttpMethod.Get, "/lists/history"),
            (HttpMethod.Get, "/lists/allergies/entry"), (HttpMethod.Post, "/lists/allergies/entry"), (HttpMethod.Post, "/no-known-allergies"),
        })
        {
            using var refused = await SendAsync(apps.OnPrem, method, Base(patient) + path, token,
                method == HttpMethod.Post ? new { name = "Peanut", status = "active", values = new Dictionary<string, string> { [VitalTests.HeartRate] = "70" }, takenAt = "2026-01-01T10:00" } : null);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal(RefusalCodes.NotOnPanel, (await refused.Content.ReadFromJsonAsync<Refusal>(JsonSerializerOptions.Web, Cancel))!.Code);
        }

        Assert.Equal(reads, await apps.AuditEventsAsync(AuditActions.Read, actorId: clinician, patientId: patient));
        Assert.Equal(rows, await RowsAsync(patient));
    }

    // Every row of the patient's chart lists and vital signs, as text: what a write would change.
    Task<List<string>> RowsAsync(Guid patient) => apps.QueryAsync(
        """
        SELECT 'a ' || id || ' ' || clinical_status FROM ehr.allergy_intolerances WHERE patient_id = @p
        UNION ALL SELECT 'm ' || id || ' ' || status FROM ehr.medication_statements WHERE patient_id = @p
        UNION ALL SELECT 'o ' || id || ' ' || status FROM ehr.observations WHERE patient_id = @p
        ORDER BY 1
        """, ("p", patient));

    async Task<List<string>> ReadsSinceAsync(Guid actor, Guid patient, DateTimeOffset since) => await apps.QueryAsync(
        """
        SELECT action || ' ' || table_name || ' ' || coalesce(part, 'none') FROM ehr.audit_events
        WHERE actor_id = @a AND patient_id = @p AND action = ANY(@reads) AND occurred_at >= @since ORDER BY 1
        """,
        ("a", actor), ("p", patient), ("reads", AuditActions.Reads), ("since", since));

    static Task<T> ReadAsync<T>(WebApplicationFactory<Program> app, string path, string token) => DesktopPatientsApiTests.ReadAsync<T>(app, path, token);

    static async Task<HttpResponseMessage> SendAsync(WebApplicationFactory<Program> app, HttpMethod method, string path, string token, object? body)
    {
        using var request = new HttpRequestMessage(method, path)
        {
            Content = body is null ? null : JsonContent.Create(body, options: JsonSerializerOptions.Web),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await CreateClient(app).SendAsync(request, Cancel);
    }

    static async Task<Dictionary<string, string[]>> ProblemsAsync(HttpResponseMessage response)
    {
        using (response)
        {
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Cancel)}");
            return (await response.Content.ReadFromJsonAsync<JsonElement>(JsonSerializerOptions.Web, Cancel)).GetProperty("errors")
                .EnumerateObject().ToDictionary(p => p.Name, p => p.Value.EnumerateArray().Select(e => e.GetString()!).ToArray());
        }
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
