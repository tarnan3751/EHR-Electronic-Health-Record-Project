using Ehr.Data.Accounts;
using Ehr.Domain.Accounts;
using Microsoft.AspNetCore.Authorization;

namespace Ehr.Domain.Authorization;

// The authorization policies, attached to whole areas by convention in Program.cs (AGENTS.md): the first layer of
// authorization; row-level security in the database is the second. Each names its cookie scheme, so a patient's
// cookie can never satisfy a clinic policy or the other way round.
public static class EhrPolicies
{
    // Any active staff account: the Clinical area's root, which holds nothing that is PHI.
    public const string Staff = "Staff";

    // Patient data: finding patients, reading charts, and later notes and orders.
    public const string Clinician = "Clinician";

    // Staff accounts and the audit log.
    public const string Admin = "Admin";

    // The portal: a patient account, which always belongs to one patient.
    public const string Patient = "Patient";

    // The APIs the desktop app calls, with its session token: a clinician's or an administrator's account. The lock,
    // sign-out and quick text, which hold nothing that is PHI.
    public const string Desktop = "Desktop";

    // The desktop app's patient data, with its session token: a clinician's account only. The offline charts, the
    // drafts written on them and the recordings made there.
    public const string DesktopClinician = "DesktopClinician";

    // The desktop app's administration, with its session token: an administrator's account only. What the web's admin
    // pages offer: staff accounts, their desktop sign-ins, the audit log, emergency accesses to review and the
    // administrator's inbox.
    public const string DesktopAdmin = "DesktopAdmin";

    public static AuthorizationOptions AddEhrPolicies(this AuthorizationOptions options)
    {
        options.AddPolicy(Staff, policy => policy
            .AddAuthenticationSchemes(AccountSchemes.Staff)
            .RequireAuthenticatedUser());
        options.AddPolicy(Clinician, policy => policy
            .AddAuthenticationSchemes(AccountSchemes.Staff)
            .RequireAuthenticatedUser()
            .RequireRole(StaffRoles.Clinician));
        options.AddPolicy(Admin, policy => policy
            .AddAuthenticationSchemes(AccountSchemes.Staff)
            .RequireAuthenticatedUser()
            .RequireRole(StaffRoles.Admin));
        options.AddPolicy(Patient, policy => policy
            .AddAuthenticationSchemes(AccountSchemes.Patient)
            .RequireAuthenticatedUser()
            // A portal account: a patient's, or a proxy-only one with no record of its own (step 6b). What either
            // sees is decided page by page from PortalSubject, and by row-level security.
            .RequireAssertion(context => context.User.IsPortalAccount()));
        options.AddPolicy(Desktop, policy => policy
            .AddAuthenticationSchemes(AccountSchemes.Desktop)
            .RequireAuthenticatedUser()
            .RequireRole(StaffRoles.Clinician, StaffRoles.Admin));
        options.AddPolicy(DesktopClinician, policy => policy
            .AddAuthenticationSchemes(AccountSchemes.Desktop)
            .RequireAuthenticatedUser()
            .RequireRole(StaffRoles.Clinician));
        options.AddPolicy(DesktopAdmin, policy => policy
            .AddAuthenticationSchemes(AccountSchemes.Desktop)
            .RequireAuthenticatedUser()
            .RequireRole(StaffRoles.Admin));

        // Nothing is anonymous unless it says so: an endpoint with no policy of its own still needs a signed-in user.
        options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
        return options;
    }
}
