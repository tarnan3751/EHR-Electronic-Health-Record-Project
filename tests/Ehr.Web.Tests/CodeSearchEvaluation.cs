using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Ehr.Data.Patients;

namespace Ehr.Web.Tests;

// How well the code search (ChartLists.SearchAsync) ranks what a primary-care clinician means: each case is what they
// type and the names (any one will do) they are looking for, spelled as the reference data spells them. Scored as the
// share of cases whose first match is offered first, in the first 3, in the first 8 and at all (the search offers
// ChartLists.Suggestions), and the mean reciprocal rank (1 for first, 1/2 for second, ..., 0 when not offered).
// CodeSearchRankingTests holds the numbers as floors. The cases are this repository's own judgment of what a
// clinician means, not measured from use: all data here is synthetic.
public static partial class CodeSearchEvaluation
{
    public sealed record Case(string Kind, string Typed, params string[] Expected);

    public sealed record Outcome(Case Case, int Rank, IReadOnlyList<string> Offered, bool LongTail);

    public sealed record Scores(int Cases, double Top1, double Top3, double Top8, double Offered, double Mrr)
    {
        public override string ToString() =>
            string.Create(CultureInfo.InvariantCulture, $"{Cases,4} cases  top-1 {Top1,6:P1}  top-3 {Top3,6:P1}  top-8 {Top8,6:P1}  offered {Offered,6:P1}  MRR {Mrr:0.000}");
    }

    public sealed record Result(IReadOnlyList<Outcome> Outcomes)
    {
        public Scores Overall => Score([.. Outcomes.Where(outcome => !outcome.LongTail)]);

        public Scores Of(string kind) => Score([.. Outcomes.Where(outcome => !outcome.LongTail && outcome.Case.Kind == kind)]);

        public Scores Tail => Score([.. Outcomes.Where(outcome => outcome.LongTail)]);

        // The scores, overall and per kind, then every case: its rank (- when not offered) and what came first.
        public string Report(bool verbose = true)
        {
            var text = new StringBuilder();
            text.Append(CultureInfo.InvariantCulture, $"overall     {Overall}\n");
            foreach (var kind in ClinicalCodeKind.All)
            {
                text.Append(CultureInfo.InvariantCulture, $"{kind,-11} {Of(kind)}\n");
            }

            text.Append(CultureInfo.InvariantCulture, $"long tail   {Tail}\n");

            if (verbose)
            {
                foreach (var outcome in Outcomes)
                {
                    var rank = outcome.Rank == 0 ? "-" : outcome.Rank.ToString(CultureInfo.InvariantCulture);
                    text.Append(CultureInfo.InvariantCulture,
                        $"{rank,3}  {(outcome.LongTail ? "tail " : "")}{outcome.Case.Kind,-10} {outcome.Case.Typed,-22} first: {string.Join(" | ", outcome.Offered.Take(3))}\n");
                }
            }

            return text.ToString();
        }
    }

    public static async Task<Result> RunAsync(Func<string, string, Task<IReadOnlyList<ClinicalCode>>> search)
    {
        var outcomes = new List<Outcome>();
        foreach (var (@case, longTail) in Cases.Select(c => (c, false)).Concat(LongTail.Select(c => (c, true))))
        {
            var offered = (await search(@case.Kind, @case.Typed)).Select(code => code.Display).ToList();
            var at = offered.FindIndex(name => Answers(@case, name));
            outcomes.Add(new(@case, at + 1, offered, longTail));
        }

        return new(outcomes);
    }

    // Whether a name is one the case is looking for.
    public static bool Answers(Case @case, string name) => @case.Expected.Any(expected => Pattern(expected).IsMatch(name));

    // The expected names that no name of their kind matches: a case spelled unlike the reference data.
    public static IEnumerable<string> Unmatched(Func<string, IReadOnlyList<string>> namesOf) =>
        Cases.Concat(LongTail).SelectMany(@case => @case.Expected.Where(expected => !namesOf(@case.Kind).Any(Pattern(expected).IsMatch))
            .Select(expected => $"{@case.Kind} \"{@case.Typed}\": {expected}"));

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Regex> Patterns = new(StringComparer.Ordinal);

    static Regex Pattern(string expected) =>
        Patterns.GetOrAdd(expected, e => new Regex("^" + Regex.Escape(e).Replace(@"\*", @"(?:(?! / )[^\[])*", StringComparison.Ordinal) + "$", RegexOptions.CultureInvariant));

    static Scores Score(IReadOnlyList<Outcome> outcomes)
    {
        double Share(Func<Outcome, bool> hit) => outcomes.Count == 0 ? 0 : (double)outcomes.Count(hit) / outcomes.Count;
        return new(outcomes.Count, Share(o => o.Rank == 1), Share(o => o.Rank is >= 1 and <= 3), Share(o => o.Rank is >= 1 and <= 8),
            Share(o => o.Rank >= 1), outcomes.Count == 0 ? 0 : outcomes.Sum(o => o.Rank == 0 ? 0 : 1.0 / o.Rank) / outcomes.Count);
    }
}
