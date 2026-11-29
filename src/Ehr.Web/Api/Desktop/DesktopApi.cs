using System.Data;
using System.Security.Claims;
using Ehr.Data;
using Ehr.Data.Patients;
using Ehr.Domain.Accounts;
using Ehr.Domain.Audit;
using Ehr.Domain.Authorization;
using Ehr.Domain.Phi;
using Ehr.Web.Api.Dictation;
using Microsoft.EntityFrameworkCore;

namespace Ehr.Web.Api.Desktop;

// The desktop app's sign-in, sign-out and assigned chart downloads. Sign-in is the one anonymous endpoint, like the sign-in
// pages; everything else under /api/desktop, and the sync API, needs the session token it hands out. The JSON is in
// DesktopApiContract.cs. The cloud app forwards these posts to the on-prem app, which can write (Forwarding/).
//
// The whole group takes the Desktop policy: a clinician's or an administrator's token. The desktop's patient data, the
// offline charts, drafts and recordings, takes DesktopClinician too: an administrator's token gets a 403 there, as an
// administrator's cookie is refused at the web's patient pages, and row-level security shows them no patient anyway.
// The administration under /api/desktop/admin takes DesktopAdmin instead: an administrator's token, what the web's admin
// pages offer (DesktopAdminApi.cs).
//
// Sign-in, POST /api/desktop/sign-in: email, password, the authenticator code and the device's name. 200 with the
// token, the session's 30-day end, until which the app may open its offline copy (OfflineAccess), the account's display
// name and its roles; 401 for a wrong email, password or code, or a locked account; 403 for an account that hasn't
// finished its web setup or is neither a clinician nor an administrator. Each refusal says why. The token itself works
// for 12 hours: after that every request with it gets a 401 saying the sign-in has ended
// (DesktopTokenHandler.SignInHeader), and the app signs in again.
//
// Unlock, POST /api/desktop/unlock with the token: the password the app's lock asks for (the expansion plan's step 19a),
// for the token's own account; the request names none. 204 when it's right; 403 with the reason when it's wrong or the
// account is now locked out, since the token itself was good (a 401 always means the token was refused). A wrong
// password counts towards the account's lockout, as at sign-in, and is rate-limited with the sign-ins
// (AccountRateLimits).
//
// Sign-out, POST /api/desktop/sign-out with the token: 204, and the token never works again.
//
// The updates, and the minimum version below which the desktop's data is refused (the expansion plan's step 20), are
// in DesktopUpdates.cs: sign-in, unlock and sign-out are never refused for the version.
//
// On-prem, the answer to every request that can change data reports how far the primary's WAL has got, as a page's
// post does (DatabaseTransactionFilter), so the cloud app can send this desktop's reads to the on-prem app until its
// replica has the save (Forwarding/LastSaveCookie.cs).
public static class DesktopApi
{
    public const string Path = "/api/desktop";

    public static IEndpointRouteBuilder MapDesktopApi(this IEndpointRouteBuilder endpoints, bool reportWalPosition)
    {
        var desktop = endpoints.MapGroup(Path).RequireAuthorization(EhrPolicies.Desktop);
        if (reportWalPosition)
        {
            desktop.AddEndpointFilter(ReportWalPositionAsync);
        }

        desktop.MapPost("/sign-in", SignInAsync).AllowAnonymous();
        desktop.MapPost("/unlock", UnlockAsync);
        desktop.MapPost("/sign-out", SignOutAsync);
        desktop.MapDesktopUpdates();
        // How many inbox items wait for the signed-in staff member, for the app bar, as the web's (InboxCountFilter):
        // either token, since the web shows it to clinicians and administrators alike.
        desktop.MapGet("/inbox/count", InboxCountAsync).RequireDesktopVersion().AddEndpointFilter(DesktopPatientsApi.IdentifyAsync);
        // The desktop's patient data, a clinician's only, and refused to a build older than the minimum
        // (DesktopVersionFilter).
        var data = desktop.MapGroup("").RequireAuthorization(EhrPolicies.DesktopClinician).RequireDesktopVersion();
        data.MapPost("/offline-panel", OfflinePanelAsync);
        data.MapDraftSync();
        data.MapOfflineDictation();
        // The panel, search and one chart, read-only (DesktopPatientsApi.cs): under this group, so a clinician's only.
        data.MapDesktopPatients();
        // Orders, results and refill requests (DesktopOrdersApi.cs), under the same group.
        data.MapDesktopOrders();
        // The clinician's inbox (DesktopInboxApi.cs).
        data.MapDesktopInbox();
        // The schedule, its appointments and booking (DesktopScheduleApi.cs): under this group, so a clinician's only.
        data.MapDesktopSchedule();
        // What the web's admin pages offer, an administrator's only (DesktopAdminApi).
        desktop.MapDesktopAdmin();
        return endpoints;
    }

    // After the handler has returned: every handler commits before it does (InTransactionAsync and the others), so the
    // position read then is at or past its commit. Not after a handler that failed, as for a page.
    static async ValueTask<object?> ReportWalPositionAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var result = await next(context);
        var http = context.HttpContext;
        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method) && !http.Response.HasStarted)
        {
            var db = http.RequestServices.GetRequiredService<EhrDbContext>();
            http.Response.Headers[DatabaseTransactionFilter.WalPositionHeader] = await WalPosition.OfPrimaryAsync(db, CancellationToken.None);
        }

        return result;
    }

    // The count only: a number about the caller's own work, which says nothing about any patient, so no read is recorded
    // (PhiReader.InboxCountAsync), as on the web.
    static Task<IResult> InboxCountAsync(EhrDbContext db, PhiReader phi, CancellationToken cancellationToken) =>
        DesktopPatientsApi.InTransactionAsync(db, async () => Results.Ok(new InboxCount(await phi.InboxCountAsync(cancellationToken))), cancellationToken);

    static async Task<IResult> SignInAsync(
        SignInRequest request, DesktopSessions sessions, EhrDbContext db, Ehr.Domain.Time.ClinicTime clinic, CancellationToken cancellationToken)
    {
        var missing = new Dictionary<string, string[]>();
        Require(missing, "email", request.Email);
        Require(missing, "password", request.Password);
        Require(missing, "code", request.Code);
        if (missing.Count > 0)
        {
            return Results.ValidationProblem(missing);
        }

        var device = string.IsNullOrWhiteSpace(request.Device) ? "desktop" : request.Device.Trim();
        // One transaction, for the account's hold once its password is checked (StaffSignIn.CheckPasswordAsync, steps
        // 19.1 and 19.2). Not cancellable once done, as a page's (DatabaseTransactionFilter).
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var signIn = await sessions.SignInAsync(request.Email!, request.Password!, request.Code!, device, cancellationToken);
        await transaction.CommitAsync(CancellationToken.None);
        return signIn.Outcome switch
        {
            DesktopSignInOutcome.SignedIn => Results.Ok(new SignInResponse(
                signIn.Token!, signIn.ExpiresAt!.Value, signIn.DisplayName!,
                new OfflineAccess(signIn.AccountId!.Value, signIn.ExpiresAt!.Value.ToUnixTimeSeconds()), signIn.Roles!, clinic.Id)),
            DesktopSignInOutcome.LockedOut => Results.Json(
                new Refusal("Account locked. Try again in 15 minutes."), statusCode: StatusCodes.Status401Unauthorized),
            DesktopSignInOutcome.NotSetUp => Results.Json(
                new Refusal("Finish setting up your account in the web app first."), statusCode: StatusCodes.Status403Forbidden),
            DesktopSignInOutcome.NotAllowed => Results.Json(
                new Refusal("This account can't use the desktop app."), statusCode: StatusCodes.Status403Forbidden),
            _ => Results.Json(new Refusal("Wrong email, password or code."), statusCode: StatusCodes.Status401Unauthorized),
        };
    }

    // The copy that answered the offline copy, in headers so the JSON stays as it was: the site, as CopyOf.Site, and the
    // position, as CopyOf.Position, by the same rule.
    public const string CopySiteHeader = "Ehr-Copy-Site";

    public const string CopyPositionHeader = "Ehr-Copy-Position";

    // POST so the cloud forwards this to the primary, where the chart reads are audited.
    static async Task<IResult> OfflinePanelAsync(
        EhrDbContext db, PhiReader phi, UserContext user, HttpContext context, Ehr.Domain.Time.ClinicTime clinic, AuditSource site,
        CancellationToken cancellationToken)
    {
        // The Desktop policy authenticates the bearer scheme after UserContextMiddleware.
        if (!Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var clinicianId))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        user.UserId = clinicianId;
        context.Response.Headers.CacheControl = "no-store";
        var before = await PositionBeforeSnapshotAsync(db, site, cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var charts = await phi.OfflinePanelAsync(limit: 25, visits: 5, cancellationToken);
        var position = await PositionAfterReadsAsync(db, site, before, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        context.Response.Headers[CopySiteHeader] = site.Name;
        if (position is not null)
        {
            context.Response.Headers[CopyPositionHeader] = position;
        }

        return Results.Ok(charts.Select(chart => Cached(chart, clinic.Id)).ToList());
    }

    // The WAL position an answer names (CopyOf.Position). On the cloud's copy it is read before the snapshot is taken:
    // before the repeatable-read transaction begins, since setting the user context is its first statement
    // (UserContextInterceptor), so the snapshot holds at least this much. On the clinic's server it is read after the
    // answer's reads, so the answer holds at most this much. One small statement either way, on no table.
    internal static Task<string?> PositionBeforeSnapshotAsync(EhrDbContext db, AuditSource site, CancellationToken cancellationToken) =>
        site.Name == Ehr.Data.Audit.AuditSources.Cloud ? WalPosition.OfThisCopyAsync(db, cancellationToken) : Task.FromResult<string?>(null);

    internal static async Task<string?> PositionAfterReadsAsync(EhrDbContext db, AuditSource site, string? before, CancellationToken cancellationToken) =>
        site.Name == Ehr.Data.Audit.AuditSources.Cloud ? before : await WalPosition.OfThisCopyAsync(db, cancellationToken);

    // A chart as the desktop app keeps it, for the offline copy and the patients route's chart (DesktopPatientsApi).
    internal static CachedChart Cached(PatientChart chart, string clinicTimeZone) =>
        new(
            chart.Patient.Id, $"{chart.Patient.GivenName} {chart.Patient.FamilyName}", chart.Patient.Mrn,
            chart.Patient.BirthDate, chart.Patient.Gender,
            chart.Allergies.Where(a => a.Code != AllergyIntolerance.NoKnownAllergy).Select(a => new CachedAllergy(a.Display, a.Reaction, a.Criticality)).ToList(),
            chart.Medications.Select(m => new CachedMedication(m.Display, m.Dosage)).ToList(),
            chart.Conditions.Select(c => new CachedCondition(c.Display, c.OnsetDate, c.Code)).ToList(),
            // The contract is unchanged: the vital signs are read from the observations taken at the visit (step 9).
            chart.Visits.Select(v => new CachedVisit(v.PeriodStart, v.Reason, Whole(chart.VisitVitals.GetValueOrDefault(v.Id)?.Systolic),
                Whole(chart.VisitVitals.GetValueOrDefault(v.Id)?.Diastolic), Whole(chart.VisitVitals.GetValueOrDefault(v.Id)?.HeartRate))).ToList(),
            // The offline copy never holds sensitive items: the chart read left them out, and says how many. Pre-visit
            // forms (step 13e), sensitive items all, are never in the chart and are counted too.
            chart.SensitiveHidden + chart.SensitiveNotesHidden + chart.Forms,
            // "No known allergies" is its own state, not an allergy in the list.
            chart.Allergies.Any(a => a.Code != AllergyIntolerance.NoKnownAllergy) ? "listed" : chart.Allergies.Count > 0 ? "none-known" : "not-recorded",
            // Signed notes and their addenda (step 10); sensitive ones were left out by the read, and are counted above.
            // A note signed in four sections (step 14) gives its Subjective and Objective as its History, each under its
            // heading, for a desktop build that knows only History, Assessment and Plan.
            chart.OfflineNotes.Select(n => new CachedNote(n.Note.SignedAt, n.SignerName, Ehr.Domain.Notes.NoteSections.HistoryForOlderReaders(n.Note), n.Note.Assessment, n.Note.Plan,
                n.Addenda.Select(a => new CachedAddendum(a.SignedAt, a.AuthorName, a.Text, !a.ByNoteAuthor)).ToList(), n.SensitiveAddendaNotKept,
                n.Note.Subjective, n.Note.Objective)).ToList(),
            // The zone the desktop shows these times in (step 10d).
            clinicTimeZone)
        {
            FamilyName = chart.Patient.FamilyName,
            GivenName = chart.Patient.GivenName,
            // As the web chart says it (ChartModel.NoKnownAllergies): only when "No known allergies" is the list's state.
            NoKnownAllergiesRecordedAt = NoneKnown(chart)?.RecordedAt,
            NoKnownAllergiesRecordedBy = NoneKnown(chart) is null ? null : chart.NoKnownAllergiesRecordedBy,
        };

    // The "No known allergies" entry when nothing else is recorded, as the web chart finds it.
    static AllergyIntolerance? NoneKnown(PatientChart chart) =>
        chart.Allergies.All(a => a.Code == AllergyIntolerance.NoKnownAllergy) ? chart.Allergies.FirstOrDefault() : null;

    // A vital sign as the desktop app's contract carries it: a whole number.
    static short? Whole(decimal? value) => value is { } v ? (short)Math.Round(v) : null;

    static async Task<IResult> UnlockAsync(UnlockRequest request, ClaimsPrincipal user, DesktopSessions sessions, EhrDbContext db, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(request.Password))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["password"] = ["Enter the password."] });
        }

        // The policy has just authenticated the token, so its session is in the principal. One transaction, for the
        // account's hold once the password is checked, as at the sign-in (step 19.2).
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var outcome = await sessions.UnlockAsync(Guid.Parse(user.FindFirstValue(DesktopTokenHandler.SessionClaim)!), request.Password, cancellationToken);
        await transaction.CommitAsync(CancellationToken.None);
        return outcome switch
        {
            DesktopUnlockOutcome.Unlocked => Results.NoContent(),
            DesktopUnlockOutcome.LockedOut => Results.Json(
                new Refusal("Account locked. Try again in 15 minutes."), statusCode: StatusCodes.Status403Forbidden),
            _ => Results.Json(new Refusal("Wrong password."), statusCode: StatusCodes.Status403Forbidden),
        };
    }

    static async Task<IResult> SignOutAsync(ClaimsPrincipal user, DesktopSessions sessions, CancellationToken cancellationToken)
    {
        // The policy has just authenticated the token, so its session is in the principal.
        await sessions.SignOutAsync(Guid.Parse(user.FindFirstValue(DesktopTokenHandler.SessionClaim)!), cancellationToken);
        return Results.NoContent();
    }

    static void Require(Dictionary<string, string[]> missing, string field, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            missing[field] = [$"Enter the {field}."];
        }
    }
}
