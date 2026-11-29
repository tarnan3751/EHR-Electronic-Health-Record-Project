namespace Ehr.Domain.Patients;

// Whether the signed-in clinician may open a patient's chart, and putting the patient on their panel or taking them off
// it from the chart: the rules the web chart (Ehr.Web's Areas/Clinical/Pages/Patients/Chart), the Reason page, the FHIR
// API and the desktop's patients API all follow, so none of them decides it alone. A chart opens to a clinician whose
// panel the patient is on (PatientAssignments), or who has emergency access to it in force (BreakGlass). Row-level
// security lets every clinician read every patient, so this is the app's gate, not the database's; the audit log is the
// control, as BreakGlass says.
public sealed class ChartAccess(PatientAssignments assignments, BreakGlass breakGlass)
{
    // The panel first; emergency access is asked about only for a patient off it, as the chart always has.
    public Task<ChartGate> GateAsync(Guid patientId, CancellationToken cancellationToken) => GateAsync(patientId, true, cancellationToken);

    // withEmergencyAccess false: only the panel opens the chart, and emergency access isn't asked about, for a caller
    // that can't honour what such a chart requires (the desktop's chart, unless it says it will show it and not keep it).
    public async Task<ChartGate> GateAsync(Guid patientId, bool withEmergencyAccess, CancellationToken cancellationToken) =>
        await assignments.IsOnPanelAsync(patientId, cancellationToken)
            ? ChartGate.Panel
            : new ChartGate(false, withEmergencyAccess ? await breakGlass.ActiveUntilAsync(patientId, cancellationToken) : null);

    // "Add to my patients": only from a chart open to the clinician, so a patient off the panel needs emergency access in
    // force first, as the chart's button does. Null when the chart isn't open to them, and nothing changes. An emergency
    // access in force is left as it is, recorded and ending when it ends; the chart is a panel chart from now on.
    public async Task<ChartGate?> AssignAsync(Guid patientId, CancellationToken cancellationToken)
    {
        if (!(await GateAsync(patientId, cancellationToken)).Open)
        {
            return null;
        }

        await assignments.AssignAsync(patientId, cancellationToken);
        return ChartGate.Panel;
    }

    // "Remove from my patients": the same rule. The answer is the chart's gate afterwards: closed, unless an emergency
    // access is still in force, which then opens the chart again until it ends.
    public async Task<ChartGate?> UnassignAsync(Guid patientId, CancellationToken cancellationToken)
    {
        if (!(await GateAsync(patientId, cancellationToken)).Open)
        {
            return null;
        }

        await assignments.EndAsync(patientId, cancellationToken);
        return new ChartGate(false, await breakGlass.ActiveUntilAsync(patientId, cancellationToken));
    }
}

// The chart's gate for one clinician and patient: on their panel, or until when their emergency access lasts (null when
// they have none in force, and always null for a patient on the panel, whose chart doesn't need it).
public sealed record ChartGate(bool OnPanel, DateTimeOffset? EmergencyUntil)
{
    public static readonly ChartGate Panel = new(true, null);

    public bool Open => OnPanel || EmergencyUntil is not null;
}
