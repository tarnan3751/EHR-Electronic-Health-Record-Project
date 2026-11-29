using Ehr.Data.Audit;
using Ehr.Domain.Notes;
using Ehr.Domain.Patients;
using Ehr.Domain.Phi;
using Ehr.Web.Forwarding;
using Microsoft.AspNetCore.Mvc;

namespace Ehr.Web.Areas.Clinical.Pages.Patients.Notes;

// Discarding a draft, from the editor's "Discard draft…": the draft as last saved, and one button that discards it for
// good. Only its author, with the patient on their panel, as for every draft page (PhiReader.ReadDraftAsync and the
// drafts' row-level security); a signed draft goes to its note. A dictation still open on the draft is closed with it,
// and the page says so; an order or allergy a dictation proposed that still waits holds the discard up
// (NoteReviews.DiscardDraftAsync). Off-site the post is forwarded to the clinic's server. The form carries the draft's
// version as the page showed it: saved again since then, nothing is discarded and the page shows the draft as it is now.
// A recorded visit's review whose transcript is kept is finished at the clinic only, so off-site such a draft isn't
// discarded either, and the page says so with no button (NoteReviews.FinishAtTheClinic).
public class DiscardModel(PhiReader phi, PatientAssignments assignments, BreakGlass breakGlass, NoteReviews reviews,
    NoteWriteAuthority authority)
    : PatientNotePage(phi, assignments, breakGlass)
{
    // A dictation into the draft is being recorded or waits for its review: discarding the draft discards it too.
    public bool OpenDictation { get; private set; }

    // A recorded visit's review is open on the draft with its transcript kept, and this request isn't at the clinic.
    public bool DiscardAtTheClinic { get; private set; }

    // The draft as it was last saved, shown beside the button, and its version, which the form sends back.
    public IReadOnlyList<NoteSection> Saved { get; private set; } = [];

    public long ShownVersion { get; private set; }

    // The version the page showed, as the form posts it.
    [BindProperty] public long Version { get; set; }

    public IReadOnlyList<string> Errors { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(Guid patientId, Guid draftId)
    {
        if (await LoadAsync(patientId, draftId) is { } refused)
        {
            return refused;
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAsync(Guid patientId, Guid draftId)
    {
        if (await LoadAsync(patientId, draftId) is { } refused)
        {
            return refused;
        }

        var result = await reviews.DiscardDraftAsync(patientId, draftId, Version,
            ClinicNetwork.AtTheClinic(Request, authority), HttpContext.RequestAborted);
        if (result.Status == StatusCodes.Status200OK)
        {
            return RedirectToPage("/Patients/Chart", new { id = patientId, discardedDraft = draftId });
        }

        // The draft as it is now, read again under the lock the discard took.
        if (await LoadAsync(patientId, draftId) is { } gone)
        {
            return gone;
        }

        Errors = result.Errors;
        Response.StatusCode = result.Status;
        return Page();
    }

    async Task<IActionResult?> LoadAsync(Guid patientId, Guid draftId)
    {
        if (await LoadPatientAsync(patientId, AuditParts.NoteDraft) is { } denied)
        {
            return denied;
        }

        var draft = await Phi.ReadDraftAsync(draftId, patientId, HttpContext.RequestAborted, tracking: false);
        if (draft is null)
        {
            return NotFound();
        }

        if (await Phi.SignedDraftAsync(draftId, patientId, HttpContext.RequestAborted) is { } signed)
        {
            return RedirectToPage("View", new { patientId, noteId = signed.Id });
        }

        Saved = NoteSections.AsSaved(draft);
        ShownVersion = draft.Version;
        // What stands in the way is said before the button is pressed, too.
        Errors = await reviews.DraftDiscardProblemsAsync(draftId, HttpContext.RequestAborted);
        OpenDictation = await reviews.HasOpenDictationAsync(draftId, HttpContext.RequestAborted);
        DiscardAtTheClinic = await reviews.DraftWaitsForTheClinicAsync(draftId, ClinicNetwork.AtTheClinic(Request, authority), HttpContext.RequestAborted);
        return null;
    }
}
