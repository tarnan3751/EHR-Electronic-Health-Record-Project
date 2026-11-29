using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Ehr.Data.Accounts;
using Ehr.Data.Audit;
using Ehr.Data.Patients;
using Ehr.Web.Api.Desktop;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;
using static Ehr.Web.Tests.Browser;

namespace Ehr.Web.Tests;

// The desktop's vital signs and chart lists (Api/Desktop/DesktopChartEditingApi.cs): each route held to its page's rules
// and words (VitalSigns, VitalsFlowsheet, ChartEntries, ChartLists), recording what its page records, behind the chart's
// gate, and read-only under emergency access.
public class DesktopChartEditingApiTests(WebApps apps) : IClassFixture<WebApps>
{
    static readonly string NotYours =
        "Not one of your patients. Break the glass to open their chart: access is audited and lasts 4 hours. The patient can see this access in the portal.";

    static string Base(Guid patient) => $"/api/desktop/patients/{patient}";

    async Task<(StaffAccount Clinician, Guid Patient, string Token, Session Session)> PanelPatientAsync(string clinicianName, string family)
    {
        var clinician = await apps.CreateStaffAsync(clinicianName, StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", family);
        await apps.AssignAsync(clinician, patient);
        return (clinician, patient, await apps.DesktopSignInAsync(apps.OnPrem, clinician), await SignInAsync(apps.OnPrem, clinician));
    }

    // A set recorded through the API and one through the page leave the same rows and the same audit events; the
    // flowsheet then shows it, as the page does, and its read is the page's.
    [Fact]
    public async Task Recording_vital_signs_records_what_the_page_records_and_the_flowsheet_shows_them()
    {
        var (clinician, desktop, token, session) = await PanelPatientAsync("Dr. Desktop Vitals", "Vitalsdesk");
        var web = await apps.InsertPatientAsync("Synthetic", "Vitalsweb");
        await apps.AssignAsync(clinician, web);
        var takenAt = (await apps.Database.NowAsync()).AddMinutes(-10).ToString("yyyy-MM-ddTHH:mm");
        (string, string)[] values = [(VitalTests.Systolic, "128"), (VitalTests.Diastolic, "82"), (VitalTests.Weight, "70"), (VitalTests.Height, "175")];

        var since = DateTimeOffset.UtcNow;
        using (var page = await VitalTests.RecordAtAsync(session.Client, web, takenAt, values))
        {
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        }

        // The page's post, less the reads of the form it was sent from and the flowsheet it is sent back to.
        var webEvents = Without(await EventsSinceAsync(clinician.Id, web, since), "read patients vitals", 2);
        since = DateTimeOffset.UtcNow;
        using (var recorded = await SendAsync(HttpMethod.Post, $"{Base(desktop)}/vitals", token,
            new { values = values.ToDictionary(v => v.Item1, v => v.Item2), takenAt }))
        {
            Assert.Equal(HttpStatusCode.OK, recorded.StatusCode);
            Assert.Equal("Saved.", (await recorded.Content.ReadFromJsonAsync<VitalsRecorded>(JsonSerializerOptions.Web, Cancel))!.Notice);
        }

        Assert.Equal(webEvents, await EventsSinceAsync(clinician.Id, desktop, since));
        Assert.Contains("insert observations", webEvents);
        Assert.Equal(await VitalTests.RecordedAsync(apps, web), await VitalTests.RecordedAsync(apps, desktop));
        Assert.Contains($"{VitalTests.BodyMassIndex} 22.9", await VitalTests.RecordedAsync(apps, desktop));

        since = DateTimeOffset.UtcNow;
        var sheet = await ReadAsync<VitalsAnswer>($"{Base(desktop)}/vitals", token);
        Assert.Equal(["patients vitals"], await ReadsSinceAsync(clinician.Id, desktop, since));
        Assert.Equal("Synthetic Vitalsdesk", sheet.PatientName);
        var set = Assert.Single(sheet.Sets);
        Assert.True(set.Markable);
        Assert.Equal(set.TakenAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss"), set.At);
        Assert.Equal(["Blood pressure 128/82 mmHg", "Weight 70 kg", "Height 175 cm", "Body mass index 22.9 kg/m²"],
            sheet.Rows.Select(row => $"{row.Name} {row.Cells.Single().Shown} {row.Unit}"));
        Assert.True(sheet.CanRecord && sheet.OnPanel && !sheet.NeedsServer);
        Assert.Equal(8, sheet.Fields.Count);
        Assert.Equal(("UTC", "UTC"), (sheet.ClockName, sheet.ClinicTimeZone));
        Assert.Empty(sheet.Trends);

        // A second set: each sign with two values has a trend, drawn as the page draws it.
        var second = (await apps.Database.NowAsync()).AddMinutes(-5).ToString("yyyy-MM-ddTHH:mm");
        using (var again = await SendAsync(HttpMethod.Post, $"{Base(desktop)}/vitals", token,
            new { values = new Dictionary<string, string> { [VitalTests.Systolic] = "150", [VitalTests.Diastolic] = "95" }, takenAt = second }))
        {
            Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        }

        var trends = (await ReadAsync<VitalsAnswer>($"{Base(desktop)}/vitals", token)).Trends;
        var systolic = trends.Single(t => t.Code == VitalTests.Systolic);
        Assert.Equal(["150", "128"], systolic.Values.Select(v => v.Shown));
        Assert.Equal((320, 120, 2), (systolic.Chart!.Width, systolic.Chart.Height, systolic.Chart.Points.Count));
        Assert.Equal(systolic.Chart.Line, string.Join(' ', systolic.Chart.Points.Select(p => $"{p.X},{p.Y}")));
        Assert.Equal([false, true], systolic.Chart.Points.Select(p => p.Outside));
        Assert.NotNull(systolic.Chart.Band);
        Assert.Equal("Values outside the shaded reference range are diamonds.", systolic.Shapes);
        var flowsheetPage = await session.Client.GetStringAsync(VitalTests.Path(desktop), Cancel);
        Assert.Contains($"points=\"{systolic.Chart.Line}\"", flowsheetPage);
    }

    // The page's rules and words, by field, and nothing recorded.
    [Fact]
    public async Task A_set_the_page_refuses_is_refused_with_its_words_and_nothing_is_recorded()
    {
        var (_, patient, token, _) = await PanelPatientAsync("Dr. Desktop Wrong Vitals", "Wrongvitals");
        var takenAt = (await apps.Database.NowAsync()).AddMinutes(-5).ToString("yyyy-MM-ddTHH:mm");

        var errors = await ProblemsAsync(await SendAsync(HttpMethod.Post, $"{Base(patient)}/vitals", token,
            new { values = new Dictionary<string, string> { [VitalTests.Systolic] = "120", [VitalTests.HeartRate] = "fast" }, takenAt = "" }));

        Assert.Equal(new Dictionary<string, string[]>
        {
            [VitalTests.Diastolic] = ["Both blood pressure numbers are required."],
            [VitalTests.HeartRate] = ["Heart rate must be a number."],
            ["takenAt"] = ["Taken is required."],
        }, errors);
        var none = await ProblemsAsync(await SendAsync(HttpMethod.Post, $"{Base(patient)}/vitals", token, new { values = new { }, takenAt }));
        Assert.Equal(["At least one vital sign is required."], none[""]);
        Assert.Empty(await VitalTests.RecordedAsync(apps, patient));
    }

    // Marking a set through the API and through the page: the same rows and audit events; the set's readings list a
    // blood pressure as one; the flowsheet then counts the reading and shows it struck when asked.
    [Fact]
    public async Task Marking_a_set_entered_in_error_records_what_the_page_records()
    {
        var (clinician, desktop, token, session) = await PanelPatientAsync("Dr. Desktop Error", "Errordesk");
        var web = await apps.InsertPatientAsync("Synthetic", "Errorweb");
        await apps.AssignAsync(clinician, web);
        var now = await apps.Database.NowAsync();
        var takenAt = now.AddMinutes(-20).ToString("yyyy-MM-ddTHH:mm");
        var at = now.AddMinutes(-20).ToString("yyyy-MM-ddTHH:mm:00");
        foreach (var patient in new[] { web, desktop })
        {
            using var recorded = await VitalTests.RecordAtAsync(session.Client, patient, takenAt, (VitalTests.Systolic, "140"), (VitalTests.Diastolic, "90"), (VitalTests.HeartRate, "70"));
            Assert.Equal(HttpStatusCode.OK, recorded.StatusCode);
        }

        var since = DateTimeOffset.UtcNow;
        var set = await ReadAsync<VitalSetAnswer>($"{Base(desktop)}/vitals/set?at={at}", token);
        Assert.Equal(["patients vitals"], await ReadsSinceAsync(clinician.Id, desktop, since));
        Assert.Equal(["Blood pressure 140/90 mmHg", "Heart rate 70 per minute"], set.Readings.Select(r => $"{r.Name} {r.Shown} {r.Unit}"));

        since = DateTimeOffset.UtcNow;
        using (var page = await VitalTests.MarkAsync(apps, session.Client, web, at, "Synthetic: wrong patient's cuff", VitalTests.Systolic))
        {
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        }

        var webEvents = Without(await EventsSinceAsync(clinician.Id, web, since), "read patients vitals", 2);
        since = DateTimeOffset.UtcNow;
        var marked = await AnswerAsync<MarkedInError>(await SendAsync(HttpMethod.Post, $"{Base(desktop)}/vitals/set/in-error?at={at}", token,
            new { chosen = new[] { set.Readings[0].Id }, reason = "Synthetic: wrong patient's cuff" }));
        Assert.Equal(1, marked.Marked);
        Assert.Equal(webEvents, await EventsSinceAsync(clinician.Id, desktop, since));
        Assert.Equal(await VitalTests.StatesAsync(apps, web), await VitalTests.StatesAsync(apps, desktop));

        var errors = await ProblemsAsync(await SendAsync(HttpMethod.Post, $"{Base(desktop)}/vitals/set/in-error?at={at}", token, new { chosen = Array.Empty<Guid>(), reason = " " }));
        Assert.Equal(new Dictionary<string, string[]> { ["chosen"] = ["Select at least one reading."], ["reason"] = ["Reason is required."] }, errors);

        var sheet = await ReadAsync<VitalsAnswer>($"{Base(desktop)}/vitals?showErrors=true", token);
        Assert.Equal(1, sheet.InError);
        var pressure = sheet.Rows.Single(row => row.Code == VitalTests.Systolic).Cells.Single();
        Assert.Null(pressure.Shown);
        Assert.Equal(("140/90", "Synthetic: wrong patient's cuff"), (pressure.InError.Single().Shown, pressure.InError.Single().Reason));
    }

    // A chart open only under emergency access reads (the flowsheet, the lists, their history) and writes nothing: each
    // write, and the forms for one, is read-only with the page's words, and records nothing.
    [Fact]
    public async Task Under_emergency_access_the_vital_signs_and_lists_read_and_write_nothing()
    {
        var access = await EmergencyAccessFlows.GrantAsync(apps, "Dr. Desktop Glass Vitals");
        var token = await apps.DesktopSignInAsync(apps.OnPrem, access.Clinician);
        var patient = access.Patient;

        var sheet = await ReadAsync<VitalsAnswer>($"{Base(patient)}/vitals", token);
        Assert.False(sheet.OnPanel || sheet.CanRecord);
        var lists = await ReadAsync<ChartListsAnswer>($"{Base(patient)}/lists", token);
        Assert.False(lists.OnPanel || lists.CanChange);
        await ReadAsync<ChartHistoryAnswer>($"{Base(patient)}/lists/history", token);

        var writes = await apps.AuditEventsAsync(AuditActions.Insert, actorId: access.Clinician.Id, patientId: patient);
        var reads = await apps.AuditEventsAsync(AuditActions.Read, actorId: access.Clinician.Id, patientId: patient);
        foreach (var (method, path, words) in new[]
        {
            (HttpMethod.Post, $"{Base(patient)}/vitals", "To record vital signs, add this patient to My patients."),
            (HttpMethod.Get, $"{Base(patient)}/vitals/set?at=2026-01-01T10:00:00", "To record vital signs, add this patient to My patients."),
            (HttpMethod.Post, $"{Base(patient)}/vitals/set/in-error?at=2026-01-01T10:00:00", "To record vital signs, add this patient to My patients."),
            (HttpMethod.Get, $"{Base(patient)}/lists/allergies/entry", "This isn't one of your patients."),
            (HttpMethod.Post, $"{Base(patient)}/lists/allergies/entry", "This isn't one of your patients."),
            (HttpMethod.Post, $"{Base(patient)}/no-known-allergies", "You can't change this patient's allergies now."),
        })
        {
            using var refused = await SendAsync(method, path, token, method == HttpMethod.Post ? new { name = "Peanut", status = "active", values = new { } } : null);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            var refusal = (await refused.Content.ReadFromJsonAsync<Refusal>(JsonSerializerOptions.Web, Cancel))!;
            Assert.Equal((words, ChartEditingRefusals.ReadOnly), (refusal.Problem, refusal.Code));
        }

        Assert.Equal(writes, await apps.AuditEventsAsync(AuditActions.Insert, actorId: access.Clinician.Id, patientId: patient));
        Assert.Equal(reads, await apps.AuditEventsAsync(AuditActions.Read, actorId: access.Clinician.Id, patientId: patient));
    }

    // A chart not open to the clinician, and an ID that is nobody's: the chart's refusal from every route, reading and
    // recording nothing.
    [Fact]
    public async Task A_chart_not_open_is_refused_by_every_route_and_nothing_is_read()
    {
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Closed Lists", StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", "Closedlists");
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);

        foreach (var id in new[] { patient, Guid.NewGuid() })
        {
            foreach (var (method, path) in new[]
            {
                (HttpMethod.Get, "/vitals"), (HttpMethod.Post, "/vitals"), (HttpMethod.Get, "/vitals/set?at=2026-01-01T10:00:00"),
                (HttpMethod.Post, "/vitals/set/in-error?at=2026-01-01T10:00:00"), (HttpMethod.Get, "/lists"), (HttpMethod.Get, "/lists/history"),
                (HttpMethod.Get, "/lists/medications/entry"), (HttpMethod.Post, "/lists/medications/entry"), (HttpMethod.Post, "/no-known-allergies"),
            })
            {
                using var refused = await SendAsync(method, Base(id) + path, token, method == HttpMethod.Post ? new { } : null);
                Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
                var refusal = (await refused.Content.ReadFromJsonAsync<Refusal>(JsonSerializerOptions.Web, Cancel))!;
                Assert.Equal((NotYours, RefusalCodes.NotOnPanel), (refusal.Problem, refusal.Code));
            }
        }

        Assert.Equal(0, await apps.AuditEventsAsync(AuditActions.Read, actorId: clinician.Id));
        Assert.Equal(0, await apps.AuditEventsAsync(AuditActions.Insert, actorId: clinician.Id));
    }

    // Adding an allergy through the API and through the page: the same rows and audit events. The form's ID makes a
    // second send save one entry; a change keeps the entry; the lists then show it with its ID.
    [Fact]
    public async Task Adding_and_changing_an_entry_records_what_the_page_records()
    {
        var (clinician, desktop, token, session) = await PanelPatientAsync("Dr. Desktop Lists", "Listsdesk");
        var web = await apps.InsertPatientAsync("Synthetic", "Listsweb");
        await apps.AssignAsync(clinician, web);

        var form = await ReadAsync<ChartEntryAnswer>($"{Base(desktop)}/lists/allergies/entry", token);
        Assert.Equal(("Add allergy", "Substance", "allergen", "Type at least two letters to search."), (form.Heading, form.Label, form.Kind, form.Hint));
        Assert.Equal(["Active", "Inactive", "Resolved"], form.Statuses.Select(s => s.Name));
        Assert.Equal("active", form.Fields.Status);
        Assert.NotNull(form.NewEntryId);

        var since = DateTimeOffset.UtcNow;
        using (var page = await PostFormAsync(session.Client, $"/patients/{web}/allergies", $"/patients/{web}/allergies",
            ("Name", "Peanut"), ("Reaction", "Hives"), ("Criticality", "high"), ("Status", "active")))
        {
            Assert.Equal($"/patients/{web}", PathOf(page));
        }

        // The page's post, less the form it was sent from and the chart it is sent back to.
        var webEvents = Without([.. (await EventsSinceAsync(clinician.Id, web, since)).Where(e => !e.EndsWith(" chart", StringComparison.Ordinal))], "read patients lists", 1);
        since = DateTimeOffset.UtcNow;
        var body = new { name = "peanut", reaction = "Hives", criticality = "high", status = "active", newEntryId = form.NewEntryId };
        var saved = await AnswerAsync<ChartEntrySaved>(await SendAsync(HttpMethod.Post, $"{Base(desktop)}/lists/allergies/entry", token, body));
        Assert.Equal((form.NewEntryId!.Value, "allergies", "Allergy saved."), (saved.Id, saved.List, saved.Notice));
        Assert.Equal(webEvents, await EventsSinceAsync(clinician.Id, desktop, since));
        Assert.Contains("insert allergy_intolerances", webEvents);
        await AnswerAsync<ChartEntrySaved>(await SendAsync(HttpMethod.Post, $"{Base(desktop)}/lists/allergies/entry", token, body));
        Assert.Single(await apps.QueryAsync("SELECT id::text FROM ehr.allergy_intolerances WHERE patient_id = @p", ("p", desktop)));

        var change = await ReadAsync<ChartEntryAnswer>($"{Base(desktop)}/lists/allergies/entry/{saved.Id}", token);
        Assert.Equal(("Change allergy", "Peanut", "Hives", "high", false), (change.Heading, change.Fields.Name, change.Fields.Reaction, change.Fields.Criticality, change.IsNew));
        await AnswerAsync<ChartEntrySaved>(await SendAsync(HttpMethod.Post, $"{Base(desktop)}/lists/allergies/entry/{saved.Id}", token,
            new { name = "Peanut", reaction = "Anaphylaxis", criticality = "high", status = "active" }));

        var lists = await ReadAsync<ChartListsAnswer>($"{Base(desktop)}/lists", token);
        Assert.Equal((saved.Id, "Peanut", "Anaphylaxis", true), (lists.Allergies.Single().Id, lists.Allergies.Single().Display, lists.Allergies.Single().Reaction, lists.Allergies.Single().HighRisk));
        Assert.Equal("listed", lists.AllergyStatus);
        Assert.True(lists.CanChange);

        var history = await ReadAsync<ChartHistoryAnswer>($"{Base(desktop)}/lists/history", token);
        Assert.Equal(["Reaction: Hives → Anaphylaxis", "Added"], history.Changes.Select(c => string.Join("; ", c.Change)));
        Assert.Equal(("Dr. Desktop Lists", "Allergy", "Peanut"), (history.Changes[0].ChangedBy, history.Changes[0].List, history.Changes[0].Entry));

        // Another patient's entry by its ID: not found.
        using var other = await SendAsync(HttpMethod.Get, $"{Base(web)}/lists/allergies/entry/{saved.Id}", token, null);
        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
    }

    // The entry form's rules and words, by field, and nothing saved; a diagnosis sensitive by its code stays sensitive.
    [Fact]
    public async Task An_entry_the_page_refuses_is_refused_with_its_words()
    {
        var (_, patient, token, _) = await PanelPatientAsync("Dr. Desktop Wrong Entry", "Wrongentry");

        var errors = await ProblemsAsync(await SendAsync(HttpMethod.Post, $"{Base(patient)}/lists/medications/entry", token,
            new { name = "Not a medication at all", status = "nonsense", started = "2020-05-01", stopped = "2019-01-01", dosage = new string('x', 201) }));

        Assert.Equal(new Dictionary<string, string[]>
        {
            ["name"] = ["Medication must be selected from the list."],
            ["status"] = ["Status is required."],
            ["dosage"] = ["Dosage must be 200 characters or less."],
            ["stopped"] = ["Stopped must be on or after Started."],
        }, errors);
        Assert.Empty(await apps.QueryAsync("SELECT id::text FROM ehr.medication_statements WHERE patient_id = @p", ("p", patient)));

        var anxiety = await AnswerAsync<ChartEntrySaved>(await SendAsync(HttpMethod.Post, $"{Base(patient)}/lists/diagnoses/entry", token,
            new { name = "Generalized anxiety disorder", status = "active", sensitive = false }));
        Assert.Equal(["true"], await apps.QueryAsync("SELECT sensitive::text FROM ehr.conditions WHERE id = @id", ("id", anxiety.Id)));
        var form = await ReadAsync<ChartEntryAnswer>($"{Base(patient)}/lists/diagnoses/entry/{anxiety.Id}", token);
        Assert.True(form.SensitiveByCode && form.Fields.Sensitive == true);

        var hidden = await ReadAsync<ChartListsAnswer>($"{Base(patient)}/lists", token);
        Assert.Equal((0, 1, false), (hidden.Diagnoses.Count, hidden.SensitiveHidden, hidden.SensitiveShown));
        var shown = await ReadAsync<ChartListsAnswer>($"{Base(patient)}/lists?sensitive=true", token);
        Assert.Equal((anxiety.Id, true), (shown.Diagnoses.Single().Id, shown.SensitiveShown));
    }

    // "Record no known allergies": recorded as the chart's button records it, the same answer twice, and refused with the
    // chart's words once an allergy is recorded.
    [Fact]
    public async Task No_known_allergies_is_recorded_as_the_chart_records_it()
    {
        var (clinician, desktop, token, session) = await PanelPatientAsync("Dr. Desktop None Known", "Noneknowndesk");
        var web = await apps.InsertPatientAsync("Synthetic", "Noneknownweb");
        await apps.AssignAsync(clinician, web);

        var since = DateTimeOffset.UtcNow;
        using (var page = await PostFormAsync(session.Client, $"/patients/{web}?handler=NoKnownAllergies", $"/patients/{web}"))
        {
            Assert.Contains("No known allergies", await Browser.ReadAsync(page));
        }

        var webWrites = (await EventsSinceAsync(clinician.Id, web, since)).Where(e => !e.EndsWith(" chart", StringComparison.Ordinal)).ToList();
        since = DateTimeOffset.UtcNow;
        Assert.Equal("No known allergies.", (await AnswerAsync<NoKnownAllergiesSaved>(await SendAsync(HttpMethod.Post, $"{Base(desktop)}/no-known-allergies", token, null))).Notice);
        Assert.Equal(webWrites, await EventsSinceAsync(clinician.Id, desktop, since));
        Assert.Equal("No known allergies.", (await AnswerAsync<NoKnownAllergiesSaved>(await SendAsync(HttpMethod.Post, $"{Base(desktop)}/no-known-allergies", token, null))).Notice);
        var lists = await ReadAsync<ChartListsAnswer>($"{Base(desktop)}/lists", token);
        Assert.Equal(("none-known", "Dr. Desktop None Known"), (lists.AllergyStatus, lists.NoKnownAllergiesRecordedBy));

        var other = await apps.InsertPatientAsync("Synthetic", "Allergicdesk");
        await apps.AssignAsync(clinician, other);
        await apps.InsertAllergyAsync(other, "Penicillin G");
        using var refused = await SendAsync(HttpMethod.Post, $"{Base(other)}/no-known-allergies", token, null);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("An allergy is already recorded.", (await refused.Content.ReadFromJsonAsync<Refusal>(JsonSerializerOptions.Web, Cancel))!.Problem);
    }

    // Another patient's entry, set or readings named under this patient's ID: nothing of theirs is read, shown, changed
    // or recorded, whichever patient's chart the clinician has open.
    [Fact]
    public async Task Another_patients_entry_set_and_readings_are_refused_under_this_patients_id()
    {
        var (clinician, mine, token, session) = await PanelPatientAsync("Dr. Desktop Two Charts", "Mineofmine");
        var theirs = await apps.InsertPatientAsync("Synthetic", "Theirsoftheirs");
        await apps.AssignAsync(clinician, theirs);
        var now = await apps.Database.NowAsync();
        var at = now.AddMinutes(-15).ToString("yyyy-MM-ddTHH:mm:00");
        using (var recorded = await VitalTests.RecordAtAsync(session.Client, theirs, now.AddMinutes(-15).ToString("yyyy-MM-ddTHH:mm"),
            (VitalTests.Systolic, "140"), (VitalTests.Diastolic, "90")))
        {
            Assert.Equal(HttpStatusCode.OK, recorded.StatusCode);
        }

        var entry = await AnswerAsync<ChartEntrySaved>(await SendAsync(HttpMethod.Post, $"{Base(theirs)}/lists/allergies/entry", token,
            new { name = "Peanut", status = "active" }));
        var theirReadings = (await ReadAsync<VitalSetAnswer>($"{Base(theirs)}/vitals/set?at={at}", token)).Readings.Select(r => r.Id).ToArray();
        Assert.Single(theirReadings);
        var states = await VitalTests.StatesAsync(apps, theirs);
        var since = DateTimeOffset.UtcNow;

        using (var form = await SendAsync(HttpMethod.Get, $"{Base(mine)}/lists/allergies/entry/{entry.Id}", token, null))
        {
            Assert.Equal(HttpStatusCode.NotFound, form.StatusCode);
        }

        using (var change = await SendAsync(HttpMethod.Post, $"{Base(mine)}/lists/allergies/entry/{entry.Id}", token,
            new { name = "Peanut", status = "resolved" }))
        {
            Assert.Equal(HttpStatusCode.NotFound, change.StatusCode);
        }

        // A new entry sent with their entry's ID as its own: refused by the database, nothing moved.
        using (var moved = await SendAsync(HttpMethod.Post, $"{Base(mine)}/lists/allergies/entry", token,
            new { name = "Peanut", status = "resolved", newEntryId = entry.Id }))
        {
            Assert.Equal(HttpStatusCode.Conflict, moved.StatusCode);
        }

        Assert.Empty((await ReadAsync<VitalSetAnswer>($"{Base(mine)}/vitals/set?at={at}", token)).Readings);
        var errors = await ProblemsAsync(await SendAsync(HttpMethod.Post, $"{Base(mine)}/vitals/set/in-error?at={at}", token,
            new { chosen = theirReadings, reason = "Synthetic: not this patient's" }));
        Assert.Equal(["Select at least one reading."], errors["chosen"]);

        Assert.Equal(["active " + theirs], await apps.QueryAsync(
            "SELECT clinical_status || ' ' || patient_id FROM ehr.allergy_intolerances WHERE id = @id", ("id", entry.Id)));
        Assert.Equal(states, await VitalTests.StatesAsync(apps, theirs));
        Assert.Empty(await EventsSinceAsync(clinician.Id, theirs, since));
        Assert.DoesNotContain(await EventsSinceAsync(clinician.Id, mine, since), e => !e.StartsWith("read ", StringComparison.Ordinal));
    }

    // Sensitive entries: left out of the lists and their history, counted, unless asked for, which is recorded as a read of
    // sensitive items; the form for a sensitive entry is recorded as the page records it, a read of sensitive items.
    [Fact]
    public async Task Sensitive_entries_are_hidden_unless_asked_for_and_recorded_as_the_pages_record_them()
    {
        var (clinician, desktop, token, session) = await PanelPatientAsync("Dr. Desktop Sensitive", "Sensitivedesk");
        var web = await apps.InsertPatientAsync("Synthetic", "Sensitiveweb");
        await apps.AssignAsync(clinician, web);
        var ids = new Dictionary<Guid, Guid>();
        foreach (var patient in new[] { desktop, web })
        {
            ids[patient] = (await AnswerAsync<ChartEntrySaved>(await SendAsync(HttpMethod.Post, $"{Base(patient)}/lists/medications/entry", token,
                new { name = "sertraline 50 MG Oral Tablet", status = "active", sensitive = true }))).Id;
        }

        var since = DateTimeOffset.UtcNow;
        var lists = await ReadAsync<ChartListsAnswer>($"{Base(desktop)}/lists", token);
        Assert.Equal((0, 1), (lists.Medications.Count, lists.SensitiveHidden));
        var history = await ReadAsync<ChartHistoryAnswer>($"{Base(desktop)}/lists/history", token);
        Assert.Equal((0, 1, false), (history.Changes.Count, history.SensitiveHidden, history.SensitiveShown));
        Assert.Equal(["read patients chart", "read patients lists"], await EventsSinceAsync(clinician.Id, desktop, since));

        since = DateTimeOffset.UtcNow;
        Assert.Single((await ReadAsync<ChartListsAnswer>($"{Base(desktop)}/lists?sensitive=true", token)).Medications);
        Assert.Single((await ReadAsync<ChartHistoryAnswer>($"{Base(desktop)}/lists/history?sensitive=true", token)).Changes);
        Assert.Equal(["read_sensitive patients chart", "read_sensitive patients lists"], await EventsSinceAsync(clinician.Id, desktop, since));

        // The form for a sensitive entry, as the page's.
        since = DateTimeOffset.UtcNow;
        using (var page = await session.Client.GetAsync($"/patients/{web}/medications/{ids[web]}", Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        }

        var webEvents = await EventsSinceAsync(clinician.Id, web, since);
        since = DateTimeOffset.UtcNow;
        Assert.True((await ReadAsync<ChartEntryAnswer>($"{Base(desktop)}/lists/medications/entry/{ids[desktop]}", token)).Fields.Sensitive);
        Assert.Equal(webEvents, await EventsSinceAsync(clinician.Id, desktop, since));
        Assert.Equal(["read_sensitive patients lists"], webEvents);
    }

    // The code search: the page's options, a diagnosis with its code; nothing about a patient, nothing recorded.
    [Fact]
    public async Task The_code_search_offers_the_pages_options_and_records_nothing()
    {
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Codes", StaffRoles.Clinician);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);

        var conditions = await ReadAsync<List<CodeOption>>("/api/desktop/patients/codes?kind=condition&q=e11.9", token);
        Assert.Contains(new CodeOption("Type 2 diabetes mellitus without complications", "E11.9"), conditions);
        var allergens = await ReadAsync<List<CodeOption>>("/api/desktop/patients/codes?kind=allergen&q=penicillin", token);
        Assert.Contains(new CodeOption("Penicillin G", null), allergens);
        Assert.Empty(await ReadAsync<List<CodeOption>>("/api/desktop/patients/codes?kind=order-lab&q=cbc", token));
        Assert.Empty(await ReadAsync<List<CodeOption>>("/api/desktop/patients/codes?kind=condition&q=e", token));
        Assert.Equal(0, await apps.AuditEventsAsync(AuditActions.Read, actorId: clinician.Id));
    }

    // An administrator's token is refused, as at every patients route.
    [Fact]
    public async Task An_administrators_token_is_refused()
    {
        var admin = await apps.CreateStaffAsync("Desktop Lists Admin", StaffRoles.Admin);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, admin);
        var patient = await apps.InsertPatientAsync("Synthetic", "Adminlists");

        foreach (var path in new[] { $"{Base(patient)}/vitals", $"{Base(patient)}/lists", "/api/desktop/patients/codes?kind=condition&q=essential" })
        {
            using var refused = await SendAsync(HttpMethod.Get, path, token, null);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }
    }

    // The events without `count` of the one named, which must be among them.
    static List<string> Without(List<string> events, string one, int count)
    {
        for (var i = 0; i < count; i++)
        {
            Assert.True(events.Remove(one), $"No {one} in {string.Join(", ", events)}");
        }

        return events;
    }

    // "action table part" for each event by the account about the patient since the moment given, sorted.
    async Task<List<string>> EventsSinceAsync(Guid actor, Guid patient, DateTimeOffset since) => await apps.QueryAsync(
        """
        SELECT action || ' ' || coalesce(table_name, '-') || coalesce(' ' || part, '') FROM ehr.audit_events
        WHERE actor_id = @a AND patient_id = @p AND occurred_at >= @since ORDER BY 1
        """,
        ("a", actor), ("p", patient), ("since", since));

    // "table part" for each read of the patient by the account since the moment given, sorted.
    async Task<List<string>> ReadsSinceAsync(Guid actor, Guid patient, DateTimeOffset since) => await apps.QueryAsync(
        """
        SELECT table_name || ' ' || coalesce(part, 'none') FROM ehr.audit_events
        WHERE actor_id = @a AND patient_id = @p AND action = ANY(@reads) AND occurred_at >= @since ORDER BY 1
        """,
        ("a", actor), ("p", patient), ("reads", AuditActions.Reads), ("since", since));

    Task<T> ReadAsync<T>(string path, string token) => DesktopPatientsApiTests.ReadAsync<T>(apps.OnPrem, path, token);

    async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string token, object? body)
    {
        using var request = new HttpRequestMessage(method, path)
        {
            Content = body is null ? null : JsonContent.Create(body, options: JsonSerializerOptions.Web),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await CreateClient(apps.OnPrem).SendAsync(request, Cancel);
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
