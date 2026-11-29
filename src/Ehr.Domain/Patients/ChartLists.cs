using Ehr.Data;
using Ehr.Data.Patients;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Ehr.Domain.Patients;

// Adding to and changing a patient's allergies, medications and diagnoses (the expansion plan's step 2), and the
// reference codes their entries are picked from. Called inside the page's database transaction
// (DatabaseTransactionFilter). The reference codes aren't PHI, so they are read here; the patient and the entry being
// changed are read through PhiReader. Who may write is the page's rule and the database's (a clinician, for a patient
// on their panel: db/policies/30-rls.sql); the database also keeps the history of every change, marks a diagnosis in a
// sensitive range sensitive whatever is sent, and records the write (65-chart-lists.sql, 40-audit.sql). Nothing
// deletes an entry: it is marked inactive, resolved or stopped.
public sealed partial class ChartLists(EhrDbContext db)
{
    // How many names the search offers as a clinician types.
    public const int Suggestions = 20;

    // The longest name, reaction or dosage the form takes: the width of those columns in all three tables
    // (AllergyIntoleranceConfiguration, MedicationStatementConfiguration, ConditionConfiguration).
    public const int MaximumLength = 200;

    // What "No known allergies" is called, stored and shown: one wording everywhere.
    public const string NoKnownAllergies = AllergyIntolerance.NoKnownAllergyDisplay;

    // What a patient can have when exposed, offered as the clinician types; anything else can be typed.
    public static readonly string[] Reactions =
    [
        "Anaphylaxis", "Contact dermatitis", "Diarrhea", "Hives", "Itching", "Nausea", "Rash", "Shortness of breath", "Sneezing",
        "Stomach cramps", "Swelling of the lips", "Vomiting", "Wheezing",
    ];

    // What the chart calls an allergy entry: "No known allergies" for that entry, whatever name it was stored with.
    public static string DisplayOf(AllergyIntolerance allergy) => DisplayOf(allergy.Code, allergy.Display);

    public static string DisplayOf(string? code, string display) => code == AllergyIntolerance.NoKnownAllergy ? NoKnownAllergies : display;

    // Names of one kind that match what was typed, the ones a clinician most likely means first. A name matches when it
    // starts with what was typed; or each word typed starts a word of the name or of its search keys ("diab mell" finds
    // "Type 2 diabetes mellitus ...", "htn" finds "Essential (primary) hypertension"); or, for a diagnosis, its code
    // starts with it. They are offered in this order (CodeRanking): a name or key that is exactly what was typed; then
    // the ranked codes (the few hundred a primary-care clinic picks most, db/reference/15-code-ranks.sql), then the
    // rest; within each, a name that starts with what was typed before one that only has its words; then the more
    // common; then the plainer and shorter. Each query is an index lookup that stops at its first matches
    // (ClinicalCodeConfiguration): there are about a hundred thousand names, but only a few hundred ranked ones. Nothing
    // for fewer than two characters.
    public async Task<IReadOnlyList<ClinicalCode>> SearchAsync(string kind, string? typed, CancellationToken cancellationToken)
    {
        var key = typed?.Trim().ToLowerInvariant() ?? "";
        if (key.Length < 2 || !ClinicalCodeKind.All.Contains(kind))
        {
            return [];
        }

        // Words of letters and digits only, so nothing typed can be read as the query's own syntax. A word of one
        // character would match too much to be worth asking for on its own, but beside a longer one it tells "type 1
        // diab" from "type 2 diab" and "vit d" from "vit b".
        var all = Word().Matches(key).Select(match => match.Value).ToList();
        var words = (all.Any(word => word.Length > 1) ? all : []).Take(6).ToList();
        var query = words.Count > 0 ? string.Join(" & ", words.Select(word => word + ":*")) : null;
        var starts = Like(key) + "%";
        var code = Like(key.ToUpperInvariant()) + "%";
        var byCode = kind == ClinicalCodeKind.Condition;
        var codes = db.ClinicalCodes.AsNoTracking().Where(c => c.Kind == kind);

        // One statement of up to four parts, each its own index lookup and limit. The ranked codes that match in any
        // of the three ways, their search keys included.
        var ranked = codes.Where(c => c.Commonness > 0);
        ranked = query is null
            ? ranked.Where(c => EF.Functions.Like(c.DisplayKey, starts) || (byCode && EF.Functions.Like(c.Code, code)))
            : ranked.Where(c => EF.Functions.Like(c.DisplayKey, starts) || (byCode && EF.Functions.Like(c.Code, code))
                || EF.Functions.ToTsVector("simple", c.Display + " " + c.SearchKeys).Matches(EF.Functions.ToTsQuery("simple", query)));
        var candidates = ranked.OrderByDescending(c => c.Commonness).ThenBy(c => c.DisplayKey).Take(RankedCandidates)
            // Then any name that starts with it.
            .Concat(codes.Where(c => EF.Functions.Like(c.DisplayKey, starts)).OrderBy(c => c.DisplayKey).ThenBy(c => c.Code).Take(Suggestions));
        if (byCode)
        {
            // A diagnosis whose code starts with it, the shortest codes first: a category's plain code ("K50.90")
            // before its long run of subdivisions.
            candidates = candidates.Concat(codes.Where(c => EF.Functions.Like(c.Code, code)).OrderBy(c => c.Code.Length).ThenBy(c => c.Code).Take(Suggestions));

            // A diagnosis's plain form, which ICD-10-CM names "..., unspecified" or "Unspecified ...": it sorts after
            // the dozens of named sites and sides that start the same way ("Cellulitis of face", ...), so it is looked
            // up by those two spellings, each from the start of the name.
            var named = Like(key) + ",%";
            var unspecified = "unspecified " + Like(key) + "%";
            candidates = candidates
                .Concat(codes.Where(c => EF.Functions.Like(c.DisplayKey, named)).OrderBy(c => c.DisplayKey).Take(Plain))
                .Concat(codes.Where(c => EF.Functions.Like(c.DisplayKey, unspecified)).OrderBy(c => c.DisplayKey).Take(Plain));
        }

        var found = new List<ClinicalCode>();
        Add(await candidates.ToListAsync(cancellationToken));

        // An unranked name with only the words typed comes after every unranked one that starts with them, so it is
        // looked for only when those leave room.
        if (found.Count < Suggestions && query is not null)
        {
            Add(await codes.Where(c => EF.Functions.ToTsVector("simple", c.Display).Matches(EF.Functions.ToTsQuery("simple", query)))
                .OrderBy(c => c.DisplayKey.Length).ThenBy(c => c.DisplayKey).ThenBy(c => c.Code).Take(Suggestions).ToListAsync(cancellationToken));
        }

        return [.. CodeRanking.Order(found, key).Take(Suggestions)];

        void Add(List<ClinicalCode> more) =>
            found.AddRange(more.Where(code => found.All(have => (have.System, have.Code) != (code.System, code.Code))));
    }

    // How many ranked matches are read: enough for every strength of a few common drugs that start the same way.
    const int RankedCandidates = 60;

    // How many plain forms of a diagnosis are read.
    const int Plain = 5;

    [System.Text.RegularExpressions.GeneratedRegex("[a-z0-9]+")]
    private static partial System.Text.RegularExpressions.Regex Word();

    // Whether a diagnosis's ICD-10-CM code is sensitive by the rule (ehr.icd10cm_is_sensitive), as the loaded reference
    // codes record it: the entry form shows such a diagnosis's "Sensitive" box checked and fixed. The database marks it
    // whatever the form sends, so a code missing from the reference list is still marked; the form just can't say so.
    public Task<bool> IsSensitiveDiagnosisAsync(string? code, CancellationToken cancellationToken) =>
        code is null
            ? Task.FromResult(false)
            : db.ClinicalCodes.AsNoTracking().AnyAsync(c => c.Kind == ClinicalCodeKind.Condition && c.Code == code && c.Sensitive, cancellationToken);

    // The code whose name is exactly what was picked or typed, in any case; or, for a diagnosis, the ICD-10-CM code
    // itself, typed in any case, with or without its dot ("i10", "E11.9", "e119"), as the form's hint offers.
    public async Task<ClinicalCode?> FindAsync(string kind, string? display, CancellationToken cancellationToken)
    {
        var typed = display?.Trim() ?? "";
        var key = typed.ToLowerInvariant();
        var named = await db.ClinicalCodes.AsNoTracking().Where(c => c.Kind == kind && c.DisplayKey == key).OrderBy(c => c.System).ThenBy(c => c.Code)
            .FirstOrDefaultAsync(cancellationToken);
        if (named is not null || kind != ClinicalCodeKind.Condition || IcdCode(typed) is not { } code)
        {
            return named;
        }

        return await db.ClinicalCodes.AsNoTracking().FirstOrDefaultAsync(c => c.Kind == kind && c.Code == code, cancellationToken);
    }

    // What was typed as an ICD-10-CM code, written as the list writes it (upper case, the dot after the third
    // character), or null when it can't be one: a letter, two characters, then up to four more.
    static string? IcdCode(string typed)
    {
        var bare = typed.Replace(".", "", StringComparison.Ordinal).ToUpperInvariant();
        if (bare.Length is < 3 or > 7 || !char.IsAsciiLetter(bare[0]) || !bare.All(char.IsAsciiLetterOrDigit))
        {
            return null;
        }

        return bare.Length == 3 ? bare : $"{bare[..3]}.{bare[3..]}";
    }

    // Adds the entry, or, when it has an ID already, saves every field of it a form can change. Refused when the
    // database refused: the patient isn't on the clinician's panel, or the entry isn't theirs to change. Nothing is
    // saved then.
    public Task<ChartSave> SaveAsync(AllergyIntolerance allergy, bool isNew, CancellationToken cancellationToken) =>
        SaveAsync(allergy, isNew, cancellationToken, nameof(AllergyIntolerance.Code), nameof(AllergyIntolerance.CodeSystem),
            nameof(AllergyIntolerance.Display), nameof(AllergyIntolerance.ClinicalStatus), nameof(AllergyIntolerance.Category),
            nameof(AllergyIntolerance.Criticality), nameof(AllergyIntolerance.Reaction), nameof(AllergyIntolerance.Severity));

    public Task<ChartSave> SaveAsync(MedicationStatement medication, bool isNew, CancellationToken cancellationToken) =>
        SaveAsync(medication, isNew, cancellationToken, nameof(MedicationStatement.Code), nameof(MedicationStatement.Display),
            nameof(MedicationStatement.Dosage), nameof(MedicationStatement.Status), nameof(MedicationStatement.EffectiveStart),
            nameof(MedicationStatement.EffectiveEnd), nameof(MedicationStatement.Sensitive));

    public Task<ChartSave> SaveAsync(Condition condition, bool isNew, CancellationToken cancellationToken) =>
        SaveAsync(condition, isNew, cancellationToken, nameof(Condition.Code), nameof(Condition.Display), nameof(Condition.ClinicalStatus),
            nameof(Condition.OnsetDate), nameof(Condition.Sensitive));

    // Adds an allergy the clinician's dictation proposed (the expansion plan's step 15) and decides the proposal with it,
    // in one savepoint: both, or neither. The allergy is added as SaveAsync adds any; the database holds the proposal to a
    // coded allergy added now by this clinician (55-ai-review.sql). Refused as SaveAsync refuses; Decided when the
    // proposal was decided first: nothing is saved then, the allergy included.
    public async Task<ProposedAllergy> AddProposedAsync(AllergyIntolerance allergy, Guid proposal, CancellationToken cancellationToken)
    {
        const string savepoint = "proposed_allergy";
        var transaction = db.Database.CurrentTransaction!;
        await transaction.CreateSavepointAsync(savepoint, cancellationToken);
        if (await SaveAsync(allergy, isNew: true, cancellationToken) != ChartSave.Saved)
        {
            await transaction.RollbackToSavepointAsync(savepoint, cancellationToken);
            return ProposedAllergy.Refused;
        }

        // A stand-in for the row, with its key and the state it must still be in: only the decision is sent.
        var row = new AiChartProposal
        {
            Id = proposal,
            PatientId = allergy.PatientId,
            Kind = AiChartProposalKinds.AllergyAddition,
            State = AiChartProposalStates.Pending,
        };
        var entry = db.Attach((object)row);
        row.State = AiChartProposalStates.Recorded;
        row.AllergyId = allergy.Id;
        entry.Property(nameof(AiChartProposal.State)).IsModified = true;
        entry.Property(nameof(AiChartProposal.AllergyId)).IsModified = true;
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.ReleaseSavepointAsync(savepoint, cancellationToken);
            return ProposedAllergy.Saved;
        }
        catch (DbUpdateConcurrencyException)
        {
            // No waiting proposal this clinician may decide: decided first, in another tab.
            await transaction.RollbackToSavepointAsync(savepoint, cancellationToken);
            return ProposedAllergy.Decided;
        }
        finally
        {
            entry.State = EntityState.Detached;
        }
    }

    // Records that the patient has no known allergies: an entry of its own, so a chart can tell it from no allergy
    // information at all. The database refuses it for a patient with an active allergy recorded, and makes it inactive
    // when one is added (db/policies/65-chart-lists.sql). AllergyRecorded when an active allergy is why it was refused.
    public Task<ChartSave> RecordNoKnownAllergiesAsync(Guid patient, CancellationToken cancellationToken) =>
        SaveAsync(new AllergyIntolerance
        {
            Id = Guid.CreateVersion7(),
            PatientId = patient,
            Code = AllergyIntolerance.NoKnownAllergy,
            Display = NoKnownAllergies,
            ClinicalStatus = AllergyClinicalStatus.Active,
            RecordedAt = DateTimeOffset.UtcNow,
        }, isNew: true, cancellationToken);

    // An insert, or an update of the named columns of the row with the entry's ID. Reads nothing: the page read the
    // entry as this patient's through PhiReader, and row-level security decides whether the write may happen.
    //
    // A new entry's ID comes with the form, chosen when it was opened, so a form posted twice (a double click, or
    // Back and post again) finds its row there already: the insert then becomes an update of it, not a second entry.
    // Updating one of the patient's entries by its ID is what changing it is, with the same policies; an ID that is
    // another patient's entry's is refused, as moving an entry is (65-chart-lists.sql).
    async Task<ChartSave> SaveAsync(object entry, bool isNew, CancellationToken cancellationToken, params string[] changed)
    {
        var saved = await TrySaveAsync(entry, isNew, cancellationToken, changed);
        // The update names the patient too: for another patient's row that would be a move, which the guard refuses,
        // so a form can only ever write its own patient's entry.
        return saved == RepeatedInsert ? await TrySaveAsync(entry, isNew: false, cancellationToken, [.. changed, "PatientId"]) : saved;
    }

    // An insert that found its ID taken: try it as an update. Never returned by SaveAsync.
    const ChartSave RepeatedInsert = (ChartSave)(-1);

    async Task<ChartSave> TrySaveAsync(object entry, bool isNew, CancellationToken cancellationToken, string[] changed)
    {
        const string savepoint = "chart_entry";
        var transaction = db.Database.CurrentTransaction!;
        await transaction.CreateSavepointAsync(savepoint, cancellationToken);
        var tracked = isNew ? db.Add(entry) : db.Attach(entry);
        if (!isNew)
        {
            foreach (var property in changed)
            {
                tracked.Property(property).IsModified = true;
            }
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.ReleaseSavepointAsync(savepoint, cancellationToken);
            return ChartSave.Saved;
        }
        catch (DbUpdateConcurrencyException)
        {
            // No row: not an entry this clinician may change.
            await transaction.RollbackToSavepointAsync(savepoint, cancellationToken);
            return ChartSave.Refused;
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.InsufficientPrivilege })
        {
            // Refused by row-level security.
            await transaction.RollbackToSavepointAsync(savepoint, cancellationToken);
            return ChartSave.Refused;
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.CheckViolation }
            && entry is AllergyIntolerance { Code: AllergyIntolerance.NoKnownAllergy })
        {
            // "No known allergies" only: refused because the patient has an allergy recorded. Any other broken
            // constraint is a fault, and is thrown.
            await transaction.RollbackToSavepointAsync(savepoint, cancellationToken);
            return ChartSave.AllergyRecorded;
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } unique
            && unique.ConstraintName == AllergyIntoleranceConfiguration.OneNoKnownAllergyIndex
            && entry is AllergyIntolerance { Code: AllergyIntolerance.NoKnownAllergy })
        {
            // "No known allergies" is already recorded (a second click, or another tab): nothing more to save.
            await transaction.RollbackToSavepointAsync(savepoint, cancellationToken);
            return ChartSave.AlreadyRecorded;
        }
        catch (DbUpdateException e) when (isNew && e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: { } key }
            && key.StartsWith("pk_", StringComparison.Ordinal))
        {
            // The form was posted before: its entry exists.
            await transaction.RollbackToSavepointAsync(savepoint, cancellationToken);
            return RepeatedInsert;
        }
        finally
        {
            tracked.State = EntityState.Detached;
        }
    }

    // What was typed, with LIKE's own characters taken literally.
    static string Like(string text) => text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal)
        .Replace("_", "\\_", StringComparison.Ordinal);
}

// How adding an allergy a dictation proposed went (ChartLists.AddProposedAsync).
public enum ProposedAllergy
{
    Saved,

    // The database refused the allergy: the patient isn't on the clinician's panel. Nothing is saved.
    Refused,

    // The proposal was decided first, in another tab. Nothing is saved, the allergy included.
    Decided,
}

// What saving a chart entry did. Nothing was saved unless Saved.
public enum ChartSave
{
    Saved,

    // The database refused the write: the patient isn't on the clinician's panel, or the entry isn't theirs.
    Refused,

    // "No known allergies" only: refused because the patient has an active allergy recorded.
    AllergyRecorded,

    // "No known allergies" only: it is already recorded, so nothing more was saved. As good as Saved to the clinician.
    AlreadyRecorded,
}
