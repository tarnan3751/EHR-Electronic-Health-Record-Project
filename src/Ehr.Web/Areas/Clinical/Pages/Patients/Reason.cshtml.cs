using System.ComponentModel.DataAnnotations;
using Ehr.Domain.Patients;
using Ehr.Web.Forwarding;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Ehr.Web.Areas.Clinical.Pages.Patients;

// Where the chart sends a clinician whose patient this isn't: the stated reason emergency access requires (BreakGlass).
// Nothing about the patient is shown here; the search results the clinician came from already were a recorded read.
// That search travels along to the chart (SearchQuery), for the way back to it. Off-site with the clinic's server
// unreachable, the reason typed is shown again on the "Not saved" page (UC 2). The reason is kept trimmed, and its
// length is checked again once trimmed: model binding checks the value as posted, so spaces around a short reason would
// otherwise make it long enough. The reason's rules and words are BreakGlass's (ReasonProblem), which the desktop's
// patients API holds a reason to as well, and whether the chart is open already is ChartAccess's.
[ShownIfNotSaved(nameof(Reason))]
public class ReasonModel(BreakGlass breakGlass, ChartAccess access) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public SearchQuery Search { get; set; } = SearchQuery.None;

    [BindProperty]
    [Required(ErrorMessage = BreakGlass.ReasonRequired)]
    [MinLength(BreakGlass.MinimumReasonLength, ErrorMessage = BreakGlass.ReasonLength)]
    [StringLength(BreakGlass.MaximumReasonLength, ErrorMessage = BreakGlass.ReasonLength)]
    public string? Reason { get; set => field = value?.Trim(); }

    public async Task<IActionResult> OnGetAsync(Guid id) =>
        (await access.GateAsync(id, HttpContext.RequestAborted)).Open
            ? RedirectToPage("Chart", Search.ChartRouteValues(id))
            : Page();

    public async Task<IActionResult> OnPostAsync(Guid id)
    {
        if (ModelState.IsValid && BreakGlass.ReasonProblem(Reason) is { } problem)
        {
            ModelState.AddModelError(nameof(Reason), problem);
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        try
        {
            await breakGlass.GrantAsync(id, Reason!, HttpContext.RequestAborted);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation })
        {
            // No patient has this ID.
            return NotFound();
        }

        return RedirectToPage("Chart", Search.ChartRouteValues(id));
    }
}
