using Ehr.Data.Patients;
using Ehr.Domain.Patients;
using Ehr.Domain.Phi;
using Ehr.Web.Forwarding;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Ehr.Web.Areas.Clinical.Pages.Patients.Lists;

// Adds or changes one entry of a patient's allergies, medications or diagnoses (the expansion plan's step 2; UC 4's
// chart). One page for the three lists, which differ only in their fields. The entry's name is picked from the
// reference codes as the clinician types (js/code-search.js fills the suggestions; without JavaScript the name is
// typed in full), and the form refuses a name that isn't one of them, so every new entry is coded. An entry recorded
// before there were codes keeps its name until it is changed. Nothing is deleted: an entry that no longer applies is
// given another status. The database keeps every change (ehr.chart_history) and records the write.
//
// An allergy the clinician's dictation proposed (the expansion plan's step 15) is added with this form too
// (allergies?proposal=<proposal>), from the dictation's review: the clinician's words are shown at the top, marked in the
// sentence they were said in, and nothing is filled in from them; the substance, picked from the codes, the reaction and
// the rest are the clinician's, and the allergy is active. "Save allergy" adds it and decides the proposal with it, in
// one transaction, and goes back to the review; the database holds the proposal to a coded allergy added now by this
// clinician. If the proposal was decided first, in another tab, nothing is saved, the allergy included, and the form
// says so. A sign-in drops the proposal's ID, as it drops any query: the clinician opens it from the review again.
//
// The order form's rule: only for a patient on the clinician's panel; anyone else, a clinician under emergency access
// included, is sent back to the chart before anything is read. Off-site, the cloud app forwards the post; when it
// can't, its "Not saved" page shows what was typed again (UC 2, ShownIfNotSaved).
[ShownIfNotSaved(nameof(Name), nameof(Reaction), nameof(Dosage))]
public class EntryModel(PhiReader phi, PatientAssignments assignments, ChartLists lists, ChartEntries entries) : PageModel
{
    // The three lists by their name in the address: the table, the kind of reference code, and what to call one entry
    // (ChartEntries, whose rules the form follows).
    public static readonly IReadOnlyDictionary<string, (string Table, string Kind, string One, string Label)> Lists = ChartEntries.Lists;

    // The search the clinician came from, from the address only: the form's own Name field is the entry's name, and
    // bound as a search criterion it would put the entry's name, a sensitive diagnosis's too, into the chart's address.
    [BindProperty(SupportsGet = true)]
    [FromQuery]
    public SearchQuery Search { get; set; } = SearchQuery.None;

    [BindProperty(SupportsGet = true)]
    public string List { get; set; } = "";

    [BindProperty(SupportsGet = true)]
    public Guid? EntryId { get; set; }

    // Set when the clinician came from the chart with sensitive items shown: the way back shows them again. From the
    // address only, never the form: "Sensitive" is the entry's own box.
    [BindProperty(SupportsGet = true, Name = "showSensitive")]
    [FromQuery]
    public bool ShowSensitive { get; set; }

    // For a new entry: its ID, chosen when the form is opened and posted with it, so posting the same form twice (a
    // double click) saves one entry, not two (ChartLists.SaveAsync). A post without one gets a new ID.
    [BindProperty]
    public Guid? NewEntryId { get; set; }

    [BindProperty]
    public string? Name { get; set; }

    [BindProperty]
    public string? Status { get; set; }

    // Allergies.
    [BindProperty]
    public string? Reaction { get; set; }

    [BindProperty]
    public string? Severity { get; set; }

    [BindProperty]
    public string? Criticality { get; set; }

    // Medications.
    [BindProperty]
    public string? Dosage { get; set; }

    [BindProperty]
    public string? Started { get; set; }

    [BindProperty]
    public string? Stopped { get; set; }

    // Diagnoses.
    [BindProperty]
    public string? Onset { get; set; }

    // Medications and diagnoses.
    [BindProperty]
    public bool Sensitive { get; set; }

    // Null only on the page that says a post wasn't saved because the patient left the clinician's panel (OffPanel),
    // which reads nothing about the patient.
    public ChartEntryForm Form { get; private set; } = null!;

    // Step 15: the allergy the clinician's dictation proposed, from the query string, and how its review shows it.
    [BindProperty(SupportsGet = true)]
    public Guid? Proposal { get; set; }

    public Notes.ProposedFromDictation? Proposed { get; private set; }

    // Set when the proposal was decided first, in another tab: nothing was saved.
    public bool ProposalDecided { get; private set; }

    // Where the proposal's review is, to go back to it.
    public string? ReviewLink => Proposed is { } proposed
        ? Url.Page("/Patients/Notes/Review", new { patientId = proposed.Row.PatientId, draftId = proposed.DraftId, reviewId = proposed.Row.ReviewId })
        : null;

    // A diagnosis whose code is in a sensitive range: its "Sensitive" box is shown checked and can't be cleared.
    public bool SensitiveByCode { get; private set; }

    // Set when the post came from a clinician who no longer has the patient on their panel.
    public bool OffPanel { get; private set; }

    // Set when the database refused the write: the "Not saved." notice above the form, which keeps what was entered.
    public bool Refused { get; private set; }

    public IReadOnlyDictionary<string, string> Errors { get; private set; } = new Dictionary<string, string>();

    // The fields in the order the form shows them.
    static readonly string[] FieldOrder = ChartEntries.FieldOrder;

    // The field that takes the focus: the first with an error; the name on a form with none. None when the database
    // refused the save, or a dictation's proposal was decided first: its notice takes the focus instead
    // (data-focus-on-load).
    public string? Focused => Refused || ProposalDecided ? null : FieldOrder.FirstOrDefault(Errors.ContainsKey) ?? (Errors.Count == 0 ? nameof(Name) : null);

    public (string Table, string Kind, string One, string Label) About => Lists[List];

    public bool IsNew => EntryId is null;

    // The statuses a form offers, with the words the chart uses for them.
    // An allergy a dictation proposed is added as one the patient has (step 15).
    public IReadOnlyList<(string Code, string Name)> Statuses => List == "allergies" && Proposal is not null
        ? [(AllergyClinicalStatus.Active, "Active")]
        : ChartListWords.Statuses(About.Table);

    // What was typed into the free-text fields, for the page that says the post wasn't saved.
    public IReadOnlyList<(string Field, string Value)> Typed =>
        [.. new (string Label, string? Text)[] { (About.Label, Name), ("Reaction", Reaction), ("Dosage", Dosage) }
            .Where(typed => !string.IsNullOrWhiteSpace(typed.Text)).Select(typed => (typed.Label, typed.Text!))];

    // The way back to the chart: with the search, and with sensitive items shown when they were.
    public Dictionary<string, string> ChartLink
    {
        get
        {
            var route = Search.RouteData();
            route["id"] = Form.Patient.Id.ToString();
            if (ShowSensitive)
            {
                route["sensitive"] = "true";
            }

            return route;
        }
    }

    public async Task<IActionResult> OnGetAsync(Guid id)
    {
        if (await LoadAsync(id) is { } refused)
        {
            return refused;
        }

        if (Form.Allergy is not null || Form.Medication is not null || Form.Condition is not null)
        {
            var filled = ChartEntries.Filled(Form);
            (Name, Status, Reaction, Severity, Criticality) = (filled.Name, filled.Status, filled.Reaction, filled.Severity, filled.Criticality);
            (Dosage, Started, Stopped, Onset, Sensitive) = (filled.Dosage, filled.Started, filled.Stopped, filled.Onset, filled.Sensitive);
            if (Form.Condition is { } condition)
            {
                SensitiveByCode = await lists.IsSensitiveDiagnosisAsync(condition.Code, HttpContext.RequestAborted);
            }
        }
        else
        {
            Status = Statuses[0].Code;
            NewEntryId = Guid.CreateVersion7();
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAsync(Guid id)
    {
        if (await LoadAsync(id) is { } refused)
        {
            return refused;
        }

        // A new entry keeps the ID its form was opened with, through any mistakes, so a repeated post updates it.
        if (IsNew && (NewEntryId is null || NewEntryId == Guid.Empty))
        {
            NewEntryId = Guid.CreateVersion7();
        }

        // The form's rules and words are ChartEntries', which the desktop's entry screen is held to too.
        var typed = new ChartEntryTyped(Name, Status, Reaction, Severity, Criticality, Dosage, Started, Stopped, Onset, Sensitive);
        var check = await entries.CheckAsync(List, Form, typed, Statuses, HttpContext.RequestAborted);
        if (List == "diagnoses")
        {
            SensitiveByCode = check.SensitiveByCode;
            Sensitive = check.Sensitive;
        }

        if (check.Errors.Count > 0)
        {
            Errors = check.Errors;
            Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
            return Page();
        }

        var code = check.Code;
        var entryId = EntryId ?? NewEntryId!.Value;
        if (Proposed is { } proposed)
        {
            var added = await lists.AddProposedAsync(new AllergyIntolerance
            {
                Id = entryId,
                PatientId = id,
                Code = code!.Code,
                CodeSystem = code.System,
                Display = code.Display,
                ClinicalStatus = AllergyClinicalStatus.Active,
                Category = code.Category,
                Criticality = Criticality,
                Reaction = ChartEntries.Blank(Reaction),
                Severity = Severity,
                RecordedAt = DateTimeOffset.UtcNow,
            }, proposed.Row.Id, HttpContext.RequestAborted);
            return added switch
            {
                ProposedAllergy.Saved => Redirect(Url.Page("/Patients/Notes/Review",
                    new { patientId = id, draftId = proposed.DraftId, reviewId = proposed.Row.ReviewId, decided = proposed.Row.Id })!),
                ProposedAllergy.Decided => ProposalNotDecided(),
                _ => NotSaved(),
            };
        }

        var saved = await entries.SaveAsync(List, id, entryId, IsNew, Form, typed, check, HttpContext.RequestAborted);
        if (saved != ChartSave.Saved)
        {
            return NotSaved();
        }

        // The chart confirms it ("Saved."), from the entry as the database now holds it.
        var chart = Search.ChartRouteValues(id);
        chart["saved"] = entryId;
        chart["savedList"] = List;
        if (ShowSensitive)
        {
            chart["sensitive"] = "true";
        }

        return RedirectToPage("/Patients/Chart", chart);
    }

    // Refused by the database (row-level security, or the entry isn't this patient's): the form again, with what was
    // entered, and a notice that says nothing was saved. An allergy a dictation proposed too (step 15): its proposal
    // stays waiting.
    PageResult NotSaved()
    {
        Refused = true;
        Response.StatusCode = StatusCodes.Status409Conflict;
        return Page();
    }

    // Nothing saved, the allergy included: the dictation's proposal was decided first, in another tab.
    PageResult ProposalNotDecided()
    {
        ProposalDecided = true;
        Response.StatusCode = StatusCodes.Status409Conflict;
        return Page();
    }

    // The gate, then the one recorded read. Null when the form may be shown. Never cached, opened or posted, as the
    // chart isn't: the form can show a sensitive entry, and it shouldn't stay on a shared computer's disk.
    async Task<IActionResult?> LoadAsync(Guid id)
    {
        Response.Headers.CacheControl = "no-store";
        if (!Lists.ContainsKey(List))
        {
            return NotFound();
        }

        if (!await assignments.IsOnPanelAsync(id, HttpContext.RequestAborted))
        {
            // A post from a form opened while the patient was on the panel: say it wasn't saved, and show what was
            // typed, without reading anything about the patient. Anything else goes back to the chart.
            if (HttpMethods.IsPost(Request.Method))
            {
                OffPanel = true;
                Response.StatusCode = StatusCodes.Status409Conflict;
                return Page();
            }

            return RedirectToPage("/Patients/Chart", Search.ChartRouteValues(id));
        }

        // An allergy a dictation proposed is a new allergy (step 15).
        if (Proposal is not null && (List != "allergies" || EntryId is not null))
        {
            return BadRequest();
        }

        if (await phi.ChartEntryAsync(id, About.Table, EntryId, HttpContext.RequestAborted, Proposal) is not { } form)
        {
            return NotFound();
        }

        Form = form;
        if (Proposal is not null)
        {
            if (form.Proposal is null || Notes.ProposedFromDictation.From(form.Proposal) is not { } proposed)
            {
                // Not an allergy proposed from this clinician's dictation of this patient: nothing to open.
                return HttpMethods.IsPost(Request.Method) ? NotFound() : RedirectToPage("/Patients/Chart", Search.ChartRouteValues(id));
            }

            Proposed = proposed;
            if (!proposed.Waiting)
            {
                // Decided already: a post says so; a link goes back to the review, which shows the decision.
                return HttpMethods.IsPost(Request.Method) ? ProposalNotDecided() : Redirect(ReviewLink!);
            }
        }

        // An entry that isn't this patient's, or doesn't exist: back to the chart, which lists what does.
        return EntryId is not null && form.Allergy is null && form.Medication is null && form.Condition is null
            ? RedirectToPage("/Patients/Chart", Search.ChartRouteValues(id))
            : null;
    }
}
