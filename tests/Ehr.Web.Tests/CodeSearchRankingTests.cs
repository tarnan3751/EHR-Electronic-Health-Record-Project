using Ehr.Data;
using Ehr.Data.Patients;
using Ehr.Domain.Patients;
using Ehr.Testing;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Ehr.Web.Tests;

// The code search's ranking against the evaluation set (CodeSearchEvaluation, CodeSearchCases), over the whole
// reference data as the migration job loads it. The scores may only go up: each is held at what the search reached when
// it was last raised. A failure prints every case's rank and what came first, so a regression names its query.
public class CodeSearchRankingTests(MigratedDatabase database) : IClassFixture<MigratedDatabase>
{
    // Top-1, top-3, top-8 and mean reciprocal rank, overall and per kind: the search before ranking (alphabetical starts,
    // then codes, then word matches by length).
    static readonly Dictionary<string, (double Top1, double Top3, double Top8, double Mrr)> Floors = new()
    {
        ["overall"] = (0.385, 0.542, 0.653, 0.477),
        [ClinicalCodeKind.Condition] = (0.233, 0.405, 0.546, 0.340),
        [ClinicalCodeKind.Medication] = (0.648, 0.761, 0.859, 0.713),
        [ClinicalCodeKind.Allergen] = (0.500, 0.667, 0.704, 0.578),
    };

    static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Every_case_looks_for_names_the_reference_data_has()
    {
        var names = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        await using (var connection = new NpgsqlConnection(database.SuperuserConnectionString))
        {
            await connection.OpenAsync(Cancel);
            await using var command = new NpgsqlCommand("SELECT kind, display FROM ehr.clinical_codes", connection);
            await using var reader = await command.ExecuteReaderAsync(Cancel);
            while (await reader.ReadAsync(Cancel))
            {
                names.TryAdd(reader.GetString(0), []);
                names[reader.GetString(0)].Add(reader.GetString(1));
            }
        }

        Assert.Empty(CodeSearchEvaluation.Unmatched(kind => names[kind]));
        Assert.True(CodeSearchEvaluation.Cases.Length >= 120);
    }

    [Fact]
    public async Task The_search_ranks_what_a_clinician_means_no_worse_than_it_did()
    {
        var options = new DbContextOptionsBuilder<EhrDbContext>();
        EhrDbContext.Configure(options, database.ConnectionStringFor("ehr_app", MigratedDatabase.AppPassword));
        await using var db = new EhrDbContext(options.Options);
        var lists = new ChartLists(db);

        var result = await CodeSearchEvaluation.RunAsync((kind, typed) => lists.SearchAsync(kind, typed, Cancel));
        var report = result.Report();
        TestContext.Current.TestOutputHelper?.WriteLine(report);

        foreach (var (scope, floor) in Floors)
        {
            var scores = scope == "overall" ? result.Overall : result.Of(scope);
            // Each floor as printed, to a tenth of a percent or a thousandth: within half of that is the same score.
            const double printed = 0.0005;
            Assert.True(scores.Top1 >= floor.Top1 - printed && scores.Top3 >= floor.Top3 - printed && scores.Top8 >= floor.Top8 - printed
                && scores.Mrr >= floor.Mrr - printed,
                $"{scope} fell below its floor {floor}:\n{report}");
        }
    }
}
