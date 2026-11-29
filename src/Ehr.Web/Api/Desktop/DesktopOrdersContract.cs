using System.Text.Json.Serialization;

namespace Ehr.Web.Api.Desktop;

// The JSON that DesktopOrdersApi receives and sends (camelCase on the wire). Every word a screen shows of an order, a
// warning or a result is the server's, as the web pages put it (OrderForms, OrderSafetyText, TestNames, Units): the
// desktop draws them and works out none of them. Times are UTC; ClinicTimeZone names the zone the desktop writes them in.

// A refusal's stable names, for the desktop to act on rather than the words (Refusal.Code).
public static class OrderRefusalCodes
{
    // Signing: warnings that don't stop the order haven't been shown. The desktop asks for the form again with the
    // item, the type, and the same replaces, refill or proposal it signs with (GET .../orders/form?type=&item=&replaces=
    // &refill=&proposal=) to show them, and the next "Sign order" sends safetySeen. A change's form reads the item under
    // the replaced order's type whatever type is asked for; a refill's is always a medication.
    public const string Notes = "order-notes";

    // The order to change or discontinue is no longer active: someone discontinued or changed it first.
    public const string Gone = "order-gone";

    // The refill request was answered first, or can no longer be approved.
    public const string RefillClosed = "refill-closed";

    // The dictation's proposal the order was opened from was decided first (dismissed, or ordered in another window).
    public const string ProposalDecided = "proposal-decided";

    // The order's results changed while they were shown (a result filed, or acknowledged, by someone else).
    public const string Stale = "results-changed";

    // The chart is open, under emergency access, but the action needs the patient on the clinician's panel.
    public const string NotOnPanel = "orders-need-panel";
}

// An active order as the chart lists it: its type's name, and its details in the form's order ("Dose: 500 mg; …").
public sealed record ListedOrder(Guid Id, string Type, string TypeName, string Display, string Summary, DateTimeOffset SignedAt);

// A lab order with results in, as the chart's Results panel lists it: its short name, the full one when it differs,
// when its latest result was released, how many results are outside their range, and whether anyone acknowledged them.
public sealed record ResultedListed(
    Guid Id, string Name, string? FullName, DateTimeOffset? ResultedAt, int Abnormal, bool Acknowledged);

// GET .../orders: the active orders, newest first, and the results, those to acknowledge first. OnPanel: the patient is
// on the clinician's panel; Writable: and the clinic's server can be reached, so the chart's "New order", "Change" and
// "Discontinue…" are offered (the chart's own rule). Otherwise the screen says, as the chart does, "To place an order,
// add this patient to My patients."
public sealed record OrdersAnswer(
    IReadOnlyList<ListedOrder> Active, IReadOnlyList<ResultedListed> Resulted, bool OnPanel, bool Writable, CopyOf Copy, string ClinicTimeZone);

// A discontinued order as its page lists it. Changed: a changed order replaced it (the page's "Changed" tag).
public sealed record DiscontinuedEntry(
    Guid Id, string Type, string TypeName, string Display, string Summary, DateTimeOffset SignedAt, DateTimeOffset DiscontinuedAt,
    string DiscontinuedBy, string Reason, bool Changed);

// GET .../orders/discontinued: newest first, up to Limit; More when there are more ("Latest 100 discontinued orders.").
public sealed record DiscontinuedAnswer(IReadOnlyList<DiscontinuedEntry> Orders, bool More, int Limit, CopyOf Copy, string ClinicTimeZone);

// An order type the form offers, and its name ("Lab").
public sealed record OrderTypeChoice(string Type, string Name);

// A detail the type asks for: its name, the form's label, and whether it is required.
public sealed record OrderFieldShown(string Name, string Label, bool Required);

// The order a change replaces, as the form shows it: "Order being changed. Metformin 500 mg tablet Dose: … · signed …".
public sealed record ReplacedOrder(Guid Id, string Display, string Summary, DateTimeOffset SignedAt);

// The refill request the order approves (step 13d), as the form shows it beside the order.
public sealed record RefillShown(
    Guid Id, string MedicationDisplay, bool Sensitive, string AskedBy, DateTimeOffset RequestedAt, string OnChart, string? Note);

// The order the clinician's dictation proposed (step 15), as the form shows it at its top: nothing is filled in from it.
// Before, Words and After: what was heard, the words marked; HeardAfter: what was heard after it, when anything was;
// Checks: the review's warnings beside it, each a sentence ("Check. You may have corrected this just after it: “…”").
public sealed record ProposedShown(
    Guid Id, Guid DraftId, Guid ReviewId, string Before, string Words, string After, string HeardAfter, IReadOnlyList<string> Checks,
    DateTimeOffset DictatedAt);

// An active order of the same product, which needs a reason: "An active order for … was signed …".
public sealed record DuplicateShown(string Display, DateTimeOffset SignedAt);

// A safety warning (step 8) in the form's words: its heading, its severity's name, the one line of advice, the source's
// detail and "Source: …" line, and whether it stops the order until a reason is given. Kind and SourceCode are the
// page's data-safety attributes; LookUp, DDInter's checker when the source is DDInter.
public sealed record WarningShown(
    string Kind, string SourceCode, string Heading, string Severity, string Advice, string? Detail, string Source, bool NeedsReason,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LookUp = null);

// What the database knows against the item: the duplicates and the warnings, allergies first, then interactions from
// the most severe. Stops: a warning needs an override reason ("Check before signing"); otherwise any warnings are notes
// that don't stop the order ("Be aware").
public sealed record OrderCheck(string Item, IReadOnlyList<DuplicateShown> Duplicates, IReadOnlyList<WarningShown> Warnings, bool Stops);

// GET .../orders/form?type=&item=&replaces=&refill=&proposal=: the order form. Proposed: the dictation's proposal it was
// opened from (proposal=), shown above it. Type: the type chosen, or null, when only the
// choice of type is shown ("Select an order type."); Types: the choice, offered for a new order only (a change keeps
// its type, a refill is a medication). Catalog: the type's common items, which the item's list starts with; the rest
// come from .../orders/catalog as the clinician types. Item and Details: what the form opens filled with, a changed
// order's or a refill's item. ItemFixed: a refill's item, which can't be changed. Check: for an item given, when it is
// the catalog's. Medication orders show the decision-support disclaimer.
public sealed record OrderFormAnswer(
    string? Type, IReadOnlyList<OrderTypeChoice> Types, IReadOnlyList<OrderFieldShown> Fields, IReadOnlyList<string> Catalog, string? Item,
    IReadOnlyDictionary<string, string> Details, bool ItemFixed, ReplacedOrder? Replaced, RefillShown? Refill, OrderCheck? Check,
    int MaximumLength, int MaximumReasonLength, CopyOf Copy, string ClinicTimeZone,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProposedShown? Proposed = null);

// GET .../orders/catalog?type=&q=: the items matching what was typed, as the web form suggests them.
public sealed record CatalogMatches(IReadOnlyList<string> Items);

// POST .../orders: "Sign order". Replaces: the active order a change replaces ("Sign changed order"); Refill: the refill
// request it approves. SafetySeen: the notes that don't stop the order have been shown. The actor is the token's.
public sealed record OrderRequest(
    string? Type, string? Item, Dictionary<string, string?>? Details, string? DuplicateReason, string? SafetyReason, bool SafetySeen,
    string? ChangeReason, Guid? Replaces, Guid? Refill, Guid? Proposal = null);

// The order signed. Changed: it replaced an order ("Order changed."); RefillApproved: it answered a refill request;
// ProposalOrdered: it decided the dictation's proposal it was opened from.
public sealed record OrderSigned(Guid Id, string Display, bool Changed, bool RefillApproved, bool ProposalOrdered = false);

// POST .../orders/{orderId}/discontinue: the reason.
public sealed record DiscontinueRequest(string? Reason);

// The order discontinued.
public sealed record OrderDiscontinued(Guid Id);

// A result filed: the test's short name, the full one when it differs, the value with its unit as shown, its flag
// ("High" or "Low"), the reference range with its unit, and when the sample was collected.
public sealed record ResultShown(
    string Code, string Name, string? FullName, string Value, string? Flag, string Range, DateTimeOffset CollectedAt);

// A test still waiting for its result, as the entry form labels it: the short name and "(mmol/L; reference range 3.5 to 5.1)".
public sealed record WaitingTest(string Code, string Name, string? FullName, string Hint);

// GET .../orders/{orderId}/results: the order's results, abnormal first, as the results page shows them. Abnormal: how
// many filed are outside their range. Seen: what this answer shows, which "Acknowledge results" sends back.
// CanAcknowledge: results nobody has acknowledged, and the clinician may (on their panel, the clinic's server
// reachable). OpenToResults: a lab order still taking results; CanEnter: and the clinician may enter them, with Waiting
// the tests to enter; LabConnected: a lab files them itself. ClockName: the collection time's clock ("UTC" or "clinic
// time"); CollectedDefault: the field's starting value, now on that clock.
public sealed record ResultsAnswer(
    Guid OrderId, string Display, string Type, string Status, string SignedBy, DateTimeOffset SignedAt, IReadOnlyList<ResultShown> Filed,
    IReadOnlyList<WaitingTest> Waiting, int Abnormal, string? AcknowledgedBy, DateTimeOffset? AcknowledgedAt, string Seen, bool OnPanel,
    bool CanAcknowledge, bool OpenToResults, bool CanEnter, bool LabConnected, string ClockName, string CollectedDefault, CopyOf Copy,
    string ClinicTimeZone, IReadOnlyList<TrendShown>? Trends = null);

// One test's values over time, as the results page draws it (_Trend.cshtml, docs/brand: sc-trend), every place on the
// chart worked out by the server (Trend): the title and its unit as shown, the chart's size, the reference range's band (absent
// without one), the line's points as an SVG polyline's, each point and whether it is outside its range (a diamond),
// the sentence under it with the screen reader's note, and every value for the table, newest first.
public sealed record TrendShown(
    string Code, string Title, string? Unit, int Width, int Height, TrendBand? Band, string Line, IReadOnlyList<TrendMark> Points, string Summary, string? Note,
    string ClockName, IReadOnlyList<TrendRow> Rows);

public sealed record TrendBand(string Y, string Height);

public sealed record TrendMark(string X, string Y, bool Outside);

// A row of the trend's table: when, on the clinic's clock as the page writes it, and the value with its flag's words.
public sealed record TrendRow(string Taken, string Value);

// POST .../orders/{orderId}/results: the values typed, by test code, and when the sample was collected, on the clinic's
// clock as a datetime-local field sends it ("2026-11-29T09:30").
public sealed record FileResultsRequest(Dictionary<string, string?>? Values, string? CollectedAt);

// POST .../orders/{orderId}/results/acknowledge: what the screen showed (ResultsAnswer.Seen).
public sealed record AcknowledgeRequest(string? Seen);

// A write to an order's results done: "Results filed." or "Results acknowledged."
public sealed record ResultsSaved(string Done);

// GET .../refills/{requestId}: the refill request, as its page shows it. State: "waiting", "approved" or "declined".
// OnChart: the medication as the chart has it now, with its status ("Active"). Renewable: "Approve request…" is offered
// (the order form for it); NotRenewable: why not, in the page's words, when it waits and isn't. Writable: the clinic's
// server can be reached, which answering needs ("Answering a refill request needs the clinic's server.").
public sealed record RefillAnswer(
    Guid Id, string MedicationDisplay, bool Sensitive, string OnChart, string AskedBy, DateTimeOffset RequestedAt, string? Note, string State,
    string? DecidedBy, DateTimeOffset? DecidedAt, string? OrderedDisplay, string? DeclineMessage, bool Renewable, string? NotRenewable,
    int MaxDeclineLength, bool Writable, CopyOf Copy, string ClinicTimeZone);

// POST .../refills/{requestId}/decline: the message to the patient.
public sealed record DeclineRequest(string? Message);

// The request declined.
public sealed record RefillDeclinedAnswer(Guid Id);
