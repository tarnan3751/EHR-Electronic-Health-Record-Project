using System.Data;
using System.Globalization;
using System.Text.Json;
using Ehr.Data;
using Ehr.Data.Audit;
using Ehr.Data.Patients;
using Ehr.Domain.Accounts;
using Ehr.Domain.Audit;
using Ehr.Domain.Notes;
using Ehr.Domain.Patients;
using Ehr.Domain.Phi;
using Ehr.Domain.Time;
using Ehr.Web.Accounts;
using Ehr.Web.Api.Dictation;
using Ehr.Web.Areas.Clinical.Pages.Patients.Notes;
using Ehr.Web.Forwarding;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Ehr.Web.Api.Desktop;

// The desktop app's notes: what the web's note pages offer a clinician for one patient (Areas/Clinical/Pages/Patients/
// Notes), so the desktop draws its own screens from the same rules, audit records and words. The JSON is in
// DesktopNotesContract.cs. Every rule is a domain service's, the one the page calls: signing, addenda and sensitivity
// (ClinicalNotes), discarding a draft with whatever dictation it has open (NoteReviews), visit summaries
// (VisitSummaries). Nothing of it is kept on the desktop. A note is typed in the desktop's own draft editor, whose drafts
// reach the server through the draft sync (DraftSyncApi.cs); these routes act on drafts the server already has.
//
// Every route is for one patient and asks the chart's gate first (ChartAccess.GateAsync), before reading or recording
// anything: a chart not open to the clinician, or an ID that is nobody's, gets the patients API's 403 refusal
// (DesktopPatientsApi.NotOpen). Under emergency access the chart is open, so the notes can be read, as the web chart lists
// them and its note page shows them; every write needs the patient on the clinician's panel, as on the pages, and off it
// gets a 403 Refusal in the page's words, recording nothing more.
//
// Notes, GET /api/desktop/patients/{id}/notes?sensitive=true|false: the chart's notes panel. The clinician's own drafts
// (PhiReader.NoteDraftsAsync, for a patient on their panel) and the signed notes (PhiReader.SignedNotesAsync), recorded
// as the web chart records that panel.
//
// Note, GET .../notes/{noteId}?sensitive=: the View page: the note, its addenda and visit summaries, sensitive addenda
// and summaries of a note that isn't sensitive only when asked for, recorded as the page records them (the patient's
// header and the note's read with the visit note's part, a view of sensitive items when one is shown).
//
// Draft, GET .../notes/drafts/{draftId}: the Confirm signature and Discard draft pages: the draft as last saved, at its
// version, and what stands in the way of signing or discarding it, in their words. A draft already signed is a 409
// Refusal naming no note; a draft that isn't the clinician's, or is gone, is a 404.
//
// Writes, each a page's post, in one transaction:
// - POST .../notes/drafts/{draftId}/sign {version, confirmed, sensitive}: ClinicalNotes.SignAsync. Answers the note's ID.
// - POST .../notes/drafts/{draftId}/discard {version}: NoteReviews.DiscardDraftAsync at the version shown, with the
//   Discard page's reads first; off-site, never while a recorded visit's transcript is kept (UC 23).
// - POST .../notes/{noteId}/addenda {text, sensitive}: ClinicalNotes.AddAddendumAsync.
// - POST .../notes/{noteId}/sensitivity {mark, reason, addendum?, summary?}: ClinicalNotes.ChangeSensitivityAsync.
// - POST .../notes/{noteId}/summaries {talkedAbout, found, nextSteps, sensitive}: VisitSummaries.ReleaseAndNotifyAsync.
// - POST .../notes/{noteId}/summaries/{summaryId}/withdraw {reason}: VisitSummaries.WithdrawAndNotifyAsync.
// What to fix is a 400 ValidationProblem by field (text, reason, talkedAbout, found, nextSteps; confirmed for signing's
// problems); every other refusal a Refusal with the page's status (403, 404, 409; 503 off the clinic's server) and words.
// Once done, each change answers what the page then says (NoteChanged), signing the new note's ID.
//
// Reads are GETs in one repeatable-read snapshot, naming the copy (CopyOf); off-site, the cloud app answers them from its
// copy and forwards the POSTs to the clinic's server, a 503 Refusal while it can't reach it (Forwarding/). Nothing is
// cached. Under the patients group (DesktopPatientsApi), so a clinician's token only, refused to a build older than the
// minimum.
static class DesktopNotesApi
{
    public static RouteGroupBuilder MapDesktopNotes(this RouteGroupBuilder patients)
    {
        var notes = patients.MapGroup("/{id:guid}/notes");
        notes.MapGet("", NotesAsync);
        notes.MapGet("/{noteId:guid}", NoteAsync);
        notes.MapGet("/drafts/{draftId:guid}", DraftAsync);
        notes.MapPost("/drafts", StartDraftAsync);
        notes.MapGet("/drafts/{draftId:guid}/edit", EditorAsync);
        notes.MapPost("/drafts/{draftId:guid}/save", SaveDraftAsync);
        notes.MapGet("/drafts/{draftId:guid}/vitals", VitalsAsync);
        var review = notes.MapGroup("/drafts/{draftId:guid}/reviews/{reviewId:guid}");
        review.MapGet("", ReviewAsync);
        review.MapPost("/decide", DecideAsync);
        review.MapPost("/reject-all", RejectAllAsync);
        review.MapPost("/complete", CompleteReviewAsync);
        review.MapPost("/discard", DiscardReviewAsync);
        review.MapPost("/proposals/{proposalId:guid}/dismiss", DismissProposalAsync);
        notes.MapPost("/drafts/{draftId:guid}/sign", SignAsync);
        notes.MapPost("/drafts/{draftId:guid}/discard", DiscardAsync);
        notes.MapPost("/{noteId:guid}/addenda", AddAddendumAsync);
        notes.MapPost("/{noteId:guid}/sensitivity", ChangeSensitivityAsync);
        notes.MapPost("/{noteId:guid}/summaries", ReleaseSummaryAsync);
        notes.MapPost("/{noteId:guid}/summaries/{summaryId:guid}/withdraw", WithdrawSummaryAsync);
        return notes;
    }

    static Task<IResult> NotesAsync(
        Guid id, bool? sensitive, EhrDbContext db, PhiReader phi, ChartAccess access, AuditSource site, ClinicTime clinic, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        DesktopPatientsApi.InSnapshotAsync(db, site, async () =>
        {
            var gate = await access.GateAsync(id, cancellationToken);
            if (!gate.Open)
            {
                return copy => DesktopPatientsApi.NotOpen(onPrem, copy);
            }

            var shown = sensitive == true;
            var (signed, hidden) = await phi.SignedNotesAsync(id, shown, cancellationToken);
            var drafts = gate.OnPanel ? await phi.NoteDraftsAsync(id, cancellationToken) : [];
            return copy => Results.Ok(new NotesAnswer(
                [.. drafts.Select(d => new ListedDraft(d.Id, d.Version))],
                [.. signed.Select(n => new ListedNote(n.Id, n.SignedAt, n.Sensitive, n.SummaryReleased))],
                hidden, shown, gate.OnPanel, copy, clinic.Id));
        }, cancellationToken);

    // The View page's reads, in its order, recorded as it records them.
    static Task<IResult> NoteAsync(
        Guid id, Guid noteId, bool? sensitive, EhrDbContext db, PhiReader phi, ChartAccess access, UserContext user, AuditSource site, ClinicTime clinic,
        OnPremStatus onPrem, CancellationToken cancellationToken) =>
        DesktopPatientsApi.InSnapshotAsync(db, site, async () =>
        {
            var gate = await access.GateAsync(id, cancellationToken);
            if (!gate.Open || await phi.HeaderAsync(id, AuditParts.VisitNote, cancellationToken) is null)
            {
                return copy => DesktopPatientsApi.NotOpen(onPrem, copy);
            }

            if (await phi.NoteWithAddendaAsync(noteId, id, sensitive == true, cancellationToken) is not var (note, addenda, summaries))
            {
                return _ => Refused(StatusCodes.Status404NotFound, NoteUnavailable);
            }

            var sourcesSensitive = note.Sensitive || addenda.SensitiveHidden > 0 || addenda.Shown.Any(a => a.Sensitive);
            var reviews = (await phi.AiReviewsAsync(note.DraftId, AuditParts.VisitNote, cancellationToken))
                .Where(r => r.State == AiReviewStates.Completed).Select(r => r.Id).ToList();
            var waiting = await phi.WaitingChartProposalsAsync(reviews, AuditParts.VisitNote, cancellationToken);
            var signer = await db.StaffUsers.Where(u => u.Id == note.SignerId).Select(u => u.DisplayName).SingleAsync(cancellationToken);
            // Who marked what sensitive after signing, by name, as the page names them.
            var markerIds = addenda.Shown.Where(a => a.SensitiveReason is not null).Select(a => a.SensitiveMarkedBy)
                .Concat(summaries.Shown.Where(s => s.SensitiveReason is not null).Select(s => s.SensitiveMarkedBy))
                .Append(note.SensitiveReason is null ? null : note.SensitiveMarkedBy).OfType<Guid>().Distinct().ToList();
            var markers = markerIds.Count == 0
                ? []
                : await db.StaffUsers.Where(u => markerIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, cancellationToken);
            string Change(bool isSensitive, Guid? markedBy) =>
                !isSensitive ? "Unmarked as sensitive" : markedBy is { } who && markers.TryGetValue(who, out var name) ? $"Marked sensitive by {name}" : "Marked sensitive";
            SensitivityChange? Changed(string? reason, DateTimeOffset? at, Func<string> words) =>
                reason is null || at is null ? null : new SensitivityChange(words(), at.Value, reason);

            var me = user.UserId ?? Guid.Empty;
            return copy => Results.Ok(new NoteAnswer(
                new SignedNote(
                    note.Id, note.DraftId, note.SignedAt, signer, note.Sensitive, Sections(NoteSections.Of(note)),
                    Changed(note.SensitiveReason, note.SensitiveChangedAt, () => Change(note.Sensitive, note.SensitiveMarkedBy)),
                    ClinicalNotes.MayUnmark(me, note.SensitiveMarkedBy, note), me == note.SignerId),
                new NoteAddendaAnswer(
                    [.. addenda.Shown.Select(a => new NoteAddendumEntry(
                        a.Id, a.Text, a.SignedAt, a.AuthorName, a.ByNoteAuthor, a.Sensitive, a.SensitiveInherited,
                        Changed(a.SensitiveReason, a.SensitiveChangedAt, () => a.SensitiveInherited ? "Sensitive with the note" : Change(a.Sensitive, a.SensitiveMarkedBy)),
                        ClinicalNotes.MayUnmark(me, a.SensitiveMarkedBy ?? a.AuthorId, note), !(a.Sensitive && note.Sensitive)))],
                    addenda.SensitiveHidden, addenda.SensitiveShown),
                new NoteSummariesAnswer(
                    [.. summaries.Shown.Select(s => new NoteSummaryEntry(
                        s.Id, s.TalkedAbout, s.Found, s.NextSteps, s.ReleasedBy, s.ReleasedAt, s.Sensitive, s.SensitiveInherited,
                        Changed(s.SensitiveReason, s.SensitiveChangedAt, () => s.SensitiveInherited ? "Sensitive with the note" : Change(s.Sensitive, s.SensitiveMarkedBy)),
                        s.WithdrawnAt, s.WithdrawnBy, s.WithdrawnReason, ClinicalNotes.MayUnmark(me, s.SensitiveMarkedBy ?? s.ReleasedById, note),
                        !(s.Sensitive && sourcesSensitive)))],
                    summaries.SensitiveHidden, summaries.SensitiveShown, summaries.HasStanding),
                sourcesSensitive, gate.OnPanel, onPrem.IsReachable, waiting.Count, copy, clinic.Id, waiting.FirstOrDefault()?.ReviewId));
        }, cancellationToken);

    // The Confirm signature and Discard draft pages' reads.
    static Task<IResult> DraftAsync(
        Guid id, Guid draftId, HttpContext context, EhrDbContext db, PhiReader phi, ChartAccess access, ClinicalNotes notes, NoteReviews reviews,
        NoteWriteAuthority authority, AuditSource site, ClinicTime clinic, OnPremStatus onPrem, CancellationToken cancellationToken) =>
        DesktopPatientsApi.InSnapshotAsync(db, site, async () =>
        {
            var gate = await access.GateAsync(id, cancellationToken);
            if (!gate.Open || await phi.HeaderAsync(id, AuditParts.NoteDraft, cancellationToken) is null)
            {
                return copy => DesktopPatientsApi.NotOpen(onPrem, copy);
            }

            if (await phi.ReadDraftAsync(draftId, id, cancellationToken, tracking: false) is not { } draft)
            {
                return _ => Refused(StatusCodes.Status404NotFound, NoteResult.Missing.Errors);
            }

            if (await phi.SignedDraftAsync(draftId, id, cancellationToken) is not null)
            {
                return _ => Refused(StatusCodes.Status409Conflict, AlreadySigned);
            }

            var signing = await notes.SigningProblemsAsync(draft, cancellationToken);
            var discarding = await reviews.DraftDiscardProblemsAsync(draftId, cancellationToken);
            var openDictation = await reviews.HasOpenDictationAsync(draftId, cancellationToken);
            var atTheClinic = await reviews.DraftWaitsForTheClinicAsync(draftId, ClinicNetwork.AtTheClinic(context.Request, authority), cancellationToken);
            return copy => Results.Ok(new DraftAnswer(
                draft.Id, draft.Version, Sections(NoteSections.AsSaved(draft)), signing, discarding, openDictation, atTheClinic, onPrem.IsReachable, copy,
                clinic.Id));
        }, cancellationToken);

    // "New note", as the chart's button: a draft of the clinician's own, for a patient on their panel only.
    static Task<IResult> StartDraftAsync(
        Guid id, EhrDbContext db, ChartAccess access, ClinicalNotes notes, NoteWriteAuthority authority, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        InTransactionAsync(db, async () =>
        {
            var gate = await access.GateAsync(id, cancellationToken);
            if (!gate.Open)
            {
                return DesktopPatientsApi.NotOpen(onPrem);
            }

            if (!gate.OnPanel)
            {
                return Refused(StatusCodes.Status403Forbidden, [WriteOffPanel]);
            }

            if (!authority.IsPrimaryHost)
            {
                return Refused(StatusCodes.Status503ServiceUnavailable, ["Saving or signing needs the clinic's server. Your work is still here."]);
            }

            return await notes.CreateAsync(id, cancellationToken) is { } draft
                ? Results.Ok(new DraftStarted(draft.Id, draft.Version))
                : Refused(StatusCodes.Status403Forbidden, [WriteOffPanel]);
        }, cancellationToken);

    // The Edit page's reads, in its order, recorded as it records them.
    static Task<IResult> EditorAsync(
        Guid id, Guid draftId, HttpContext context, EhrDbContext db, PhiReader phi, ChartAccess access, ClinicalNotes notes, AuditSource site, ClinicTime clinic,
        OnPremStatus onPrem, CancellationToken cancellationToken) =>
        DesktopPatientsApi.InSnapshotAsync(db, site, async () =>
        {
            var gate = await access.GateAsync(id, cancellationToken);
            if (!gate.Open || await phi.HeaderAsync(id, AuditParts.NoteDraft, cancellationToken) is null)
            {
                return copy => DesktopPatientsApi.NotOpen(onPrem, copy);
            }

            if (await phi.ReadDraftAsync(draftId, id, cancellationToken, tracking: false) is not { } draft)
            {
                return _ => Refused(StatusCodes.Status404NotFound, NoteResult.Missing.Errors);
            }

            if (await phi.SignedDraftAsync(draftId, id, cancellationToken) is not null)
            {
                return _ => Refused(StatusCodes.Status409Conflict, AlreadySigned);
            }

            var reviews = await phi.AiReviewsAsync(draftId, AuditParts.NoteDraft, cancellationToken);
            var waiting = onPrem.IsReachable
                ? await phi.WaitingChartProposalsAsync([.. reviews.Select(r => r.Id)], AuditParts.NoteDraft, cancellationToken)
                : [];
            var content = NoteContent.From(draft);
            var templates = await notes.TemplatesAsync(cancellationToken);
            var origin = NoteContent.OriginOf(draft) switch { NoteOrigin.History => "history", NoteOrigin.Body => "body", _ => "sections" };
            return copy => Results.Ok(new EditorAnswer(
                draft.Id, draft.Version, content.Subjective, content.Objective, content.Assessment, content.Plan, origin, draft.NoteTemplateCode,
                [.. templates.Select(t => new VisitType(t.Code, t.Title, $"{t.Title}: {t.SubjectivePrompt}", $"{t.Title}: {t.ObjectivePrompt}",
                    $"{t.Title}: {t.AssessmentPrompt}", $"{t.Title}: {t.PlanPrompt}"))],
                NoteSections.Definitions, Sections(NoteSections.AsSaved(draft)),
                reviews.Any(r => r.State is AiReviewStates.Pending or AiReviewStates.Recording), waiting.Count, onPrem.IsReachable, copy, clinic.Id,
                reviews.FirstOrDefault(r => r.State is AiReviewStates.Pending or AiReviewStates.Recording)?.Id,
                CanDictate(context, onPrem)));
        }, cancellationToken);

    // The Edit page's Save and Review posts: saved at the version the editor last had acknowledged, and, for "Sign
    // note…", checked for signing (ClinicalNotes.SaveForEditorAsync).
    static Task<IResult> SaveDraftAsync(
        Guid id, Guid draftId, SaveDraftRequest request, EhrDbContext db, ChartAccess access, ClinicalNotes notes, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        InTransactionAsync(db, async () =>
        {
            if (await access.GateAsync(id, cancellationToken) is not { Open: true })
            {
                return DesktopPatientsApi.NotOpen(onPrem);
            }

            var content = new NoteContent(request.Subjective ?? "", request.Objective ?? "", request.Assessment ?? "", request.Plan ?? "");
            var template = string.IsNullOrEmpty(request.NoteTemplateCode) ? null : request.NoteTemplateCode;
            var (result, problems) = await notes.SaveForEditorAsync(id, draftId, request.Version, content, request.Review, cancellationToken, template);
            return result.Draft is { } saved ? Results.Ok(new DraftSaved(saved.Version, problems)) : Answer(result.Status, result.Errors, "note");
        }, cancellationToken);

    // "Add vital signs to Objective…": as the Edit page's Vitals handler, for a patient on the clinician's panel and their
    // own unsigned draft only; otherwise not found, nothing read. Read as the vital signs page reads them.
    static Task<IResult> VitalsAsync(
        Guid id, Guid draftId, EhrDbContext db, PhiReader phi, ChartAccess access, AuditSource site, ClinicTime clinic, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        DesktopPatientsApi.InSnapshotAsync(db, site, async () =>
        {
            if (await access.GateAsync(id, cancellationToken) is not { Open: true })
            {
                return copy => DesktopPatientsApi.NotOpen(onPrem, copy);
            }

            if (!await phi.IsAssignedAsync(id, cancellationToken) || !await phi.OwnsUnsignedDraftAsync(draftId, id, cancellationToken))
            {
                return _ => Refused(StatusCodes.Status404NotFound, NoteResult.Missing.Errors);
            }

            var offer = ObjectiveVitals.Of(await phi.ObjectiveVitalsAsync(id, clinic, cancellationToken), clinic);
            return _ => Results.Ok(new VitalsOffer(offer.Text, offer.Day, offer.Today));
        }, cancellationToken);

    // The Review page's reads (ReadReviewAsync), as a GET: a recorded visit's transcript read at the clinic only.
    static Task<IResult> ReviewAsync(
        Guid id, Guid draftId, Guid reviewId, HttpContext context, EhrDbContext db, ChartAccess access, AuditSource site,
        OnPremStatus onPrem, CancellationToken cancellationToken) =>
        DesktopPatientsApi.InSnapshotAsync(db, site, async () =>
        {
            if (await access.GateAsync(id, cancellationToken) is not { Open: true })
            {
                return copy => DesktopPatientsApi.NotOpen(onPrem, copy);
            }

            var (answer, refused) = await ReadReviewAsync(context, id, draftId, reviewId, read: true, cancellationToken);
            return answer is null ? _ => refused! : copy => Results.Ok(answer with { Copy = copy });
        }, cancellationToken);

    // The Review page's posts, each through NoteReviews as the page calls it, with the page's rule that a recorded visit's
    // review whose transcript is kept is decided at the clinic only (NoteReviews.WaitsForTheClinic); discarding the
    // dictation and dismissing a proposed order or allergy aren't decisions on the fields, and so not held to it, as on the
    // page.
    static Task<IResult> DecideAsync(
        Guid id, Guid draftId, Guid reviewId, ReviewDecision request, HttpContext context, EhrDbContext db, ChartAccess access,
        NoteReviews reviews, OnPremStatus onPrem, CancellationToken cancellationToken) =>
        ReviewChangeAsync(id, draftId, reviewId, context, db, access, onPrem, finishes: false, atTheClinicOnly: true,
            () => reviews.DecideAsync(reviewId, request.ProposalId, request.Version, request.DecisionKey, request.Decision ?? "", request.EditedValue, cancellationToken),
            cancellationToken);

    static Task<IResult> RejectAllAsync(
        Guid id, Guid draftId, Guid reviewId, ReviewFinish request, HttpContext context, EhrDbContext db, ChartAccess access,
        NoteReviews reviews, OnPremStatus onPrem, CancellationToken cancellationToken) =>
        ReviewChangeAsync(id, draftId, reviewId, context, db, access, onPrem, finishes: true, atTheClinicOnly: true,
            () => reviews.RejectAllAndFinishAsync(reviewId, request.Version, cancellationToken), cancellationToken);

    static Task<IResult> CompleteReviewAsync(
        Guid id, Guid draftId, Guid reviewId, ReviewFinish request, HttpContext context, EhrDbContext db, ChartAccess access,
        NoteReviews reviews, OnPremStatus onPrem, CancellationToken cancellationToken) =>
        ReviewChangeAsync(id, draftId, reviewId, context, db, access, onPrem, finishes: true, atTheClinicOnly: true,
            () => reviews.CompleteAsync(reviewId, request.Version, request.Append, cancellationToken), cancellationToken);

    static Task<IResult> DiscardReviewAsync(
        Guid id, Guid draftId, Guid reviewId, HttpContext context, EhrDbContext db, ChartAccess access, NoteReviews reviews,
        OnPremStatus onPrem, CancellationToken cancellationToken) =>
        ReviewChangeAsync(id, draftId, reviewId, context, db, access, onPrem, finishes: true, atTheClinicOnly: false,
            () => reviews.DiscardAsync(reviewId, cancellationToken), cancellationToken);

    static Task<IResult> DismissProposalAsync(
        Guid id, Guid draftId, Guid reviewId, Guid proposalId, HttpContext context, EhrDbContext db, ChartAccess access,
        NoteReviews reviews, OnPremStatus onPrem, CancellationToken cancellationToken) =>
        ReviewChangeAsync(id, draftId, reviewId, context, db, access, onPrem, finishes: false, atTheClinicOnly: false,
            () => reviews.DismissAsync(reviewId, proposalId, cancellationToken), cancellationToken);

    // As the page's ChangeAsync: the review read first (without a visit's transcript), as this patient's draft's; the
    // change; then, unless it finished the review, the review as it now stands, read with it.
    static Task<IResult> ReviewChangeAsync(
        Guid id, Guid draftId, Guid reviewId, HttpContext context, EhrDbContext db, ChartAccess access, OnPremStatus onPrem,
        bool finishes, bool atTheClinicOnly, Func<Task<ReviewResult>> change, CancellationToken cancellationToken) =>
        InTransactionAsync(db, async () =>
        {
            if (await access.GateAsync(id, cancellationToken) is not { Open: true })
            {
                return DesktopPatientsApi.NotOpen(onPrem);
            }

            var (before, refused) = await ReadReviewAsync(context, id, draftId, reviewId, read: false, cancellationToken);
            if (before is null)
            {
                return refused!;
            }

            var result = atTheClinicOnly && before.DecideAtTheClinic ? ReviewResult.Invalid(NoteReviews.FinishAtTheClinic) : await change();
            if (result.Status != StatusCodes.Status200OK)
            {
                return Answer(result.Status, result.Errors, "review");
            }

            if (finishes)
            {
                return Results.Ok(new ReviewChanged(true, null));
            }

            var (after, _) = await ReadReviewAsync(context, id, draftId, reviewId, read: false, cancellationToken);
            return Results.Ok(new ReviewChanged(false, after));
        }, cancellationToken);

    // The Review page's reads (ReviewModel.ReadAsync), in its order, recorded together in one statement as it records
    // them: the patient's header, the review (with a recorded visit's transcript only at the clinic and for a read that
    // shows it), the draft, the proposals, the proposed orders and allergies, and whether the draft is signed. A review
    // that isn't this patient's draft's is the page's 404.
    static Task<(ReviewAnswer? Answer, IResult? Refused)> ReadReviewAsync(
        HttpContext context, Guid id, Guid draftId, Guid reviewId, bool read, CancellationToken cancellationToken)
    {
        var services = context.RequestServices;
        var phi = services.GetRequiredService<PhiReader>();
        var atTheClinic = ClinicNetwork.AtTheClinic(context.Request, services.GetRequiredService<NoteWriteAuthority>());
        var onPrem = services.GetRequiredService<OnPremStatus>();
        var keep = services.GetRequiredService<AmbientTranscriptKeep>();
        var clinic = services.GetRequiredService<ClinicTime>();
        return phi.TogetherAsync<(ReviewAnswer?, IResult?)>(async () =>
        {
            var missing = Refused(StatusCodes.Status404NotFound, ReviewResult.Missing.Errors);
            if (await phi.HeaderAsync(id, AuditParts.NoteDraft, cancellationToken) is null)
            {
                return (null, missing);
            }

            var (review, transcript) = atTheClinic && read
                ? await phi.AiReviewWithTranscriptAsync(reviewId, cancellationToken)
                : (await phi.AiReviewAsync(reviewId, cancellationToken), null);
            if (review is null || review.PatientId != id || review.DraftId != draftId)
            {
                return (null, missing);
            }

            if (await phi.ReadDraftAsync(draftId, id, cancellationToken, tracking: false) is not { } draft)
            {
                return (null, missing);
            }

            var result = ReviewModel.ResultOf(review);
            var ambient = review.Mode == AiReviewModes.Ambient;
            var kept = false;
            string? conversation = null;
            if (ambient && result is not null)
            {
                kept = transcript is not null || !(atTheClinic && read) && await phi.AmbientTranscriptKeptAsync(reviewId, cancellationToken);
                result = result with { Transcript = null! };
                if (transcript is not null)
                {
                    conversation = ReviewModel.TextOf(transcript.Transcript);
                }
            }

            var proposals = await phi.AiProposalsAsync(reviewId, cancellationToken);
            string[] fields = result?.Fields?.History is not null || proposals.Any(p => p.Field == "history") ? ["history", "assessment", "plan"]
                : ["subjective", "objective", "assessment", "plan"];
            var chart = (await phi.ChartProposalsAsync(reviewId, AuditParts.NoteDraft, cancellationToken))
                .Select(row => ProposedFromDictation.From(row, review, result)).OfType<ProposedFromDictation>().ToList();
            var signed = await phi.SignedDraftAsync(draftId, id, cancellationToken) is not null;

            var decideAtTheClinic = NoteReviews.WaitsForTheClinic(review, kept, atTheClinic);
            var (shown, note) = ambient && !kept
                ? (null, review.State == AiReviewStates.Pending ? NoteReviews.TranscriptGone(keep) : "Transcript deleted when the review was finished.")
                : ambient && decideAtTheClinic ? (null, "Readable only at the clinic.")
                : (ambient ? conversation : result?.Transcript?.Text, (string?)null);
            return (new ReviewAnswer(
                review.Id, draftId, draft.Version, review.State, ambient, signed, result?.SpokenLanguage == SpokenLanguage.Spanish, kept, decideAtTheClinic,
                ambient && !kept && review.State == AiReviewStates.Pending, shown, note, review.CreatedAt,
                [.. fields.Select(field => proposals.SingleOrDefault(p => p.Field == field) is var proposal
                    ? new ReviewField(field, FieldLabel(field), proposal?.Id, proposal?.State, StateWords(proposal?.State), proposal?.OriginalValue,
                        proposal?.ApprovedValue, [.. ReviewModel.StatementsOf(result, field).Select(s => new TranslatedSentence(s.English, s.Spanish))])
                    : null!)],
                [.. chart.Select(p => new ReviewChartProposal(
                    p.Row.Id, p.IsOrder, p.KindWords, p.StateWords, p.Waiting, p.Before, p.Words, p.After, p.HeardAfter,
                    p.Waiting ? [.. p.Warnings.Select(w => $"Check. {ProposedFromDictation.WarningWords(w.Code)} “{w.Said}”")] : [],
                    p.Row.DecidedAt, p.Row.OrderId, p.Row.AllergyId))],
                Sections(NoteSections.AsSaved(draft)), onPrem.IsReachable, null, clinic.Id, result, Conversation(transcript?.Transcript)), null);
        }, cancellationToken);
    }

    // As the Dictate page decides whether to say "Dictation unavailable.": the clinic's server can't be reached, or, on the
    // clinic's server, the dictation service isn't set up (the cloud app holds no settings for it, and says nothing).
    static bool CanDictate(HttpContext context, OnPremStatus onPrem) =>
        onPrem.IsReachable && context.RequestServices.GetService<DictationSidecar>() is not { IsConfigured: false };

    // A recorded visit's transcript as stored, parsed, as the page puts it beside its snapshot (ReviewModel.ConversationJson).
    static JsonElement? Conversation(string? stored)
    {
        if (stored is null)
        {
            return null;
        }

        using var parsed = JsonDocument.Parse(stored);
        return parsed.RootElement.Clone();
    }

    // A proposal's state, and a field's heading, in the Review page's words (Review.cshtml's StateWords and FieldLabel).
    static string StateWords(string? state) => state switch
    {
        AiProposalStates.Pending => "Awaiting review",
        AiProposalStates.Accepted => "Accepted",
        AiProposalStates.Edited => "Edited",
        AiProposalStates.Rejected => "Rejected",
        _ => "No usable suggestion",
    };

    static string FieldLabel(string field) => field == "history" ? "History (goes into Subjective)" : char.ToUpperInvariant(field[0]) + field[1..];

    // The Confirm page's post: SignAsync alone, as the page's post calls it.
    static Task<IResult> SignAsync(
        Guid id, Guid draftId, SignDraftRequest request, EhrDbContext db, ChartAccess access, ClinicalNotes notes, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        InTransactionAsync(db, async () =>
        {
            if (await access.GateAsync(id, cancellationToken) is not { Open: true })
            {
                return DesktopPatientsApi.NotOpen(onPrem);
            }

            var result = await notes.SignAsync(id, draftId, request.Version, request.Confirmed, cancellationToken, request.Sensitive);
            return result.Note is { } note ? Results.Ok(new DraftSigned(note.Id)) : Answer(result.Status, result.Errors, "confirmed");
        }, cancellationToken);

    // The Discard page's post: its reads, as the page makes them before its button does anything, then the discard.
    static Task<IResult> DiscardAsync(
        Guid id, Guid draftId, DiscardDraftRequest request, HttpContext context, EhrDbContext db, PhiReader phi, ChartAccess access, NoteReviews reviews,
        NoteWriteAuthority authority, OnPremStatus onPrem, CancellationToken cancellationToken) =>
        InTransactionAsync(db, async () =>
        {
            if (await access.GateAsync(id, cancellationToken) is not { Open: true } || await phi.HeaderAsync(id, AuditParts.NoteDraft, cancellationToken) is null)
            {
                return DesktopPatientsApi.NotOpen(onPrem);
            }

            if (await phi.ReadDraftAsync(draftId, id, cancellationToken, tracking: false) is null)
            {
                return Refused(StatusCodes.Status404NotFound, NoteResult.Missing.Errors);
            }

            if (await phi.SignedDraftAsync(draftId, id, cancellationToken) is not null)
            {
                return Refused(StatusCodes.Status409Conflict, AlreadySigned);
            }

            var atTheClinic = ClinicNetwork.AtTheClinic(context.Request, authority);
            await reviews.DraftDiscardProblemsAsync(draftId, cancellationToken);
            await reviews.HasOpenDictationAsync(draftId, cancellationToken);
            await reviews.DraftWaitsForTheClinicAsync(draftId, atTheClinic, cancellationToken);
            var result = await reviews.DiscardDraftAsync(id, draftId, request.Version, atTheClinic, cancellationToken);
            return result.Status == StatusCodes.Status200OK ? Results.Ok(new NoteChanged("Draft discarded.", false)) : Answer(result.Status, result.Errors, "draft");
        }, cancellationToken);

    static Task<IResult> AddAddendumAsync(
        Guid id, Guid noteId, AddendumRequest request, EhrDbContext db, PhiReader phi, ChartAccess access, ClinicalNotes notes, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        OnNoteAsync(id, noteId, ClinicalNotes.AddendumOffPanel, db, phi, access, onPrem, async note =>
        {
            var result = await notes.AddAddendumAsync(id, noteId, request.Text, request.Sensitive, cancellationToken);
            return result.Status == StatusCodes.Status200OK
                ? Results.Ok(new NoteChanged("Addendum signed.", request.Sensitive && !note.Sensitive))
                : Answer(result.Status, result.Errors, "text");
        }, cancellationToken);

    static Task<IResult> ChangeSensitivityAsync(
        Guid id, Guid noteId, SensitivityRequest request, EhrDbContext db, PhiReader phi, ChartAccess access, ClinicalNotes notes, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        OnNoteAsync(id, noteId, ClinicalNotes.SensitivityOffPanel, db, phi, access, onPrem, async note =>
        {
            // What it is first, as the page loads it (recording what that records), then what the form offered.
            if (await notes.SensitivityTargetAsync(note, request.Addendum, request.Summary, cancellationToken) is not { } target)
            {
                return Refused(StatusCodes.Status404NotFound, NoteUnavailable);
            }

            if (request.Mark is not { } mark)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["mark"] = ["Say whether to mark or unmark it."] });
            }

            var result = await notes.ChangeSensitivityAsync(target, mark, request.Reason, cancellationToken);
            return result.Status == StatusCodes.Status200OK
                ? Results.Ok(new NoteChanged(mark ? "Marked sensitive." : "Unmarked as sensitive.", mark && (request.Addendum ?? request.Summary) is not null))
                : Answer(result.Status, result.Errors, "reason");
        }, cancellationToken);

    static Task<IResult> ReleaseSummaryAsync(
        Guid id, Guid noteId, SummaryRequest request, EhrDbContext db, PhiReader phi, ChartAccess access, VisitSummaries summaries,
        IOptions<SiteAddresses> addresses, OnPremStatus onPrem, CancellationToken cancellationToken) =>
        OnNoteAsync(id, noteId, VisitSummaries.ReleaseOffPanel, db, phi, access, onPrem, async note =>
        {
            var sourcesSensitive = await phi.NoteSourcesSensitiveAsync(note, cancellationToken);
            var result = await summaries.ReleaseAndNotifyAsync(
                note, request.TalkedAbout, request.Found, request.NextSteps, request.Sensitive, PortalSummaries(addresses), cancellationToken);
            if (result.Status == StatusCodes.Status200OK)
            {
                return Results.Ok(new NoteChanged("Released.", request.Sensitive && !sourcesSensitive));
            }

            if (result.Status != StatusCodes.Status422UnprocessableEntity)
            {
                return Refused(result.Status, result.Errors);
            }

            // Each error under the part it is about, as the page marks those parts; one about none of them under "summary".
            return Results.ValidationProblem(result.Errors
                .Select((error, at) => (Field: at < result.ErrorParts.Count && result.ErrorParts[at] is { } part ? SummaryFields[part] : "summary", error))
                .GroupBy(e => e.Field).ToDictionary(g => g.Key, g => g.Select(e => e.error).ToArray()));
        }, cancellationToken);

    static Task<IResult> WithdrawSummaryAsync(
        Guid id, Guid noteId, Guid summaryId, WithdrawSummaryRequest request, EhrDbContext db, PhiReader phi, ChartAccess access, VisitSummaries summaries,
        IOptions<SiteAddresses> addresses, OnPremStatus onPrem, CancellationToken cancellationToken) =>
        OnNoteAsync(id, noteId, VisitSummaries.WithdrawOffPanel, db, phi, access, onPrem, async note =>
        {
            if (await phi.NoteSummaryAsync(note, summaryId, cancellationToken) is not { } summary)
            {
                return Refused(StatusCodes.Status404NotFound, NoteUnavailable);
            }

            var result = await summaries.WithdrawAndNotifyAsync(id, summary, request.Reason, PortalSummaries(addresses), cancellationToken);
            return result.Status == StatusCodes.Status200OK ? Results.Ok(new NoteChanged("Withdrawn.", false)) : Answer(result.Status, result.Errors, "reason");
        }, cancellationToken);

    // A post about a signed note, as the note's pages load it first: the chart's gate, the patient's header with the
    // visit note's part, the panel (off it, the page's words and nothing more read), and the note, read without showing
    // it (a sensitive one's view isn't recorded: nothing of its text is shown). Then the change, in one transaction.
    static Task<IResult> OnNoteAsync(
        Guid id, Guid noteId, string offPanel, EhrDbContext db, PhiReader phi, ChartAccess access, OnPremStatus onPrem, Func<ClinicalNote, Task<IResult>> change,
        CancellationToken cancellationToken) =>
        InTransactionAsync(db, async () =>
        {
            var gate = await access.GateAsync(id, cancellationToken);
            if (!gate.Open || await phi.HeaderAsync(id, AuditParts.VisitNote, cancellationToken) is null)
            {
                return DesktopPatientsApi.NotOpen(onPrem);
            }

            if (!gate.OnPanel)
            {
                return Refused(StatusCodes.Status403Forbidden, [offPanel]);
            }

            return await phi.NoteAsync(noteId, id, cancellationToken, shown: false) is { } note
                ? await change(note)
                : Refused(StatusCodes.Status404NotFound, NoteUnavailable);
        }, cancellationToken);

    // One transaction for a write, as the patients API's (DesktopPatientsApi.InTransactionAsync). A write the database
    // refused because the draft changed or was signed at the same moment is the pages' 409, in their words
    // (NoteWriteExceptionFilter, which covers only the pages): the transaction is rolled back before it is answered.
    static async Task<IResult> InTransactionAsync(EhrDbContext db, Func<Task<IResult>> write, CancellationToken cancellationToken)
    {
        try
        {
            return await DesktopPatientsApi.InTransactionAsync(db, write, cancellationToken);
        }
        catch (Exception e) when (NoteWriteExceptionFilter.IsWriteConflict(e))
        {
            db.ChangeTracker.Clear();
            return Refused(StatusCodes.Status409Conflict, [NoteWriteExceptionFilter.Message]);
        }
    }

    static readonly string[] SummaryFields = ["talkedAbout", "found", "nextSteps"];

    // "To write a note, add this patient to My patients.", as the chart says it.
    const string WriteOffPanel = "To write a note, add this patient to My patients.";

    static readonly string[] NoteUnavailable = ["This note is unavailable."];

    static readonly string[] AlreadySigned = ["This note is signed."];

    // The configured portal's list of summaries, never built from this request (step 6c), as the Summary page links it.
    static string PortalSummaries(IOptions<SiteAddresses> addresses) => Links.Build(addresses.Value.PortalBaseUrl, "/portal/summaries");

    static IReadOnlyList<NoteSectionText> Sections(IReadOnlyList<NoteSection> sections) => [.. sections.Select(s => new NoteSectionText(s.Title, s.Text))];

    // A domain result that isn't done: what to fix (422) under the field it is about, as a 400 ValidationProblem; any
    // other refusal as a Refusal with its status and words.
    static IResult Answer(int status, IReadOnlyList<string> errors, string field) =>
        status == StatusCodes.Status422UnprocessableEntity
            ? Results.ValidationProblem(new Dictionary<string, string[]> { [field] = [.. errors] })
            : Refused(status, errors);

    static IResult Refused(int status, IReadOnlyList<string> errors) => Results.Json(new Refusal(string.Join(" ", errors)), statusCode: status);
}
