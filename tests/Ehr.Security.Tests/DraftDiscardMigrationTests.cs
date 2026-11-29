using Ehr.Data.Accounts;
using Ehr.Migrations;
using Ehr.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;
using static Ehr.Testing.TestRun;

namespace Ehr.Security.Tests;

// Discarding a draft (docs/UC14.md): the DiscardClinicalDrafts migration goes down, on a database in use (policies
// applied, as after any deploy), while no draft has been discarded, and takes the rules that read its column with it. Down
// is refused once a draft has been discarded: without the column, the draft would come back as one to write in again.
// Refused, it changes nothing and leaves the drafts' row-level security enabled and forced. A database of its own: it
// migrates down and up.
public class DraftDiscardMigrationTests(MigratedDatabase database) : IClassFixture<MigratedDatabase>
{
    const string Before = "DesktopSessionRevokedBy";

    string App => database.ConnectionStringFor("ehr_app", MigratedDatabase.AppPassword);

    async Task MigrateAsync(string? target)
    {
        await using var context = EhrDbContextFactory.Create(database.OwnerConnectionString, new StringWriter());
        var name = target is null ? null : context.Database.GetMigrations().Single(migration => migration.EndsWith("_" + target, StringComparison.Ordinal));
        await context.GetService<IMigrator>().MigrateAsync(name, Cancel);
    }

    Task<List<string>> StepObjectsAsync() => Accounts.QueryAsync(database.SuperuserConnectionString, null,
        """
        SELECT 'column ' || attname FROM pg_attribute WHERE attrelid = 'ehr.clinical_drafts'::regclass AND attname = 'discarded_at' AND NOT attisdropped
        UNION ALL
        SELECT 'function ' || p.proname FROM pg_proc p
        WHERE p.pronamespace = 'ehr'::regnamespace AND p.proname IN ('guard_draft_discard', 'refuse_review_of_discarded_draft')
        UNION ALL
        SELECT 'trigger ' || t.tgname FROM pg_trigger t
        WHERE NOT t.tgisinternal AND t.tgname IN ('clinical_drafts_discard', 'ai_note_reviews_discarded_draft')
        UNION ALL
        SELECT 'protection ' || relrowsecurity::text || ' ' || relforcerowsecurity::text FROM pg_class WHERE oid = 'ehr.clinical_drafts'::regclass
        ORDER BY 1
        """);

    [Fact]
    public async Task Down_takes_the_rules_with_it_and_is_refused_once_a_draft_is_discarded()
    {
        var everything = await StepObjectsAsync();
        Assert.Equal(
            ["column discarded_at", "function guard_draft_discard", "function refuse_review_of_discarded_draft",
             "protection true true", "trigger ai_note_reviews_discarded_draft", "trigger clinical_drafts_discard"],
            everything);
        var clinician = await Accounts.StaffAsync(database, StaffRoles.Clinician);
        var patient = await Accounts.PatientAsync(database, clinician);
        await Accounts.AssignAsync(database, clinician, patient);
        var draft = Guid.CreateVersion7();
        await Accounts.ExecuteAsync(App, clinician,
            """
            INSERT INTO ehr.clinical_drafts
                (id, patient_id, clinician_id, body, version, subjective, objective, assessment, plan, structured_version, has_unreviewed_proposals)
            VALUES (@id, @patient, @owner, 'Synthetic plain text', 1, 'Synthetic subjective', '', '', '', 1, false)
            """, ("id", draft), ("patient", patient), ("owner", clinician));

        // Nothing discarded: down, and up again.
        await MigrateAsync(Before);
        Assert.Equal(["protection true true"], await StepObjectsAsync());
        await MigrateAsync(null);
        await database.ApplyAsync();
        Assert.Equal(everything, await StepObjectsAsync());

        // Discarded once, the migration stays, and so does the discarded draft.
        await Accounts.ExecuteAsync(App, clinician,
            "UPDATE ehr.clinical_drafts SET discarded_at = now(), version = version + 1 WHERE id = @id", ("id", draft));
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => MigrateAsync(Before));
        var cause = refused;
        while (cause is not PostgresException && cause.InnerException is { } inner)
        {
            cause = inner;
        }

        var error = Assert.IsType<PostgresException>(cause);
        Assert.Equal("55000", error.SqlState);
        Assert.Contains("Migration DiscardClinicalDrafts is not undone", error.MessageText, StringComparison.Ordinal);
        Assert.Equal(everything, await StepObjectsAsync());
        Assert.Equal(["2|t|"], await Accounts.QueryAsync(database.SuperuserConnectionString, null,
            "SELECT concat_ws('|', version, discarded_at IS NOT NULL, body) FROM ehr.clinical_drafts WHERE id = @id", ("id", draft)));
    }
}
