using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Ehr.Data.Accounts;
using Ehr.Data.Audit;
using Ehr.Domain.Patients;
using Ehr.Testing;
using Ehr.Web.Api.Desktop;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;
using static Ehr.Web.Tests.Browser;
using static Ehr.Web.Tests.NoteAddendumTests;

namespace Ehr.Web.Tests;

// The desktop's notes API (Api/Desktop/DesktopNotesApi.cs): a patient's drafts and signed notes, a signed note with its
// addenda and visit summaries, signing and discarding a draft, an addendum, marking sensitive, and releasing and
// withdrawing a visit summary. Each by the web page's rule (the domain service the page calls), with the page's words,
// and recording what the page records: each flow is done once on the web and once through the API, by the same
// clinician for two patients, and their audit rows compared. All data is synthetic.
public class DesktopNotesApiTests(WebApps apps) : IClassFixture<WebApps>
{
    static string Notes(Guid patient) => $"/api/desktop/patients/{patient}/notes";

    static string Note(Guid patient, Guid note) => $"{Notes(patient)}/{note}";

    static string Draft(Guid patient, Guid draft) => $"{Notes(patient)}/drafts/{draft}";

    static readonly string NotYours =
        "Not one of your patients. Break the glass to open their chart: access is audited and lasts 4 hours. The patient can see this access in the portal.";

    sealed record Clinic(StaffAccount Clinician, Session Session, string Token, Guid Web, Guid Desktop);

    // A clinician with two patients on their panel, signed in on the web and on the desktop.
    async Task<Clinic> ClinicAsync(string name)
    {
        var clinician = await apps.CreateStaffAsync(name, StaffRoles.Clinician);
        var web = await apps.InsertPatientAsync("Synthetic", "Notesweb");
        var desktop = await apps.InsertPatientAsync("Synthetic", "Notesdesk");
        await apps.AssignAsync(clinician, web);
        await apps.AssignAsync(clinician, desktop);
        return new(clinician, await SignInAsync(apps.OnPrem, clinician), await apps.DesktopSignInAsync(apps.OnPrem, clinician), web, desktop);
    }

    // A draft of the clinician's own, saved and reviewed as the editor does, ready to sign at version 2.
    static async Task<(Guid Draft, string Path)> ReviewedDraftAsync(HttpClient client, Guid patient)
    {
        using var created = await PostFormAsync(client, $"/patients/{patient}?handler=NewNote", $"/patients/{patient}");
        var (path, token) = (PathOf(created), Token(await ReadAsync(created)));
        using var request = new HttpRequestMessage(HttpMethod.Post, path + "?handler=Review");
        request.Headers.Add("HX-Request", "true");
        request.Content = Form([("__RequestVerificationToken", token), ("Version", 1), ("Subjective", Subjective), ("Objective", Objective),
            ("Assessment", "Synthetic assessment: viral illness."), ("Plan", "Synthetic plan: rest and follow-up.")]);
        using var reviewed = await client.SendAsync(request, Cancel);
        Assert.Equal(HttpStatusCode.OK, reviewed.StatusCode);
        return (Guid.Parse(path.Split('/')[^1]), path);
    }

    [Fact]
    public async Task The_notes_list_is_the_charts_notes_panel_and_is_recorded_as_the_chart_records_it()
    {
        var clinic = await ClinicAsync("Dr. Desktop Notes List");
        var plain = await SignedNoteAsync(clinic.Session.Client, clinic.Desktop);
        var sensitive = await SignedNoteAsync(clinic.Session.Client, clinic.Desktop, sensitive: true);
        var (draft, _) = await ReviewedDraftAsync(clinic.Session.Client, clinic.Desktop);
        using (var released = await VisitSummaryTests.ReleaseAsync(clinic.Session.Client, clinic.Desktop, plain))
        {
            Assert.Equal(HttpStatusCode.OK, released.StatusCode);
        }

        var since = DateTimeOffset.UtcNow;
        var list = await DesktopPatientsApiTests.ReadAsync<NotesAnswer>(apps.OnPrem, Notes(clinic.Desktop), clinic.Token);

        Assert.Equal([(draft, 2L)], list.Drafts.Select(d => (d.Id, d.Version)));
        var note = Assert.Single(list.Notes);
        Assert.Equal((plain, false, true), (note.Id, note.Sensitive, note.SummaryReleased));
        Assert.Equal((1, false, true, "UTC"), (list.SensitiveHidden, list.SensitiveShown, list.OnPanel, list.ClinicTimeZone));
        Assert.Equal(AuditSources.OnPrem, list.Copy.Site);
        Assert.Equal(["read clinical_drafts chart", "read clinical_notes chart", "read patients chart"], await EventsSinceAsync(clinic.Clinician.Id, clinic.Desktop, since));

        since = DateTimeOffset.UtcNow;
        var shown = await DesktopPatientsApiTests.ReadAsync<NotesAnswer>(apps.OnPrem, Notes(clinic.Desktop) + "?sensitive=true", clinic.Token);
        Assert.Equal([sensitive, plain], shown.Notes.Select(n => n.Id));
        Assert.Equal((0, true), (shown.SensitiveHidden, shown.SensitiveShown));
        Assert.Equal(
            ["read clinical_drafts chart", "read clinical_notes chart", "read clinical_notes chart", "read_sensitive patients chart"],
            await EventsSinceAsync(clinic.Clinician.Id, clinic.Desktop, since));
    }

    [Fact]
    public async Task A_signed_note_is_shown_as_its_page_shows_it_and_recorded_alike()
    {
        var clinic = await ClinicAsync("Dr. Desktop Note View");
        var webNote = await SignedNoteAsync(clinic.Session.Client, clinic.Web);
        var deskNote = await SignedNoteAsync(clinic.Session.Client, clinic.Desktop);
        foreach (var (patient, note) in new[] { (clinic.Web, webNote), (clinic.Desktop, deskNote) })
        {
            using var added = await AddAsync(clinic.Session.Client, patient, note, "Synthetic addendum: results reviewed.");
            using var hidden = await AddAsync(clinic.Session.Client, patient, note, "Synthetic addendum: sensitive detail.", sensitive: true);
            using var released = await VisitSummaryTests.ReleaseAsync(clinic.Session.Client, patient, note);
        }

        var since = DateTimeOffset.UtcNow;
        Assert.Equal(HttpStatusCode.OK, (await clinic.Session.Client.GetAsync(NotePath(clinic.Web, webNote), Cancel)).StatusCode);
        var webEvents = await EventsSinceAsync(clinic.Clinician.Id, clinic.Web, since);
        var answer = await DesktopPatientsApiTests.ReadAsync<NoteAnswer>(apps.OnPrem, Note(clinic.Desktop, deskNote), clinic.Token);
        Assert.Equal(webEvents, await EventsSinceAsync(clinic.Clinician.Id, clinic.Desktop, since));

        Assert.Equal((deskNote, "Dr. Desktop Note View", false, true, true), (answer.Note.Id, answer.Note.Signer, answer.Note.Sensitive, answer.Note.IsSigner, answer.OnPanel));
        Assert.Equal(["Subjective", "Objective", "Assessment", "Plan"], answer.Note.Sections.Select(s => s.Title));
        Assert.Equal(Subjective, answer.Note.Sections[0].Text);
        var addendum = Assert.Single(answer.Addenda.Shown);
        Assert.Equal(("Synthetic addendum: results reviewed.", true, true), (addendum.Text, addendum.ByNoteAuthor, addendum.CanChangeSensitivity));
        Assert.Equal((1, false), (answer.Addenda.SensitiveHidden, answer.Addenda.SensitiveShown));
        // A sensitive addendum makes the summary sensitive with it: hidden until asked for, and still standing.
        Assert.Empty(answer.Summaries.Shown);
        Assert.Equal((1, true), (answer.Summaries.SensitiveHidden, answer.Summaries.HasStanding));
        Assert.True(answer.SourcesSensitive);
        Assert.True(answer.CanWrite);

        // Sensitive addenda asked for: shown, and the view recorded as the page records it.
        since = DateTimeOffset.UtcNow;
        Assert.Equal(HttpStatusCode.OK, (await clinic.Session.Client.GetAsync(NotePath(clinic.Web, webNote) + "?sensitive=true", Cancel)).StatusCode);
        webEvents = await EventsSinceAsync(clinic.Clinician.Id, clinic.Web, since);
        var shown = await DesktopPatientsApiTests.ReadAsync<NoteAnswer>(apps.OnPrem, Note(clinic.Desktop, deskNote) + "?sensitive=true", clinic.Token);
        Assert.Equal(webEvents, await EventsSinceAsync(clinic.Clinician.Id, clinic.Desktop, since));
        Assert.Contains("read_sensitive patients visit-note", webEvents);
        Assert.Equal(2, shown.Addenda.Shown.Count);
        Assert.True(shown.Addenda.SensitiveShown);
        var summary = Assert.Single(shown.Summaries.Shown);
        Assert.Equal((VisitSummaryTests.TalkedAbout, VisitSummaryTests.Found, true, true), (summary.TalkedAbout, summary.Found, summary.SensitiveInherited, summary.Sensitive));
        // Sensitive with the addendum: it can't be unmarked on its own, and isn't offered.
        Assert.False(summary.CanChangeSensitivity);

        // Not this patient's note: not found, as the page.
        using var other = await SendAsync(apps.OnPrem, HttpMethod.Get, Note(clinic.Desktop, webNote), clinic.Token, null);
        await AssertRefusedAsync(other, HttpStatusCode.NotFound, "This note is unavailable.");
    }

    [Fact]
    public async Task An_addendum_is_signed_as_the_page_signs_it_with_its_words()
    {
        var clinic = await ClinicAsync("Dr. Desktop Addendum");
        var webNote = await SignedNoteAsync(clinic.Session.Client, clinic.Web);
        var deskNote = await SignedNoteAsync(clinic.Session.Client, clinic.Desktop);

        var since = DateTimeOffset.UtcNow;
        using (var web = await AddAsync(clinic.Session.Client, clinic.Web, webNote, "Synthetic addendum: called the patient.", sensitive: true))
        {
            Assert.Equal(HttpStatusCode.OK, web.StatusCode);
        }

        var webEvents = await WritesSinceAsync(clinic.Clinician.Id, clinic.Web, since);
        var deskSince = DateTimeOffset.UtcNow;
        var done = await AnswerAsync<NoteChanged>(await PostAsync(Note(clinic.Desktop, deskNote) + "/addenda", clinic.Token,
            new { text = "Synthetic addendum: called the patient.", sensitive = true }));
        var deskEvents = await WritesSinceAsync(clinic.Clinician.Id, clinic.Desktop, since);
        // The post's reads are the page's post's: the patient's header and the note, not shown.
        Assert.Equal(["read clinical_notes visit-note", "read patients visit-note"], await ReadsSinceAsync(clinic.Clinician.Id, clinic.Desktop, deskSince));

        Assert.Equal(("Addendum signed.", true), (done.Done, done.ShowSensitive));
        Assert.Equal([$"{clinic.Clinician.Id} true Synthetic addendum: called the patient."], await AddendaAsync(apps, clinic.Desktop));
        // What the change records is the page's: the web's post is followed by the pages around it, whose reads differ.
        Assert.Equal(webEvents, deskEvents);
        Assert.Contains("insert note_addenda -", deskEvents);

        await AssertFieldAsync(await PostAsync(Note(clinic.Desktop, deskNote) + "/addenda", clinic.Token, new { text = "   " }), "text", "Addendum is required.");
    }

    [Fact]
    public async Task Marking_and_unmarking_follow_the_pages_rules_and_words()
    {
        var clinic = await ClinicAsync("Dr. Desktop Marks");
        var colleague = await apps.CreateStaffAsync("Dr. Desktop Colleague", StaffRoles.Clinician);
        await apps.AssignAsync(colleague, clinic.Desktop);
        var colleagueToken = await apps.DesktopSignInAsync(apps.OnPrem, colleague);
        var webNote = await SignedNoteAsync(clinic.Session.Client, clinic.Web);
        var deskNote = await SignedNoteAsync(clinic.Session.Client, clinic.Desktop);
        const string reason = "Contains a synthetic sensitive detail.";

        var since = DateTimeOffset.UtcNow;
        using (var web = await ChangeSensitivityAsync(clinic.Session.Client, clinic.Web, webNote, mark: true, reason))
        {
            Assert.Equal(HttpStatusCode.OK, web.StatusCode);
        }

        var webEvents = await WritesSinceAsync(clinic.Clinician.Id, clinic.Web, since);
        var marked = await AnswerAsync<NoteChanged>(await PostAsync(Note(clinic.Desktop, deskNote) + "/sensitivity", clinic.Token, new { mark = true, reason }));
        Assert.Equal(("Marked sensitive.", false), (marked.Done, marked.ShowSensitive));
        Assert.Equal(webEvents, await WritesSinceAsync(clinic.Clinician.Id, clinic.Desktop, since));
        Assert.Equal($"note true {clinic.Clinician.Id} {reason}", (await SensitivityAsync(apps, clinic.Desktop)).First());

        // The form sent again: already as asked.
        await AssertRefusedAsync(await PostAsync(Note(clinic.Desktop, deskNote) + "/sensitivity", clinic.Token, new { mark = true, reason }),
            HttpStatusCode.Conflict, "Already marked sensitive.");
        // Someone who neither marked it nor signed the note can't unmark it: the view says so, and the database refuses.
        var view = await DesktopPatientsApiTests.ReadAsync<NoteAnswer>(apps.OnPrem, Note(clinic.Desktop, deskNote), colleagueToken);
        Assert.Equal((true, false, false), (view.Note.Sensitive, view.Note.MayUnmark, view.Note.IsSigner));
        Assert.Equal("Marked sensitive by Dr. Desktop Marks", view.Note.SensitivityChange!.Words);
        await AssertRefusedAsync(await PostAsync(Note(clinic.Desktop, deskNote) + "/sensitivity", colleagueToken, new { mark = false, reason }),
            HttpStatusCode.Forbidden, "Only the person who marked it sensitive, or the note's signer, can unmark it.");
        await AssertFieldAsync(await PostAsync(Note(clinic.Desktop, deskNote) + "/sensitivity", clinic.Token, new { mark = false, reason = " " }),
            "reason", "Reason is required.");

        var unmarked = await AnswerAsync<NoteChanged>(await PostAsync(Note(clinic.Desktop, deskNote) + "/sensitivity", clinic.Token, new { mark = false, reason }));
        Assert.Equal("Unmarked as sensitive.", unmarked.Done);
    }

    [Fact]
    public async Task A_visit_summary_is_released_and_withdrawn_as_the_pages_do_it()
    {
        var clinic = await ClinicAsync("Dr. Desktop Summaries");
        var webNote = await SignedNoteAsync(clinic.Session.Client, clinic.Web);
        var deskNote = await SignedNoteAsync(clinic.Session.Client, clinic.Desktop);

        await AssertFieldAsync(
            await PostAsync(Note(clinic.Desktop, deskNote) + "/summaries", clinic.Token, new { talkedAbout = "", found = VisitSummaryTests.Found, nextSteps = VisitSummaryTests.NextSteps }),
            "talkedAbout", "“What we talked about” is required.");

        var since = DateTimeOffset.UtcNow;
        using (var web = await VisitSummaryTests.ReleaseAsync(clinic.Session.Client, clinic.Web, webNote))
        {
            Assert.Equal(HttpStatusCode.OK, web.StatusCode);
        }

        var webEvents = await WritesSinceAsync(clinic.Clinician.Id, clinic.Web, since);
        var released = await AnswerAsync<NoteChanged>(await PostAsync(Note(clinic.Desktop, deskNote) + "/summaries", clinic.Token,
            new { talkedAbout = VisitSummaryTests.TalkedAbout, found = VisitSummaryTests.Found, nextSteps = VisitSummaryTests.NextSteps }));
        Assert.Equal(("Released.", false), (released.Done, released.ShowSensitive));
        Assert.Equal(webEvents, await WritesSinceAsync(clinic.Clinician.Id, clinic.Desktop, since));
        Assert.Equal([$"{clinic.Clinician.Id} false standing {VisitSummaryTests.TalkedAbout}"], await VisitSummaryTests.SummariesAsync(apps, clinic.Desktop));

        await AssertRefusedAsync(
            await PostAsync(Note(clinic.Desktop, deskNote) + "/summaries", clinic.Token,
                new { talkedAbout = VisitSummaryTests.TalkedAbout, found = VisitSummaryTests.Found, nextSteps = VisitSummaryTests.NextSteps }),
            HttpStatusCode.Conflict, "A summary is already released. Withdraw it first to write another.");

        var webSummary = await VisitSummaryTests.StandingAsync(apps, clinic.Web);
        var deskSummary = await VisitSummaryTests.StandingAsync(apps, clinic.Desktop);
        since = DateTimeOffset.UtcNow;
        using (var web = await VisitSummaryTests.WithdrawAsync(clinic.Session.Client, clinic.Web, webNote, webSummary))
        {
            Assert.Equal(HttpStatusCode.OK, web.StatusCode);
        }

        webEvents = await WritesSinceAsync(clinic.Clinician.Id, clinic.Web, since);
        var withdraw = Note(clinic.Desktop, deskNote) + $"/summaries/{deskSummary}/withdraw";
        await AssertFieldAsync(await PostAsync(withdraw, clinic.Token, new { reason = "" }), "reason", "Reason is required.");
        var withdrawn = await AnswerAsync<NoteChanged>(await PostAsync(withdraw, clinic.Token, new { reason = "Written for the wrong visit." }));
        Assert.Equal("Withdrawn.", withdrawn.Done);
        Assert.Equal(webEvents, await WritesSinceAsync(clinic.Clinician.Id, clinic.Desktop, since));
        await AssertRefusedAsync(await PostAsync(withdraw, clinic.Token, new { reason = "Again." }), HttpStatusCode.Conflict, "Already withdrawn.");
    }

    [Fact]
    public async Task A_draft_is_shown_signed_and_discarded_as_its_pages_do_it()
    {
        var clinic = await ClinicAsync("Dr. Desktop Signs");
        var (webDraft, webPath) = await ReviewedDraftAsync(clinic.Session.Client, clinic.Web);
        var (deskDraft, _) = await ReviewedDraftAsync(clinic.Session.Client, clinic.Desktop);

        var draft = await DesktopPatientsApiTests.ReadAsync<DraftAnswer>(apps.OnPrem, Draft(clinic.Desktop, deskDraft), clinic.Token);
        Assert.Equal((deskDraft, 2L, true, false, false), (draft.Id, draft.Version, draft.CanWrite, draft.OpenDictation, draft.DiscardAtTheClinic));
        Assert.Empty(draft.SigningProblems);
        Assert.Empty(draft.DiscardProblems);
        Assert.Equal(["Subjective", "Objective", "Assessment", "Plan"], draft.Sections.Select(s => s.Title));

        // The Confirm page's rules: the tick, then the version.
        await AssertFieldAsync(await PostAsync(Draft(clinic.Desktop, deskDraft) + "/sign", clinic.Token, new { version = 2, confirmed = false }),
            "confirmed", "Confirm that you have reviewed this note.");
        await AssertRefusedAsync(await PostAsync(Draft(clinic.Desktop, deskDraft) + "/sign", clinic.Token, new { version = 1, confirmed = true }),
            HttpStatusCode.Conflict, "This draft changed elsewhere. Open the saved draft in another tab and compare before saving again.");

        var since = DateTimeOffset.UtcNow;
        using (var web = await PostFormAsync(clinic.Session.Client, webPath + "/confirm?version=2", webPath + "/confirm?version=2", ("Version", 2), ("Confirmed", true)))
        {
            Assert.Equal(HttpStatusCode.OK, web.StatusCode);
        }

        var webEvents = await WritesSinceAsync(clinic.Clinician.Id, clinic.Web, since);
        var signed = await AnswerAsync<DraftSigned>(await PostAsync(Draft(clinic.Desktop, deskDraft) + "/sign", clinic.Token, new { version = 2, confirmed = true }));
        Assert.Equal(webEvents, await WritesSinceAsync(clinic.Clinician.Id, clinic.Desktop, since));
        Assert.Single(webEvents, e => e.StartsWith("sign_note clinical_notes", StringComparison.Ordinal));
        Assert.Contains(signed.NoteId, (await DesktopPatientsApiTests.ReadAsync<NotesAnswer>(apps.OnPrem, Notes(clinic.Desktop), clinic.Token)).Notes.Select(n => n.Id));
        await AssertRefusedAsync(await SendAsync(apps.OnPrem, HttpMethod.Get, Draft(clinic.Desktop, deskDraft), clinic.Token, null), HttpStatusCode.Conflict, "This note is signed.");

        // Discarding, from the Discard page and through the API.
        var (webDiscard, webDiscardPath) = await ReviewedDraftAsync(clinic.Session.Client, clinic.Web);
        var (deskDiscard, _) = await ReviewedDraftAsync(clinic.Session.Client, clinic.Desktop);
        since = DateTimeOffset.UtcNow;
        using (var web = await PostFormAsync(clinic.Session.Client, webDiscardPath + "/discard", webDiscardPath + "/discard", ("Version", 2)))
        {
            Assert.Equal(HttpStatusCode.OK, web.StatusCode);
        }

        webEvents = await WritesSinceAsync(clinic.Clinician.Id, clinic.Web, since);
        // Saved since the version shown: nothing is discarded, in the Discard page's words.
        await AssertRefusedAsync(await PostAsync(Draft(clinic.Desktop, deskDiscard) + "/discard", clinic.Token, new { version = 1 }), HttpStatusCode.Conflict,
            "This draft changed elsewhere. It's shown here as it is now. Check it before discarding it.");
        since = DateTimeOffset.UtcNow;
        var discarded = await AnswerAsync<NoteChanged>(await PostAsync(Draft(clinic.Desktop, deskDiscard) + "/discard", clinic.Token, new { version = 2 }));
        Assert.Equal("Draft discarded.", discarded.Done);
        Assert.Equal(webEvents, await WritesSinceAsync(clinic.Clinician.Id, clinic.Desktop, since));
        await AssertRefusedAsync(await SendAsync(apps.OnPrem, HttpMethod.Get, Draft(clinic.Desktop, deskDiscard), clinic.Token, null),
            HttpStatusCode.NotFound, "This draft isn't available. Check that the patient is in My patients and the draft is yours.");
        Assert.DoesNotContain(deskDiscard, (await DesktopPatientsApiTests.ReadAsync<NotesAnswer>(apps.OnPrem, Notes(clinic.Desktop), clinic.Token)).Drafts.Select(d => d.Id));
        Assert.NotEqual(webDraft, webDiscard);
    }

    // Every route asks the chart's gate first: another clinician's patient, or nobody's ID, gets the chart's refusal, and
    // nothing is read, written or recorded.
    [Fact]
    public async Task A_chart_not_open_to_the_clinician_is_refused_everywhere_and_nothing_is_recorded()
    {
        var owner = await ClinicAsync("Dr. Desktop Notes Owner");
        var note = await SignedNoteAsync(owner.Session.Client, owner.Desktop);
        var (draft, _) = await ReviewedDraftAsync(owner.Session.Client, owner.Desktop);
        var stranger = await apps.CreateStaffAsync("Dr. Desktop Notes Stranger", StaffRoles.Clinician);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, stranger);

        foreach (var patient in new[] { owner.Desktop, Guid.NewGuid() })
        {
            foreach (var path in new[] { Notes(patient), Note(patient, note), Draft(patient, draft) })
            {
                await AssertRefusedAsync(await SendAsync(apps.OnPrem, HttpMethod.Get, path, token, null), HttpStatusCode.Forbidden, NotYours, RefusalCodes.NotOnPanel);
            }

            foreach (var (path, body) in new (string, object?)[]
            {
                (Draft(patient, draft) + "/sign", new { version = 2, confirmed = true }), (Draft(patient, draft) + "/discard", new { version = 2 }),
                (Note(patient, note) + "/addenda", new { text = "Synthetic." }), (Note(patient, note) + "/sensitivity", new { mark = true, reason = "Synthetic reason." }),
                (Note(patient, note) + "/summaries", new { talkedAbout = "a", found = "b", nextSteps = "c" }),
                (Note(patient, note) + $"/summaries/{Guid.NewGuid()}/withdraw", new { reason = "Synthetic reason." }),
            })
            {
                await AssertRefusedAsync(await PostAsync(path, token, body), HttpStatusCode.Forbidden, NotYours, RefusalCodes.NotOnPanel);
            }
        }

        Assert.Equal(0, await apps.AuditEventsAsync(AuditActions.Read, actorId: stranger.Id));
        Assert.Empty(await EventsSinceAsync(stranger.Id, owner.Desktop, DateTimeOffset.MinValue));
        Assert.Single((await DesktopPatientsApiTests.ReadAsync<NotesAnswer>(apps.OnPrem, Notes(owner.Desktop), owner.Token)).Drafts);
    }

    // Under emergency access the notes can be read, as the web chart lists them and the note page shows them; every
    // change needs the patient on the panel, and says so in the page's words, writing nothing.
    [Fact]
    public async Task Under_emergency_access_notes_are_read_and_changes_refused_in_the_pages_words()
    {
        var owner = await ClinicAsync("Dr. Desktop Notes Panel");
        var note = await SignedNoteAsync(owner.Session.Client, owner.Desktop);
        var covering = await apps.CreateStaffAsync("Dr. Desktop Notes Covering", StaffRoles.Clinician);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, covering);
        await AnswerAsync<EmergencyAccessStarted>(await PostAsync($"/api/desktop/patients/{owner.Desktop}/emergency-access", token, new { reason = EmergencyAccessFlows.Reason }));

        var list = await DesktopPatientsApiTests.ReadAsync<NotesAnswer>(apps.OnPrem, Notes(owner.Desktop), token);
        Assert.Equal((note, false, 0), (Assert.Single(list.Notes).Id, list.OnPanel, list.Drafts.Count));
        var view = await DesktopPatientsApiTests.ReadAsync<NoteAnswer>(apps.OnPrem, Note(owner.Desktop, note), token);
        Assert.False(view.OnPanel);

        var writes = await EventsSinceAsync(covering.Id, owner.Desktop, DateTimeOffset.MinValue);
        await AssertRefusedAsync(await PostAsync(Note(owner.Desktop, note) + "/addenda", token, new { text = "Synthetic." }), HttpStatusCode.Forbidden,
            "To sign an addendum, add this patient to My patients.");
        await AssertRefusedAsync(await PostAsync(Note(owner.Desktop, note) + "/sensitivity", token, new { mark = true, reason = "Synthetic reason." }),
            HttpStatusCode.Forbidden, "To change this, add this patient to My patients.");
        await AssertRefusedAsync(await PostAsync(Note(owner.Desktop, note) + "/summaries", token, new { talkedAbout = "a", found = "b", nextSteps = "c" }),
            HttpStatusCode.Forbidden, "To write a visit summary, add this patient to My patients.");
        await AssertRefusedAsync(await PostAsync(Note(owner.Desktop, note) + $"/summaries/{Guid.NewGuid()}/withdraw", token, new { reason = "Synthetic reason." }),
            HttpStatusCode.Forbidden, "To withdraw a visit summary, add this patient to My patients.");
        var after = await EventsSinceAsync(covering.Id, owner.Desktop, DateTimeOffset.MinValue);
        Assert.Equal(writes.Count + 4, after.Count);
        Assert.All(after.Skip(writes.Count), e => Assert.Equal("read patients visit-note", e));
    }

    // An administrator's token is refused, as at every patient route.
    [Fact]
    public async Task An_administrators_token_is_refused()
    {
        var admin = await apps.CreateStaffAsync("Desktop Notes Admin", StaffRoles.Admin);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, admin);
        using var refused = await SendAsync(apps.OnPrem, HttpMethod.Get, Notes(Guid.NewGuid()), token, null);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("no-store", (await SendAsync(apps.OnPrem, HttpMethod.Get, Notes(Guid.NewGuid()), await apps.DesktopTokenAsync(), null)).Headers.CacheControl?.ToString());
    }

    // "action table part" for each event by the account about the patient since the moment given, in the order recorded.
    async Task<List<string>> EventsSinceAsync(Guid actor, Guid patient, DateTimeOffset since) => await apps.QueryAsync(
        """
        SELECT action || ' ' || coalesce(table_name, '-') || ' ' || coalesce(part, '-') FROM ehr.audit_events
        WHERE actor_id = @a AND patient_id = @p AND occurred_at >= @since ORDER BY 1
        """,
        ("a", actor), ("p", patient), ("since", since));

    // The same, for the events that aren't reads: what a change records.
    async Task<List<string>> WritesSinceAsync(Guid actor, Guid patient, DateTimeOffset since) =>
        [.. (await EventsSinceAsync(actor, patient, since)).Where(e => !AuditActions.Reads.Contains(e.Split(' ')[0]))];

    // The same, for the reads alone.
    async Task<List<string>> ReadsSinceAsync(Guid actor, Guid patient, DateTimeOffset since) =>
        [.. (await EventsSinceAsync(actor, patient, since)).Where(e => AuditActions.Reads.Contains(e.Split(' ')[0]))];

    static async Task AssertRefusedAsync(HttpResponseMessage response, HttpStatusCode status, string problem, string? code = null)
    {
        using (response)
        {
            Assert.True(response.StatusCode == status, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Cancel)}");
            var refusal = (await response.Content.ReadFromJsonAsync<Refusal>(JsonSerializerOptions.Web, Cancel))!;
            Assert.Equal((problem, code), (refusal.Problem, refusal.Code));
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
