using Ehr.Data.Inbox;
using Ehr.Domain.Phi;

namespace Ehr.Domain.Inbox;

// What the inbox offers for each item: where it opens for a clinician, and whether "Mark done" is offered for it. The
// web's inbox page (Areas/Clinical/Pages/Inbox) and the desktop's inbox API both ask here, so the two offer the same.
public static class InboxActions
{
    // An order's results are done by acknowledging them on their own page, which records who and when, an
    // administrator's item for results no clinician could receive too (step 18a), a refill request by answering it
    // (step 13d), and an emergency access by reviewing it (step 18). Anything else, a result item with no order behind
    // it included, is marked done in the inbox. Off-site, marking needs the clinic's server too, which the caller adds.
    public static bool MarkedHere(InboxEntry item) =>
        !((item.Kind is InboxItemKind.Result or InboxItemKind.UnroutedResult) && item.SourceTable == "orders")
        && !(item.Kind == InboxItemKind.RefillRequest && item.SourceTable == "refill_requests")
        && !(item.Kind == InboxItemKind.EmergencyAccessReview && item.SourceTable == "break_glass_accesses");

    // Where an item opens for a clinician, with the words of its link: null when it opens nowhere for them. At most one
    // of these fits an item, each kind having its own source.
    public static InboxLink? ClinicianLink(InboxEntry item)
    {
        if (item.PatientId is null || item.SourceId is not { } source)
        {
            return null;
        }

        return item switch
        {
            // Step 13e: the item is the way to the answers only while it is open (PhiReader.FormAnswersAsync).
            { Kind: InboxItemKind.FormAlert, SourceTable: "questionnaire_responses", DoneAt: null } => new(InboxLink.FormAnswers, source, "Open the answers"),
            // Where it gets acknowledged, which is what marks it done.
            { Kind: InboxItemKind.Result, SourceTable: "orders" } => new(InboxLink.Results, source, "Open the results"),
            // Step 10b: someone else added to a note this clinician signed.
            { Kind: InboxItemKind.Addendum, SourceTable: "clinical_notes" } => new(InboxLink.Note, source, "Open the note", "addenda"),
            // Step 13a: someone else withdrew a visit summary this clinician released.
            { Kind: InboxItemKind.SummaryWithdrawn, SourceTable: "clinical_notes" } => new(InboxLink.Note, source, "Open the note", "summary"),
            // Step 13d: where it gets answered, which is what marks it done.
            { Kind: InboxItemKind.RefillRequest, SourceTable: "refill_requests" } => new(InboxLink.Refill, source, "Review the request"),
            // Where it came from: the conversation, which is where it gets answered.
            { SourceTable: "message_threads" } => new(InboxLink.Conversation, source, "Open the conversation"),
            _ => null,
        };
    }
}

// Where an inbox item opens: Target is one of the names below, Source the row it opens (the answers, order, note,
// refill request or conversation), Words its link's, and Fragment the part of the page it opens at, when one.
public sealed record InboxLink(string Target, Guid Source, string Words, string? Fragment = null)
{
    public const string FormAnswers = "form-answers";

    public const string Results = "results";

    public const string Note = "note";

    public const string Refill = "refill";

    public const string Conversation = "conversation";
}
