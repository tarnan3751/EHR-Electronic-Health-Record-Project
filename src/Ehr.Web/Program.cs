using System.Security.Cryptography.X509Certificates;
using Ehr.Data;
using Ehr.Data.Audit;
using Ehr.Domain.Accounts;
using Ehr.Domain.Audit;
using Ehr.Domain.Authorization;
using Ehr.Domain.QuickTexts;
using Ehr.Web;
using Ehr.Web.Api.Audit;
using Ehr.Web.Api.Desktop;
using Ehr.Web.Api.Dictation;
using Ehr.Web.Api.Fhir;
using Ehr.Web.Api.Lab;
using Ehr.Web.Api.Sync;
using Ehr.Web.CloudAudit;
using Ehr.Web.Email;
using Ehr.Web.Forwarding;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;

var builder = WebApplication.CreateBuilder(args);

// One binary runs on both servers. These two settings say which server this is and which database it uses.
var site = builder.Configuration.GetValue<Site?>("Ehr:Site")
    ?? throw new InvalidOperationException("Set Ehr:Site to OnPrem or Cloud.");
var connectionString = builder.Configuration.GetConnectionString("Ehr")
    ?? throw new InvalidOperationException("Set ConnectionStrings:Ehr. See \"Running the apps\" in README.md.");

builder.Services.AddEhrData(connectionString);
builder.Services.AddScoped<QuickTextSaver>();
builder.Services.AddScoped<Ehr.Domain.Notes.ClinicalNotes>();
builder.Services.AddScoped<Ehr.Domain.Notes.VisitSummaries>();
// The portal's "something new" email, which visit summaries and refill requests send.
builder.Services.AddScoped<Ehr.Domain.Accounts.PortalNotices>();
// Refill requests (Ehr.Domain.Refills).
builder.Services.AddScoped<Ehr.Domain.Refills.RefillRequests>();
builder.Services.AddScoped<Ehr.Domain.Notes.NoteReviews>();
// Listening to a visit (step 16): how long a transcript of a review nobody finished is kept, which both apps' reviews say;
// and whether the clinic listens to visits at all, off unless switched on (Ambient/AmbientListening).
builder.Services.AddSingleton(Ehr.Web.Ambient.AmbientTranscriptPurgeService.KeepFrom(builder.Configuration));
builder.Services.AddSingleton(Ehr.Web.Ambient.AmbientListening.From(builder.Configuration));
builder.Services.AddSingleton(new Ehr.Domain.Notes.NoteWriteAuthority(site == Site.OnPrem));
// Which of the two apps this is, for the few pages that write as part of a read (marking a message read) and so must
// know whether their database takes writes.
builder.Services.AddSingleton(new Ehr.Web.SiteKind(site));
// UC 1: placing orders (Ehr.Domain.Orders).
builder.Services.AddScoped<Ehr.Domain.Orders.ClinicalOrders>();
// Adding to and changing allergies, medications and diagnoses (Ehr.Domain.Patients).
builder.Services.AddScoped<Ehr.Domain.Patients.ChartLists>();
builder.Services.AddScoped<Ehr.Domain.Patients.ChartEntries>();
// Secure messages (Ehr.Domain.Messaging).
builder.Services.AddScoped<Ehr.Domain.Messaging.SecureMessages>();
builder.Services.AddScoped<Ehr.Domain.Messaging.ClinicianMessages>();
builder.Services.AddScoped<Ehr.Domain.Proxies.ProxyAccess>();
builder.Services.AddScoped<Ehr.Domain.Results.LabResults>();
builder.Services.AddScoped<Ehr.Domain.Results.VitalSigns>();
builder.Services.AddScoped<Ehr.Domain.Proxies.ProxyInvitations>();
builder.Services.AddScoped<Ehr.Domain.Proxies.ClinicProxyGrants>();
builder.Services.AddScoped<Ehr.Web.PortalSubject>();
// Appointments (Ehr.Domain.Scheduling).
builder.Services.AddScoped<Ehr.Domain.Scheduling.Appointments>();
builder.Services.AddScoped<Ehr.Domain.Scheduling.AppointmentDesk>();
// The application's clock for the schedule's rules of the time of day (AppointmentDesk.Clock): the system's; the tests
// put a shifted one in its place.
builder.Services.AddKeyedSingleton(Ehr.Domain.Scheduling.AppointmentDesk.Clock, TimeProvider.System);
// Pre-visit forms (Ehr.Domain.Forms; step 13e).
builder.Services.AddScoped<Ehr.Domain.Forms.PreVisitForms>();
// The staff inbox (Ehr.Domain.Inbox).
builder.Services.AddScoped<Ehr.Domain.Inbox.StaffInbox>();

// Accounts, sign-in and the authorization policies (Ehr.Domain). The audit log names which server recorded an event.
builder.Services.AddEhrAccounts(builder.Configuration);
builder.Services.AddSingleton(new AuditSource(site == Site.OnPrem ? AuditSources.OnPrem : AuditSources.Cloud));

// The clinic's time zone (step 10d): required outside Development, where the default is UTC.
builder.Services.AddSingleton(Ehr.Domain.Time.ClinicTime.FromSettings(
    builder.Configuration["Ehr:Clinic:TimeZone"], builder.Configuration["Ehr:Clinic:TimeZoneAbbreviations"], builder.Environment.IsDevelopment()));
// The addresses the app's links are built from, the portal's also naming the host whose / goes to the portal (below):
// required outside Development, so a deployment that forgot one fails here, at startup, with what to set (step 6c).
var siteAddresses = SiteAddresses.Checked(builder.Configuration.GetSection(SiteAddresses.Section).Get<SiteAddresses>(), builder.Environment.IsDevelopment());
builder.Services.PostConfigure<SiteAddresses>(addresses =>
{
    addresses.ClinicalBaseUrl = siteAddresses.ClinicalBaseUrl;
    addresses.PortalBaseUrl = siteAddresses.PortalBaseUrl;
});
// Passkeys for staff (step 19), optional: the domain they are tied to and the staff sites' addresses, checked here, so a
// deployment with a wrong one fails at startup, with what to set; with neither, outside Development, there are none.
builder.Services.AddSingleton(PasskeySettings.Checked(builder.Configuration.GetSection(PasskeySettings.Section).Get<PasskeySettings>(), builder.Environment.IsDevelopment()));
// Only the on-prem app hashes enrollment codes (the cloud app forwards those posts), so only it holds the key: the
// cloud server has a copy of the codes' table, and the key beside it would undo what the key is for.
builder.Services.AddSingleton(site != Site.OnPrem
    ? CodeHasher.None
    : new CodeHasher(builder.Configuration[CodeHasher.Setting] is { Length: > 0 } configuredKey
        ? configuredKey
        : builder.Environment.IsDevelopment()
            // Not a secret: a development database's enrollment codes are synthetic.
            ? "development-only enrollment code key, not a secret"
            : throw new InvalidOperationException(
                $"Set {CodeHasher.Setting} to a secret of at least {CodeHasher.MinimumKeyLength} characters. The app won't start without it: "
                + "portal enrollment codes are stored as a hash keyed with it.")));

// The account POSTs (the sign-ins, the portal's account forms, the desktop app's unlock and the staff passkeys page's)
// are limited per client address, and account emails per recipient (AccountRateLimits).
var rateLimits = builder.Configuration.GetSection(RateLimitOptions.Section).Get<RateLimitOptions>() ?? new RateLimitOptions();
builder.Services.AddAccountRateLimits(rateLimits,
    site == Site.OnPrem && builder.Configuration["Ehr:CloudAudit:Key"] is { Length: > 0 } sharedKey ? AccountRateLimits.ForwardedProof(sharedKey) : null);

// The portal's emails: through the mail server in Ehr:Smtp when there is one, otherwise into the log, for development.
builder.Services.Configure<SmtpOptions>(builder.Configuration.GetSection(SmtpOptions.Section));
// The desktop app's updates and the oldest build that may sync (Api/Desktop/DesktopUpdates.cs): a minimum that isn't a
// version stops the app at start, rather than refuse every build.
builder.Services.AddOptions<DesktopUpdateOptions>().Bind(builder.Configuration.GetSection(DesktopUpdateOptions.Section))
    .Validate(desktop => string.IsNullOrWhiteSpace(desktop.MinimumVersion) || desktop.Minimum is not null,
        "Ehr:Desktop:MinimumVersion must be a version, such as 0.2.1, or empty.")
    .ValidateOnStart();
// They go out from a queue in memory (QueuedEmailSender), so a response never waits for the mail server, and one
// address gets only so many an hour (CappedEmailSender).
var emailSender = builder.Configuration[$"{SmtpOptions.Section}:Host"] is { Length: > 0 } ? typeof(SmtpEmailSender) : typeof(LoggingEmailSender);
builder.Services.AddSingleton(emailSender);
builder.Services.AddSingleton(services => new QueuedEmailSender(
    new CappedEmailSender((IEmailSender)services.GetRequiredService(emailSender), rateLimits.EmailsPerAddressPerHour, TimeProvider.System),
    services.GetRequiredService<ILogger<QueuedEmailSender>>()));
builder.Services.AddSingleton<IEmailSender>(services => services.GetRequiredService<QueuedEmailSender>());
builder.Services.AddHostedService(services => services.GetRequiredService<QueuedEmailSender>());

// The keys that protect cookies and form tokens live in the database, so they survive a restart and both servers share
// them: a form the cloud app renders is saved by the on-prem app. Only on-prem creates them; the cloud app reads them
// from the replica. At rest they are encrypted with the certificate in Ehr:DataProtection, which both servers hold, so
// a copy of the table alone can't forge a cookie; without one, the keys are stored in the clear, and the log says so.
var dataProtection = builder.Services.AddDataProtection()
    .SetApplicationName("Ehr")
    .PersistKeysToDbContext<EhrDbContext>();
var keyCertificatePath = builder.Configuration["Ehr:DataProtection:Certificate"];
if (keyCertificatePath is { Length: > 0 })
{
    var keyCertificate = X509Certificate2.CreateFromPemFile(keyCertificatePath, builder.Configuration["Ehr:DataProtection:CertificateKey"]);
    dataProtection.ProtectKeysWithCertificate(keyCertificate).UnprotectKeysWithAnyCertificate(keyCertificate);
}

// Whether the on-prem app can save; only the cloud app ever finds that it can't. Every page shows it.
builder.Services.AddSingleton<OnPremStatus>();

if (site == Site.OnPrem)
{
    // The first admin account, when there are none. Only the primary can write it.
    builder.Services.AddHostedService<AdminBootstrap>();

    // The dictation service runs beside the models, on-prem only (Api/Dictation).
    builder.Services.AddSingleton(DictationSidecar.FromConfiguration(builder.Configuration));
    // Listening to a visit (step 16): transcripts of reviews nobody finished go after 7 days at most (Ambient/).
    builder.Services.AddHostedService<Ehr.Web.Ambient.AmbientTranscriptPurgeService>();

    // A lab's key, when there is one (Api/Lab): the door, and its rate limit, check what a request presents against it.
    if (builder.Configuration[LabApiKey.Setting] is { Length: > 0 })
    {
        builder.Services.AddSingleton(LabApiKey.FromConfiguration(builder.Configuration));
    }
}
else
{
    dataProtection.DisableAutomaticKeyGeneration();

    // The cloud app saves nothing itself; it forwards those requests to the on-prem app.
    builder.Services.AddHttpForwarder();
    builder.Services.AddSingleton(OnPremApp.FromConfiguration(builder.Configuration));
    builder.Services.AddSingleton<LastSaveCookie>();

    // It serves PHI reads from its replica, so it records them in its own queue and ships them to the on-prem app,
    // which keeps working while the on-prem app is down (CloudAudit).
    var queueDirectory = builder.Configuration["Ehr:CloudAudit:Directory"]
        ?? throw new InvalidOperationException("Set Ehr:CloudAudit:Directory to where the cloud app keeps its audit events.");
    builder.Services.AddSingleton(new CloudAuditQueue(queueDirectory));
    builder.Services.AddSingleton<IDurableAuditQueue>(services => services.GetRequiredService<CloudAuditQueue>());
    // A request's events are written to it together, with one flush, before the response begins (step 10c).
    builder.Services.AddScoped<RequestAuditEvents>();
    builder.Services.AddScoped<IAuditQueue>(services => services.GetRequiredService<RequestAuditEvents>());
    builder.Services.AddSingleton(CloudAuditKey.FromConfiguration(builder.Configuration));
    builder.Services.AddSingleton<CloudAuditShipper>();
    builder.Services.AddHostedService(services => services.GetRequiredService<CloudAuditShipper>());
}

builder.Services.AddRazorPages(options =>
{
    // Authorization attaches to whole areas, never handler by handler (AGENTS.md). The Account folders, where people
    // sign in and register, are the only anonymous pages. The database's row-level security is the second layer.
    options.Conventions.AuthorizeAreaFolder("Clinical", "/", EhrPolicies.Staff);
    options.Conventions.AuthorizeAreaFolder("Clinical", "/Patients", EhrPolicies.Clinician);
    options.Conventions.AuthorizeAreaFolder("Clinical", "/Schedule", EhrPolicies.Clinician);
    options.Conventions.AuthorizeAreaFolder("Clinical", "/Admin", EhrPolicies.Admin);
    options.Conventions.AllowAnonymousToAreaFolder("Clinical", "/Account");
    options.Conventions.AuthorizeAreaFolder("Portal", "/", EhrPolicies.Patient);
    options.Conventions.AllowAnonymousToAreaFolder("Portal", "/Account");
})
    // Only the on-prem app reports its WAL position after a POST (DatabaseTransactionFilter).
    .AddMvcOptions(options =>
    {
        options.Filters.Add(new TypeFilterAttribute(typeof(DatabaseTransactionFilter)) { Arguments = [site == Site.OnPrem] });
        // After the transaction filter, so it runs inside the page's transaction, as the signed-in user.
        options.Filters.Add(new TypeFilterAttribute(typeof(InboxCountFilter)));
        // The same, for whose record a portal page is about (FR-19).
        options.Filters.Add(new TypeFilterAttribute(typeof(PortalSubjectFilter)));
        options.Filters.Add(new Ehr.Web.Areas.Clinical.Pages.Patients.Notes.NoteWriteExceptionFilter());
        // Nothing signed in is cached (step 18).
        options.Filters.Add(new NoStoreFilter());
    })
    // Validation runs on the server only, so pages don't need the jQuery validation attributes.
    .AddViewOptions(options => options.HtmlHelperOptions.ClientValidationEnabled = false);

var app = builder.Build();
if (keyCertificatePath is not { Length: > 0 })
{
    app.Logger.LogWarning("Ehr:DataProtection:Certificate is not set, so the keys that protect cookies and form tokens are stored in the database in the clear.");
}

// Routing first, so the cloud app's forwarding can tell page requests from static files. Forwarded requests are
// authenticated and authorized by the on-prem app; everything served here is authenticated below, but for the redirect
// of the portal's bare address just after routing, and the signed-in account reaches the database through
// UserContextMiddleware before any handler runs.
app.UseRouting();
// The portal's own address opened bare, such as the local stack's https://portal.example.com:9443/. The portal is under
// /portal, so / there goes to /portal, which signs a patient in, rather than to the clinic's home, which sends anyone
// not signed in to the staff sign-in. Only when the portal has an address of its own (Ehr:Links; in Development, unless
// set, both are the local address), only for a GET or HEAD of / itself, and before forwarding, so the cloud app answers
// it. The Host header is its sender's to write, so all it decides is whether / answers with a redirect to that one
// fixed local path.
var portalHost = HostString.FromUriComponent(new Uri(siteAddresses.PortalBaseUrl!));
if (portalHost != HostString.FromUriComponent(new Uri(siteAddresses.ClinicalBaseUrl!)))
{
    app.Use(async (context, next) =>
    {
        if (context.Request.Path == "/" && context.Request.Host == portalHost
            && (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)))
        {
            context.Response.Redirect(AccountSchemes.PortalPath);
            return;
        }

        await next(context);
    });
}

// Before forwarding, so the cloud app counts each off-site client by its own address.
app.UseRateLimiter();
if (site == Site.Cloud)
{
    app.UseMiddleware<CloudForwardingMiddleware>();
}

// A page that fails says so, after forwarding, so forwarded responses pass by untouched (ErrorPages). The FHIR API's
// refusals and failures are OperationOutcomes instead (Api/Fhir).
app.UseErrorPages();
app.UseFhirErrors();
if (site == Site.Cloud)
{
    // A request's audit events reach the disk before any of its response is sent; if they can't, the error pages
    // above answer instead (CloudAuditFlushMiddleware).
    app.UseMiddleware<CloudAuditFlushMiddleware>();
}

app.UseAuthentication();
app.UseMiddleware<UserContextMiddleware>();
app.UseAuthorization();

// Static files are the same for everyone, signed in or not.
app.MapStaticAssets().AllowAnonymous();
app.MapRazorPages().WithStaticAssets();
// The desktop app signs in at /api/desktop and sends the session token it gets with every sync request. Both APIs
// take the Desktop policy: a clinician's or an administrator's session token, and nothing else; the desktop's patient
// data takes DesktopClinician too, a clinician's only (Api/Desktop, Api/Sync). Quick text is open to an administrator's
// token as the Quick text page is to an administrator's cookie.
// Only the on-prem app reports its WAL position after a write, as for the pages (DesktopApi).
app.MapDesktopApi(reportWalPosition: site == Site.OnPrem);
// Both refuse the desktop's data to a build older than Ehr:Desktop:MinimumVersion (DesktopUpdates.cs, step 20). Quick
// text's group takes the Desktop policy and the minimum where it is mapped (QuickTextSync.MapQuickTextSync).
app.MapQuickTextSync();
// The cloud app ships its audit events here, with the key both apps share. Without a key (an on-prem app run on its
// own, as in "Running the apps") there's no cloud app and no door.
if (site == Site.OnPrem && builder.Configuration["Ehr:CloudAudit:Key"] is { Length: > 0 })
{
    app.MapCloudAudit(CloudAuditKey.FromConfiguration(builder.Configuration));
}

// A lab's system is handed the lab orders waiting for results and files their results here, with a key of its own
// (Api/Lab, the expansion plan's step 12). Only the on-prem app, and only with a key: without one there is no lab and no
// door. The cloud app forwards nothing under /api/lab (CloudForwardingMiddleware): the door is the clinic's network's.
if (site == Site.OnPrem && builder.Configuration[LabApiKey.Setting] is { Length: > 0 })
{
    app.MapLabApi();
}

// The read-only FHIR R4 API, for clinicians, with the staff cookie: the whole group takes the Clinician policy, and
// each patient the chart's gate (Api/Fhir). Both apps map it; off-site it reads the cloud copy, and its reads are
// recorded in the cloud app's audit queue, as the pages' are.
app.MapFhirApi().RequireAuthorization(EhrPolicies.Clinician);

// Dictation, for clinicians in the browser, with the staff cookie. Only the on-prem app maps it; the cloud app
// forwards it there, as it does every POST and DELETE (Api/Dictation).
if (site == Site.OnPrem)
{
    app.MapDictationApi().RequireAuthorization(EhrPolicies.Clinician);
}

app.Run();
