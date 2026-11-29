using System.Text.Json;
using Ehr.Web.Api.Dictation;

namespace Ehr.Web.Api.Desktop;

// The JSON that DesktopNotesApi receives and sends (camelCase on the wire): what the web's note pages show, field for
// field, so the desktop app's notes screens read the same. Times are UTC instants; the desktop writes them in the clinic's
// time zone, which every answer names.

// A patient's notes, as the web chart's notes panel lists them. Drafts: the clinician's own unsigned drafts, newest
// first, only for a patient on their panel ("Your drafts"). Notes: the signed notes, newest first, sensitive ones only
// when asked for (SensitiveShown), otherwise counted (SensitiveHidden). OnPanel: the patient is on the clinician's panel,
// which writing a note needs; off it, the chart is open under emergency access and "To write a note, add this patient to
// My patients." is said instead.
public sealed record NotesAnswer(
    IReadOnlyList<ListedDraft> Drafts, IReadOnlyList<ListedNote> Notes, int SensitiveHidden, bool SensitiveShown, bool OnPanel, CopyOf Copy,
    string ClinicTimeZone);

// "Open draft · unsigned": the draft's ID and the version the server has, which signing names.
public sealed record ListedDraft(Guid Id, long Version);

// "Signed note · <when>", tagged "Sensitive" and "Summary released" as the chart tags them.
public sealed record ListedNote(Guid Id, DateTimeOffset SignedAt, bool Sensitive, bool SummaryReleased);

// One section of a note or draft, under the heading it was written with (NoteSections): Subjective, Objective, Assessment
// and Plan; History, Assessment and Plan for one written before them; or "Draft text" for a draft the desktop last saved.
public sealed record NoteSectionText(string Title, string Text);

// A change to something's sensitivity after it was signed or released, as the note's page writes it under the item:
// Words ("Marked sensitive by Dr. Hale", "Unmarked as sensitive", "Sensitive with the note"), then when, then the reason.
public sealed record SensitivityChange(string Words, DateTimeOffset At, string Reason);

// A signed note as its page shows it (View): who signed it and when, its sections, whether it is sensitive, the change
// to its sensitivity since, its addenda and visit summaries, and what the page offers. OnPanel: the page offers adding an
// addendum, writing or withdrawing a summary and marking sensitive only then ("To sign an addendum, add this patient to
// My patients." otherwise). CanWrite: whether the clinic's server, which saves them, can be reached; while it can't, the
// page offers none of them. WaitingProposals: the orders and allergies the note's dictations proposed that still wait,
// WaitingReviewId the review of the first of them ("Review it").
public sealed record NoteAnswer(
    SignedNote Note, NoteAddendaAnswer Addenda, NoteSummariesAnswer Summaries, bool SourcesSensitive, bool OnPanel, bool CanWrite, int WaitingProposals,
    CopyOf Copy, string ClinicTimeZone, Guid? WaitingReviewId = null);

// MayUnmark: the clinician may unmark it once it is sensitive (they marked it or signed the note). IsSigner: they signed it.
public sealed record SignedNote(
    Guid Id, Guid DraftId, DateTimeOffset SignedAt, string Signer, bool Sensitive, IReadOnlyList<NoteSectionText> Sections,
    SensitivityChange? SensitivityChange, bool MayUnmark, bool IsSigner);

// The addenda shown, oldest first; how many sensitive ones are hidden; whether sensitive ones were asked for.
public sealed record NoteAddendaAnswer(IReadOnlyList<NoteAddendumEntry> Shown, int SensitiveHidden, bool SensitiveShown);

// ByNoteAuthor: written by the note's signer; one that isn't is labeled "Addendum by <author>, not the note's author".
// SensitiveInherited: sensitive only because the note is ("Sensitive with the note"). CanChangeSensitivity: the page
// offers "Mark sensitive" or "Unmark as sensitive" for it (not for an addendum of a sensitive note that is sensitive).
public sealed record NoteAddendumEntry(
    Guid Id, string Text, DateTimeOffset SignedAt, string Author, bool ByNoteAuthor, bool Sensitive, bool SensitiveInherited,
    SensitivityChange? SensitivityChange, bool MayUnmark, bool CanChangeSensitivity);

// The note's visit summaries shown: the standing one first, then those withdrawn, latest first. HasStanding: one stands
// in the portal, shown or not, and then no other is offered.
public sealed record NoteSummariesAnswer(IReadOnlyList<NoteSummaryEntry> Shown, int SensitiveHidden, bool SensitiveShown, bool HasStanding);

// A visit summary's three parts (What we talked about, What we found, What happens next), who released it and when, and,
// withdrawn, who withdrew it, when and why. CanChangeSensitivity as for an addendum (not while the note or an addendum
// is sensitive and it is too).
public sealed record NoteSummaryEntry(
    Guid Id, string TalkedAbout, string Found, string NextSteps, string ReleasedBy, DateTimeOffset ReleasedAt, bool Sensitive, bool SensitiveInherited,
    SensitivityChange? SensitivityChange, DateTimeOffset? WithdrawnAt, string? WithdrawnBy, string? WithdrawnReason, bool MayUnmark,
    bool CanChangeSensitivity);

// A draft as the Confirm signature and Discard draft pages show it: as last saved, at Version, which signing names.
// SigningProblems: what stands in the way of signing it now, in the Confirm page's words (none: it can be signed).
// DiscardProblems: what stands in the way of discarding it, in the Discard page's words. OpenDictation: a dictation
// waiting on it is discarded with it. DiscardAtTheClinic: a recorded visit's review is open on it with its transcript
// kept, and this request isn't at the clinic: it is discarded only there ("Discard this draft at the clinic."), and the
// page offers no button. CanWrite: the clinic's server can be reached.
public sealed record DraftAnswer(
    Guid Id, long Version, IReadOnlyList<NoteSectionText> Sections, IReadOnlyList<string> SigningProblems, IReadOnlyList<string> DiscardProblems,
    bool OpenDictation, bool DiscardAtTheClinic, bool CanWrite, CopyOf Copy, string ClinicTimeZone);

// "Discard draft": the version shown, so text saved since is never discarded unseen.
public sealed record DiscardDraftRequest(long Version);

// "Sign note": the version reviewed, the "I have reviewed this note" tick, and "Sensitive".
public sealed record SignDraftRequest(long Version, bool Confirmed, bool Sensitive);

// The note just signed.
public sealed record DraftSigned(Guid NoteId);

// "Sign addendum": the text and, for a note that isn't sensitive, "Sensitive".
public sealed record AddendumRequest(string? Text, bool Sensitive);

// "Mark sensitive" (Mark true) or "Unmark as sensitive" (false), as the form offered it, for the note itself, or one of
// its addenda (Addendum), or one of its visit summaries (Summary), with the reason.
public sealed record SensitivityRequest(bool? Mark, string? Reason, Guid? Addendum, Guid? Summary);

// "Release visit summary": the three parts and "Sensitive".
public sealed record SummaryRequest(string? TalkedAbout, string? Found, string? NextSteps, bool Sensitive);

// "Withdraw summary": the reason.
public sealed record WithdrawSummaryRequest(string? Reason);

// What the note's page says once a change is done ("Addendum signed.", "Marked sensitive.", "Unmarked as sensitive.",
// "Released.", "Withdrawn."), and whether to show sensitive items when the note is shown again: what was just marked or
// written sensitive is shown to the person who did it, as the page shows it.
public sealed record NoteChanged(string Done, bool ShowSensitive);

// A draft as the note editor opens it (the Edit page): its four sections as the editor fills them, where their text
// came from (Origin: "sections"; "history", a draft written before four sections, its History in Subjective; or "body",
// one last saved by the desktop's offline drafts, all its text in Subjective: the page then says to sort it), its
// version, which a save names, and its visit type. VisitTypes: the visit types in the editor's order, each with its
// prompts for the four sections as the page shows them ("Title: prompt"). Definitions: what each section holds, as the
// page says under its heading, by section. DictationWaiting: a dictation into it is being recorded or waits for its
// review, ActiveReviewId that review ("Resume dictation review"). WaitingProposals: the orders and allergies its
// dictations proposed that still wait. CanWrite: the clinic's
// server can be reached; while it can't, the page shows the draft as last saved (Saved) and no editor. CanDictate:
// dictation can be taken, as the Dictate page decides it says "Dictation unavailable." or not: the clinic's server can be
// reached and, on the clinic's server, the dictation service is set up.
public sealed record EditorAnswer(
    Guid Id, long Version, string Subjective, string Objective, string Assessment, string Plan, string Origin, string? NoteTemplateCode,
    IReadOnlyList<VisitType> VisitTypes, IReadOnlyDictionary<string, string> Definitions, IReadOnlyList<NoteSectionText> Saved, bool DictationWaiting,
    int WaitingProposals, bool CanWrite, CopyOf Copy, string ClinicTimeZone, Guid? ActiveReviewId = null, bool CanDictate = false);

public sealed record VisitType(string Code, string Title, string Subjective, string Objective, string Assessment, string Plan);

// "New note": the new draft, empty, at its first version.
public sealed record DraftStarted(Guid Id, long Version);

// "Save draft" (and the editor's saving as the clinician types), or "Sign note…" (Review): the version the editor last
// had acknowledged, the four sections and the visit type, or none.
public sealed record SaveDraftRequest(long Version, string? Subjective, string? Objective, string? Assessment, string? Plan, string? NoteTemplateCode, bool Review);

// Saved, at Version. Problems: for "Sign note…", what holds the signature in the Confirm page's words; none, and it can
// be signed at Version.
public sealed record DraftSaved(long Version, IReadOnlyList<string> Problems);

// "Add vital signs to Objective…": the latest day's vital signs as text (none when there are none), the day they were
// taken, and whether it is today.
public sealed record VitalsOffer(string? Text, string? Day, bool Today);

// A dictation's review, as the Review page shows it (Notes/Review): the review's state ("recording", "pending",
// "completed"…), whether it is a recorded visit's (Ambient), the draft's Version, which a decision names, and whether the
// draft is Signed. Translated: dictated in Spanish, each field's English beside the Spanish (Statements). A recorded
// visit's: TranscriptKept, DecideAtTheClinic (kept, and this request isn't at the clinic: read-only here, "Finish this
// review at the clinic."), TranscriptGone (gone from a review still open: reject, or edit into your own words; never
// accept as offered). Transcript: the words to show, or, in TranscriptNote, what the page says in their place. Fields: the
// proposed fields in the page's order. ChartProposals: the orders and allergies it proposes. Saved: the draft as saved.
// Copy: the copy a read came from; none in a change's answer, read by the clinic's server with the change. Result: the
// dictation's result exactly as the page's snapshot has it (each field's warnings, sources and who said them, what was
// left empty and why, the instructions not carried over, the transcript's unclear passages), for the screen to show what
// the page shows before Accept; a recorded visit's without its transcript, as the page's. Conversation: a recorded
// visit's transcript as stored (its segments, who said each, the unclear ones), read at the clinic, as the page has it
// beside its snapshot; none in a change's answer, as the page's decision answers have none.
public sealed record ReviewAnswer(
    Guid Id, Guid DraftId, long Version, string State, bool Ambient, bool Signed, bool Translated, bool TranscriptKept, bool DecideAtTheClinic,
    bool TranscriptGone, string? Transcript, string? TranscriptNote, DateTimeOffset CreatedAt, IReadOnlyList<ReviewField> Fields,
    IReadOnlyList<ReviewChartProposal> ChartProposals, IReadOnlyList<NoteSectionText> Saved, bool CanWrite, CopyOf? Copy, string ClinicTimeZone,
    DictationResult? Result = null, JsonElement? Conversation = null);

// A proposed field: its heading as the page shows it, its proposal (none: "No usable suggestion"), its state and the
// page's words for it, the value proposed, the value approved, and, dictated in Spanish, each sentence beside the Spanish.
public sealed record ReviewField(
    string Field, string Label, Guid? ProposalId, string? State, string StateWords, string? OriginalValue, string? ApprovedValue,
    IReadOnlyList<TranslatedSentence> Statements);

public sealed record TranslatedSentence(string English, string Spanish);

// An order or allergy the dictation proposes, as the page shows it: its words as heard with the text either side, what
// was heard after it, its warnings while it waits (the page's "Check. …" sentences), and its decision.
public sealed record ReviewChartProposal(
    Guid Id, bool IsOrder, string KindWords, string StateWords, bool Waiting, string Before, string Words, string After, string HeardAfter,
    IReadOnlyList<string> Warnings, DateTimeOffset? DecidedAt, Guid? OrderId, Guid? AllergyId);

// A decision on one proposed field: the draft's version shown, the proposal, a key of the editor's own for this decision
// (sent again with a retry, so it is made once), "accepted", "rejected" or "edited", and the edited value.
public sealed record ReviewDecision(long Version, Guid ProposalId, Guid DecisionKey, string? Decision, string? EditedValue);

// "Reject every proposal and delete the conversation" (Version), and "Add approved fields and continue to note" (Version,
// Append: after the existing text).
public sealed record ReviewFinish(long Version, bool Append);

// A review change done. Finished: the review is over (completed, every proposal rejected, or discarded), and the note
// goes on in the editor. Review: otherwise, the review as it now stands, read with the change.
public sealed record ReviewChanged(bool Finished, ReviewAnswer? Review);
