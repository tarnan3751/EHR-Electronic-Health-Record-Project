using Ehr.Data.Accounts;
using Ehr.Domain.Audit;
using Ehr.Domain.Authorization;
using Ehr.Domain.Patients;
using Ehr.Domain.Phi;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Ehr.Domain.Accounts;

public static class AccountServiceCollectionExtensions
{
    // Accounts, sign-in and authorization: Identity for the two kinds of account, each with its own store and its own
    // cookie; staff passkeys; the policies attached to the areas; and the services the pages call. The host adds the
    // AuditSource, the checked PasskeySettings and, on the on-prem site, AdminBootstrap.
    public static IServiceCollection AddEhrAccounts(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<BootstrapOptions>(configuration.GetSection(BootstrapOptions.Section));
        services.Configure<SiteAddresses>(configuration.GetSection(SiteAddresses.Section));

        // One IdentityOptions for both kinds of account.
        services.Configure<IdentityOptions>(options =>
        {
            // Length rather than composition rules; Identity's default of six characters is too short here.
            options.Password.RequiredLength = 12;
            options.Password.RequireDigit = false;
            options.Password.RequireLowercase = false;
            options.Password.RequireUppercase = false;
            options.Password.RequireNonAlphanumeric = false;
            options.Lockout.MaxFailedAccessAttempts = 5;
            options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
            options.Lockout.AllowedForNewUsers = true;
            options.User.RequireUniqueEmail = true;
        });

        // The explicit store types matter: the default registration would give both kinds of account the same claim,
        // login and token entities, which can only map to one table. ProtectedTokenStore encrypts the authenticator key
        // and recovery codes before they are saved; the host configures where Data Protection keeps its keys. Only staff
        // accounts have passkeys (step 19): the patient store's passkey type is mapped to no table.
        services.AddDataProtection();
        services.AddIdentityCore<StaffUser>()
            .AddUserStore<ProtectedTokenStore<StaffUser, StaffUserClaim, StaffUserLogin, StaffUserToken, StaffUserPasskey>>()
            .AddClaimsPrincipalFactory<StaffClaimsPrincipalFactory>()
            .AddDefaultTokenProviders();
        services.AddIdentityCore<PatientUser>()
            .AddUserStore<ProtectedTokenStore<PatientUser, PatientUserClaim, PatientUserLogin, PatientUserToken, IdentityUserPasskey<Guid>>>()
            .AddClaimsPrincipalFactory<PatientClaimsPrincipalFactory>()
            .AddDefaultTokenProviders();

        // A passkey in place of the authenticator code, for staff only (step 19). Identity's own handler makes and checks
        // the ceremonies, called directly (StaffPasskeys): SignInManager's passkey methods keep their state in Identity's
        // two-factor cookie and sign in without the password. The person must be verified by the device (a PIN, a
        // fingerprint, a face) both when a passkey is made and whenever it is used, and only the staff sites' own
        // addresses may make or use one (PasskeySettings).
        services.AddScoped<IPasskeyHandler<StaffUser>, PasskeyHandler<StaffUser>>();
        services.AddOptions<IdentityPasskeyOptions>().Configure<PasskeySettings>((options, passkeys) =>
        {
            options.ServerDomain = passkeys.Domain;
            options.UserVerificationRequirement = "required";
            options.ValidateOrigin = context => ValueTask.FromResult(!context.CrossOrigin && passkeys.Allows(context.Origin));
        });

        services.AddAuthentication(AccountSchemes.Default)
            .AddPolicyScheme(AccountSchemes.Default, "Staff or patient cookie, by path",
                options => options.ForwardDefaultSelector = AccountSchemes.Select)
            .AddCookie(AccountSchemes.Staff, options =>
            {
                Cookie(options, "__Host-Ehr.Staff", SessionTimes.Idle);
                SessionEvents(options);
                options.LoginPath = "/sign-in";
                options.LogoutPath = "/sign-out";
                options.AccessDeniedPath = "/denied";
                options.Events.OnValidatePrincipal = CookieSecurityStamp.ValidateAsync<StaffUser>;
                // A refused request under /api or /fhir gets 401 (not signed in as staff) or 403 (signed in, but not
                // allowed), never a redirect, as with the desktop app's token; a page is still sent to sign in, or to denied.
                options.Events.OnRedirectToLogin = StatusOnApiPaths(options.Events.OnRedirectToLogin, StatusCodes.Status401Unauthorized);
                options.Events.OnRedirectToAccessDenied = StatusOnApiPaths(options.Events.OnRedirectToAccessDenied, StatusCodes.Status403Forbidden);
            })
            .AddCookie(AccountSchemes.Patient, options =>
            {
                Cookie(options, "__Host-Ehr.Patient", SessionTimes.Idle);
                SessionEvents(options);
                options.LoginPath = "/portal/sign-in";
                options.LogoutPath = "/portal/sign-out";
                options.AccessDeniedPath = "/portal/denied";
                options.Events.OnValidatePrincipal = CookieSecurityStamp.ValidateAsync<PatientUser>;
            })
            .AddCookie(AccountSchemes.StaffPending, options =>
            {
                // Between the password and the second factor. Ten minutes, not extended.
                Cookie(options, "__Host-Ehr.StaffPending", TimeSpan.FromMinutes(10));
                options.SlidingExpiration = false;
                options.LoginPath = "/sign-in";
            })
            // The desktop app's session token, on the API paths. A refused request gets a 401, never a redirect.
            .AddScheme<AuthenticationSchemeOptions, DesktopTokenHandler>(AccountSchemes.Desktop, "Desktop session token", _ => { });

        services.AddAuthorization(options => options.AddEhrPolicies());

        services.AddScoped<AuditRecorder>();
        services.AddScoped<AuditLog>();
        services.AddScoped<EmergencyAccessReviews>();
        services.AddScoped<PhiReader>();
        services.AddScoped<StaffSignIn>();
        services.AddScoped<StaffAccounts>();
        services.AddScoped<StaffPasskeys>();
        services.AddScoped<DesktopSessions>();
        services.AddScoped<PatientSignIn>();
        services.AddScoped<PatientRegistration>();
        services.AddScoped<PatientAccounts>();
        services.AddScoped<PatientEnrollments>();
        services.AddScoped<PatientAssignments>();
        services.AddScoped<BreakGlass>();
        services.AddScoped<ChartAccess>();
        return services;
    }

    // Every cookie: host-bound (the __Host- prefix needs Secure, Path=/ and no Domain), never readable by scripts,
    // never sent cross-site, and idle-limited, with the lifetime extended by use: for a signed-in staff member or patient,
    // 15 minutes after the last request, and never past 12 hours (SessionEvents, SessionTimes).
    static void Cookie(CookieAuthenticationOptions options, string name, TimeSpan lifetime)
    {
        options.Cookie.Name = name;
        options.Cookie.HttpOnly = true;
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.Path = "/";
        options.ExpireTimeSpan = lifetime;
        options.SlidingExpiration = true;
    }

    // The sign-in's time kept in its ticket, and a renewal whenever a minute has passed, but for a check of how long is
    // left (SessionTimes). The account check every few minutes, and the 12-hour end, are OnValidatePrincipal's.
    static void SessionEvents(CookieAuthenticationOptions options)
    {
        options.Events.OnSigningIn = SessionTimes.SigningInAsync;
        options.Events.OnCheckSlidingExpiration = SessionTimes.CheckSlidingExpirationAsync;
    }

    // Under /api and /fhir, the status instead of the redirect; anywhere else, the redirect as before.
    static Func<RedirectContext<CookieAuthenticationOptions>, Task> StatusOnApiPaths(
        Func<RedirectContext<CookieAuthenticationOptions>, Task> redirect, int status) =>
        context =>
        {
            if (!context.Request.Path.StartsWithSegments(AccountSchemes.ApiPath) && !context.Request.Path.StartsWithSegments(AccountSchemes.FhirPath))
            {
                return redirect(context);
            }

            context.Response.StatusCode = status;
            return Task.CompletedTask;
        };
}
