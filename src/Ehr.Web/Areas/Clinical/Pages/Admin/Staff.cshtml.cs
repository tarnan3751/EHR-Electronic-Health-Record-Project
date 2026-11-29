using System.Security.Claims;
using Ehr.Data.Accounts;
using Ehr.Domain.Accounts;
using Ehr.Web.Accounts;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;

namespace Ehr.Web.Areas.Clinical.Pages.Admin;

// Staff accounts, for admins: who there is, creating one, and looking after one. A new account gets a one-time setup
// link, shown once, which the admin passes on; the person chooses their password with it and enrolls an authenticator
// at their first sign-in. The same link serves a forgotten password; a lost phone or device gets the authenticator
// reset, which removes the account's passkeys too (step 19); and a person who leaves has the account disabled. An admin does none of these to their own account. An account's desktop sign-ins, their own included, are revoked from their own page (DesktopSignIns). Nothing here is PHI.
public class StaffModel(StaffAccounts accounts, IOptions<SiteAddresses> links) : PageModel
{
    public IReadOnlyList<StaffUser> Staff { get; private set; } = [];

    [BindProperty]
    public InviteForm Input { get; set; } = new();

    public string? SetupLink { get; private set; }

    [TempData]
    public string? Message { get; set; }

    public Guid CurrentUserId => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public async Task OnGetAsync() => Staff = await accounts.ListAsync(HttpContext.RequestAborted);

    public Task<IActionResult> OnPostReissueAsync(Guid id) => ActOnAsync(id, async member =>
    {
        var reissued = await accounts.ReissueAsync(member, HttpContext.RequestAborted);
        if (!reissued.Result.Succeeded)
        {
            return reissued.Result.Errors.First().Description;
        }

        // The account's old password, if it had one, has stopped working; the link is the only way back in.
        SetupLink = Links.StaffSetup(links.Value, member.Id, reissued.Token!);
        return null;
    });

    public Task<IActionResult> OnPostResetAuthenticatorAsync(Guid id) => ActOnAsync(id, async member =>
    {
        Message = ResetMessage(member, await accounts.ResetAuthenticatorAsync(member, HttpContext.RequestAborted));
        return null;
    });

    public Task<IActionResult> OnPostDisableAsync(Guid id) => ActOnAsync(id, async member =>
    {
        await accounts.DisableAsync(member, HttpContext.RequestAborted);
        // Disabling ends the account's desktop sign-ins, a clinician's or an administrator's, but deletes nothing on
        // their computers: revoking them does, before or after (DesktopSignIns, the expansion plan's step 20).
        Message = DisabledMessage(member);
        return null;
    });

    public Task<IActionResult> OnPostEnableAsync(Guid id) => ActOnAsync(id, async member =>
    {
        await accounts.EnableAsync(member, HttpContext.RequestAborted);
        Message = EnabledMessage(member);
        return null;
    });

    // An action on another account. The action returns a problem to show, or null when it's done; a setup link to show
    // stays on this page, since it's shown once, and anything else redirects, so a refresh repeats nothing.
    async Task<IActionResult> ActOnAsync(Guid id, Func<StaffUser, Task<string?>> action)
    {
        ModelState.Clear();
        var member = await accounts.FindOtherAsync(id, CurrentUserId);
        if (member is null)
        {
            ModelState.AddModelError("", StaffAccounts.NotYoursToChange);
        }
        else if (await action(member) is { } problem)
        {
            ModelState.AddModelError("", problem);
        }
        else if (SetupLink is null)
        {
            return RedirectToPage();
        }

        Staff = await accounts.ListAsync(HttpContext.RequestAborted);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var roles = Input.Roles();
        if (roles.Count == 0)
        {
            ModelState.AddModelError("", InviteForm.NoRole);
        }

        if (ModelState.IsValid)
        {
            var invitation = await accounts.InviteAsync(Input.Email!, Input.DisplayName!, roles, HttpContext.RequestAborted);
            if (invitation.Result.Succeeded)
            {
                SetupLink = Links.StaffSetup(links.Value, invitation.User!.Id, invitation.Token!);
                ModelState.Clear();
                Input = new InviteForm();
            }
            else if (InviteForm.IsEmailTaken(invitation.Result))
            {
                ModelState.AddModelError($"{nameof(Input)}.{nameof(InviteForm.Email)}", InviteForm.EmailTaken);
            }
            else
            {
                foreach (var error in invitation.Result.Errors)
                {
                    ModelState.AddModelError("", error.Description);
                }
            }
        }

        Staff = await accounts.ListAsync(HttpContext.RequestAborted);
        return Page();
    }

    // What the page says once an action is done, which the desktop app's administration says too (Api/Desktop).
    public static string ResetMessage(StaffUser member, int passkeys) =>
        $"Authenticator reset for {member.DisplayName}."
        + (passkeys switch { 0 => "", 1 => " Their passkey was removed.", _ => $" Their {passkeys} passkeys were removed." });

    public static string DisabledMessage(StaffUser member) => $"{member.DisplayName} is disabled. Revoke their desktop sign-ins now.";

    public static string EnabledMessage(StaffUser member) => $"{member.DisplayName} can sign in again.";

    // An account's status in the table, and in the desktop app's list of accounts.
    public static string StatusOf(StaffUser member) =>
        StaffAccounts.IsDisabled(member) ? "Disabled"
        : member.LockoutEnd is { } until && until > DateTimeOffset.UtcNow ? $"Locked until {until:u}"
        : member.PasswordHash is null ? "Invited, not set up"
        : member.TwoFactorEnabled ? "Active"
        : "Authenticator not set up";
}
