using Ehr.Data;
using Ehr.Data.Accounts;
using Ehr.Data.Audit;
using Ehr.Data.Patients;
using Ehr.Domain.Accounts;
using Ehr.Domain.Audit;

namespace Ehr.Domain.Patients;

// Issues portal enrollment codes to patients, at the clinic. The code is returned once, for the clinician to hand
// over; only its keyed hash is kept (CodeHasher). The caller has just read the patient through the PHI reader, and the foreign key
// refuses an ID that is no patient. Issuing one is an audit event.
public sealed class PatientEnrollments(EhrDbContext db, AuditRecorder audit, CodeHasher hasher)
{
    // A code lets whoever holds it register the patient's portal account, so one is issued only for a patient on the
    // clinician's panel, never under emergency access alone: the rule and the words the web chart's handler and the
    // desktop's route both follow.
    public const string NotOnPanel = "To issue an enrollment code, add this patient to My patients.";

    public static bool MayIssue(ChartGate gate) => gate.OnPanel;

    public async Task<string> IssueAsync(Guid patientId, CancellationToken cancellationToken)
    {
        var code = EnrollmentCodes.Generate();
        // Through the database's function, which sets who issued it, when, and that it lasts fourteen days; the app
        // roles can't write the table themselves (db/policies/45-codes.sql).
        await CodeStore.IssueEnrollmentAsync(db, Guid.CreateVersion7(), patientId, hasher.Enrollment(code), cancellationToken);
        audit.Record(AuditActions.EnrollmentIssued, patientId: patientId);
        await db.SaveChangesAsync(cancellationToken);
        return EnrollmentCodes.Format(code);
    }
}
