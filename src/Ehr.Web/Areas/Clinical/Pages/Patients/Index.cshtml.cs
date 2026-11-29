using Ehr.Data.Patients;
using Ehr.Domain.Patients;
using Ehr.Domain.Phi;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Ehr.Web.Areas.Clinical.Pages.Patients;

// The clinician's patients: their own panel first, and a search across the clinic by name, date of birth and MRN,
// combined, with the patients on their panel marked as theirs and the rest as restricted, since opening one of those
// asks for a reason first (Reason). Criteria that can't be searched as given say why instead. Results also come as the
// clinician types (OnGetResultsAsync, through htmx), the results alone and fewer of them; a plain submit still works
// without JavaScript. Every patient listed is a PHI read, recorded by the PHI reader; row-level security decides which
// patients exist for this clinician.
public class IndexModel(PhiReader phi, PatientAssignments assignments) : PageModel
{
    // The limits, as the shared criteria have them (PatientSearchCriteria): the desktop app's search lists as many.
    public const int Limit = PatientSearchCriteria.Limit;

    public const int LiveLimit = PatientSearchCriteria.LiveLimit;

    public const int PanelLimit = PatientSearchCriteria.PanelLimit;

    [BindProperty(SupportsGet = true)]
    public SearchQuery Search { get; set; } = SearchQuery.None;

    // Why the search can't run as given, to correct; empty when it ran or there was none.
    public IReadOnlyList<string> Problems { get; private set; } = [];

    // Whether a search ran: then Results holds what it found, otherwise PanelPatients the panel.
    public bool Searched { get; private set; }

    // The panel, when there is no search, and whether more patients are on it than are listed.
    public IReadOnlyList<Patient> PanelPatients { get; private set; } = [];

    public bool PanelMore { get; private set; }

    // The search results, when there is one, and whether more patients matched than are listed.
    public IReadOnlyList<Patient> Results { get; private set; } = [];

    public bool More { get; private set; }

    // Whether these are results as the clinician types, which list up to LiveLimit.
    public bool Live { get; private set; }

    // Who is on the panel, to mark in the results.
    public IReadOnlySet<Guid> Panel { get; private set; } = new HashSet<Guid>();

    // The latest date of birth a search takes (PatientSearchCriteria), for the form's date field.
    public static DateOnly LatestBirthDate => PatientSearchCriteria.LatestBirthDate;

    public Task OnGetAsync() => LoadAsync(Limit);

    // The results alone, for htmx to put under the form as the clinician types.
    public async Task<IActionResult> OnGetResultsAsync()
    {
        Live = true;
        await LoadAsync(LiveLimit);
        return Partial("_SearchResults", this);
    }

    async Task LoadAsync(int limit)
    {
        if (Search.IsEmpty)
        {
            // Fields emptied as the clinician types list nobody: the panel would be up to PanelLimit more reads at every
            // pause, and Clear brings it back. The form submitted with every field empty lists nobody either, and asks
            // for something to search by (UC 3): only the page with no criteria at all, where signing in, Clear and the
            // way back from a chart land, lists the panel.
            if (Live)
            {
                return;
            }

            if (Request.Query.ContainsKey("name") || Request.Query.ContainsKey("birthdate") || Request.Query.ContainsKey("mrn"))
            {
                Problems = [PatientSearchCriteria.NothingToSearch];
                return;
            }

            (PanelPatients, PanelMore) = await phi.PanelAsync(PanelLimit, HttpContext.RequestAborted);
            return;
        }

        // The criteria are checked as the desktop app's search checks them (PatientSearchCriteria), before anything is read.
        var (criteria, problems) = PatientSearchCriteria.Check(Search.Name, Search.Birthdate, Search.Mrn);
        Problems = [.. problems.Select(problem => problem.Message)];
        if (criteria is null)
        {
            return;
        }

        var found = await phi.SearchPatientsAsync(criteria.Name, criteria.BirthDate, criteria.Mrn, limit, HttpContext.RequestAborted);
        (Searched, Results, More) = (true, found.Patients, found.More);
        Panel = await assignments.PanelIdsAsync(HttpContext.RequestAborted);
    }
}
