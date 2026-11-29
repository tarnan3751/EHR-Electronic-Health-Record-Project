using System.Globalization;
using Ehr.Data.Patients;
using Ehr.Domain.Phi;

namespace Ehr.Domain.Patients;

// Adding or changing one entry of a patient's allergies, medications or diagnoses from the entry form (the expansion
// plan's step 2): the form's rules and words, and the entry they build. The web's entry form (Lists/Entry) and the
// desktop's entry screen both send what was typed here, so neither decides it alone. The entry's name must be one of the
// reference codes, unless it is the name it already has; nothing is deleted, an entry that no longer applies is given
// another status. Who may write is the caller's gate (a clinician with the patient on their panel) and the database's
// (ChartLists). `form` is the entry form as read through PhiReader (ChartEntryAsync): the entry being changed, when one
// is, already checked to be this patient's.
public sealed class ChartEntries(ChartLists lists)
{
    // The three lists by their name in the address: the table, the kind of reference code, what to call one entry, and
    // the label of its name field.
    public static readonly IReadOnlyDictionary<string, (string Table, string Kind, string One, string Label)> Lists =
        new Dictionary<string, (string, string, string, string)>
        {
            ["allergies"] = (ChartListWords.Allergies, ClinicalCodeKind.Allergen, "allergy", "Substance"),
            ["medications"] = (ChartListWords.Medications, ClinicalCodeKind.Medication, "medication", "Medication"),
            ["diagnoses"] = (ChartListWords.Diagnoses, ClinicalCodeKind.Condition, "diagnosis", "Diagnosis"),
        };

    // The fields in the order the form shows them, by the names its errors are keyed by.
    public static readonly string[] FieldOrder = ["Name", "Reaction", "Severity", "Criticality", "Dosage", "Started", "Stopped", "Onset", "Status"];

    // Checks what was typed against the form's rules. The answer's errors are keyed by field ("Name", "Status", ...):
    // empty when the entry may be saved. `statuses` are the ones the form offers.
    public async Task<ChartEntryCheck> CheckAsync(
        string list, ChartEntryForm form, ChartEntryTyped typed, IReadOnlyList<(string Code, string Name)> statuses, CancellationToken cancellationToken)
    {
        var about = Lists[list];
        var errors = new Dictionary<string, string>();
        var name = typed.Name?.Trim() ?? "";
        var current = form.Allergy?.Display ?? form.Medication?.Display ?? form.Condition?.Display;
        // An unchanged name keeps the code it has, or its lack of one; a new name must be one of the reference codes.
        var kept = current is not null && string.Equals(name, current, StringComparison.OrdinalIgnoreCase);
        var code = kept ? null : await lists.FindAsync(about.Kind, name, cancellationToken);
        if (name.Length == 0)
        {
            errors["Name"] = $"{about.Label} is required.";
        }
        else if (!kept && code is null)
        {
            errors["Name"] = $"{about.Label} must be selected from the list.";
        }

        if (!statuses.Any(status => status.Code == typed.Status))
        {
            errors["Status"] = "Status is required.";
        }

        foreach (var (field, value) in new[] { ("Reaction", typed.Reaction), ("Dosage", typed.Dosage) })
        {
            if (value?.Trim().Length > ChartLists.MaximumLength)
            {
                errors[field] = $"{field} must be {ChartLists.MaximumLength} characters or less.";
            }
        }

        if (typed.Severity is not null && !AllergySeverity.All.Contains(typed.Severity))
        {
            errors["Severity"] = "Severity must be selected from the list.";
        }

        if (typed.Criticality is not null && !AllergyCriticality.All.Contains(typed.Criticality))
        {
            errors["Criticality"] = "Criticality must be selected from the list.";
        }

        var started = Parse("Started", typed.Started, errors);
        var stopped = Parse("Stopped", typed.Stopped, errors);
        var onset = Parse("Onset", typed.Onset, errors);
        if (started is not null && stopped is not null && stopped < started)
        {
            errors["Stopped"] = "Stopped must be on or after Started.";
        }

        // A diagnosis sensitive by its code stays sensitive whatever was sent (its box is fixed, and a disabled box
        // isn't sent); the database holds the same rule.
        var sensitiveByCode = list == "diagnoses"
            && (code?.Sensitive ?? (kept && await lists.IsSensitiveDiagnosisAsync(form.Condition?.Code, cancellationToken)));
        return new ChartEntryCheck(errors, code, kept, current, started, stopped, onset, typed.Sensitive || sensitiveByCode, sensitiveByCode);
    }

    // Saves a checked entry (no errors): a new one with `entryId`, the ID its form was opened with, so a form sent twice
    // saves one entry; or the form's entry, every field the form changes. Refused as ChartLists refuses.
    public Task<ChartSave> SaveAsync(
        string list, Guid patient, Guid entryId, bool isNew, ChartEntryForm form, ChartEntryTyped typed, ChartEntryCheck check, CancellationToken cancellationToken)
    {
        var (kept, code, current) = (check.Kept, check.Code, check.Current);
        return list switch
        {
            "allergies" => lists.SaveAsync(new AllergyIntolerance
            {
                Id = entryId,
                PatientId = patient,
                Code = kept ? form.Allergy!.Code : code!.Code,
                CodeSystem = kept ? form.Allergy!.CodeSystem : code!.System,
                Display = kept ? current! : code!.Display,
                ClinicalStatus = typed.Status!,
                Category = kept ? form.Allergy!.Category : code!.Category,
                Criticality = typed.Criticality,
                Reaction = Blank(typed.Reaction),
                Severity = typed.Severity,
                RecordedAt = form.Allergy?.RecordedAt ?? DateTimeOffset.UtcNow,
            }, isNew, cancellationToken),
            "medications" => lists.SaveAsync(new MedicationStatement
            {
                Id = entryId,
                PatientId = patient,
                Code = kept ? form.Medication!.Code : code!.Code,
                Display = kept ? current! : code!.Display,
                Dosage = Blank(typed.Dosage),
                Status = typed.Status!,
                EffectiveStart = check.Started,
                EffectiveEnd = check.Stopped,
                Sensitive = check.Sensitive,
            }, isNew, cancellationToken),
            _ => lists.SaveAsync(new Condition
            {
                Id = entryId,
                PatientId = patient,
                Code = kept ? form.Condition!.Code : code!.Code,
                Display = kept ? current! : code!.Display,
                ClinicalStatus = typed.Status!,
                OnsetDate = check.Onset,
                Sensitive = check.Sensitive,
            }, isNew, cancellationToken),
        };
    }

    // What the form shows for an entry being changed: its fields as typed text, as the form fills them.
    public static ChartEntryTyped Filled(ChartEntryForm form) =>
        form.Allergy is { } allergy
            ? new ChartEntryTyped(allergy.Display, allergy.ClinicalStatus, Reaction: allergy.Reaction, Severity: allergy.Severity, Criticality: allergy.Criticality)
            : form.Medication is { } medication
                ? new ChartEntryTyped(medication.Display, medication.Status, Dosage: medication.Dosage, Started: Date(medication.EffectiveStart),
                    Stopped: Date(medication.EffectiveEnd), Sensitive: medication.Sensitive)
                : form.Condition is { } condition
                    ? new ChartEntryTyped(condition.Display, condition.ClinicalStatus, Onset: Date(condition.OnsetDate), Sensitive: condition.Sensitive)
                    : new ChartEntryTyped(null, null);

    public static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    static string? Date(DateOnly? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    static DateOnly? Parse(string field, string? value, Dictionary<string, string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            && date <= DateOnly.FromDateTime(DateTime.UtcNow.AddDays(1)) && date.Year >= 1900)
        {
            return date;
        }

        errors[field] = $"{field} must be a real date, not in the future.";
        return null;
    }
}

// What was typed into the entry form. Dates as "yyyy-MM-dd"; Severity and Criticality as their codes, null for "Not
// recorded".
public sealed record ChartEntryTyped(
    string? Name, string? Status, string? Reaction = null, string? Severity = null, string? Criticality = null, string? Dosage = null,
    string? Started = null, string? Stopped = null, string? Onset = null, bool Sensitive = false);

// The entry form checked (ChartEntries.CheckAsync): what is wrong, by field, and what saving needs: the reference code
// picked (null when the name was kept), whether the name was kept, the entry's name now, the dates read, whether the
// entry is sensitive (a diagnosis sensitive by its code always is) and whether that is fixed by its code.
public sealed record ChartEntryCheck(
    IReadOnlyDictionary<string, string> Errors, ClinicalCode? Code, bool Kept, string? Current, DateOnly? Started, DateOnly? Stopped, DateOnly? Onset,
    bool Sensitive, bool SensitiveByCode);
