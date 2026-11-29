using Ehr.Data;
using Ehr.Data.Audit;
using Ehr.Data.Patients;
using Ehr.Domain.Audit;
using Microsoft.EntityFrameworkCore;

namespace Ehr.Domain.Patients;

// Emergency access. Every clinician may open every chart, but a chart off their panel asks for a reason first. The
// reason is recorded twice in one transaction: as a break_glass audit event, and as a BreakGlassAccess row that lets
// this clinician back into the chart for Duration without asking again, which the database puts in the administrators'
// inboxes to review (db/policies/72-emergency-access-review.sql, step 18). This is the app's gate, not the database's:
// row-level security lets clinicians read every patient, as the team decided, and the audit log is the control. A
// patient on the clinician's panel never needs it (PatientAssignments).
public sealed class BreakGlass(EhrDbContext db, UserContext user, AuditRecorder audit)
{
    public static readonly TimeSpan Duration = TimeSpan.FromHours(4);

    public const int MinimumReasonLength = 10;

    public const int MaximumReasonLength = 500;

    // The Reason page's words for a reason that can't be recorded, which the desktop's patients API answers too.
    public const string ReasonRequired = "Reason is required.";

    public const string ReasonLength = "Reason must be 10 to 500 characters.";

    // The reason's rules, with the Reason page's words: one is required, and it needs 10 to 500 characters once trimmed,
    // so spaces around a short reason don't make it long enough. Null when the reason may be recorded.
    public static string? ReasonProblem(string? reason) => reason?.Trim() switch
    {
        null or "" => ReasonRequired,
        { Length: < MinimumReasonLength or > MaximumReasonLength } => ReasonLength,
        _ => null,
    };

    // Until when the clinician's emergency access to the patient lasts, or null when they have none now.
    public async Task<DateTimeOffset?> ActiveUntilAsync(Guid patientId, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var until = await db.BreakGlassAccesses.AsNoTracking()
            .Where(a => a.PatientId == patientId && a.ClinicianId == user.UserId && a.ExpiresAt > now)
            .MaxAsync(a => (DateTimeOffset?)a.ExpiresAt, cancellationToken);
        return until;
    }

    // Grants the clinician the chart for Duration, and records why. The foreign key refuses an ID that is no patient. The
    // page checks the reason first, with messages; this check is for any other caller, so no grant is recorded without one.
    public async Task<DateTimeOffset> GrantAsync(Guid patientId, string reason, CancellationToken cancellationToken)
    {
        reason = reason.Trim();
        if (reason.Length is < MinimumReasonLength or > MaximumReasonLength)
        {
            throw new ArgumentException($"A reason needs {MinimumReasonLength} to {MaximumReasonLength} characters.", nameof(reason));
        }

        var now = DateTimeOffset.UtcNow;
        var access = new BreakGlassAccess
        {
            Id = Guid.CreateVersion7(),
            PatientId = patientId,
            ClinicianId = user.UserId!.Value,
            Reason = reason,
            GrantedAt = now,
            ExpiresAt = now + Duration,
        };
        db.BreakGlassAccesses.Add(access);
        audit.Record(AuditActions.BreakGlass, patientId, "break_glass_accesses", access.Id, reason);
        await db.SaveChangesAsync(cancellationToken);
        return access.ExpiresAt;
    }
}
