using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Ehr.Web.Api.Desktop;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;
using static Ehr.Web.Tests.Browser;

namespace Ehr.Web.Tests;

// A dictation's review through the desktop's notes API (Api/Desktop/DesktopNotesApi.cs): read as the Review page reads
// it, each field decided, the proposed orders and allergies dismissed, and the review completed into the draft, through
// the page's domain service (NoteReviews), with its words; and a recorded visit's, decided at the clinic only. All data is
// synthetic.
public class DesktopNoteReviewApiTests(WebApps apps) : IClassFixture<WebApps>
{
    static string Review(Guid patient, Guid draft, Guid review) => $"/api/desktop/patients/{patient}/notes/drafts/{draft}/reviews/{review}";

    [Fact]
    public async Task A_dictation_is_read_as_its_page_reads_it_decided_and_completed()
    {
        var web = await DictationProposalTests.DictateAsync(apps);
        var desk = await DictationProposalTests.DictateAsync(apps);
        var clinician = (await apps.ClinicianAsync()).Id;
        var token = await apps.DesktopTokenAsync();
        var path = Review(desk.Patient, desk.Draft, desk.Review);

        var since = DateTimeOffset.UtcNow;
        Assert.Equal(HttpStatusCode.OK, (await web.Session.Client.GetAsync(web.ReviewPath, Cancel)).StatusCode);
        var webReads = await EventsSinceAsync(clinician, web.Patient, since);
        var review = await DesktopPatientsApiTests.ReadAsync<ReviewAnswer>(apps.OnPrem, path, token);
        Assert.Equal(webReads, await EventsSinceAsync(clinician, desk.Patient, since));

        Assert.Equal(("pending", false, false), (review.State, review.Ambient, review.Signed));
        // The editor says a dictation waits, and which, for "Resume dictation review".
        var waiting = await DesktopPatientsApiTests.ReadAsync<EditorAnswer>(apps.OnPrem, $"/api/desktop/patients/{desk.Patient}/notes/drafts/{desk.Draft}/edit", token);
        Assert.Equal((true, (Guid?)desk.Review), (waiting.DictationWaiting, waiting.ActiveReviewId));
        Assert.Equal(["subjective", "objective", "assessment", "plan"], review.Fields.Select(f => f.Field));
        Assert.Equal("Subjective", review.Fields[0].Label);
        Assert.False(string.IsNullOrEmpty(review.Transcript));
        Assert.Equal(2, review.ChartProposals.Count(p => p.Waiting));
        Assert.Contains(review.ChartProposals, p => p.IsOrder && p.KindWords == "Order");

        // Each field decided, as the page decides it; a decision on one already decided is the page's 409.
        var version = review.Version;
        var edited = review.Fields.Last(f => f.State == "pending").Field;
        ReviewAnswer? now = review;
        foreach (var field in review.Fields.Where(f => f.State == "pending"))
        {
            var changed = await AnswerAsync<ReviewChanged>(await PostAsync(path + "/decide", token,
                new { version, proposalId = field.ProposalId, decisionKey = Guid.NewGuid(), decision = field.Field == edited ? "edited" : "accepted", editedValue = "Synthetic words, edited." }));
            Assert.False(changed.Finished);
            now = changed.Review!;
            version = now.Version;
        }

        Assert.All(now!.Fields.Where(f => f.ProposalId is not null), f => Assert.NotEqual("pending", f.State));
        Assert.Equal("Edited", now.Fields.Single(f => f.Field == edited).StateWords);
        await AssertRefusedAsync(await PostAsync(path + "/decide", token,
            new { version, proposalId = now.Fields[0].ProposalId, decisionKey = Guid.NewGuid(), decision = "rejected" }), HttpStatusCode.Conflict);

        // A proposed order dismissed: its state as the page words it.
        var order = review.ChartProposals.First(p => p.IsOrder);
        var dismissed = await AnswerAsync<ReviewChanged>(await PostAsync(path + $"/proposals/{order.Id}/dismiss", token, null));
        Assert.Equal("Dismissed", dismissed.Review!.ChartProposals.Single(p => p.Id == order.Id).StateWords);

        var completed = await AnswerAsync<ReviewChanged>(await PostAsync(path + "/complete", token, new { version, append = false }));
        Assert.True(completed.Finished);
        var editor = await DesktopPatientsApiTests.ReadAsync<EditorAnswer>(apps.OnPrem, $"/api/desktop/patients/{desk.Patient}/notes/drafts/{desk.Draft}/edit", token);
        Assert.Equal("Synthetic words, edited.", edited switch
        {
            "subjective" => editor.Subjective,
            "objective" => editor.Objective,
            "assessment" => editor.Assessment,
            _ => editor.Plan,
        });
        Assert.False(editor.DictationWaiting);

        // Under another draft's path: the page's 404.
        using var elsewhere = await SendAsync(apps.OnPrem, HttpMethod.Get, Review(desk.Patient, web.Draft, desk.Review), token, null);
        Assert.Equal(HttpStatusCode.NotFound, elsewhere.StatusCode);
    }

    // A recorded visit's review with its transcript kept: read off-site without it and decided at the clinic only.
    [Fact]
    public async Task A_recorded_visits_review_is_decided_at_the_clinic_only()
    {
        apps.Dictation.Reset();
        var d = await AmbientFlows.DraftAsync(apps);
        var token = await apps.DesktopTokenAsync();
        var path = Review(d.Listening.Patient, d.Draft, d.Listening.Review);

        var away = await DesktopPatientsApiTests.ReadAsync<ReviewAnswer>(apps.Cloud, path, token);
        Assert.Equal((true, true, true, null, "Readable only at the clinic."), (away.Ambient, away.TranscriptKept, away.DecideAtTheClinic, away.Transcript, away.TranscriptNote));
        var pending = away.Fields.First(f => f.State == "pending");
        await AssertFieldAsync(await SendAsync(apps.Cloud, HttpMethod.Post, path + "/decide", token,
            new { version = away.Version, proposalId = pending.ProposalId, decisionKey = Guid.NewGuid(), decision = "rejected" }),
            "review", "Finish this review at the clinic.");

        var here = await DesktopPatientsApiTests.ReadAsync<ReviewAnswer>(apps.OnPrem, path, token);
        Assert.False(here.DecideAtTheClinic);
        Assert.False(string.IsNullOrEmpty(here.Transcript));
        var decided = await AnswerAsync<ReviewChanged>(await PostAsync(path + "/decide", token,
            new { version = here.Version, proposalId = pending.ProposalId, decisionKey = Guid.NewGuid(), decision = "rejected" }));
        Assert.Equal("Rejected", decided.Review!.Fields.Single(f => f.ProposalId == pending.ProposalId).StateWords);
    }

    // Dictated from the desktop into a draft it started: the dictation API's routes for the desktop (its token), as the
    // web's Dictate page uses them for a note, then reviewed through the notes API. Another clinician's patient: refused
    // before the service is asked.
    [Fact]
    public async Task A_draft_is_dictated_into_from_the_desktop_and_reviewed()
    {
        apps.Dictation.Proposals = true;
        var clinician = await apps.ClinicianAsync();
        var patient = await apps.InsertPatientAsync("Synthetic", "Dictatedesk");
        await apps.AssignAsync(clinician, patient);
        var token = await apps.DesktopTokenAsync();
        var draft = await AnswerAsync<DraftStarted>(await PostAsync($"/api/desktop/patients/{patient}/notes/drafts", token, null));
        const string At = "/api/desktop/offline-dictation";
        var review = Guid.NewGuid();

        var bound = await ReadJsonAsync(await PostAsync($"{At}/for-note?patient={patient}", token,
            new { reviewId = review, patientId = patient, draftId = draft.Id, version = draft.Version, spokenLanguage = "en" }), HttpStatusCode.Created);
        var session = bound.GetProperty("sessionId").GetString()!;
        for (var seq = 0; seq < 3; seq++)
        {
            using var chunk = new HttpRequestMessage(HttpMethod.Post, $"{At}/{session}/audio?patient={patient}&seq={seq}") { Content = new ByteArrayContent([1, 2, 3]) };
            chunk.Content.Headers.ContentType = new("audio/webm");
            chunk.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var taken = await CreateClient(apps.OnPrem).SendAsync(chunk, Cancel);
            Assert.Equal(HttpStatusCode.OK, taken.StatusCode);
        }

        await ReadJsonAsync(await PostAsync($"{At}/{session}/stop?patient={patient}", token, null), HttpStatusCode.OK);
        await ReadJsonAsync(await PostAsync($"{At}/review/{review}/stage?patient={patient}", token, new { version = draft.Version }), HttpStatusCode.OK);

        var editor = await DesktopPatientsApiTests.ReadAsync<EditorAnswer>(apps.OnPrem, $"/api/desktop/patients/{patient}/notes/drafts/{draft.Id}/edit", token);
        Assert.Equal((true, (Guid?)review), (editor.DictationWaiting, editor.ActiveReviewId));
        var shown = await DesktopPatientsApiTests.ReadAsync<ReviewAnswer>(apps.OnPrem, Review(patient, draft.Id, review), token);
        Assert.Equal("pending", shown.State);
        Assert.Contains(shown.Fields, f => f.State == "pending");

        var stranger = await apps.CreateStaffAsync("Dr. Desktop Not Dictating", Ehr.Data.Accounts.StaffRoles.Clinician);
        var theirs = await apps.DesktopSignInAsync(apps.OnPrem, stranger);
        using var refused = await PostAsync($"{At}/for-note?patient={patient}", theirs,
            new { reviewId = Guid.NewGuid(), patientId = patient, draftId = draft.Id, version = draft.Version });
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
    }

    // A visit listened to from the desktop, at the clinic: the Listen page's routes for the desktop (its token), consent
    // to review; the editor offers it there. Through the cloud app, refused before anything reaches the service.
    [Fact]
    public async Task A_visit_is_listened_to_from_the_desktop_at_the_clinic_only()
    {
        apps.Dictation.Reset();
        var clinician = await apps.ClinicianAsync();
        var patient = await apps.InsertPatientAsync("Synthetic", "Listendesk");
        await apps.AssignAsync(clinician, patient);
        var token = await apps.DesktopTokenAsync();
        var draft = await AnswerAsync<DraftStarted>(await PostAsync($"/api/desktop/patients/{patient}/notes/drafts", token, null));
        var editor = await DesktopPatientsApiTests.ReadAsync<EditorAnswer>(apps.OnPrem, $"/api/desktop/patients/{patient}/notes/drafts/{draft.Id}/edit", token);
        Assert.True(editor.CanListen);
        Assert.False((await DesktopPatientsApiTests.ReadAsync<EditorAnswer>(apps.Cloud, $"/api/desktop/patients/{patient}/notes/drafts/{draft.Id}/edit", token)).CanListen);
        const string At = "/api/desktop/offline-dictation/ambient";
        var review = Guid.NewGuid();
        var consent = new { reviewId = review, patientId = patient, draftId = draft.Id, version = draft.Version, speakers = 2, givenBy = "patient", agreed = true };

        using (var away = await SendAsync(apps.Cloud, HttpMethod.Post, $"{At}/start?patient={patient}", token, consent))
        {
            Assert.Equal(HttpStatusCode.NotFound, away.StatusCode);
            Assert.Contains("Listening works only on the clinic's network.", await away.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        }

        var bound = await ReadJsonAsync(await PostAsync($"{At}/start?patient={patient}", token, consent), HttpStatusCode.Created);
        var session = bound.GetProperty("sessionId").GetString()!;
        using (var chunk = new HttpRequestMessage(HttpMethod.Post, $"{At}/{session}/audio?patient={patient}&seq=0") { Content = new ByteArrayContent([1, 2, 3]) })
        {
            chunk.Content.Headers.ContentType = new("audio/webm");
            chunk.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var taken = await CreateClient(apps.OnPrem).SendAsync(chunk, Cancel);
            Assert.Equal(HttpStatusCode.OK, taken.StatusCode);
        }

        var stopped = await ReadJsonAsync(await PostAsync($"{At}/{session}/stop?patient={patient}", token, null), HttpStatusCode.OK);
        Assert.Equal("awaiting_speakers", stopped.GetProperty("sorting").GetString());
        await ReadJsonAsync(await PostAsync($"{At}/{session}/speakers?patient={patient}", token,
            new { speakers = new Dictionary<string, string> { ["1"] = "clinician", ["2"] = "patient" } }), HttpStatusCode.OK);
        var drafted = await ReadJsonAsync(await PostAsync($"{At}/{session}/result?patient={patient}", token, null), HttpStatusCode.OK);
        Assert.Equal("done", drafted.GetProperty("sorting").GetString());
        await ReadJsonAsync(await PostAsync($"/api/desktop/offline-dictation/review/{review}/stage?patient={patient}", token, new { version = draft.Version }), HttpStatusCode.OK);

        var shown = await DesktopPatientsApiTests.ReadAsync<ReviewAnswer>(apps.OnPrem, Review(patient, draft.Id, review), token);
        Assert.Equal(("pending", true), (shown.State, shown.Ambient));
    }

    static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        using (response)
        {
            Assert.True(response.StatusCode == status, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Cancel)}");
            return (await response.Content.ReadFromJsonAsync<JsonElement>(JsonSerializerOptions.Web, Cancel)).Clone();
        }
    }

    async Task<List<string>> EventsSinceAsync(Guid actor, Guid patient, DateTimeOffset since) => await apps.QueryAsync(
        """
        SELECT action || ' ' || coalesce(table_name, '-') || ' ' || coalesce(part, '-') FROM ehr.audit_events
        WHERE actor_id = @a AND patient_id = @p AND occurred_at >= @since ORDER BY 1
        """,
        ("a", actor), ("p", patient), ("since", since));

    static async Task AssertRefusedAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        using (response)
        {
            Assert.True(response.StatusCode == status, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Cancel)}");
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
