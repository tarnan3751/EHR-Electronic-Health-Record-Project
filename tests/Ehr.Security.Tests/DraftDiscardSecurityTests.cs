using Ehr.Data.Accounts;
using Ehr.Testing;
using Npgsql;
using Xunit;

namespace Ehr.Security.Tests;

// Discarding a draft, in direct SQL as the runtime role: what the database holds to even if an application check is
// missed (db/policies/50-clinical-notes.sql, 55-ai-review.sql). All rows are synthetic.
public class DraftDiscardSecurityTests(MigratedDatabase database) : IClassFixture<MigratedDatabase>
{
    string App => database.ConnectionStringFor("ehr_app", MigratedDatabase.AppPassword);

    const string Discard = "UPDATE ehr.clinical_drafts SET discarded_at = '2000-01-01', version = version + 1 WHERE id = @id RETURNING id";

    const string StartReview = """
        INSERT INTO ehr.ai_note_reviews
            (id, patient_id, draft_id, clinician_id, session_id, max_seconds, max_chunk_bytes, state, started_version, created_at)
        VALUES (@review, @patient, @id, @owner, @session, 900, 100000, 'recording', @version, now())
        """;

    async Task<(Guid Clinician, Guid Patient, Guid Draft)> DraftAsync()
    {
        var clinician = await Accounts.StaffAsync(database, StaffRoles.Clinician);
        var patient = await Accounts.PatientAsync(database, clinician);
        await Accounts.AssignAsync(database, clinician, patient);
        var draft = Guid.CreateVersion7();
        await Accounts.ExecuteAsync(App, clinician,
            """
            INSERT INTO ehr.clinical_drafts
                (id, patient_id, clinician_id, body, version, subjective, objective, assessment, plan, structured_version, has_unreviewed_proposals)
            VALUES (@id, @patient, @owner, 'Synthetic plain text', 1, 'Synthetic subjective', 'Synthetic objective', 'Synthetic assessment', 'Synthetic plan', 1, false)
            """, ("id", draft), ("patient", patient), ("owner", clinician));
        return (clinician, patient, draft);
    }

    Task StartReviewAsync(Guid clinician, Guid patient, Guid draft, Guid review, long version = 1) =>
        Accounts.ExecuteAsync(App, clinician, StartReview, ("review", review), ("patient", patient), ("id", draft), ("owner", clinician),
            ("session", Guid.NewGuid().ToString("N")), ("version", version));

    async Task RefusedAsync(Guid clinician, string sql, params (string, object)[] parameters)
    {
        var error = await Assert.ThrowsAsync<PostgresException>(() => Accounts.ExecuteAsync(App, clinician, sql, parameters));
        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
    }

    [Fact]
    public async Task A_discarded_draft_keeps_no_text_and_the_time_is_the_databases()
    {
        var (clinician, _, draft) = await DraftAsync();

        await Accounts.ExecuteAsync(App, clinician, Discard, ("id", draft));

        Assert.Equal(["2"], await Accounts.QueryAsync(App, clinician,
            """
            SELECT version FROM ehr.clinical_drafts
            WHERE id = @id AND discarded_at > now() - interval '1 minute' AND structured_version = version
              AND body = '' AND subjective = '' AND objective = '' AND assessment = '' AND plan = ''
              AND history IS NULL AND note_template_code IS NULL AND NOT has_unreviewed_proposals
            """, ("id", draft)));
    }

    [Fact]
    public async Task A_discarded_draft_is_never_edited_signed_dictated_into_or_brought_back()
    {
        var (clinician, patient, draft) = await DraftAsync();
        await Accounts.ExecuteAsync(App, clinician, Discard, ("id", draft));

        await RefusedAsync(clinician, "UPDATE ehr.clinical_drafts SET body = 'Refused', version = version + 1 WHERE id = @id", ("id", draft));
        await RefusedAsync(clinician, "UPDATE ehr.clinical_drafts SET discarded_at = NULL, version = version + 1 WHERE id = @id", ("id", draft));
        await RefusedAsync(clinician,
            """
            INSERT INTO ehr.clinical_notes (id, draft_id, patient_id, draft_version, subjective, objective, assessment, plan, signer_id, signed_at)
            VALUES (@note, @id, @patient, 2, '', '', '', '', @owner, now())
            """, ("note", Guid.CreateVersion7()), ("id", draft), ("patient", patient), ("owner", clinician));
        var error = await Assert.ThrowsAsync<PostgresException>(() => StartReviewAsync(clinician, patient, draft, Guid.CreateVersion7(), version: 2));
        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal(["0"], await Accounts.QueryAsync(App, clinician, "SELECT count(*) FROM ehr.clinical_notes WHERE draft_id = @id", ("id", draft)));
    }

    [Fact]
    public async Task Only_its_author_with_the_patient_on_their_panel_discards_a_draft()
    {
        var (clinician, patient, draft) = await DraftAsync();
        var colleague = await Accounts.StaffAsync(database, StaffRoles.Clinician);
        var admin = await Accounts.StaffAsync(database, StaffRoles.Admin);
        await Accounts.AssignAsync(database, colleague, patient);

        foreach (var other in new Guid?[] { colleague, admin, null })
        {
            Assert.Empty(await Accounts.QueryAsync(App, other, Discard, ("id", draft)));
        }

        await Accounts.ExecuteAsync(App, clinician, "UPDATE ehr.patient_assignments SET ended_at = now() WHERE patient_id = @id AND clinician_id = @owner",
            ("id", patient), ("owner", clinician));
        Assert.Empty(await Accounts.QueryAsync(App, clinician, Discard, ("id", draft)));
        Assert.Equal(["1"], await Accounts.QueryAsync(database.SuperuserConnectionString, null,
            "SELECT count(*) FROM ehr.clinical_drafts WHERE id = @id AND discarded_at IS NULL AND body = 'Synthetic plain text'", ("id", draft)));
    }

    [Fact]
    public async Task A_signed_draft_is_not_discarded()
    {
        var (clinician, patient, draft) = await DraftAsync();
        await Accounts.ExecuteAsync(App, clinician,
            """
            INSERT INTO ehr.clinical_notes (id, draft_id, patient_id, draft_version, subjective, objective, assessment, plan, signer_id, signed_at)
            VALUES (@note, @id, @patient, 1, 'Synthetic subjective', 'Synthetic objective', 'Synthetic assessment', 'Synthetic plan', @owner, now())
            """, ("note", Guid.CreateVersion7()), ("id", draft), ("patient", patient), ("owner", clinician));

        await RefusedAsync(clinician, Discard, ("id", draft));
    }

    [Fact]
    public async Task A_draft_with_a_dictation_waiting_is_not_discarded_until_it_is_settled()
    {
        var (clinician, patient, draft) = await DraftAsync();
        var review = Guid.CreateVersion7();
        await StartReviewAsync(clinician, patient, draft, review);

        // Being recorded, then staged with a proposal still to review: refused both times, and the text stays.
        await RefusedAsync(clinician, Discard, ("id", draft));
        await Accounts.ExecuteAsync(App, clinician,
            """
            UPDATE ehr.ai_note_reviews SET state = 'pending', result_json = @result::jsonb WHERE id = @review;
            INSERT INTO ehr.ai_field_proposals (id, review_id, patient_id, field, original_value, state)
            VALUES (@proposal, @review, @patient, 'subjective', 'Synthetic proposal', 'pending');
            """, ("review", review), ("patient", patient), ("proposal", Guid.CreateVersion7()),
            ("result", """{"sorting":"done","fields":{"subjective":{"status":"pending","value":"Synthetic proposal","sources":[{"start":0,"end":18}],"warnings":[]}}}"""));
        await RefusedAsync(clinician, Discard, ("id", draft));
        Assert.Equal(["Synthetic plain text"], await Accounts.QueryAsync(App, clinician,
            "SELECT body FROM ehr.clinical_drafts WHERE id = @id AND discarded_at IS NULL", ("id", draft)));

        // A dictation that was cancelled before anything was saved from it doesn't stand in the way.
        var (other, otherPatient, otherDraft) = await DraftAsync();
        var cancelled = Guid.CreateVersion7();
        await StartReviewAsync(other, otherPatient, otherDraft, cancelled);
        await Accounts.ExecuteAsync(App, other, "UPDATE ehr.ai_note_reviews SET state = 'cancelled' WHERE id = @review", ("review", cancelled));
        Assert.Single(await Accounts.QueryAsync(App, other, Discard, ("id", otherDraft)));
    }
}
