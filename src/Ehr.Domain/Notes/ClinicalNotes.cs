using Ehr.Data;
using Ehr.Data.Audit;
using Ehr.Data.Patients;
using Ehr.Domain.Audit;
using Ehr.Domain.Phi;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Ehr.Domain.Notes;

// Called inside the page's database transaction. PHI reads are audited by PhiReader; writes and signing are
// audited by the database. The insert trigger locks the source draft and validates the exact signed snapshot.
public sealed class ClinicalNotes(EhrDbContext db, PhiReader phi, UserContext user, AuditRecorder audit, NoteWriteAuthority authority)
{
    // What an addendum, or marking or unmarking, says for a patient off the clinician's panel: here, on the note's page,
    // and in the desktop's notes API.
    public const string AddendumOffPanel = "To sign an addendum, add this patient to My patients.";

    public const string SensitivityOffPanel = "To change this, add this patient to My patients.";

    public async Task<ClinicalDraft?> CreateAsync(Guid patient, CancellationToken cancel)
    {
        if (!authority.IsPrimaryHost)
        {
            throw new InvalidOperationException("Draft creation requires the authoritative on-premises host.");
        }

        if (!await phi.IsAssignedAsync(patient, cancel) || await phi.PatientAsync(patient, AuditParts.NoteDraft, cancel) is null)
        {
            return null;
        }

        var draft = new ClinicalDraft
        {
            Id = Guid.CreateVersion7(),
            PatientId = patient,
            ClinicianId = user.UserId!.Value,
            Body = "",
            Subjective = "",
            Objective = "",
            Assessment = "",
            Plan = "",
            Version = 1,
            StructuredVersion = 1,
        };
        db.AddRange(draft);
        await db.SaveChangesAsync(cancel);
        return draft;
    }

    // The visit types a note can be written for (step 14), in the order the editor lists them: reference data, not PHI.
    public Task<List<Ehr.Data.Reference.NoteTemplate>> TemplatesAsync(CancellationToken cancel) =>
        db.NoteTemplates.AsNoTracking().OrderBy(t => t.Position).ToListAsync(cancel);

    // `template`: the visit type the author chose, or none (step 14). Guidance for the editor only; saved with the draft.
    public async Task<NoteResult> SaveAsync(Guid patient, Guid id, long version, NoteContent content, CancellationToken cancel, string? template = null)
    {
        if (!authority.IsPrimaryHost)
        {
            return new(503, ["Saving or signing needs the clinic's server. Your work is still here."]);
        }

        var draft = await phi.ReadDraftAsync(id, patient, cancel);
        if (draft is null)
        {
            return NoteResult.Missing;
        }

        if (await phi.SignedDraftAsync(id, patient, cancel) is not null)
        {
            return new(409, ["This note is signed."]);
        }

        if (draft.Version != version)
        {
            return NoteResult.Conflict;
        }

        if (content.Validate(signing: false, NoteContent.OriginOf(draft)) is { Count: > 0 } errors)
        {
            return new(422, errors);
        }

        if (template is not null && !await db.NoteTemplates.AnyAsync(t => t.Code == template, cancel))
        {
            return new(422, ["Visit type must be selected from the list."]);
        }

        draft.NoteTemplateCode = template;
        content.ApplyTo(draft);
        await db.SaveChangesAsync(cancel);
        return new(200, [], draft);
    }

    // "Save draft", or "Sign note…" (`review`), as the Edit page and the desktop's notes API do it: the draft saved
    // (SaveAsync) and, for a review, what stands in the way of signing it as saved (SigningProblemsAsync). Problems:
    // what wasn't saved, or what holds the signature once saved; with none and a review, it can be signed at the
    // saved draft's version.
    public async Task<(NoteResult Result, IReadOnlyList<string> Problems)> SaveForEditorAsync(
        Guid patient, Guid id, long version, NoteContent content, bool review, CancellationToken cancel, string? template = null)
    {
        var result = await SaveAsync(patient, id, version, content, cancel, template);
        return review && result.Draft is { } saved ? (result, await SigningProblemsAsync(saved, cancel)) : (result, result.Errors);
    }

    // Discards the author's own unsigned draft, for good. The database empties the row, sets the time and refuses every
    // later change (db/policies/51-draft-discard.sql); the apps then read it as a draft that isn't there
    // (PhiReader.ReadDraftAsync). `version` is the draft's as its author last saw it, as for saving and signing: text
    // saved since then is never discarded unseen. Never while a dictation's review or one of its proposals waits: the
    // page goes through NoteReviews.DiscardDraftAsync, which closes an open dictation first and then calls this.
    public async Task<NoteResult> DiscardAsync(Guid patient, Guid id, long version, CancellationToken cancel)
    {
        if (!authority.IsPrimaryHost)
        {
            return new(503, ["Discarding a draft needs the clinic's server."]);
        }

        var draft = await phi.ReadDraftAsync(id, patient, cancel);
        if (draft is null)
        {
            return NoteResult.Missing;
        }

        if (await phi.SignedDraftAsync(id, patient, cancel) is not null)
        {
            return new(409, ["This note is signed."]);
        }

        if (draft.Version != version)
        {
            return NoteResult.DiscardConflict;
        }

        if (await DiscardProblemsAsync(draft, cancel) is { Count: > 0 } errors)
        {
            return new(422, errors);
        }

        draft.DiscardedAt = DateTimeOffset.UtcNow;
        draft.Version++;
        await db.SaveChangesAsync(cancel);
        return new(200, []);
    }

    // What stands in the way of discarding a draft as it is: a dictation still being recorded or reviewed, or an order
    // or allergy one of its dictations proposed that still waits. The database checks the same (guard_draft_discard).
    public async Task<IReadOnlyList<string>> DiscardProblemsAsync(ClinicalDraft draft, CancellationToken cancel)
    {
        var errors = new List<string>();
        var reviews = await phi.AiReviewsAsync(draft.Id, AuditParts.NoteDraft, cancel);
        if (reviews.Any(r => r.State == AiReviewStates.Recording))
        {
            errors.Add("Finish or discard the unfinished dictation first.");
        }

        if (draft.HasUnreviewedProposals || reviews.Any(r => r.State == AiReviewStates.Pending))
        {
            errors.Add("Finish the dictation review first.");
        }

        if ((await phi.WaitingChartProposalsAsync([.. reviews.Select(r => r.Id)], AuditParts.NoteDraft, cancel)).Count > 0)
        {
            errors.Add("Review the proposed orders and allergies first.");
        }

        return errors;
    }

    public static IReadOnlyList<string> SigningProblems(ClinicalDraft draft)
    {
        var errors = NoteContent.From(draft).Validate(signing: true).ToList();
        if (draft.StructuredVersion != draft.Version)
        {
            errors.Add("This draft changed elsewhere. Reopen it and save before signing.");
        }
        else if (draft.History is not null)
        {
            // Written before notes had four sections (step 14): the database signs it only once its author has saved it so.
            errors.Add("Move what belongs in Objective out of History, then save before signing.");
        }

        if (draft.HasUnreviewedProposals)
        {
            errors.Add("Review every dictated field before signing.");
        }

        return errors;
    }

    public async Task<IReadOnlyList<string>> SigningProblemsAsync(ClinicalDraft draft, CancellationToken cancel)
    {
        var errors = SigningProblems(draft).ToList();
        foreach (var review in await phi.AiReviewsAsync(draft.Id, AuditParts.NoteDraft, cancel))
        {
            var proposals = await phi.AiProposalsAsync(review.Id, cancel);
            var pending = proposals.Where(p => p.State == AiProposalStates.Pending).Select(p => p.Field).ToList();
            if (review.State == AiReviewStates.Recording)
            {
                errors.Add("Finish or discard the unfinished dictation before signing this note.");
            }
            if (review.State == AiReviewStates.Pending || pending.Count > 0)
            {
                errors.Add(pending.Count > 0 ? $"Review the pending fields: {string.Join(", ", pending)}."
                    : "Finish the dictation review before signing.");
            }
            if (review.State == AiReviewStates.Completed && (review.ImportedVersion is null || review.ImportedVersion > draft.Version))
            {
                errors.Add("The dictation review doesn't match this draft. Reopen it before signing.");
            }
        }

        return errors;
    }

    // `sensitive` (step 10): the signer marks the note sensitive, for good, as it is signed.
    public async Task<NoteResult> SignAsync(Guid patient, Guid id, long version, bool confirmed, CancellationToken cancel, bool sensitive = false)
    {
        // ReadDraft enforces ownership AND current panel assignment through RLS, even for a retried signature.
        if (!authority.IsPrimaryHost)
        {
            return new(503, ["Saving or signing needs the clinic's server. Your work is still here."]);
        }

        var draft = await phi.ReadDraftAsync(id, patient, cancel);
        if (draft is null)
        {
            return NoteResult.Missing;
        }

        if (!confirmed)
        {
            return new(422, ["Confirm that you have reviewed this note."]);
        }

        if (await phi.SignedDraftAsync(id, patient, cancel) is { } existing)
        {
            if (existing.DraftVersion == version && existing.Sensitive != sensitive)
            {
                // A retry that ticks or clears "Sensitive" can't change a note that was already signed (step 10).
                return new(409, [existing.Sensitive
                    ? "This note is already signed, as sensitive."
                    : "This note is already signed, not as sensitive."]);
            }

            return existing.DraftVersion == version
                ? new(200, [], Note: existing)
                : NoteResult.Conflict;
        }

        if (draft.Version != version)
        {
            return NoteResult.Conflict;
        }

        if (await SigningProblemsAsync(draft, cancel) is { Count: > 0 } errors)
        {
            return new(422, errors);
        }

        var note = new ClinicalNote
        {
            Id = Guid.CreateVersion7(),
            DraftId = id,
            PatientId = patient,
            DraftVersion = version,
            Subjective = draft.Subjective!,
            Objective = draft.Objective!,
            Assessment = draft.Assessment!,
            Plan = draft.Plan!,
            Sensitive = sensitive,
        };
        db.AddRange(note);
        audit.Record(AuditActions.SignNote, patient, "clinical_notes", note.Id);
        await db.SaveChangesAsync(cancel);
        return new(200, [], Note: note);
    }

    // What marking or unmarking would act on (step 10b; a visit summary, step 13a): the note itself, one of its addenda,
    // or one of its visit summaries, whether it is sensitive now, and whether the signed-in clinician may unmark it: they
    // made it sensitive (an addendum's or summary's author when nobody marked it after), or they signed the note. The
    // Sensitivity page and the desktop's notes API both ask here. The caller has read the note as this patient's; an
    // addendum's or summary's read is recorded as PhiReader records it. Null when the addendum or summary isn't the note's.
    public async Task<SensitivityTarget?> SensitivityTargetAsync(ClinicalNote note, Guid? addendum, Guid? summary, CancellationToken cancel)
    {
        var me = user.UserId ?? Guid.Empty;
        if (addendum is { } addendumId)
        {
            return await phi.AddendumAsync(note, addendumId, cancel) is { } entry
                ? new SensitivityTarget(note, entry, null, entry.Sensitive, MayUnmark(me, entry.SensitiveMarkedBy ?? entry.AuthorId, note), note.Sensitive, false)
                : null;
        }

        if (summary is { } summaryId)
        {
            return await phi.NoteSummaryAsync(note, summaryId, cancel) is { } entry
                ? new SensitivityTarget(note, null, entry, entry.Sensitive, MayUnmark(me, entry.SensitiveMarkedBy ?? entry.ReleasedById, note),
                    await phi.NoteSourcesSensitiveAsync(note, cancel), false)
                : null;
        }

        return new SensitivityTarget(note, null, null, note.Sensitive, MayUnmark(me, note.SensitiveMarkedBy, note), note.Sensitive, me == note.SignerId);
    }

    // Who may unmark something sensitive: the person who made it so, or the note's signer. The database decides it again
    // on the row (db/policies/30-rls.sql); this is what the screens say before anything is posted.
    public static bool MayUnmark(Guid me, Guid? madeSensitiveBy, ClinicalNote note) => me == madeSensitiveBy || me == note.SignerId;

    // Marks or unmarks what the target names, as the form offered when it was shown (`mark`), and not "the other of
    // whatever it is now": a form sent twice, or after someone else changed it, would otherwise undo it.
    public async Task<SensitivityResult> ChangeSensitivityAsync(SensitivityTarget target, bool mark, string? reason, CancellationToken cancel) =>
        mark == target.Sensitive
            ? new SensitivityResult(409, [mark ? "Already marked sensitive." : "Already unmarked."])
            : await SetSensitivityAsync(target.Note.PatientId, target.Note.Id, target.Addendum?.Id, mark, reason, cancel, target.Summary?.Id);

    // Marks a signed note, or one of its addenda, sensitive after signing, or unmarks it, with a reason (step 10b); or one
    // of its visit summaries (step 13a), under the addenda's rules. The text never changes. The database decides who may
    // (a clinician with the patient on their panel marks; only the person who made it sensitive, or the note's signer,
    // unmarks), sets who and when, and marks a note's addenda and summaries with it (db/policies/30-rls.sql,
    // 50-clinical-notes.sql and 52-visit-summaries.sql). The caller has read the note as this patient's, and the
    // addendum or summary as the note's.
    public async Task<SensitivityResult> SetSensitivityAsync(Guid patient, Guid note, Guid? addendum, bool sensitive, string? reason, CancellationToken cancel, Guid? summary = null)
    {
        if (!authority.IsPrimaryHost)
        {
            return new(503, ["This change needs the clinic's server. Your reason is still here."]);
        }

        reason = reason?.Trim();
        if (string.IsNullOrEmpty(reason))
        {
            return new(422, ["Reason is required."]);
        }

        if (reason.Length > 500)
        {
            return new(422, ["Reason must be 500 characters or less."]);
        }

        if (!await phi.IsAssignedAsync(patient, cancel))
        {
            return new(403, [SensitivityOffPanel]);
        }

        // Only the two columns the apps may update; the row is found by its ID, under row-level security.
        object row = (addendum, summary) switch
        {
            ({ } id, _) => new NoteAddendum { Id = id, NoteId = note, PatientId = patient, Text = "", Sensitive = sensitive, SensitiveReason = reason },
            (_, { } id) => new VisitSummary { Id = id, NoteId = note, PatientId = patient, TalkedAbout = "", Found = "", NextSteps = "", Sensitive = sensitive, SensitiveReason = reason },
            _ => new ClinicalNote { Id = note, PatientId = patient, Assessment = "", Plan = "", Sensitive = sensitive, SensitiveReason = reason },
        };
        const string savepoint = "note_sensitivity";
        var transaction = db.Database.CurrentTransaction!;
        await transaction.CreateSavepointAsync(savepoint, cancel);
        try
        {
            var entry = db.Attach(row);
            entry.Property(nameof(ClinicalNote.Sensitive)).IsModified = true;
            entry.Property(nameof(ClinicalNote.SensitiveReason)).IsModified = true;
            await db.SaveChangesAsync(cancel);
            await transaction.ReleaseSavepointAsync(savepoint, cancel);
            return new(200, []);
        }
        catch (DbUpdateConcurrencyException)
        {
            // No row the database lets this person update: unmarking is for the person who marked it or the note's
            // signer (the policy decides, on the row as it stood); the panel was checked above.
            await transaction.RollbackToSavepointAsync(savepoint, cancel);
            return new(403, [sensitive
                ? "This couldn't be marked. Open the note again."
                : "Only the person who marked it sensitive, or the note's signer, can unmark it."]);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.InsufficientPrivilege or PostgresErrorCodes.CheckViolation } refusal)
        {
            await transaction.RollbackToSavepointAsync(savepoint, cancel);
            return refusal.SqlState == PostgresErrorCodes.InsufficientPrivilege
                ? new(403, ["Only the person who marked it sensitive, or the note's signer, can unmark it."])
                : new(409, [(addendum, summary, sensitive) switch
                {
                    (not null, _, false) => "This can't be unmarked. The note is sensitive, or it was already unmarked.",
                    (_, not null, false) => "This can't be unmarked. The note or an addendum is sensitive, or it was already unmarked.",
                    _ => "This has already been changed. Open the note again.",
                }]);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected })
        {
            // Someone changed the note's sensitivity and an addendum's at the same moment, and the database refused
            // this one of the two. Nothing was changed.
            await transaction.RollbackToSavepointAsync(savepoint, cancel);
            return new(409, ["This note changed at the same moment. Open the note again."]);
        }
        finally
        {
            db.Entry(row).State = EntityState.Detached;
        }
    }

    // Signs an addendum to a signed note (step 10): a new text attached to the note, which stays as it was. The
    // database decides who may (a clinician with the patient on their panel, as themselves), sets who signed and when,
    // and makes an addendum to a sensitive note sensitive (db/policies/30-rls.sql and 50-clinical-notes.sql).
    public async Task<AddendumResult> AddAddendumAsync(Guid patient, Guid note, string? text, bool sensitive, CancellationToken cancel)
    {
        if (!authority.IsPrimaryHost)
        {
            return new(503, ["Signing an addendum needs the clinic's server. Your text is still here."]);
        }

        text = text?.ReplaceLineEndings("\n").Trim();
        if (string.IsNullOrEmpty(text))
        {
            return new(422, ["Addendum is required."]);
        }

        if (text.Length > NoteAddendumConfiguration.MaxLength)
        {
            return new(422, [$"Addendum must be {NoteAddendumConfiguration.MaxLength:N0} characters or less."]);
        }

        if (!await phi.IsAssignedAsync(patient, cancel))
        {
            return new(403, [AddendumOffPanel]);
        }

        object addendum = new NoteAddendum { Id = Guid.CreateVersion7(), NoteId = note, PatientId = patient, AuthorId = user.UserId ?? Guid.Empty, Text = text, Sensitive = sensitive };
        const string savepoint = "note_addendum";
        var transaction = db.Database.CurrentTransaction!;
        await transaction.CreateSavepointAsync(savepoint, cancel);
        try
        {
            db.Add(addendum);
            await db.SaveChangesAsync(cancel);
            await transaction.ReleaseSavepointAsync(savepoint, cancel);
            return new(200, []);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.InsufficientPrivilege or PostgresErrorCodes.CheckViolation or PostgresErrorCodes.ForeignKeyViolation,
        } refusal)
        {
            await transaction.RollbackToSavepointAsync(savepoint, cancel);
            return refusal.SqlState == PostgresErrorCodes.InsufficientPrivilege
                ? new(403, [AddendumOffPanel])
                : new(404, ["This note is unavailable."]);
        }
        finally
        {
            db.Entry(addendum).State = EntityState.Detached;
        }
    }
}

// What marking or unmarking acts on (ClinicalNotes.SensitivityTargetAsync): the note, or one of its addenda or visit
// summaries; whether it is sensitive now; whether the signed-in clinician may unmark it; whether the note (for an
// addendum) or the note or an addendum (for a summary) is sensitive; and whether they signed the note, for the note itself.
public sealed record SensitivityTarget(
    ClinicalNote Note, AddendumEntry? Addendum, VisitSummaryEntry? Summary, bool Sensitive, bool MayUnmark, bool SourcesSensitive, bool IsSigner)
{
    // An addendum can't be unmarked while its note is sensitive, nor a summary while the note or an addendum is.
    public bool HeldByNote => (Addendum is not null && Note.Sensitive) || (Summary is not null && SourcesSensitive);
}

// What became of marking or unmarking: 200 done; 422 with what to fix; 403 not allowed (off the panel, or not the
// person who may unmark); 409 it is already as asked, or an addendum of a sensitive note; 503 off the clinic's server.
public sealed record SensitivityResult(int Status, IReadOnlyList<string> Errors);

// What became of an addendum: 200 signed; 422 with what to fix; 403 the patient isn't on the clinician's panel; 404
// the note isn't this patient's; 503 off the clinic's server.
public sealed record AddendumResult(int Status, IReadOnlyList<string> Errors);

public sealed record NoteResult(int Status, IReadOnlyList<string> Errors, ClinicalDraft? Draft = null, ClinicalNote? Note = null)
{
    public static NoteResult Missing => new(404, ["This draft isn't available. Check that the patient is in My patients and the draft is yours."]);
    public static NoteResult Conflict => new(409, ["This draft changed elsewhere. Open the saved draft in another tab and compare before saving again."]);

    // Discarding a draft saved again after the page asking was shown: the page shows it again, as it is now.
    public static NoteResult DiscardConflict => new(409, ["This draft changed elsewhere. It's shown here as it is now. Check it before discarding it."]);
}

// Host configuration, never supplied by an HTTP request. PostgreSQL additionally refuses replica/read-only writes.
public sealed record NoteWriteAuthority(bool IsPrimaryHost);
