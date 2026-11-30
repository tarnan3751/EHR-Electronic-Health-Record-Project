using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Ehr.Data.Accounts;
using Ehr.Data.Audit;
using Ehr.Testing;
using Ehr.Web.Api.Desktop;
using Ehr.Web.Areas.Clinical.Pages.Patients.Notes;
using Ehr.Web.CloudAudit;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Ehr.Web.Tests.Browser;
using static Ehr.Web.Tests.NoteAddendumTests;

namespace Ehr.Web.Tests;

// The desktop's notes API (Api/Desktop/DesktopNotesApi.cs) where it refuses: writes the database refuses at the same
// moment, another clinician's draft, another patient's note or draft under this patient's path, emergency access,
// off-site and with the clinic's server cut off, a recorded visit's draft, a draft whose dictation waits, a retried
// signature, and sensitivity the pages refuse. Each as the pages answer it, with their words. All data is synthetic.
public class DesktopNotesApiRefusalTests(WebApps apps) : IClassFixture<WebApps>
{
    static string Notes(Guid patient) => $"/api/desktop/patients/{patient}/notes";

    static string Note(Guid patient, Guid note) => $"{Notes(patient)}/{note}";

    static string Draft(Guid patient, Guid draft) => $"{Notes(patient)}/drafts/{draft}";

    const string Missing = "This draft isn't available. Check that the patient is in My patients and the draft is yours.";

    // A clinician with a patient on their panel, signed in on the web and on the desktop.
    async Task<(StaffAccount Clinician, Session Session, string Token, Guid Patient)> OnPanelAsync(string name, string family)
    {
        var clinician = await apps.CreateStaffAsync(name, StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", family);
        await apps.AssignAsync(clinician, patient);
        return (clinician, await SignInAsync(apps.OnPrem, clinician), await apps.DesktopSignInAsync(apps.OnPrem, clinician), patient);
    }

    // A draft saved and reviewed as the editor does it, ready to sign at version 2.
    static async Task<Guid> ReviewedDraftAsync(HttpClient client, Guid patient)
    {
        using var created = await PostFormAsync(client, $"/patients/{patient}?handler=NewNote", $"/patients/{patient}");
        var (path, token) = (PathOf(created), Token(await ReadAsync(created)));
        using var request = new HttpRequestMessage(HttpMethod.Post, path + "?handler=Review");
        request.Headers.Add("HX-Request", "true");
        request.Content = Form([("__RequestVerificationToken", token), ("Version", 1), ("Subjective", Subjective), ("Objective", Objective),
            ("Assessment", "Synthetic assessment: viral illness."), ("Plan", "Synthetic plan: rest and follow-up.")]);
        using var reviewed = await client.SendAsync(request, Cancel);
        Assert.Equal(HttpStatusCode.OK, reviewed.StatusCode);
        return Guid.Parse(path.Split('/')[^1]);
    }

    // Signatures at the same moment, and a signature racing a discard: each answered as the page answers it, a 200 or
    // the page's 409 with its words when the database refused the loser, never a 500.
    [Fact]
    public async Task Writes_the_database_refuses_at_the_same_moment_are_the_pages_409_never_a_500()
    {
        var (clinician, session, token, patient) = await OnPanelAsync("Dr. Desktop Race", "Racedesk");
        var answers = new List<(HttpStatusCode Status, string Body)>();
        var signedRounds = 0;
        for (var round = 0; round < 4; round++)
        {
            var draft = await ReviewedDraftAsync(session.Client, patient);
            var sign = (Draft(patient, draft) + "/sign", (object)new { version = 2, confirmed = true });
            (string Path, object Body)[] racing = round % 2 == 0 ? [sign, sign] : [sign, (Draft(patient, draft) + "/discard", new { version = 2 })];
            var responses = await Task.WhenAll(racing.Select(each => PostAsync(apps.OnPrem, each.Path, token, each.Body)));
            var bodies = new List<(HttpStatusCode Status, string Body)>();
            foreach (var response in responses)
            {
                using (response)
                {
                    bodies.Add((response.StatusCode, await response.Content.ReadAsStringAsync(Cancel)));
                }
            }

            Assert.Contains(bodies, b => b.Status == HttpStatusCode.OK);
            if (bodies.Any(b => b.Status == HttpStatusCode.OK && b.Body.Contains("noteId", StringComparison.Ordinal)))
            {
                signedRounds++;
            }

            answers.AddRange(bodies);
        }

        // A 200, or a refusal as the pages give it: the page's 409 when the database refused the loser, the draft gone or
        // signed when the other came first. Never a 500.
        Assert.All(answers, a => Assert.True(a.Status is HttpStatusCode.OK or HttpStatusCode.Conflict or HttpStatusCode.NotFound, $"{(int)a.Status}: {a.Body}"));
        Assert.All(answers.Where(a => a.Status == HttpStatusCode.Conflict), a => Assert.Contains(
            JsonSerializer.Deserialize<Refusal>(a.Body, JsonSerializerOptions.Web)!.Problem,
            new[] { NoteWriteExceptionFilter.Message, "This note is signed.", "This draft changed elsewhere. It's shown here as it is now. Check it before discarding it." }));
        Assert.Equal([signedRounds.ToString(System.Globalization.CultureInfo.InvariantCulture)],
            await apps.QueryAsync("SELECT count(*)::text FROM ehr.clinical_notes WHERE patient_id = @p", ("p", patient)));
        Assert.Equal(signedRounds, await apps.AuditEventsAsync(AuditActions.SignNote, actorId: clinician.Id, patientId: patient));
    }

    // A colleague with the patient on their panel too: the author's draft is no draft of theirs, as on the pages.
    [Fact]
    public async Task A_colleagues_draft_is_nobodys_to_read_sign_or_discard()
    {
        var (_, session, _, patient) = await OnPanelAsync("Dr. Desktop Author", "Authordesk");
        var draft = await ReviewedDraftAsync(session.Client, patient);
        var colleague = await apps.CreateStaffAsync("Dr. Desktop Colleague Two", StaffRoles.Clinician);
        await apps.AssignAsync(colleague, patient);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, colleague);

        await AssertRefusedAsync(await SendAsync(apps.OnPrem, HttpMethod.Get, Draft(patient, draft), token, null), HttpStatusCode.NotFound, Missing);
        await AssertRefusedAsync(await PostAsync(apps.OnPrem, Draft(patient, draft) + "/sign", token, new { version = 2, confirmed = true }), HttpStatusCode.NotFound, Missing);
        await AssertRefusedAsync(await PostAsync(apps.OnPrem, Draft(patient, draft) + "/discard", token, new { version = 2 }), HttpStatusCode.NotFound, Missing);
        Assert.Empty((await DesktopPatientsApiTests.ReadAsync<NotesAnswer>(apps.OnPrem, Notes(patient), token)).Drafts);
        Assert.Equal(["f|f"], await apps.QueryAsync(
            "SELECT concat_ws('|', d.discarded_at IS NOT NULL, EXISTS (SELECT 1 FROM ehr.clinical_notes n WHERE n.draft_id = d.id)) FROM ehr.clinical_drafts d WHERE d.id = @d",
            ("d", draft)));
        Assert.Equal(0, await apps.AuditEventsAsync(AuditActions.SignNote, actorId: colleague.Id));
    }

    // Patient B's note, draft, addendum or summary under patient A's path: not found on every write, nothing written.
    [Fact]
    public async Task Another_patients_note_or_draft_under_this_patients_path_is_not_found_and_nothing_is_written()
    {
        var (clinician, session, token, a) = await OnPanelAsync("Dr. Desktop Two Patients", "Patientadesk");
        var b = await apps.InsertPatientAsync("Synthetic", "Patientbdesk");
        await apps.AssignAsync(clinician, b);
        var noteB = await SignedNoteAsync(session.Client, b);
        using (var added = await AddAsync(session.Client, b, noteB, "Synthetic addendum of B."))
        {
            Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        }

        using (var released = await VisitSummaryTests.ReleaseAsync(session.Client, b, noteB))
        {
            Assert.Equal(HttpStatusCode.OK, released.StatusCode);
        }

        var draftB = await ReviewedDraftAsync(session.Client, b);
        var noteA = await SignedNoteAsync(session.Client, a);
        var addendumB = Guid.Parse((await apps.QueryAsync("SELECT id::text FROM ehr.note_addenda WHERE patient_id = @p", ("p", b))).Single());
        var summaryB = await VisitSummaryTests.StandingAsync(apps, b);
        var writes = await WritesAsync(clinician.Id);

        foreach (var (path, body) in new (string, object)[]
        {
            (Draft(a, draftB) + "/sign", new { version = 2, confirmed = true }), (Draft(a, draftB) + "/discard", new { version = 2 }),
            (Note(a, noteB) + "/addenda", new { text = "Synthetic." }), (Note(a, noteB) + "/sensitivity", new { mark = true, reason = "Synthetic reason." }),
            (Note(a, noteB) + "/summaries", new { talkedAbout = "a", found = "b", nextSteps = "c" }),
            (Note(a, noteB) + $"/summaries/{summaryB}/withdraw", new { reason = "Synthetic reason." }),
            (Note(a, noteA) + "/sensitivity", new { mark = true, reason = "Synthetic reason.", addendum = addendumB }),
            (Note(a, noteA) + $"/summaries/{summaryB}/withdraw", new { reason = "Synthetic reason." }),
        })
        {
            using var response = await PostAsync(apps.OnPrem, path, token, body);
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{path}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Cancel)}");
        }

        Assert.Equal(writes, await WritesAsync(clinician.Id));
        Assert.Equal(["f|f"], await apps.QueryAsync(
            "SELECT concat_ws('|', d.discarded_at IS NOT NULL, EXISTS (SELECT 1 FROM ehr.clinical_notes n WHERE n.draft_id = d.id)) FROM ehr.clinical_drafts d WHERE d.id = @d",
            ("d", draftB)));
    }

    // Under emergency access a draft can be neither signed nor discarded: drafts are their author's, on their panel.
    [Fact]
    public async Task Under_emergency_access_a_draft_is_neither_signed_nor_discarded()
    {
        var (_, session, _, patient) = await OnPanelAsync("Dr. Desktop Draft Owner", "Glassdraftdesk");
        var draft = await ReviewedDraftAsync(session.Client, patient);
        var covering = await apps.CreateStaffAsync("Dr. Desktop Glass Draft", StaffRoles.Clinician);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, covering);
        using (var started = await PostAsync(apps.OnPrem, $"/api/desktop/patients/{patient}/emergency-access", token, new { reason = EmergencyAccessFlows.Reason }))
        {
            Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        }

        await AssertRefusedAsync(await PostAsync(apps.OnPrem, Draft(patient, draft) + "/sign", token, new { version = 2, confirmed = true }), HttpStatusCode.NotFound, Missing);
        await AssertRefusedAsync(await PostAsync(apps.OnPrem, Draft(patient, draft) + "/discard", token, new { version = 2 }), HttpStatusCode.NotFound, Missing);
        Assert.Equal(0, await apps.AuditEventsAsync(AuditActions.SignNote, actorId: covering.Id));
    }

    // Off-site the cloud app answers the reads from its copy, naming it, their reads reaching the clinic's log through
    // its queue; it forwards the writes, and with the clinic's server cut off each is a 503 saying so.
    [Fact]
    public async Task Off_site_the_reads_come_from_the_cloud_copy_and_the_writes_are_forwarded_or_refused()
    {
        var (clinician, session, token, patient) = await OnPanelAsync("Dr. Desktop Notes Away", "Awaynotesdesk");
        var note = await SignedNoteAsync(session.Client, patient);
        var draft = await ReviewedDraftAsync(session.Client, patient);
        var forwarded = apps.Forwarded.Count;

        var list = await DesktopPatientsApiTests.ReadAsync<NotesAnswer>(apps.Cloud, Notes(patient), token);
        var view = await DesktopPatientsApiTests.ReadAsync<NoteAnswer>(apps.Cloud, Note(patient, note), token);
        var shown = await DesktopPatientsApiTests.ReadAsync<DraftAnswer>(apps.Cloud, Draft(patient, draft), token);
        await apps.ShipCloudAuditAsync();
        Assert.Equal([AuditSources.Cloud, AuditSources.Cloud, AuditSources.Cloud], new[] { list.Copy.Site, view.Copy.Site, shown.Copy.Site });
        Assert.DoesNotContain(apps.Forwarded.Skip(forwarded), request => request.Contains("/notes", StringComparison.Ordinal));
        Assert.Contains("clinical_notes visit-note", await apps.QueryAsync(
            "SELECT DISTINCT table_name || ' ' || part FROM ehr.audit_events WHERE actor_id = @a AND patient_id = @p AND source = 'cloud' AND action = 'read'",
            ("a", clinician.Id), ("p", patient)));

        using (var added = await PostAsync(apps.Cloud, Note(patient, note) + "/addenda", token, new { text = "Synthetic addendum from away." }))
        {
            Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        }

        Assert.Contains($"POST {Note(patient, note)}/addenda", apps.Forwarded.Skip(forwarded));
        Assert.Single(await AddendaAsync(apps, patient));

        Assert.False(await apps.CloudCutOff.Services.GetRequiredService<CloudAuditShipper>().ShipAsync(Cancel));
        using var refused = await PostAsync(apps.CloudCutOff, Draft(patient, draft) + "/sign", token, new { version = 2, confirmed = true });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        Assert.Equal("""{"problem":"Not saved. The clinic's server can't be reached."}""", await refused.Content.ReadAsStringAsync(Cancel));
    }

    // A recorded visit's draft whose transcript is kept: off-site it says so and isn't discarded (UC 23); at the clinic
    // it is.
    [Fact]
    public async Task A_recorded_visits_draft_is_discarded_only_at_the_clinic()
    {
        apps.Dictation.Reset();
        var d = await AmbientFlows.DraftAsync(apps);
        var patient = d.Listening.Patient;
        var token = await apps.DesktopTokenAsync();

        var away = await DesktopPatientsApiTests.ReadAsync<DraftAnswer>(apps.Cloud, Draft(patient, d.Draft), token);
        var here = await DesktopPatientsApiTests.ReadAsync<DraftAnswer>(apps.OnPrem, Draft(patient, d.Draft), token);
        Assert.Equal((true, false), (away.DiscardAtTheClinic, here.DiscardAtTheClinic));

        await AssertFieldAsync(await PostAsync(apps.Cloud, Draft(patient, d.Draft) + "/discard", token, new { version = here.Version }), "draft", "Finish this review at the clinic.");
        Assert.Equal(["false"], await apps.QueryAsync("SELECT (discarded_at IS NOT NULL)::text FROM ehr.clinical_drafts WHERE id = @d", ("d", d.Draft)));

        using var discarded = await PostAsync(apps.OnPrem, Draft(patient, d.Draft) + "/discard", token, new { version = here.Version });
        Assert.Equal(HttpStatusCode.OK, discarded.StatusCode);
    }

    // A dictation still waiting for its review holds the signature, with the Confirm page's words.
    [Fact]
    public async Task A_draft_whose_dictation_waits_is_refused_signing_with_the_pages_words()
    {
        var dictated = await DictationProposalTests.DictateAsync(apps);
        var token = await apps.DesktopTokenAsync();

        var draft = await DesktopPatientsApiTests.ReadAsync<DraftAnswer>(apps.OnPrem, Draft(dictated.Patient, dictated.Draft), token);
        Assert.NotEmpty(draft.SigningProblems);

        using var refused = await PostAsync(apps.OnPrem, Draft(dictated.Patient, dictated.Draft) + "/sign", token, new { version = draft.Version, confirmed = true });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var errors = (await refused.Content.ReadFromJsonAsync<JsonElement>(JsonSerializerOptions.Web, Cancel)).GetProperty("errors");
        Assert.Equal(draft.SigningProblems, errors.GetProperty("confirmed").EnumerateArray().Select(e => e.GetString()!));
    }

    // Signed as sensitive, a retry that clears "Sensitive" can't change it; a sensitive note read by its ID is a recorded
    // view of sensitive items.
    [Fact]
    public async Task A_retried_signature_cant_change_sensitivity_and_a_sensitive_note_read_is_recorded_so()
    {
        var (clinician, session, token, patient) = await OnPanelAsync("Dr. Desktop Retry", "Retrydesk");
        var draft = await ReviewedDraftAsync(session.Client, patient);

        using var signed = await PostAsync(apps.OnPrem, Draft(patient, draft) + "/sign", token, new { version = 2, confirmed = true, sensitive = true });
        var note = (await signed.Content.ReadFromJsonAsync<DraftSigned>(JsonSerializerOptions.Web, Cancel))!.NoteId;
        await AssertRefusedAsync(await PostAsync(apps.OnPrem, Draft(patient, draft) + "/sign", token, new { version = 2, confirmed = true, sensitive = false }),
            HttpStatusCode.Conflict, "This note is already signed, as sensitive.");

        var before = await apps.AuditEventsAsync(AuditActions.ReadSensitive, actorId: clinician.Id, patientId: patient);
        var view = await DesktopPatientsApiTests.ReadAsync<NoteAnswer>(apps.OnPrem, Note(patient, note), token);
        Assert.True(view.Note.Sensitive);
        Assert.Equal(before + 1, await apps.AuditEventsAsync(AuditActions.ReadSensitive, actorId: clinician.Id, patientId: patient));
    }

    // An addendum of another note isn't this note's; one sensitive with its note can't be unmarked on its own.
    [Fact]
    public async Task Sensitivity_refuses_another_notes_addendum_and_one_sensitive_with_its_note()
    {
        var (_, session, token, patient) = await OnPanelAsync("Dr. Desktop Inherit", "Inheritdesk");
        var plain = await SignedNoteAsync(session.Client, patient);
        var sensitive = await SignedNoteAsync(session.Client, patient, sensitive: true);
        using (var added = await AddAsync(session.Client, patient, sensitive, "Synthetic addendum of a sensitive note."))
        {
            Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        }

        var addendum = Guid.Parse((await apps.QueryAsync("SELECT id::text FROM ehr.note_addenda WHERE note_id = @n", ("n", sensitive))).Single());

        await AssertRefusedAsync(await PostAsync(apps.OnPrem, Note(patient, plain) + "/sensitivity", token, new { mark = false, reason = "Synthetic reason.", addendum }),
            HttpStatusCode.NotFound, "This note is unavailable.");
        await AssertRefusedAsync(await PostAsync(apps.OnPrem, Note(patient, sensitive) + "/sensitivity", token, new { mark = false, reason = "Synthetic reason.", addendum }),
            HttpStatusCode.Conflict, "This can't be unmarked. The note is sensitive, or it was already unmarked.");
    }

    // "action table" for each event by the account that isn't a read, sorted.
    Task<List<string>> WritesAsync(Guid actor) => apps.QueryAsync(
        "SELECT action || ' ' || coalesce(table_name, '-') FROM ehr.audit_events WHERE actor_id = @a AND NOT action = ANY(@reads) ORDER BY 1",
        ("a", actor), ("reads", AuditActions.Reads));

    static async Task AssertRefusedAsync(HttpResponseMessage response, HttpStatusCode status, string problem)
    {
        using (response)
        {
            Assert.True(response.StatusCode == status, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Cancel)}");
            Assert.Equal(problem, (await response.Content.ReadFromJsonAsync<Refusal>(JsonSerializerOptions.Web, Cancel))!.Problem);
        }
    }

    static async Task AssertFieldAsync(HttpResponseMessage response, string field, string problem)
    {
        using (response)
        {
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Cancel)}");
            var errors = (await response.Content.ReadFromJsonAsync<JsonElement>(JsonSerializerOptions.Web, Cancel)).GetProperty("errors");
            Assert.Equal([problem], errors.GetProperty(field).EnumerateArray().Select(e => e.GetString()));
        }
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
}
