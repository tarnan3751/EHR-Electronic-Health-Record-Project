using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Ehr.Data.Accounts;
using Ehr.Testing;
using Xunit;
using static Ehr.Web.Tests.Browser;

namespace Ehr.Web.Tests;

// Discarding a draft from the note editor ("Discard draft…"): its own page asks once, the draft is then gone from the
// chart and from every page that opened it, and the desktop's draft sync hears of it. All rows are synthetic.
public class DraftDiscardTests(WebApps apps) : IClassFixture<WebApps>
{
    const string Text = "Synthetic subjective: to be discarded.";

    sealed record DraftPage(Session Session, StaffAccount Clinician, Guid Patient, Guid Draft, string Path);

    // A saved draft of the clinician's own, at version 2.
    async Task<DraftPage> DraftAsync(StaffAccount? author = null)
    {
        var clinician = author ?? await apps.ClinicianAsync();
        var patient = await apps.InsertPatientAsync("Synthetic", "Discard");
        await apps.AssignAsync(clinician, patient);
        var session = await SignInAsync(apps.OnPrem, clinician);
        using var created = await PostFormAsync(session.Client, $"/patients/{patient}?handler=NewNote", $"/patients/{patient}");
        var path = PathOf(created);
        using var saved = await PostFormAsync(session.Client, path + "?handler=Save", created,
            ("Version", 1), ("Subjective", Text), ("Objective", ""), ("Assessment", ""), ("Plan", ""));
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        return new(session, clinician, patient, Guid.Parse(path.Split('/')[^1]), path);
    }

    static Task<HttpResponseMessage> DiscardAsync(DraftPage page, HttpClient? client = null) =>
        PostFormAsync(client ?? page.Session.Client, page.Path + "/discard", page.Path + "/discard");

    async Task<HttpClient> DesktopAsync(StaffAccount clinician)
    {
        var desktop = CreateClient(apps.OnPrem);
        desktop.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await apps.DesktopSignInAsync(apps.OnPrem, clinician));
        return desktop;
    }

    static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel)).RootElement.Clone();

    [Fact]
    public async Task The_editor_links_to_a_page_that_asks_once_and_shows_the_draft()
    {
        var page = await DraftAsync();

        var editor = await page.Session.Client.GetStringAsync(page.Path, Cancel);
        Assert.Contains($"href=\"{page.Path}/discard\"", editor);
        Assert.Contains("Discard draft…", Words(editor));

        var asking = await page.Session.Client.GetStringAsync(page.Path + "/discard", Cancel);
        var words = Words(asking);
        Assert.Contains("Discard draft", words);
        Assert.Contains("This can't be undone.", words);
        Assert.Contains(Text, words);
        Assert.Contains("Back to draft", words);
        Assert.DoesNotContain("htmx.min.js", asking);
        // Opening the page discards nothing.
        Assert.Contains(Text, await page.Session.Client.GetStringAsync(page.Path, Cancel));
    }

    [Fact]
    public async Task A_discarded_draft_is_gone_from_the_chart_and_from_every_page_that_opened_it()
    {
        var page = await DraftAsync();

        using var discarded = await DiscardAsync(page);

        Assert.Equal(HttpStatusCode.OK, discarded.StatusCode);
        Assert.Equal($"/patients/{page.Patient}", PathOf(discarded));
        var chart = await ReadAsync(discarded);
        Assert.Contains("Draft discarded.", Words(chart));
        Assert.DoesNotContain(page.Path, chart);
        Assert.DoesNotContain("Your drafts", Words(chart));

        foreach (var path in new[] { page.Path, page.Path + "/discard", page.Path + "/confirm?version=3" })
        {
            using var gone = await page.Session.Client.GetAsync(path, Cancel);
            Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        }

        // Nothing of its text is kept, and the row says when it was discarded.
        Assert.Equal(["3|t|t"], await apps.QueryAsync(
            """
            SELECT concat_ws('|', version, discarded_at IS NOT NULL,
                body = '' AND subjective = '' AND objective = '' AND assessment = '' AND plan = '')
            FROM ehr.clinical_drafts WHERE id = @id
            """, ("id", page.Draft)));
    }

    [Fact]
    public async Task The_chart_says_a_draft_was_discarded_only_when_one_was()
    {
        var page = await DraftAsync();

        var chart = await page.Session.Client.GetStringAsync($"/patients/{page.Patient}?discardedDraft={page.Draft}", Cancel);

        Assert.DoesNotContain("Draft discarded.", Words(chart));
        Assert.Contains(page.Path, chart);
    }

    [Fact]
    public async Task Only_its_author_reaches_the_page_or_discards_the_draft()
    {
        var page = await DraftAsync();
        var colleague = await apps.CreateStaffAsync("Dr. Colleague of Drafts", StaffRoles.Clinician);
        await apps.AssignAsync(colleague, page.Patient);
        var other = await SignInAsync(apps.OnPrem, colleague);

        using var asking = await other.Client.GetAsync(page.Path + "/discard", Cancel);
        Assert.Equal(HttpStatusCode.NotFound, asking.StatusCode);
        // The colleague's own token, from a page of their own, posted to the author's draft.
        using var refused = await PostFormAsync(other.Client, page.Path + "/discard", $"/patients/{page.Patient}");
        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);

        Assert.Contains(Text, await page.Session.Client.GetStringAsync(page.Path, Cancel));
    }

    // A draft made by dictating, its review still waiting: the orders and allergies the dictation proposed are decided
    // first, each on its own; then the draft is discarded with its review, every field still waiting rejected.
    [Fact]
    public async Task A_dictated_draft_is_discarded_with_its_review_once_its_proposed_orders_and_allergies_are_decided()
    {
        var dictated = await DictationProposalTests.DictateAsync(apps);
        var page = new DraftPage(dictated.Session, await apps.ClinicianAsync(), dictated.Patient, dictated.Draft,
            $"/patients/{dictated.Patient}/notes/drafts/{dictated.Draft}");
        const string waitingFields = "SELECT count(*) FROM ehr.ai_field_proposals WHERE review_id = @id AND state = 'pending'";
        var fields = int.Parse((await apps.QueryAsync(waitingFields, ("id", dictated.Review)))[0], System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(fields > 0);

        using (var refused = await DiscardAsync(page))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
            Assert.Contains("Can't be discarded. Review the proposed orders and allergies first.", Words(await refused.Content.ReadAsStringAsync(Cancel)));
        }

        Assert.Equal(["pending|f"], await apps.QueryAsync(
            "SELECT concat_ws('|', r.state, d.discarded_at IS NOT NULL) FROM ehr.ai_note_reviews r JOIN ehr.clinical_drafts d ON d.id = r.draft_id WHERE r.id = @id",
            ("id", dictated.Review)));
        foreach (var proposal in new[] { dictated.Order, dictated.Allergy })
        {
            using var dismissed = await DictationProposalTests.DismissAsync(dictated, proposal);
            Assert.True(dismissed.IsSuccessStatusCode);
        }

        Assert.Contains("The dictation waiting on this draft is discarded with it.", Words(await page.Session.Client.GetStringAsync(page.Path + "/discard", Cancel)));
        using var discarded = await DiscardAsync(page);

        Assert.Equal(HttpStatusCode.OK, discarded.StatusCode);
        Assert.Contains("Draft discarded.", Words(await ReadAsync(discarded)));
        Assert.Equal(["completed|t"], await apps.QueryAsync(
            "SELECT concat_ws('|', r.state, d.discarded_at IS NOT NULL AND d.body = '') FROM ehr.ai_note_reviews r JOIN ehr.clinical_drafts d ON d.id = r.draft_id WHERE r.id = @id",
            ("id", dictated.Review)));
        Assert.Equal([$"0|{fields}"], await apps.QueryAsync(
            "SELECT concat_ws('|', count(*) FILTER (WHERE state = 'pending'), count(*) FILTER (WHERE state = 'rejected')) FROM ehr.ai_field_proposals WHERE review_id = @id",
            ("id", dictated.Review)));
    }

    [Fact]
    public async Task A_dictation_still_being_recorded_is_cancelled_when_its_draft_is_discarded()
    {
        var stopped = await DictationProposalTests.StopAsync(apps);
        var page = new DraftPage(stopped.Session, await apps.ClinicianAsync(), stopped.Patient, stopped.Draft,
            $"/patients/{stopped.Patient}/notes/drafts/{stopped.Draft}");

        using var discarded = await DiscardAsync(page);

        Assert.Equal(HttpStatusCode.OK, discarded.StatusCode);
        Assert.Contains("Draft discarded.", Words(await ReadAsync(discarded)));
        Assert.Equal(["cancelled|t"], await apps.QueryAsync(
            "SELECT concat_ws('|', r.state, d.discarded_at IS NOT NULL) FROM ehr.ai_note_reviews r JOIN ehr.clinical_drafts d ON d.id = r.draft_id WHERE r.id = @id",
            ("id", stopped.Review)));
    }

    [Fact]
    public async Task The_desktop_sync_hears_of_a_discarded_draft_and_saves_nothing_to_it()
    {
        var page = await DraftAsync();
        using var desktop = await DesktopAsync(page.Clinician);
        using var discarded = await DiscardAsync(page);
        Assert.Equal(HttpStatusCode.OK, discarded.StatusCode);

        using var pulled = await desktop.PostAsJsonAsync("/api/desktop/drafts/pull", new { Since = "0", Patients = new[] { page.Patient } }, Cancel);
        var draft = Assert.Single((await JsonAsync(pulled)).GetProperty("drafts").EnumerateArray());
        Assert.Equal(page.Draft, draft.GetProperty("id").GetGuid());
        Assert.Equal("", draft.GetProperty("body").GetString());
        Assert.True(draft.GetProperty("discarded").GetBoolean());
        Assert.False(draft.GetProperty("withheld").GetBoolean());

        // An edit made on the desktop before it heard, and a new draft sent under the same ID: neither is saved.
        foreach (long? baseVersion in new long?[] { 2, 3, null })
        {
            using var pushed = await desktop.PostAsJsonAsync("/api/desktop/drafts/push",
                new { Key = Guid.NewGuid(), Id = page.Draft, PatientId = page.Patient, BaseVersion = baseVersion, Body = "Synthetic text typed offline" }, Cancel);
            var answer = await JsonAsync(pushed);
            Assert.Equal("invalid", answer.GetProperty("outcome").GetString());
            Assert.Equal("This draft was discarded.", answer.GetProperty("problem").GetString());
        }

        Assert.Equal(["0"], await apps.QueryAsync(
            "SELECT count(*) FROM ehr.clinical_drafts WHERE id = @id AND (body <> '' OR discarded_at IS NULL)", ("id", page.Draft)));
    }
}
