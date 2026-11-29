using Ehr.Data.Patients;
using Ehr.Domain.Patients;
using Ehr.Domain.Phi;
using Ehr.Domain.Results;
using Ehr.Web.Areas.Clinical.Pages.Patients.Messages;
using Ehr.Web.Forwarding;
using Microsoft.AspNetCore.Mvc;

namespace Ehr.Web.Areas.Clinical.Pages.Patients.Vitals;

// Marking readings of one set of vital signs "entered in error" (the expansion plan's step 9b), with a reason. Nothing
// is deleted or edited: the readings stay in the record, marked, and are left out of the flowsheet, the trends, the
// chart and the offline copy; the correct values are recorded as a new set. A blood pressure is one reading, its two
// numbers marked together (step 9c). Only a clinician with the patient on their panel (MessagePage's gate, as for
// recording). Off-site the post is forwarded to the clinic's server.
[ShownIfNotSaved(nameof(Reason))]
public class ErrorModel(PhiReader phi, PatientAssignments assignments, BreakGlass breakGlass, VitalSigns vitals) : MessagePage(assignments, breakGlass)
{
    // The set: the time its readings were taken, UTC, to the second.
    [BindProperty(SupportsGet = true)]
    public string? At { get; set; }

    // The readings chosen, by observation ID.
    [BindProperty]
    public List<Guid> Chosen { get; set; } = [];

    [BindProperty]
    public string? Reason { get; set; }

    public PatientVitals Vitals { get; private set; } = null!;

    // The set's readings that stand, in the flowsheet's order: a blood pressure by its systolic value.
    public IReadOnlyList<Observation> Readings => Set.Readings;

    // The diastolic value of each blood pressure reading listed, by reading ID (step 9c).
    public IReadOnlyDictionary<Guid, Observation> Diastolic => Set.Diastolic;

    public DateTimeOffset Taken => Set.Taken;

    // The set (VitalSigns.SetAt), as the desktop's route reads it too.
    VitalSet Set { get; set; } = null!;

    public IReadOnlyDictionary<string, string> Errors { get; private set; } = new Dictionary<string, string>();

    public async Task<IActionResult> OnGetAsync(Guid patientId) => await LoadAsync(patientId) ?? Page();

    public async Task<IActionResult> OnPostAsync(Guid patientId)
    {
        if (await LoadAsync(patientId) is { } refused)
        {
            return refused;
        }

        // The marking's rules and words are VitalSigns.MarkChosenAsync's, which the desktop's route calls too.
        var (errors, marked) = await vitals.MarkChosenAsync(Set, Chosen, Reason, HttpContext.RequestAborted);
        if (errors.Count == 0)
        {
            return RedirectToPage("Index", new { patientId, marked });
        }

        Errors = errors;
        Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
        return Page();
    }

    async Task<IActionResult?> LoadAsync(Guid patientId)
    {
        // Reading the set to mark it is part of writing: emergency access doesn't open this page.
        if (await GateAsync(patientId, writing: true) is { } refused)
        {
            return refused;
        }

        if (VitalSigns.SetMoment(At) is not { } taken)
        {
            return NotFound();
        }

        if (await phi.VitalsAsync(patientId, HttpContext.RequestAborted) is not { } read)
        {
            return NotFound();
        }

        Vitals = read;
        Set = VitalSigns.SetAt(read.Signs, taken);
        return Readings.Count == 0 ? RedirectToPage("Index", new { patientId }) : null;
    }
}
