using Ehr.Data.Patients;

namespace Ehr.Domain.Patients;

// The order the code search (ChartLists.SearchAsync) offers its matches in: what a primary-care clinician most likely
// means first. Works on the few dozen matches the search has read, never on the table.
public static class CodeRanking
{
    // Words that make a name narrower than its plain form: offered after the plain form unless they were typed.
    static readonly string[] Qualifiers =
    [
        "other", "pregnancy", "childbirth", "puerperium", "newborn", "due to", "with ", "following", "sequela", "encounter",
        "history", "family", "drug-induced", "induced", "secondary", "elsewhere", " left", " right", "bilateral", "[", " / ",
        "injection", "injectable", "syringe", "pack", "kit", "nda",
    ];

    // The order: a name or search key that is exactly what was typed; then a ranked code that is common (5 or more) or
    // whose name or key starts with what was typed, the commonest first; then the rest by how well they match (the name
    // starting with it, a key starting with it, only its words), each the commonest first; then the plainer: fewer
    // qualifiers not typed, the "unspecified" form, the shorter name.
    public static IEnumerable<ClinicalCode> Order(IEnumerable<ClinicalCode> matches, string key)
    {
        var upper = key.ToUpperInvariant();
        return matches
            .Select(c => (Code: c, Match: Match(c, key, upper)))
            .OrderBy(m => Exact(m.Code, key) ? 0 : 1)
            .ThenBy(m => Leads(m.Code, m.Match) ? 0 : 1)
            .ThenByDescending(m => Leads(m.Code, m.Match) ? m.Code.Commonness : 0)
            .ThenBy(m => m.Match)
            .ThenByDescending(m => m.Code.Commonness)
            .ThenBy(m => Qualifiers.Count(q => m.Code.DisplayKey.Contains(q, StringComparison.Ordinal) && !key.Contains(q.Trim(), StringComparison.Ordinal)))
            .ThenBy(m => m.Code.DisplayKey.Contains("unspecified", StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(m => m.Code.DisplayKey.Length)
            .ThenBy(m => m.Code.DisplayKey, StringComparer.Ordinal)
            .ThenBy(m => m.Code.Code, StringComparer.Ordinal)
            .Select(m => m.Code);
    }

    // A ranked code offered before every name that isn't: a common one, or one that starts with what was typed.
    static bool Leads(ClinicalCode code, int match) => code.Commonness >= 5 || (code.Commonness > 0 && match < 2);

    // The name, or one of its search keys, is what was typed.
    static bool Exact(ClinicalCode code, string key) => code.DisplayKey == key || Keys(code).Contains(key, StringComparer.Ordinal);

    // ICD-10-CM's plain form of some diagnoses: "Unspecified glaucoma" starts, for this, with "glaucoma".
    const string Unspecified = "unspecified ";

    // How well it matches: 0 when the name (after any leading "Unspecified") or a diagnosis's code (with or without its
    // dot) starts with what was typed; 1 when one of its search keys does; 2 when it only has the words typed.
    static int Match(ClinicalCode code, string key, string upper) =>
        code.DisplayKey.StartsWith(key, StringComparison.Ordinal) || code.DisplayKey.StartsWith(Unspecified + key, StringComparison.Ordinal)
        || (code.Kind == ClinicalCodeKind.Condition && (code.Code.StartsWith(upper, StringComparison.Ordinal)
            || code.Code.Replace(".", "", StringComparison.Ordinal).StartsWith(upper, StringComparison.Ordinal))) ? 0
        : Keys(code).Any(k => k.StartsWith(key, StringComparison.Ordinal)) ? 1 : 2;

    static string[] Keys(ClinicalCode code) =>
        code.SearchKeys.Length == 0 ? [] : code.SearchKeys.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
}
