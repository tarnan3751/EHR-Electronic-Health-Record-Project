using Ehr.Domain.Messaging;
using Ehr.Domain.Patients;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Ehr.Web.Areas.Clinical.Pages.Patients.Messages;

// What the clinician's message pages share (FR-18): who may open them and who may write, by ClinicianMessages' rule,
// which the desktop's messages API follows too. A thread is open to whoever the chart is open to, a clinician with the
// patient on their panel or under emergency access; only a panel clinician, one of the patient's care team, writes.
// Anyone else is sent to the chart, which asks for a reason, before anything is read.
public abstract class MessagePage(PatientAssignments assignments, BreakGlass breakGlass) : PageModel
{
    public bool OnPanel { get; private set; }

    // The chart's gate as these pages read it: emergency access is asked about only for a reader off the panel.
    protected ChartGate Gate { get; private set; } = new(false, null);

    protected async Task<IActionResult?> GateAsync(Guid patientId, bool writing)
    {
        Response.Headers.CacheControl = "no-store";
        OnPanel = await assignments.IsOnPanelAsync(patientId, HttpContext.RequestAborted);
        Gate = OnPanel || writing ? new ChartGate(OnPanel, null) : new ChartGate(false, await breakGlass.ActiveUntilAsync(patientId, HttpContext.RequestAborted));
        return ClinicianMessages.Opens(Gate, writing) ? null : RedirectToPage("/Patients/Chart", new { id = patientId });
    }
}
