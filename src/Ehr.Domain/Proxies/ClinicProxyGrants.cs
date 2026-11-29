namespace Ehr.Domain.Proxies;

// The clinic recording and removing proxy access for a patient (FR-19): what the clinician's "People who can see this
// record" page (Ehr.Web's Areas/Clinical/Pages/Patients/Proxies) and the desktop's proxies route both do, so neither
// decides it alone. Who may, a clinician with the patient on their panel, the caller has checked first, as the page's
// gate (MessagePage) does; the database refuses anyone else (ProxyAccess). Called inside the request's transaction, with
// the patient's grants as the caller has just read them (PhiReader.ProxyGrantsAsync). A grant the clinic records never
// includes sensitive items: only the patient allows that.
public sealed class ClinicProxyGrants(ProxyAccess access, ProxyInvitations invitations)
{
    // Gives the address access, replacing a grant to the same address still in force, then sends it the invitation
    // (ProxyInvitations) with the portal's sign-in link. PortalLink turns a portal path into the link the email carries.
    // The fields' problems, by field (Email, Scope, Days), as ProxyAccess.Check names them, with the page's words when the
    // database refuses the address: empty when access was given.
    public async Task<Dictionary<string, string>> GiveAsync(
        Guid patientId, IReadOnlyList<ProxyGrantEntry> grants, string? email, string? scope, int days, Func<string, string> portalLink,
        CancellationToken cancellationToken)
    {
        var errors = ProxyAccess.Check(email, scope, days, staff: true);
        if (errors.Count > 0)
        {
            return errors;
        }

        var earlier = grants.Where(g => g.RevokedAt is null && string.Equals(g.Email, email!.Trim(), StringComparison.OrdinalIgnoreCase)).Select(g => g.Id);
        var (result, grant) = await access.GiveAsync(patientId, earlier, email!, scope!, includeSensitive: false, days, cancellationToken);
        if (result != GiveResult.Given)
        {
            errors["Email"] = "Check the address and try again.";
            return errors;
        }

        // The email's link lets someone with no portal account create one that sees only this record (step 6b).
        var code = await invitations.IssueAsync(grant, cancellationToken);
        await access.NotifyAsync(email!, portalLink("/portal/sign-in"), portalLink($"/portal/invitation?code={code}"), cancellationToken);
        return errors;
    }

    // Removes a grant of the patient's that is in force now. False when it is none of those, or the database refused.
    public async Task<bool> RevokeAsync(IReadOnlyList<ProxyGrantEntry> grants, Guid grantId, CancellationToken cancellationToken) =>
        grants.Any(g => g.Id == grantId && g.InForce) && await access.RevokeAsync(grantId, cancellationToken);
}
