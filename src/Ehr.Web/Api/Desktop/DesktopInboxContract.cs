using System.Text.Json.Serialization;

namespace Ehr.Web.Api.Desktop;

// The JSON that DesktopInboxApi receives and sends (camelCase on the wire): what the web's inbox page and a clinician's
// message pages show, field for field, so the desktop app's screens read the same. Times are UTC; ClinicTimeZone, an
// IANA name, is the zone the desktop writes them in, as the pages do.

// The app bar's count (GET /api/desktop/inbox/count), for a clinician's or an administrator's token: how many items in
// the account's own inbox still need action, the number the web's app bar shows.
public sealed record InboxCount(int Waiting);

// The clinician's inbox: the page's items but those an administrator is given as one (DesktopAdminApi's inbox), what
// needs action, or with done=true what was done, in the page's order, up to Limit, and More when there are more of
// those. NotNow: off-site while the clinic's server can't be reached, the page's words for why nothing can be marked
// done ("Marking an item done needs the clinic's server."); null when it can.
public sealed record ClinicianInbox(
    IReadOnlyList<ClinicianInboxItem> Items, bool More, int Limit, string? NotNow, CopyOf Copy, string ClinicTimeZone);

// One item as the page's row shows it. KindName: the page's tag for its kind. The patient by name, "Family, Given", and
// MRN, as the page names them to a clinician; each a recorded read of the patient with the inbox's part. Abnormal: a
// result with a value outside its reference range (the page's "Abnormal" tag). NeedsReview: a pre-visit form's answer
// to review (its "Needs review" tag). MarkDone: the page offers "Mark done" for it. Opens: where it opens, the page's
// link. Note: what the page says under the item ("Once done, the answers open only from the chart." for a pre-visit
// form still to do, "Open from the patient's chart." for one done whose patient is on the panel), or null.
public sealed record ClinicianInboxItem(
    Guid Id, string Kind, string KindName, string Summary, DateTimeOffset CreatedAt, DateTimeOffset? DoneAt, Guid? PatientId, string? PatientName,
    string? PatientMrn, bool Abnormal, bool NeedsReview, bool MarkDone, InboxOpens? Opens, string? Note);

// Where an item opens: Target is "conversation", "results", "note", "refill" or "form-answers"; Source the row it opens
// (the conversation, order, note, refill request or form's answers) for the patient PatientId; Words the link's words;
// Fragment the part of the page it opens at ("addenda" or "summary" for a note), or absent.
public sealed record InboxOpens(
    string Target, Guid PatientId, Guid Source, string Words, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Fragment);

// "Mark done" done: the item marked.
public sealed record InboxItemDone(Guid Id);

// A patient's conversations, as the chart's Messages section lists them: the latest few, latest first. MayWrite: the
// chart offers "New message" (the patient on the clinician's panel and the clinic's server reachable). The patient by
// name ("Family, Given") and MRN, for the screen's heading.
public sealed record PatientConversations(
    Guid PatientId, string PatientName, string PatientMrn, IReadOnlyList<ConversationListed> Threads, bool MayWrite, CopyOf Copy, string ClinicTimeZone);

// New: the patient has written in it since the care team last opened it (the chart's "New" tag).
public sealed record ConversationListed(Guid Id, string Subject, DateTimeOffset LastMessageAt, bool New);

// One conversation as its page shows it: the subject and the messages in order. MayReply: the page offers its reply
// form; otherwise CannotReply says why, in the page's words ("To reply, add this patient to My patients." or "Messages
// can't be sent until the clinic's server is back.").
public sealed record Conversation(
    Guid Id, Guid PatientId, string PatientName, string PatientMrn, string Subject, IReadOnlyList<ConversationMessage> Messages, bool MayReply,
    string? CannotReply, CopyOf Copy, string ClinicTimeZone);

// One message: Sender "staff" or "patient"; From as the page names the writer; Mine: from the care team's side, which
// the page marks as its reader's own.
public sealed record ConversationMessage(Guid Id, string Sender, string From, string Body, DateTimeOffset SentAt, bool Mine);

// A new conversation, as the New message page's form sends it.
public sealed record NewConversation(string? Subject, string? Body);

// A reply, as the conversation page's form sends it.
public sealed record ConversationReply(string? Body);

// Sent: the conversation it is in, which GET .../messages/{thread} shows, with "Sent." as the page says.
public sealed record ConversationSent(Guid ThreadId);
