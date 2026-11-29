using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.Json;
using Ehr.Data;
using Ehr.Data.Accounts;
using Ehr.Data.Audit;
using Ehr.Data.Inbox;
using Ehr.Domain.Accounts;
using Ehr.Domain.Audit;
using Ehr.Domain.Authorization;
using Ehr.Domain.Phi;
using Ehr.Domain.Time;
using Ehr.Web.Accounts;
using Ehr.Web.Areas.Clinical.Pages.Admin;
using Ehr.Web.Forwarding;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using InboxModel = Ehr.Web.Areas.Clinical.Pages.Inbox.IndexModel;

namespace Ehr.Web.Api.Desktop;

// The desktop app's administration: what the web's admin pages offer an administrator (Areas/Clinical/Pages/Admin, and
// the Inbox as an administrator has it), for the desktop app to draw as its own screens. The whole group takes the
// DesktopAdmin policy, an administrator's desktop token and nothing else: a clinician's token gets a 403, and a staff
// cookie, an administrator's included, is never read here (a 401), so no page's form token is needed. A build older
// than the minimum gets a 426 (DesktopVersionFilter). The JSON is in DesktopAdminContract.cs.
//
// Each route calls the domain service its page calls, with the page's rules and words, and records what the page
// records, as the same administrator: the audit log reads the same whichever client did it. Reads are GETs, which the
// cloud app answers from its replica; writes are POSTs, which it forwards to the on-prem app, the one that can save
// (Forwarding/). While it can't reach it, a write is refused with a 503 and a Refusal ("Not saved. The clinic's server
// can't be reached."), and the reads of the two pages that hide their form then say why (NotNow), as those pages do.
//
//   GET  /staff                                  the staff page's list
//   POST /staff                                  a new account; answers its setup link, once
//   POST /staff/{id}/disable, /enable            disable or enable another account
//   POST /staff/{id}/setup-link                  a new setup link for another account (a forgotten password)
//   POST /staff/{id}/reset-authenticator         a new authenticator enrollment for another account, its passkeys removed
//   GET  /staff/{id}/desktop-sign-ins            how many desktop sign-ins haven't ended, and what revoking loses
//   POST /staff/{id}/desktop-sign-ins/revoke     revoke them all, the remote wipe (an administrator's own too)
//   GET  /audit                                  the audit log, with the audit page's filters and paging
//   GET  /emergency-access/{id}                  an emergency access to review
//   POST /emergency-access/{id}/review           its review: an outcome and a note
//   GET  /inbox                                  the administrator's items in the inbox (done=true for what was done)
public static class DesktopAdminApi
{
    // Under the desktop group (DesktopApi), whose Desktop policy an administrator's token meets too.
    public const string Path = "/api/desktop/admin";

    public static void MapDesktopAdmin(this RouteGroupBuilder desktop)
    {
        var admin = desktop.MapGroup("/admin").RequireAuthorization(EhrPolicies.DesktopAdmin)
            .RequireDesktopVersion().AddEndpointFilter(AsTheAdministratorAsync);
        admin.MapGet("/staff", StaffAsync);
        admin.MapPost("/staff", CreateAsync);
        admin.MapPost("/staff/{id:guid}/disable", DisableAsync);
        admin.MapPost("/staff/{id:guid}/enable", EnableAsync);
        admin.MapPost("/staff/{id:guid}/setup-link", ReissueAsync);
        admin.MapPost("/staff/{id:guid}/reset-authenticator", ResetAuthenticatorAsync);
        admin.MapGet("/staff/{id:guid}/desktop-sign-ins", DesktopSignInsAsync);
        admin.MapPost("/staff/{id:guid}/desktop-sign-ins/revoke", RevokeAsync);
        admin.MapGet("/audit", AuditAsync);
        admin.MapGet("/emergency-access/{id:guid}", EmergencyAccessAsync);
        admin.MapPost("/emergency-access/{id:guid}/review", ReviewAsync);
        admin.MapGet("/inbox", InboxAsync);
    }

    // The desktop token is authenticated by the policy, after UserContextMiddleware, so the administrator reaches the
    // database here: their ID in the request's UserContext, then one transaction for the handler, committed when it
    // returns, as a page's is (DatabaseTransactionFilter), so row-level security and the audit see them. Nothing
    // answered here is cached.
    static async ValueTask<object?> AsTheAdministratorAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        http.Response.Headers.CacheControl = "no-store";
        if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var administrator))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        http.RequestServices.GetRequiredService<UserContext>().UserId = administrator;
        var db = http.RequestServices.GetRequiredService<EhrDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(http.RequestAborted);
        var result = await next(context);
        // Not cancellable: once the handler has finished, its work is kept even if the app has gone.
        await transaction.CommitAsync(CancellationToken.None);
        return result;
    }

    static Guid Administrator(UserContext user) => user.UserId!.Value;

    static async Task<IResult> StaffAsync(StaffAccounts accounts, UserContext user, CancellationToken cancellationToken)
    {
        var staff = await accounts.ListAsync(cancellationToken);
        return Results.Ok(staff.Select(member => new StaffMember(
            member.Id, member.DisplayName, member.Email ?? "", member.Roles, StaffModel.StatusOf(member), StaffAccounts.IsDisabled(member),
            !StaffAccounts.IsDisabled(member) && member.LockoutEnd is { } until && until > DateTimeOffset.UtcNow ? until : null,
            member.PasswordHash is not null, member.TwoFactorEnabled, member.Id == Administrator(user))).ToList());
    }

    // The staff page's form, held to its rules (InviteForm): the same words, by field.
    static async Task<IResult> CreateAsync(NewStaffMember request, StaffAccounts accounts, IOptions<SiteAddresses> links, CancellationToken cancellationToken)
    {
        var form = new InviteForm { Email = request.Email, DisplayName = request.DisplayName, Clinician = request.Clinician, Admin = request.Admin };
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(form, new ValidationContext(form), results, validateAllProperties: true);
        var problems = results
            .GroupBy(result => JsonNamingPolicy.CamelCase.ConvertName(result.MemberNames.Single()))
            .ToDictionary(field => field.Key, field => field.Select(result => result.ErrorMessage!).ToArray());
        var roles = form.Roles();
        if (roles.Count == 0)
        {
            problems["roles"] = [InviteForm.NoRole];
        }

        if (problems.Count > 0)
        {
            return Results.ValidationProblem(problems);
        }

        var invitation = await accounts.InviteAsync(form.Email!, form.DisplayName!, roles, cancellationToken);
        if (!invitation.Result.Succeeded)
        {
            // An email already taken is the Email field's mistake, said beside it; any other reason Identity gives is
            // shown above the form.
            return InviteForm.IsEmailTaken(invitation.Result)
                ? Results.ValidationProblem(new Dictionary<string, string[]> { ["email"] = [InviteForm.EmailTaken] })
                : Results.Json(new Refusal(string.Join(" ", invitation.Result.Errors.Select(e => e.Description))), statusCode: StatusCodes.Status409Conflict);
        }

        return Results.Ok(new SetupLink(invitation.User!.Id, Links.StaffSetup(links.Value, invitation.User.Id, invitation.Token!)));
    }

    static Task<IResult> DisableAsync(Guid id, StaffAccounts accounts, UserContext user, CancellationToken cancellationToken) =>
        ActOnAsync(id, accounts, user, async member =>
        {
            await accounts.DisableAsync(member, cancellationToken);
            return Results.Ok(new AdminDone(StaffModel.DisabledMessage(member)));
        });

    static Task<IResult> EnableAsync(Guid id, StaffAccounts accounts, UserContext user, CancellationToken cancellationToken) =>
        ActOnAsync(id, accounts, user, async member =>
        {
            await accounts.EnableAsync(member, cancellationToken);
            return Results.Ok(new AdminDone(StaffModel.EnabledMessage(member)));
        });

    // The account's old password, if it had one, stops working; the link is the only way back in.
    static Task<IResult> ReissueAsync(Guid id, StaffAccounts accounts, UserContext user, IOptions<SiteAddresses> links, CancellationToken cancellationToken) =>
        ActOnAsync(id, accounts, user, async member =>
        {
            var reissued = await accounts.ReissueAsync(member, cancellationToken);
            return reissued.Result.Succeeded
                ? Results.Ok(new SetupLink(member.Id, Links.StaffSetup(links.Value, member.Id, reissued.Token!)))
                : Results.Json(new Refusal(reissued.Result.Errors.First().Description), statusCode: StatusCodes.Status409Conflict);
        });

    static Task<IResult> ResetAuthenticatorAsync(Guid id, StaffAccounts accounts, UserContext user, CancellationToken cancellationToken) =>
        ActOnAsync(id, accounts, user, async member =>
            Results.Ok(new AdminDone(StaffModel.ResetMessage(member, await accounts.ResetAuthenticatorAsync(member, cancellationToken)))));

    // An action on another account, never the administrator's own (StaffAccounts.FindOtherAsync): refused with the
    // staff page's words, and nothing recorded, for their own account and for an ID with no account alike.
    static async Task<IResult> ActOnAsync(Guid id, StaffAccounts accounts, UserContext user, Func<StaffUser, Task<IResult>> action) =>
        await accounts.FindOtherAsync(id, Administrator(user)) is { } member
            ? await action(member)
            : Results.Json(new Refusal(StaffAccounts.NotYoursToChange), statusCode: StatusCodes.Status403Forbidden);

    // The desktop sign-ins page's words (Admin/DesktopSignIns.cshtml), which DesktopAdminApiTests holds to the page.
    const string WhatIsLost = "Each computer deletes its SwiftChart data the next time it connects. Unsent drafts and recordings are lost.";

    const string RevokeNow = "Revoke now: a computer that signs out first keeps its data.";

    const string RevokingNeedsTheClinic = "Revoking needs the clinic's server.";

    // Any account's, the administrator's own included, as its page.
    static async Task<IResult> DesktopSignInsAsync(
        Guid id, StaffAccounts accounts, DesktopSessions sessions, OnPremStatus onPrem, CancellationToken cancellationToken)
    {
        if (await accounts.FindAsync(id) is not { } member)
        {
            return Results.NotFound();
        }

        return Results.Ok(new DesktopSignInsSummary(member.Id, member.DisplayName, await sessions.UnendedCountAsync(id, cancellationToken),
            WhatIsLost, RevokeNow, onPrem.IsReachable ? null : RevokingNeedsTheClinic));
    }

    static async Task<IResult> RevokeAsync(Guid id, StaffAccounts accounts, DesktopSessions sessions, UserContext user, CancellationToken cancellationToken)
    {
        if (await accounts.FindAsync(id) is not { } member)
        {
            return Results.NotFound();
        }

        var revoked = await sessions.RevokeAllAsync(id, Administrator(user), cancellationToken);
        return Results.Ok(new DesktopSignInsRevoked(revoked, DesktopSignInsModel.RevokedMessage(member, revoked)));
    }

    // The audit page's filters, by the same names, and its paging: before is the older page's start (OlderBefore).
    // Patients by ID, never a value of patient data (AuditLog).
    static async Task<IResult> AuditAsync(
        string? action, string? part, Guid? actor, Guid? patient, DateOnly? from, DateOnly? to, bool? flagged, string? review, DateTimeOffset? before,
        AuditLog log, StaffAccounts accounts, EmergencyAccessReviews reviews, CancellationToken cancellationToken)
    {
        var staff = await accounts.ListAsync(cancellationToken);
        var page = await log.ReadAsync(AuditFilter.Of(action, part, actor, patient, from, to, flagged ?? false, review, before), cancellationToken);
        var reviewed = await reviews.ReviewsOfAsync(page.Events, cancellationToken);
        return Results.Ok(new AuditLogPage(
            [.. page.Events.Select(e => new AuditRow(
                e.Id, e.OccurredAt, e.ActorId, page.ActorOf(e), e.Action, AuditModel.ActionName(e.Action), e.PatientId, e.TableName, e.RowId, e.Part,
                e.Reason, e.Sensitive, page.Fields.GetValueOrDefault(e.Id), e.Details, e.Source,
                e.Action == AuditActions.BreakGlass && e.RowId is { } access ? new AuditAccess(access, reviewed.GetValueOrDefault(access)?.Outcome) : null))],
            page.More,
            page.More ? page.Events[^1].OccurredAt : null,
            [.. AuditActions.All.Select(a => new AuditChoice(a, AuditModel.ActionName(a)))],
            AuditParts.All,
            [.. staff.Select(member => new AuditChoice(member.Id.ToString(), member.DisplayName))]));
    }

    const string ReviewingNeedsTheClinic = "Marking an access reviewed needs the clinic's server.";

    static async Task<IResult> EmergencyAccessAsync(
        Guid id, EmergencyAccessReviews reviews, UserContext user, OnPremStatus onPrem, CancellationToken cancellationToken) =>
        await reviews.ReadAsync(id, cancellationToken) is { } access ? Results.Ok(Describe(access, user, onPrem)) : Results.NotFound();

    // The review page's rules: the review's own (EmergencyAccessReviews.Check), then the database's, said in the page's
    // words. Nothing is saved when either refuses.
    static async Task<IResult> ReviewAsync(
        Guid id, ReviewRequest request, EmergencyAccessReviews reviews, UserContext user, OnPremStatus onPrem, CancellationToken cancellationToken)
    {
        if (await reviews.ReadAsync(id, cancellationToken) is null)
        {
            return Results.NotFound();
        }

        var note = request.Note?.Trim();
        var problems = EmergencyAccessReviews.Check(request.Outcome, note);
        if (problems.Count > 0)
        {
            return Results.ValidationProblem(problems.ToDictionary(p => JsonNamingPolicy.CamelCase.ConvertName(p.Key), p => new[] { p.Value }));
        }

        var outcome = await reviews.ReviewAsync(id, request.Outcome!, note!, cancellationToken);
        return outcome switch
        {
            ReviewOutcome.Reviewed => Results.Ok(Describe((await reviews.ReadAsync(id, cancellationToken))!, user, onPrem)),
            ReviewOutcome.NotFound => Results.NotFound(),
            ReviewOutcome.OwnAccess => Results.Json(new Refusal(EmergencyAccessReviews.Problem(outcome)), statusCode: StatusCodes.Status403Forbidden),
            ReviewOutcome.AlreadyReviewed or ReviewOutcome.NotEnded =>
                Results.Json(new Refusal(EmergencyAccessReviews.Problem(outcome)), statusCode: StatusCodes.Status409Conflict),
            ReviewOutcome.NoteLength => Results.ValidationProblem(new Dictionary<string, string[]> { ["note"] = [EmergencyAccessReviews.Problem(outcome)] }),
            _ => Results.ValidationProblem(new Dictionary<string, string[]> { ["outcome"] = [EmergencyAccessReviews.Problem(outcome)] }),
        };
    }

    static EmergencyAccessView Describe(EmergencyAccessForReview access, UserContext user, OnPremStatus onPrem) => new(
        access.Id, access.Clinician, access.ClinicianId, access.PatientId, access.Reason, access.GrantedAt, access.ExpiresAt,
        access.Ended(DateTimeOffset.UtcNow), access.ClinicianId == Administrator(user),
        [.. access.Events.Select(e => new EmergencyAccessEvent(
            e.OccurredAt, e.Action, AuditModel.ActionName(e.Action), e.Part, e.TableName, e.RowId, e.Source == AuditSources.Cloud ? "Off-site" : "On-site"))],
        access.MoreEvents,
        access.Review is { } review
            ? new EmergencyAccessReviewed(review.Outcome, EmergencyAccessOutcomes.Names[review.Outcome], access.Reviewer!, review.ReviewedAt, review.Note)
            : null,
        onPrem.IsReachable ? null : ReviewingNeedsTheClinic);

    // The administrator's inbox: the Inbox page's items of the kinds an administrator is given as one, for every
    // caller, a clinician who is an administrator too included (PhiReader.AdministratorInboxAsync). Patients by ID only,
    // and no read recorded. A clinician's own items are for the clinician's routes, never here.
    static async Task<IResult> InboxAsync(bool? done, PhiReader phi, ClinicTime clinic, CancellationToken cancellationToken)
    {
        var page = await phi.AdministratorInboxAsync(done ?? false, InboxModel.Limit, cancellationToken);
        return Results.Ok(new AdminInbox(
            [.. page.Items.Select(item => new AdminInboxItem(
                item.Id, item.Kind, InboxItemKind.Names.GetValueOrDefault(item.Kind, item.Kind), item.Summary, item.CreatedAt, item.DoneAt, item.PatientId,
                item.Kind == InboxItemKind.EmergencyAccessReview && item.SourceTable == "break_glass_accesses" ? item.SourceId : null,
                item.Kind == InboxItemKind.UnroutedResult && item.SourceTable == "orders" && item.DoneAt is null
                    ? "Ask a clinician to add this patient to their patients and acknowledge the results."
                    : null))],
            page.More,
            InboxModel.Limit,
            clinic.Id));
    }
}
