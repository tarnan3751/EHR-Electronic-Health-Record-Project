using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Ehr.Data.Accounts;
using Ehr.Data.Audit;
using Ehr.Testing;
using Ehr.Web.Api.Desktop;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;
using static Ehr.Web.Tests.Browser;
using static Ehr.Web.Tests.NoteAddendumTests;

namespace Ehr.Web.Tests;

// The desktop's note editor through the notes API (Api/Desktop/DesktopNotesApi.cs): "New note", the draft as the Edit
// page opens it, saving it with the page's version check and words, "Sign note…" and then signing, and the vital signs
// for Objective. Each by the page's rule, recorded as the page records it. All data is synthetic.
public class DesktopNoteEditorApiTests(WebApps apps) : IClassFixture<WebApps>
{
    static string Notes(Guid patient) => $"/api/desktop/patients/{patient}/notes";

    static string Draft(Guid patient, Guid draft) => $"{Notes(patient)}/drafts/{draft}";

    async Task<(StaffAccount Clinician, Session Session, string Token, Guid Web, Guid Desktop)> ClinicAsync(string name)
    {
        var clinician = await apps.CreateStaffAsync(name, StaffRoles.Clinician);
        var web = await apps.InsertPatientAsync("Synthetic", "Editorweb");
        var desktop = await apps.InsertPatientAsync("Synthetic", "Editordesk");
        await apps.AssignAsync(clinician, web);
        await apps.AssignAsync(clinician, desktop);
        return (clinician, await SignInAsync(apps.OnPrem, clinician), await apps.DesktopSignInAsync(apps.OnPrem, clinician), web, desktop);
    }

    static object Sections(long version, bool review = false, string? template = null) => new
    {
        version,
        subjective = Subjective,
        objective = Objective,
        assessment = "Synthetic assessment: viral illness.",
        plan = "Synthetic plan: rest and follow-up.",
        noteTemplateCode = template,
        review,
    };

    // New note, opened, saved, "Sign note…", signed: a note, as the web editor makes one, with the same records.
    [Fact]
    public async Task A_note_is_started_written_saved_and_signed_as_the_editor_does_it()
    {
        var clinic = await ClinicAsync("Dr. Desktop Editor");

        var since = DateTimeOffset.UtcNow;
        using (var created = await PostFormAsync(clinic.Session.Client, $"/patients/{clinic.Web}?handler=NewNote", $"/patients/{clinic.Web}"))
        {
            Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        }

        var webWrites = await WritesSinceAsync(clinic.Clinician.Id, clinic.Web, since);
        var started = await AnswerAsync<DraftStarted>(await PostAsync(Notes(clinic.Desktop) + "/drafts", clinic.Token, null));
        Assert.Equal(1, started.Version);
        Assert.Equal(webWrites, await WritesSinceAsync(clinic.Clinician.Id, clinic.Desktop, since));

        var editor = await DesktopPatientsApiTests.ReadAsync<EditorAnswer>(apps.OnPrem, Draft(clinic.Desktop, started.Id) + "/edit", clinic.Token);
        Assert.Equal((started.Id, 1L, "sections", "", false, true), (editor.Id, editor.Version, editor.Origin, editor.Subjective, editor.DictationWaiting, editor.CanWrite));
        Assert.Equal(4, editor.Definitions.Count);
        Assert.NotEmpty(editor.VisitTypes);
        var type = editor.VisitTypes[0];
        Assert.StartsWith($"{type.Title}: ", type.Subjective, StringComparison.Ordinal);
        // Dictate is offered as the Dictate page decides: on the clinic's server with its dictation service set up, and
        // off-site while the clinic's server can be reached; with it cut off, not.
        Assert.True(editor.CanDictate);
        var away = await DesktopPatientsApiTests.ReadAsync<EditorAnswer>(apps.CloudCutOff, Draft(clinic.Desktop, started.Id) + "/edit", clinic.Token);
        Assert.False(away.CanDictate);

        // Saved, then saved again with the version it had before: the page's conflict, in its words.
        var saved = await AnswerAsync<DraftSaved>(await PostAsync(Draft(clinic.Desktop, started.Id) + "/save", clinic.Token, Sections(1, template: type.Code)));
        Assert.Equal((2L, 0), (saved.Version, saved.Problems.Count));
        await AssertRefusedAsync(await PostAsync(Draft(clinic.Desktop, started.Id) + "/save", clinic.Token, Sections(1)), HttpStatusCode.Conflict,
            "This draft changed elsewhere. Open the saved draft in another tab and compare before saving again.");
        var reopened = await DesktopPatientsApiTests.ReadAsync<EditorAnswer>(apps.OnPrem, Draft(clinic.Desktop, started.Id) + "/edit", clinic.Token);
        Assert.Equal((2L, Subjective, type.Code), (reopened.Version, reopened.Subjective, reopened.NoteTemplateCode));

        // A blank section can be saved but not signed: "Sign note…" says so in the Confirm page's words.
        var blank = await AnswerAsync<DraftSaved>(await PostAsync(Draft(clinic.Desktop, started.Id) + "/save", clinic.Token,
            new { version = 2, subjective = Subjective, objective = "", assessment = "a", plan = "p", review = true }));
        Assert.Equal(["Objective is required."], blank.Problems);

        var ready = await AnswerAsync<DraftSaved>(await PostAsync(Draft(clinic.Desktop, started.Id) + "/save", clinic.Token, Sections(blank.Version, review: true)));
        Assert.Empty(ready.Problems);
        var signed = await AnswerAsync<DraftSigned>(await PostAsync(Draft(clinic.Desktop, started.Id) + "/sign", clinic.Token,
            new { version = ready.Version, confirmed = true }));
        var view = await DesktopPatientsApiTests.ReadAsync<NoteAnswer>(apps.OnPrem, $"{Notes(clinic.Desktop)}/{signed.NoteId}", clinic.Token);
        Assert.Equal(Subjective, view.Note.Sections[0].Text);
        await AssertRefusedAsync(await SendAsync(apps.OnPrem, HttpMethod.Get, Draft(clinic.Desktop, started.Id) + "/edit", clinic.Token, null),
            HttpStatusCode.Conflict, "This note is signed.");
    }

    // The editor's read and save record what the Edit page's do.
    [Fact]
    public async Task Opening_and_saving_a_draft_is_recorded_as_the_edit_page_records_it()
    {
        var clinic = await ClinicAsync("Dr. Desktop Editor Records");
        var web = await AnswerAsync<DraftStarted>(await PostAsync(Notes(clinic.Web) + "/drafts", clinic.Token, null));
        var desk = await AnswerAsync<DraftStarted>(await PostAsync(Notes(clinic.Desktop) + "/drafts", clinic.Token, null));
        var webPath = $"/patients/{clinic.Web}/notes/drafts/{web.Id}";

        var since = DateTimeOffset.UtcNow;
        var page = await clinic.Session.Client.GetAsync(webPath, Cancel);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var webReads = await EventsSinceAsync(clinic.Clinician.Id, clinic.Web, since);
        await DesktopPatientsApiTests.ReadAsync<EditorAnswer>(apps.OnPrem, Draft(clinic.Desktop, desk.Id) + "/edit", clinic.Token);
        Assert.Equal(webReads, await EventsSinceAsync(clinic.Clinician.Id, clinic.Desktop, since));

        since = DateTimeOffset.UtcNow;
        using (var request = new HttpRequestMessage(HttpMethod.Post, webPath + "?handler=Save"))
        {
            request.Headers.Add("HX-Request", "true");
            request.Content = Form([("__RequestVerificationToken", Token(await page.Content.ReadAsStringAsync(Cancel))), ("Version", 1), ("Subjective", Subjective),
                ("Objective", Objective), ("Assessment", "a"), ("Plan", "p")]);
            using var saved = await clinic.Session.Client.SendAsync(request, Cancel);
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        }

        var webSave = await EventsSinceAsync(clinic.Clinician.Id, clinic.Web, since);
        await AnswerAsync<DraftSaved>(await PostAsync(Draft(clinic.Desktop, desk.Id) + "/save", clinic.Token,
            new { version = 1, subjective = Subjective, objective = Objective, assessment = "a", plan = "p" }));
        Assert.Equal(webSave, await EventsSinceAsync(clinic.Clinician.Id, clinic.Desktop, since));
    }

    // A draft last saved by the desktop's offline drafts (its plain text): opened as the Edit page opens it, all of it in
    // Subjective for its author to sort; once saved in four sections it can be signed.
    [Fact]
    public async Task A_draft_last_saved_offline_opens_with_its_text_in_subjective_and_can_then_be_signed()
    {
        var clinic = await ClinicAsync("Dr. Desktop Offline Text");
        var started = await AnswerAsync<DraftStarted>(await PostAsync(Notes(clinic.Desktop) + "/drafts", clinic.Token, null));
        using var desktop = CreateClient(apps.OnPrem);
        desktop.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", clinic.Token);
        using (var pushed = await desktop.PostAsJsonAsync("/api/desktop/drafts/push",
            new { Key = Guid.NewGuid(), Id = started.Id, PatientId = clinic.Desktop, BaseVersion = 1, Body = "Synthetic text typed offline." }, Cancel))
        {
            Assert.Equal("applied", (await pushed.Content.ReadFromJsonAsync<JsonElement>(JsonSerializerOptions.Web, Cancel)).GetProperty("outcome").GetString());
        }

        var editor = await DesktopPatientsApiTests.ReadAsync<EditorAnswer>(apps.OnPrem, Draft(clinic.Desktop, started.Id) + "/edit", clinic.Token);
        Assert.Equal(("body", "Synthetic text typed offline.", ""), (editor.Origin, editor.Subjective, editor.Objective));
        var unsorted = await AnswerAsync<DraftSaved>(await PostAsync(Draft(clinic.Desktop, started.Id) + "/save", clinic.Token,
            new { version = editor.Version, subjective = editor.Subjective, objective = "", assessment = "", plan = "", review = true }));
        Assert.Contains("Objective is required.", unsorted.Problems);
        var ready = await AnswerAsync<DraftSaved>(await PostAsync(Draft(clinic.Desktop, started.Id) + "/save", clinic.Token, Sections(unsorted.Version, review: true)));
        Assert.Empty(ready.Problems);
        await AnswerAsync<DraftSigned>(await PostAsync(Draft(clinic.Desktop, started.Id) + "/sign", clinic.Token, new { version = ready.Version, confirmed = true }));
    }

    // Off the panel (under emergency access) there is no New note, in the chart's words; another's draft is nobody's to
    // open, save or read vital signs for; the page's field rules come back by field.
    [Fact]
    public async Task The_editor_refuses_as_the_pages_do()
    {
        var clinic = await ClinicAsync("Dr. Desktop Editor Owner");
        var started = await AnswerAsync<DraftStarted>(await PostAsync(Notes(clinic.Desktop) + "/drafts", clinic.Token, null));
        var covering = await apps.CreateStaffAsync("Dr. Desktop Editor Covering", StaffRoles.Clinician);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, covering);
        await AnswerAsync<EmergencyAccessStarted>(await PostAsync($"/api/desktop/patients/{clinic.Desktop}/emergency-access", token, new { reason = EmergencyAccessFlows.Reason }));

        await AssertRefusedAsync(await PostAsync(Notes(clinic.Desktop) + "/drafts", token, null), HttpStatusCode.Forbidden, "To write a note, add this patient to My patients.");
        const string Missing = "This draft isn't available. Check that the patient is in My patients and the draft is yours.";
        await AssertRefusedAsync(await SendAsync(apps.OnPrem, HttpMethod.Get, Draft(clinic.Desktop, started.Id) + "/edit", token, null), HttpStatusCode.NotFound, Missing);
        await AssertRefusedAsync(await PostAsync(Draft(clinic.Desktop, started.Id) + "/save", token, Sections(1)), HttpStatusCode.NotFound, Missing);
        await AssertRefusedAsync(await SendAsync(apps.OnPrem, HttpMethod.Get, Draft(clinic.Desktop, started.Id) + "/vitals", token, null), HttpStatusCode.NotFound, Missing);
        Assert.Equal(0, await apps.AuditEventsAsync(AuditActions.Insert, actorId: covering.Id, table: "clinical_drafts"));

        using var tooLong = await PostAsync(Draft(clinic.Desktop, started.Id) + "/save", clinic.Token,
            new { version = 1, subjective = new string('a', 16_001), objective = "", assessment = "", plan = "" });
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        var errors = (await tooLong.Content.ReadFromJsonAsync<JsonElement>(JsonSerializerOptions.Web, Cancel)).GetProperty("errors");
        Assert.Contains("Subjective must be 16,000 characters or less.", errors.GetProperty("note").EnumerateArray().Select(e => e.GetString()));
    }

    // The latest day's vital signs, as the Edit page's Vitals handler gives them, recorded as it records them.
    [Fact]
    public async Task Vital_signs_for_objective_are_the_edit_pages()
    {
        var clinic = await ClinicAsync("Dr. Desktop Editor Vitals");
        await apps.InsertVisitAsync(clinic.Desktop, DateTimeOffset.UtcNow.AddHours(-1), reason: "Check-up", systolic: 124, diastolic: 78, heartRate: 70);
        await apps.InsertVisitAsync(clinic.Web, DateTimeOffset.UtcNow.AddHours(-1), reason: "Check-up", systolic: 124, diastolic: 78, heartRate: 70);
        var desk = await AnswerAsync<DraftStarted>(await PostAsync(Notes(clinic.Desktop) + "/drafts", clinic.Token, null));
        var web = await AnswerAsync<DraftStarted>(await PostAsync(Notes(clinic.Web) + "/drafts", clinic.Token, null));

        var since = DateTimeOffset.UtcNow;
        using var page = await clinic.Session.Client.GetAsync($"/patients/{clinic.Web}/notes/drafts/{web.Id}?handler=Vitals", Cancel);
        var expected = await page.Content.ReadFromJsonAsync<JsonElement>(JsonSerializerOptions.Web, Cancel);
        var webReads = await EventsSinceAsync(clinic.Clinician.Id, clinic.Web, since);
        var offer = await DesktopPatientsApiTests.ReadAsync<VitalsOffer>(apps.OnPrem, Draft(clinic.Desktop, desk.Id) + "/vitals", clinic.Token);

        Assert.Equal(expected.GetProperty("text").GetString(), offer.Text);
        Assert.Contains("124/78", offer.Text, StringComparison.Ordinal);
        Assert.True(offer.Today);
        Assert.Equal(webReads, await EventsSinceAsync(clinic.Clinician.Id, clinic.Desktop, since));
    }

    // The editor beside the offline drafts' sync, and what it refuses: a push the editor saved past is the sync's
    // conflict; a current push is a draft last saved offline, all its text in Subjective; a stale save, a signed draft's
    // and a discarded draft's are the page's 409, 409 and 404; and the author's own draft with the patient taken off
    // their panel is the chart's refusal, or, under emergency access, not theirs to save (404).
    [Fact]
    public async Task The_editor_against_the_offline_sync_and_its_refusals()
    {
        var clinic = await ClinicAsync("Dr. Desktop Editor Sync");
        using var desktop = CreateClient(apps.OnPrem);
        desktop.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", clinic.Token);
        async Task<string> PushAsync(Guid draft, long baseVersion, string body)
        {
            using var pushed = await desktop.PostAsJsonAsync("/api/desktop/drafts/push",
                new { Key = Guid.NewGuid(), Id = draft, PatientId = clinic.Desktop, BaseVersion = baseVersion, Body = body }, Cancel);
            return (await pushed.Content.ReadFromJsonAsync<JsonElement>(JsonSerializerOptions.Web, Cancel)).GetProperty("outcome").GetString()!;
        }

        var draft = await AnswerAsync<DraftStarted>(await PostAsync(Notes(clinic.Desktop) + "/drafts", clinic.Token, null));
        var saved = await AnswerAsync<DraftSaved>(await PostAsync(Draft(clinic.Desktop, draft.Id) + "/save", clinic.Token, Sections(1)));
        Assert.Equal("conflict", await PushAsync(draft.Id, 1, "Synthetic text typed offline, before the editor saved."));
        Assert.Equal("applied", await PushAsync(draft.Id, saved.Version, "Synthetic text typed offline, after."));
        var opened = await DesktopPatientsApiTests.ReadAsync<EditorAnswer>(apps.OnPrem, Draft(clinic.Desktop, draft.Id) + "/edit", clinic.Token);
        Assert.Equal(("body", "Synthetic text typed offline, after.", ""), (opened.Origin, opened.Subjective, opened.Objective));
        await AssertRefusedAsync(await PostAsync(Draft(clinic.Desktop, draft.Id) + "/save", clinic.Token, Sections(saved.Version)), HttpStatusCode.Conflict,
            "This draft changed elsewhere. Open the saved draft in another tab and compare before saving again.");

        var ready = await AnswerAsync<DraftSaved>(await PostAsync(Draft(clinic.Desktop, draft.Id) + "/save", clinic.Token, Sections(opened.Version, review: true)));
        await AnswerAsync<DraftSigned>(await PostAsync(Draft(clinic.Desktop, draft.Id) + "/sign", clinic.Token, new { version = ready.Version, confirmed = true }));
        await AssertRefusedAsync(await PostAsync(Draft(clinic.Desktop, draft.Id) + "/save", clinic.Token, Sections(ready.Version)), HttpStatusCode.Conflict,
            "This note is signed.");

        var gone = await AnswerAsync<DraftStarted>(await PostAsync(Notes(clinic.Desktop) + "/drafts", clinic.Token, null));
        await AnswerAsync<NoteChanged>(await PostAsync(Draft(clinic.Desktop, gone.Id) + "/discard", clinic.Token, new { version = gone.Version }));
        const string Missing = "This draft isn't available. Check that the patient is in My patients and the draft is yours.";
        await AssertRefusedAsync(await PostAsync(Draft(clinic.Desktop, gone.Id) + "/save", clinic.Token, Sections(gone.Version)), HttpStatusCode.NotFound, Missing);

        var off = await AnswerAsync<DraftStarted>(await PostAsync(Notes(clinic.Web) + "/drafts", clinic.Token, null));
        await AnswerAsync<PanelChange>(await PostAsync($"/api/desktop/patients/{clinic.Web}/unassign", clinic.Token, null));
        using (var refused = await PostAsync(Draft(clinic.Web, off.Id) + "/save", clinic.Token, Sections(off.Version)))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal(RefusalCodes.NotOnPanel, (await refused.Content.ReadFromJsonAsync<Refusal>(JsonSerializerOptions.Web, Cancel))!.Code);
        }

        await AnswerAsync<EmergencyAccessStarted>(await PostAsync($"/api/desktop/patients/{clinic.Web}/emergency-access", clinic.Token, new { reason = EmergencyAccessFlows.Reason }));
        await AssertRefusedAsync(await PostAsync(Draft(clinic.Web, off.Id) + "/save", clinic.Token, Sections(off.Version)), HttpStatusCode.NotFound, Missing);
    }

    async Task<List<string>> EventsSinceAsync(Guid actor, Guid patient, DateTimeOffset since) => await apps.QueryAsync(
        """
        SELECT action || ' ' || coalesce(table_name, '-') || ' ' || coalesce(part, '-') FROM ehr.audit_events
        WHERE actor_id = @a AND patient_id = @p AND occurred_at >= @since ORDER BY 1
        """,
        ("a", actor), ("p", patient), ("since", since));

    async Task<List<string>> WritesSinceAsync(Guid actor, Guid patient, DateTimeOffset since) =>
        [.. (await EventsSinceAsync(actor, patient, since)).Where(e => !AuditActions.Reads.Contains(e.Split(' ')[0]))];

    static async Task AssertRefusedAsync(HttpResponseMessage response, HttpStatusCode status, string problem)
    {
        using (response)
        {
            Assert.True(response.StatusCode == status, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Cancel)}");
            Assert.Equal(problem, (await response.Content.ReadFromJsonAsync<Refusal>(JsonSerializerOptions.Web, Cancel))!.Problem);
        }
    }

    Task<HttpResponseMessage> PostAsync(string path, string token, object? body) => SendAsync(apps.OnPrem, HttpMethod.Post, path, token, body);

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
