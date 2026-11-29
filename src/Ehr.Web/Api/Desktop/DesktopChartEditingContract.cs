using System.Text.Json.Serialization;

namespace Ehr.Web.Api.Desktop;

// The JSON that DesktopChartEditingApi receives and sends (camelCase on the wire): the vital signs page and the chart's
// lists, for the desktop's own screens. Times are UTC; ClinicTimeZone names the zone the desktop writes them in, and
// ClockName what the web calls that clock ("clinic time", or "UTC").

public static class ChartEditingRefusals
{
    // A 403 for a write (or the form for one) to a chart open only under the clinician's emergency access: it reads,
    // and only a clinician with the patient on their panel writes, as on the web. Problem says what to do.
    public const string ReadOnly = "read-only";
}

// The vital signs page (Vitals/Index): the sets listed, newest first, each sign's row and the trends, and the form.
// CanRecord: the form is offered (the patient on the clinician's panel, and the clinic's server reachable); OnPanel
// false says "To record vital signs, add this patient to My patients."; NeedsServer: on the panel, but the clinic's
// server can't be reached, so nothing can be recorded or marked now. TakenAt: the form's default, the clinic's clock
// now, as a datetime-local field takes it. InError: how many readings are entered in error; ShowErrors and Earlier echo
// what was asked; MoreSets: sets beyond those listed.
public sealed record VitalsAnswer(
    string PatientName, IReadOnlyList<FlowsheetSet> Sets, IReadOnlyList<FlowsheetRow> Rows, IReadOnlyList<VitalTrend> Trends,
    IReadOnlyList<VitalField> Fields, string TakenAt, bool OnPanel, bool CanRecord, bool NeedsServer, int InError, bool ShowErrors, bool Earlier,
    bool MoreSets, int Columns, string ClockName, string ClinicTimeZone, CopyOf Copy);

// One set's column: when it was taken, its address for marking it ("yyyy-MM-ddTHH:mm:ss", UTC), and whether it has a
// reading that stands, so it can be marked entered in error.
public sealed record FlowsheetSet(DateTimeOffset TakenAt, string At, bool Markable);

// One sign's row: its code, name and unit as the page shows them, and its cell in each set, in the sets' order.
public sealed record FlowsheetRow(string Code, string Name, string? Unit, IReadOnlyList<FlowsheetCell> Cells);

// A cell: the value that stands ("120/80" for a blood pressure), or null, with its flags; and, when entries in error are
// shown, those of this sign at this time, struck through, each with its reason.
public sealed record FlowsheetCell(string? Shown, IReadOnlyList<string> Flags, IReadOnlyList<StruckValue> InError);

public sealed record StruckValue(string Shown, string? Reason);

// A trend (_Trend): its title and unit, its summary sentence, what its shapes mean for a screen reader (Shapes), every
// value, newest first, as its table lists them, and its chart as the page draws it (Chart).
public sealed record VitalTrend(
    string Code, string Title, string? Unit, string Summary, IReadOnlyList<TrendValue> Values, TrendChart? Chart = null, string? Shapes = null);

// The trend's chart in the page's own coordinates (Trend: Width by Height), worked out by the server as the page's SVG is:
// the reference range's band (absent without a range), the line through the points, and each point, oldest first, a
// diamond when Outside (flagged), a circle otherwise.
public sealed record TrendChart(int Width, int Height, TrendBand? Band, string Line, IReadOnlyList<TrendMark> Points);

public sealed record TrendBand(string Y, string Height);

public sealed record TrendMark(string X, string Y, bool Outside);

// Flag: "outside the range", "needs follow-up", or null.
public sealed record TrendValue(DateTimeOffset TakenAt, string Shown, string? Flag);

// A field of the form: its LOINC code, label and unit.
public sealed record VitalField(string Code, string Label, string Unit);

// Recording a set: the values typed by LOINC code, and when, on the clinic's clock ("yyyy-MM-ddTHH:mm").
// Field errors come back as a ValidationProblem keyed by LOINC code, "takenAt", and "" for the whole form.
public sealed record RecordVitals(IReadOnlyDictionary<string, string?>? Values, string? TakenAt);

// A set recorded: the page's notice ("Saved.").
public sealed record VitalsRecorded(string Notice);

// Marking readings of a set entered in error (Vitals/Error): the set's readings that stand, a blood pressure as one
// (both numbers in Shown), to choose from.
public sealed record VitalSetAnswer(
    string PatientName, DateTimeOffset TakenAt, string At, IReadOnlyList<SetReading> Readings, string ClockName, string ClinicTimeZone, CopyOf Copy);

public sealed record SetReading(Guid Id, string Name, string Shown, string? Unit);

// The set's readings chosen and the reason (required, at most 500 characters). Errors keyed "chosen", "reason", "".
public sealed record MarkInError(IReadOnlyList<Guid>? Chosen, string? Reason);

// How many readings were marked.
public sealed record MarkedInError(int Marked);

// The chart's three lists, with each entry's ID, as the web chart lists them (sensitive ones only when asked for, and
// counted otherwise). AllergyStatus: "listed", "none-known" or "not-recorded"; NoKnownAllergiesRecordedAt/By with
// "none-known". CanChange: Add, Change and "Record no known allergies" are offered (on the panel, the clinic's server
// reachable).
public sealed record ChartListsAnswer(
    string PatientName, IReadOnlyList<ListedAllergy> Allergies, IReadOnlyList<ListedMedication> Medications, IReadOnlyList<ListedDiagnosis> Diagnoses,
    string AllergyStatus, DateTimeOffset? NoKnownAllergiesRecordedAt, string? NoKnownAllergiesRecordedBy, int SensitiveHidden, bool SensitiveShown,
    bool OnPanel, bool CanChange, string ClinicTimeZone, CopyOf Copy);

public sealed record ListedAllergy(Guid Id, string Display, string? Reaction, bool HighRisk);

public sealed record ListedMedication(Guid Id, string Display, string? Dosage, bool Sensitive);

public sealed record ListedDiagnosis(Guid Id, string Display, string? Code, DateOnly? OnsetDate, bool Sensitive);

// The entry form (Lists/Entry): its heading's words ("Add allergy"), the name field's label and hint, the code kind its
// search takes (GET .../codes), the fields filled, and the choices. NewEntryId: a new entry's ID, sent back with the save
// so sending it twice saves one entry. SensitiveByCode: a diagnosis whose code makes it sensitive, its box checked and
// fixed.
public sealed record ChartEntryAnswer(
    string PatientName, string List, string Heading, string One, string Label, string Hint, string Kind, bool IsNew, Guid? NewEntryId, ChartEntryFields Fields,
    IReadOnlyList<Choice> Statuses, IReadOnlyList<Choice> Severities, IReadOnlyList<Choice> Criticalities, IReadOnlyList<string> Reactions,
    bool SensitiveByCode, int MaximumLength, CopyOf Copy);

public sealed record Choice(string Code, string Name);

// The entry's fields, as the form sends them back too. Dates "yyyy-MM-dd"; Severity and Criticality codes, null for "Not
// recorded". Which fields a list has: allergies Reaction, Severity, Criticality; medications Dosage, Started, Stopped,
// Sensitive; diagnoses Onset, Sensitive; each Name and Status. NewEntryId: with a new entry, the ID its form gave.
// Field errors come back as a ValidationProblem keyed "name", "status", "reaction", ... (camelCase). Sent back: an
// empty Severity or Criticality is "Not recorded", as the page's empty option; Sensitive absent keeps a changed entry's
// own (and is false for a new one), so a client that doesn't send it never unmarks a sensitive entry.
public sealed record ChartEntryFields(
    string? Name, string? Status, string? Reaction = null, string? Severity = null, string? Criticality = null, string? Dosage = null,
    string? Started = null, string? Stopped = null, string? Onset = null, bool? Sensitive = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? NewEntryId = null);

// An entry saved: its ID, its list and the "Saved." notice's words as the chart says them.
public sealed record ChartEntrySaved(Guid Id, string List, string Notice);

// "Record no known allergies" recorded (or already recorded): the chart's words.
public sealed record NoKnownAllergiesSaved(string Notice);

// The history of the lists (Lists/History), newest first. SensitiveHidden: changes left out; More: only the latest
// Limit are listed.
public sealed record ChartHistoryAnswer(
    string PatientName, IReadOnlyList<HistoryChange> Changes, bool More, int Limit, int SensitiveHidden, bool SensitiveShown, string ClockName,
    string ClinicTimeZone, CopyOf Copy);

// ChangedBy: "The system" when nobody is named. List: "Allergy", "Medication" or "Diagnosis". Change: each line.
public sealed record HistoryChange(DateTimeOffset ChangedAt, string ChangedBy, string List, string Entry, IReadOnlyList<string> Change);

// A reference code offered as the clinician types (Lists/Codes): its name, and for a diagnosis its code beside it.
public sealed record CodeOption(string Name, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Label);
