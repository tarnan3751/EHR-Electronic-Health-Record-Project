using System.ComponentModel.DataAnnotations;
using Ehr.Data.Accounts;
using Microsoft.AspNetCore.Identity;

namespace Ehr.Web.Accounts;

// What the staff admin page posts to create an account, and what the desktop app's administration sends for the same
// (Api/Desktop): both check it by these rules, so a new account is held to the same ones whichever client made it.
public class InviteForm
{
    // What an administrator is told when they chose no role: an account has at least one.
    public const string NoRole = "Select at least one role.";

    // What an administrator is told, beside the Email field, when an account already has that email.
    public const string EmailTaken = "Email is already in use.";

    // Whether an account wasn't created because its email (the account's user name too) is another account's.
    public static bool IsEmailTaken(IdentityResult result) =>
        result.Errors.Any(error => error.Code is nameof(IdentityErrorDescriber.DuplicateUserName) or nameof(IdentityErrorDescriber.DuplicateEmail));

    [Required(ErrorMessage = "Email is required.")]
    [EmailAddress(ErrorMessage = "Email must be in the format name@example.com.")]
    public string? Email { get; set; }

    [Required(ErrorMessage = "Display name is required.")]
    [StringLength(200, ErrorMessage = "Display name must be 200 characters or fewer.")]
    public string? DisplayName { get; set; }

    public bool Clinician { get; set; }

    public bool Admin { get; set; }

    // The StaffRoles chosen, in the order the page lists them; empty when none was (NoRole).
    public List<string> Roles()
    {
        var roles = new List<string>();
        if (Clinician)
        {
            roles.Add(StaffRoles.Clinician);
        }

        if (Admin)
        {
            roles.Add(StaffRoles.Admin);
        }

        return roles;
    }
}
