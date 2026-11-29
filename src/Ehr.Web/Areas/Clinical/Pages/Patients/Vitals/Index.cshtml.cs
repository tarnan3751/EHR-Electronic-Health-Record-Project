using System.Globalization;
using Ehr.Data.Patients;
using Ehr.Domain.Patients;
using Ehr.Domain.Phi;
using Ehr.Domain.Results;
using Ehr.Web.Areas.Clinical.Pages.Patients.Messages;
using Ehr.Web.Forwarding;
using Microsoft.AspNetCore.Mvc;

namespace Ehr.Web.Areas.Clinical.Pages.Patients.Vitals;

// A patient's vital signs (the expansion plan's step 9): the flowsheet, the latest sets side by side, a blood pressure
// as one reading (step 9c); a trend for each sign with more than one value; and recording a new set. Open to whoever
// the chart is open to; only a clinician with the patient on their panel records (MessagePage's gate). The database
// names each sign, gives it its unit and reference range, and works out the body mass index
// (db/policies/75-results.sql). Off-site it is read from the cloud copy and the form's post is forwarded to the
// clinic's server.
[ShownIfNotSaved(
    "Values[8480-6]", "Values[8462-4]", "Values[8867-4]", "Values[8310-5]", "Values[9279-1]", "Values[59408-5]", "Values[29463-7]", "Values[8302-2]",
    nameof(TakenAt))]
public class IndexModel(PhiReader phi, PatientAssignments assignments, BreakGlass breakGlass, VitalSigns vitals, Ehr.Domain.Time.ClinicTime clinic) : MessagePage(assignments, breakGlass)
{
    // How many sets the flowsheet shows side by side, and how many with "Show earlier sets" (VitalsFlowsheet).
    public const int Columns = VitalsFlowsheet.Columns;
    public const int EarlierColumns = VitalsFlowsheet.EarlierColumns;

    // "Show earlier sets" (step 9b): any set a trend draws can be shown, and so corrected.
    [BindProperty(SupportsGet = true)]
    public bool Earlier { get; set; }

    // Whether there are sets beyond the ones shown.
    public bool MoreSets => Flowsheet.MoreSets;

    // The values typed, by LOINC code.
    [BindProperty]
    public Dictionary<string, string?> Values { get; set; } = [];

    // When they were taken, on the clinic's clock (step 10d), as a datetime-local field sends it.
    [BindProperty]
    public string? TakenAt { get; set; }

    [BindProperty(SupportsGet = true)]
    public bool Saved { get; set; }

    // "Show entries in error" (step 9b): the flowsheet lists them too, struck through.
    [BindProperty(SupportsGet = true)]
    public bool ShowErrors { get; set; }

    // After marking: how many were marked.
    [BindProperty(SupportsGet = true)]
    public int? Marked { get; set; }

    // What the flowsheet shows (VitalsFlowsheet), which the desktop's vital signs screen shows too.
    VitalsFlowsheet Flowsheet { get; set; } = null!;

    // How many of the patient's vital signs are marked entered in error.
    public int InError => Flowsheet.InError;

    // The entries in error at a time, for the flowsheet when they are shown.
    public IEnumerable<Observation> ErrorsAt(string code, DateTimeOffset time) => Flowsheet.ErrorsAt(code, time);

    public PatientVitals Vitals => Flowsheet.Vitals;

    public IReadOnlyDictionary<string, string> Errors { get; private set; } = new Dictionary<string, string>();

    // The latest times a set was taken, newest first, and each sign's value at each.
    public IReadOnlyList<DateTimeOffset> Times => Flowsheet.Times;

    public IReadOnlyList<Trend> Trends => Flowsheet.Trends;

    public Observation? At(string code, DateTimeOffset time) => Flowsheet.At(code, time);

    // The blood pressure that stands at a time, its two numbers from one reading (step 9c).
    public BloodPressure? PressureAt(DateTimeOffset time) => Flowsheet.PressureAt(time);

    // The blood pressures entered in error at a time, each its reading's values, systolic first.
    public IEnumerable<IReadOnlyList<Observation>> PressureErrorsAt(DateTimeOffset time) => Flowsheet.PressureErrorsAt(time);

    // A blood pressure's values in error as one value, "120/80"; a half marked alone before readings existed shows a
    // dash for the other, "120/—".
    public static string PressureShown(IReadOnlyList<Observation> values) => VitalsFlowsheet.PressureShown(values);

    public async Task<IActionResult> OnGetAsync(Guid patientId)
    {
        // The clinic's clock, which is what the field takes (step 10d).
        TakenAt ??= clinic.Now.ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture);
        return await LoadAsync(patientId, writing: false) ?? Page();
    }

    public async Task<IActionResult> OnPostAsync(Guid patientId)
    {
        if (await LoadAsync(patientId, writing: true) is { } refused)
        {
            return refused;
        }

        // The set's rules, words and recording are VitalSigns.RecordTypedAsync's, which the desktop's route calls too.
        var errors = await vitals.RecordTypedAsync(patientId, Vitals.Signs, Values, TakenAt, clinic, HttpContext.RequestAborted);
        if (errors.Count == 0)
        {
            return RedirectToPage(new { patientId, saved = true });
        }

        Errors = errors;
        Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
        return Page();
    }

    async Task<IActionResult?> LoadAsync(Guid patientId, bool writing)
    {
        if (await GateAsync(patientId, writing) is { } refused)
        {
            return refused;
        }

        if (await phi.VitalsAsync(patientId, HttpContext.RequestAborted) is not { } read)
        {
            return NotFound();
        }

        Flowsheet = new VitalsFlowsheet(read, Earlier, ShowErrors);
        return null;
    }
}
