using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Ehr.Data.Accounts;
using Ehr.Data.Audit;
using Ehr.Data.Inbox;
using Ehr.Domain.Accounts;
using Ehr.Domain.Authorization;
using Ehr.Web.Api.Desktop;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Ehr.Web.Tests.Browser;
using static Ehr.Web.Tests.EmergencyAccessFlows;

namespace Ehr.Web.Tests;

// The desktop app's administration (Api/Desktop/DesktopAdminApi): what the web's admin pages offer, for an
// administrator's desktop token alone. Each read answers what its page shows, each write does what its page's does and
// leaves the same audit rows, and each refusal says what the page says. Off-site, reads come from the cloud app's copy
// and writes are forwarded, or, with the clinic's server cut off, refused.
public class DesktopAdminApiTests(WebApps apps) : IClassFixture<WebApps>
{
    const string Admin = DesktopAdminApi.Path;

    // Every route, with a target that exists: (method, path, JSON body or null).
    static (HttpMethod Method, string Path, object? Body)[] Routes(Guid account, Guid access) =>
    [
        (HttpMethod.Get, $"{Admin}/staff", null),
        (HttpMethod.Post, $"{Admin}/staff", new { email = WebApps.NewEmail(), displayName = "Dr. Route Check", clinician = true, admin = false }),
        (HttpMethod.Post, $"{Admin}/staff/{account}/disable", null),
        (HttpMethod.Post, $"{Admin}/staff/{account}/enable", null),
        (HttpMethod.Post, $"{Admin}/staff/{account}/setup-link", null),
        (HttpMethod.Post, $"{Admin}/staff/{account}/reset-authenticator", null),
        (HttpMethod.Get, $"{Admin}/staff/{account}/desktop-sign-ins", null),
        (HttpMethod.Post, $"{Admin}/staff/{account}/desktop-sign-ins/revoke", null),
        (HttpMethod.Get, $"{Admin}/audit", null),
        (HttpMethod.Get, $"{Admin}/emergency-access/{access}", null),
        (HttpMethod.Post, $"{Admin}/emergency-access/{access}/review", new { outcome = EmergencyAccessOutcomes.Appropriate, note = Note }),
        (HttpMethod.Get, $"{Admin}/inbox", null),
    ];

    [Fact]
    public void Every_administration_route_requires_the_DesktopAdmin_policy()
    {
        var endpoints = apps.OnPrem.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.StartsWith(Admin, StringComparison.Ordinal) == true)
            .ToList();

        Assert.Equal(12, endpoints.Count);
        Assert.All(endpoints, endpoint => Assert.Contains(
            endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>(), data => data.Policy == EhrPolicies.DesktopAdmin));
    }

    // An administrator's token is answered at every route; a clinician's gets a 403; no token, a bad one, an
    // administrator's staff cookie and a patient's portal cookie each get a 401 and no redirect, so no page's form token
    // ever comes into it. A build older than the minimum gets a 426.
    [Fact]
    public async Task Only_an_administrators_desktop_token_is_answered()
    {
        var adminAccount = await apps.CreateStaffAsync("Route Admin", StaffRoles.Admin);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, adminAccount);
        var clinicianToken = await apps.DesktopSignInAsync(apps.OnPrem, await apps.CreateStaffAsync("Dr. Route Clinician", StaffRoles.Clinician));
        var target = await apps.CreateStaffAsync("Dr. Route Target", StaffRoles.Clinician);
        var access = await GrantAsync(apps, "Dr. Route Access");
        await EndAsync(apps, access.Id);
        var cookie = await SignInAsync(apps.OnPrem, adminAccount);
        var (email, password) = await apps.CreatePatientAccountAsync(await apps.InsertPatientAsync("Synthetic", "Portalcookie"));
        var portal = new CookieContainer();
        using (var signedIn = await PostFormAsync(Client(apps.OnPrem, portal), "/portal/sign-in", "/portal/sign-in", ("Input.Email", email), ("Input.Password", password)))
        {
            Assert.Equal("/portal", PathOf(signedIn));
        }

        await using var minimum = apps.OnPrem.WithWebHostBuilder(builder => builder.UseSetting("Ehr:Desktop:MinimumVersion", "99.0.0"));
        foreach (var (method, path, body) in Routes(target.Id, access.Id))
        {
            using (var answered = await SendAsync(apps.OnPrem, method, path, token, body))
            {
                Assert.True(answered.StatusCode is HttpStatusCode.OK, $"{method} {path}: {(int)answered.StatusCode}");
                Assert.Equal("no-store", answered.Headers.CacheControl?.ToString());
            }

            using (var clinician = await SendAsync(apps.OnPrem, method, path, clinicianToken, body))
            {
                Assert.True(clinician.StatusCode == HttpStatusCode.Forbidden, $"{method} {path}: {(int)clinician.StatusCode}");
            }

            foreach (var refused in new[]
            {
                await SendAsync(apps.OnPrem, method, path, null, body),
                await SendAsync(apps.OnPrem, method, path, "not-a-token", body),
                await SendAsync(Client(apps.OnPrem, cookie.Jar, followRedirects: false), method, path, null, body),
                await SendAsync(Client(apps.OnPrem, portal, followRedirects: false), method, path, null, body),
            })
            {
                using (refused)
                {
                    Assert.True(refused.StatusCode == HttpStatusCode.Unauthorized, $"{method} {path}: {(int)refused.StatusCode}");
                    Assert.Null(refused.Headers.Location);
                }
            }

            using var old = await SendAsync(minimum, method, path, token, body);
            Assert.Equal(HttpStatusCode.UpgradeRequired, old.StatusCode);
            Assert.StartsWith("Update needed.", await ProblemAsync(old));
        }

        // Nothing the refused requests asked for was done: the one disable, enable, setup link, reset and revocation
        // recorded for the account are the administrator's, made with their token.
        Assert.Equal(
            [
                $"{AuditActions.AccountDisabled} {adminAccount.Id}", $"{AuditActions.AccountEnabled} {adminAccount.Id}", $"{AuditActions.PasswordReset} {adminAccount.Id}",
                $"{AuditActions.AuthenticatorReset} {adminAccount.Id}", $"{AuditActions.DesktopRevoked} {adminAccount.Id}",
            ],
            await apps.QueryAsync("SELECT action || ' ' || actor_id FROM ehr.audit_events WHERE row_id = @t ORDER BY occurred_at, id", ("t", target.Id)));
    }

    // A token whose sign-in ended, or that was signed out or revoked, is refused as at the desktop's other routes: the
    // marker for a 12-hour sign-in or a revocation, none for a sign-out.
    [Fact]
    public async Task An_ended_signed_out_or_revoked_token_says_so()
    {
        var signedOutToken = await apps.DesktopSignInAsync(apps.OnPrem, await apps.CreateStaffAsync("Signed Out Admin", StaffRoles.Admin));
        using (var signedOut = await SendAsync(apps.OnPrem, HttpMethod.Post, "/api/desktop/sign-out", signedOutToken, null))
        {
            Assert.Equal(HttpStatusCode.NoContent, signedOut.StatusCode);
        }

        var revokedAccount = await apps.CreateStaffAsync("Revoked Admin", StaffRoles.Admin);
        var revokedToken = await apps.DesktopSignInAsync(apps.OnPrem, revokedAccount);
        var revoker = await apps.DesktopSignInAsync(apps.OnPrem, await apps.CreateStaffAsync("Revoking Admin", StaffRoles.Admin));
        using (var revoked = await SendAsync(apps.OnPrem, HttpMethod.Post, $"{Admin}/staff/{revokedAccount.Id}/desktop-sign-ins/revoke", revoker, null))
        {
            Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        }

        foreach (var (token, marker) in new[] { (signedOutToken, (string?)null), (revokedToken, DesktopTokenHandler.Revoked) })
        {
            foreach (var site in new[] { apps.OnPrem, apps.Cloud })
            {
                using var refused = await SendAsync(site, HttpMethod.Get, $"{Admin}/staff", token, null);
                Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
                Assert.Equal(marker, refused.Headers.TryGetValues(DesktopTokenHandler.SignInHeader, out var values) ? values.Single() : null);
            }
        }

        var lateToken = await apps.DesktopSignInAsync(apps.OnPrem, await apps.CreateStaffAsync("Late Admin", StaffRoles.Admin));
        apps.Clock.Pass(TimeSpan.FromHours(12));
        using var ended = await SendAsync(apps.OnPrem, HttpMethod.Get, $"{Admin}/audit", lateToken, null);
        Assert.Equal(HttpStatusCode.Unauthorized, ended.StatusCode);
        Assert.Equal([DesktopTokenHandler.SignInEnded], ended.Headers.GetValues(DesktopTokenHandler.SignInHeader));
    }

    // The list is the staff page's: each account with the page's status, and the caller's own marked, on which the page
    // offers no action.
    [Fact]
    public async Task The_staff_list_is_the_staff_pages()
    {
        var self = await apps.CreateStaffAsync("List Admin", StaffRoles.Admin);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, self);
        var invited = await apps.CreateStaffWithoutAuthenticatorAsync("Dr. Half Set Up", StaffRoles.Clinician);
        var page = await (await SignInAsync(apps.OnPrem, self)).Client.GetStringAsync("/admin/staff", Cancel);

        var staff = await ReadAsync<List<StaffMember>>(await SendAsync(apps.OnPrem, HttpMethod.Get, $"{Admin}/staff", token, null));

        Assert.Equal(Count(page, "Desktop sign-ins</a>"), staff.Count);
        foreach (var member in staff)
        {
            Assert.Contains($"<td class=\"sc-table__fit\">{WebUtility.HtmlEncode(member.DisplayName)}</td>", page);
            Assert.Contains($"<td>{WebUtility.HtmlEncode(member.Status)}</td>", page);
        }

        var own = Assert.Single(staff, m => m.Own);
        Assert.Equal(self.Id, own.Id);
        Assert.Equal(("Active", true, true, false), (own.Status, own.SetUp, own.Authenticator, own.Disabled));
        Assert.Equal([StaffRoles.Admin], own.Roles);
        var half = Assert.Single(staff, m => m.Id == invited.Id);
        Assert.Equal(("Authenticator not set up", false), (half.Status, half.Authenticator));
    }

    // A new account answers its setup link once, as the page shows it, and the link sets the person's password; the
    // form's rules refuse what the page refuses, with its words.
    [Fact]
    public async Task A_new_account_answers_its_setup_link_which_works()
    {
        var adminAccount = await apps.CreateStaffAsync("Creating Admin", StaffRoles.Admin);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, adminAccount);
        var email = WebApps.NewEmail();

        var created = await ReadAsync<SetupLink>(await SendAsync(apps.OnPrem, HttpMethod.Post, $"{Admin}/staff", token,
            new { email, displayName = "Dr. Desktop Invited", clinician = true, admin = false }));

        Assert.StartsWith("https://", created.Link);
        Assert.Contains($"/sign-in/setup?user={created.Id}&token=", created.Link);
        Assert.Equal(1, await apps.AuditEventsAsync(AuditActions.StaffInvited, actorId: adminAccount.Id));
        var client = Client(apps.OnPrem, new CookieContainer());
        var setupPath = new Uri(created.Link).PathAndQuery;
        const string password = "chosen-from-the-desktop-link";
        using (var setUp = await PostFormAsync(client, setupPath, setupPath, ("Input.Password", password), ("Input.Confirm", password)))
        {
            Assert.Contains("Password set.", await Browser.ReadAsync(setUp));
        }

        using (var signIn = await PostFormAsync(client, "/sign-in", "/sign-in", ("Input.Email", email), ("Input.Password", password)))
        {
            Assert.Equal("/sign-in/enroll", PathOf(signIn));
        }

        using var invalid = await SendAsync(apps.OnPrem, HttpMethod.Post, $"{Admin}/staff", token, new { email = "not-an-email", displayName = "", clinician = false, admin = false });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var errors = (await invalid.Content.ReadFromJsonAsync<JsonElement>(JsonSerializerOptions.Web, Cancel)).GetProperty("errors");
        Assert.Equal("Email must be in the format name@example.com.", errors.GetProperty("email")[0].GetString());
        Assert.Equal("Display name is required.", errors.GetProperty("displayName")[0].GetString());
        Assert.Equal("Select at least one role.", errors.GetProperty("roles")[0].GetString());

        using var taken = await SendAsync(apps.OnPrem, HttpMethod.Post, $"{Admin}/staff", token, new { email, displayName = "Dr. Again", clinician = true, admin = false });
        Assert.Equal(HttpStatusCode.BadRequest, taken.StatusCode);
        var takenErrors = (await taken.Content.ReadFromJsonAsync<JsonElement>(JsonSerializerOptions.Web, Cancel)).GetProperty("errors");
        Assert.Equal("Email is already in use.", takenErrors.GetProperty("email")[0].GetString());
        Assert.Equal(1, await apps.AuditEventsAsync(AuditActions.StaffInvited, actorId: adminAccount.Id));
    }

    // Creating, a new setup link, an authenticator reset, disabling and enabling, done once on the page and once from
    // the desktop, each to an account of its own: the same audit rows, by the administrator who acted, and the same
    // words.
    [Fact]
    public async Task The_staff_actions_do_what_the_pages_do_and_record_the_same()
    {
        var webAdmin = await apps.CreateStaffAsync("Web Staff Admin", StaffRoles.Admin);
        var desktopAdmin = await apps.CreateStaffAsync("Desktop Staff Admin", StaffRoles.Admin);
        var web = await SignInAsync(apps.OnPrem, webAdmin);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, desktopAdmin);
        var onWeb = await apps.CreateStaffAsync("Dr. Web Target", StaffRoles.Clinician);
        var onDesktop = await apps.CreateStaffAsync("Dr. Desktop Target", StaffRoles.Clinician);
        var desktopTargetToken = await apps.DesktopSignInAsync(apps.OnPrem, onDesktop);
        var since = DateTimeOffset.UtcNow;

        using (var created = await PostFormAsync(web.Client, "/admin/staff", "/admin/staff",
            ("Input.Email", WebApps.NewEmail()), ("Input.DisplayName", "Dr. Web Invited"), ("Input.Clinician", "true")))
        {
            Assert.Contains("Account created.", await Browser.ReadAsync(created));
        }

        await ReadAsync<SetupLink>(await SendAsync(apps.OnPrem, HttpMethod.Post, $"{Admin}/staff", token,
            new { email = WebApps.NewEmail(), displayName = "Dr. Desktop Invited Too", clinician = true, admin = false }));

        foreach (var (handler, route) in new[] { ("Reissue", "setup-link"), ("ResetAuthenticator", "reset-authenticator"), ("Disable", "disable"), ("Enable", "enable") })
        {
            using var page = await PostFormAsync(web.Client, $"/admin/staff?handler={handler}", "/admin/staff", ("id", onWeb.Id));
            var html = await Browser.ReadAsync(page);
            using var answered = await SendAsync(apps.OnPrem, HttpMethod.Post, $"{Admin}/staff/{onDesktop.Id}/{route}", token, null);
            Assert.Equal(HttpStatusCode.OK, answered.StatusCode);
            if (route == "setup-link")
            {
                var link = await ReadAsync<SetupLink>(answered);
                Assert.Equal(onDesktop.Id, link.Id);
                Assert.Contains($"/sign-in/setup?user={onDesktop.Id}&token=", link.Link);
                Assert.Contains($"/sign-in/setup?user={onWeb.Id}&amp;token=", html);
            }
            else
            {
                var message = (await ReadAsync<AdminDone>(answered)).Message;
                Assert.Contains(WebUtility.HtmlEncode(message.Replace("Dr. Desktop Target", "Dr. Web Target")), html);
            }
        }

        Assert.Equal(await RowsAsync(webAdmin.Id, onWeb.Id, since), await RowsAsync(desktopAdmin.Id, onDesktop.Id, since));
        Assert.Equal(
            [
                $"{AuditActions.StaffInvited} staff_users other - onprem", $"{AuditActions.PasswordReset} staff_users target - onprem",
                $"{AuditActions.AuthenticatorReset} staff_users target - onprem", $"{AuditActions.AccountDisabled} staff_users target - onprem",
                $"{AuditActions.AccountEnabled} staff_users target - onprem",
            ],
            await RowsAsync(desktopAdmin.Id, onDesktop.Id, since));
        // The disabled account's desktop sign-in ended, as from the page.
        using var ended = await SendAsync(apps.OnPrem, HttpMethod.Get, "/api/sync/quick-texts?since=0", desktopTargetToken, null);
        Assert.Equal(HttpStatusCode.Unauthorized, ended.StatusCode);
    }

    // An administrator acts on no account of their own, and on no account that doesn't exist: the page's words, and
    // nothing recorded or changed.
    [Fact]
    public async Task An_administrator_cannot_act_on_their_own_account_or_one_that_doesnt_exist()
    {
        var self = await apps.CreateStaffAsync("Self Desktop Admin", StaffRoles.Admin);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, self);
        var since = DateTimeOffset.UtcNow;

        foreach (var id in new[] { self.Id, Guid.CreateVersion7() })
        {
            foreach (var route in new[] { "disable", "enable", "setup-link", "reset-authenticator" })
            {
                using var refused = await SendAsync(apps.OnPrem, HttpMethod.Post, $"{Admin}/staff/{id}/{route}", token, null);
                Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
                Assert.Equal(StaffAccounts.NotYoursToChange, await ProblemAsync(refused));
            }
        }

        Assert.Empty(await RowsAsync(self.Id, self.Id, since));
        using var still = await SendAsync(apps.OnPrem, HttpMethod.Get, $"{Admin}/staff", token, null);
        Assert.Equal(HttpStatusCode.OK, still.StatusCode);
        using var unknown = await SendAsync(apps.OnPrem, HttpMethod.Get, $"{Admin}/staff/{Guid.CreateVersion7()}/desktop-sign-ins", token, null);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    // The desktop sign-ins page's count and words, then the revocation: recorded as from the page, and each revoked token
    // answers with the wipe marker. An administrator's own may be revoked too.
    [Fact]
    public async Task Revoking_desktop_sign_ins_wipes_as_from_the_page()
    {
        var adminAccount = await apps.CreateStaffAsync("Wipe Desktop Admin", StaffRoles.Admin);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, adminAccount);
        var lost = await apps.CreateStaffAsync("Dr. Lost Laptop", StaffRoles.Clinician);
        string[] tokens = [await apps.DesktopSignInAsync(apps.OnPrem, lost), await apps.DesktopSignInAsync(apps.OnPrem, lost)];
        var page = await (await SignInAsync(apps.OnPrem, adminAccount)).Client.GetStringAsync($"/admin/staff/{lost.Id}/desktop", Cancel);

        var summary = await ReadAsync<DesktopSignInsSummary>(await SendAsync(apps.OnPrem, HttpMethod.Get, $"{Admin}/staff/{lost.Id}/desktop-sign-ins", token, null));

        Assert.Equal((lost.Id, "Dr. Lost Laptop", 2, (string?)null), (summary.Id, summary.DisplayName, summary.Unended, summary.NotNow));
        Assert.Contains("Dr. Lost Laptop has 2 active desktop sign-ins.", page);
        Assert.Contains(WebUtility.HtmlEncode(summary.WhatIsLost), page);
        Assert.Contains(WebUtility.HtmlEncode(summary.RevokeNow), page);

        var revoked = await ReadAsync<DesktopSignInsRevoked>(await SendAsync(apps.OnPrem, HttpMethod.Post, $"{Admin}/staff/{lost.Id}/desktop-sign-ins/revoke", token, null));
        Assert.Equal(2, revoked.Revoked);
        Assert.StartsWith("Dr. Lost Laptop's desktop sign-ins are revoked.", revoked.Message);
        Assert.Equal(
            ["{\"client\": \"desktop\", \"sessions\": 2}"],
            await apps.QueryAsync("SELECT details::text FROM ehr.audit_events WHERE action = @a AND actor_id = @b AND row_id = @c",
                ("a", AuditActions.DesktopRevoked), ("b", adminAccount.Id), ("c", lost.Id)));
        foreach (var gone in tokens)
        {
            using var refused = await SendAsync(apps.OnPrem, HttpMethod.Get, "/api/sync/quick-texts?since=0", gone, null);
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
            Assert.Equal([DesktopTokenHandler.Revoked], refused.Headers.GetValues(DesktopTokenHandler.SignInHeader));
        }

        var none = await ReadAsync<DesktopSignInsRevoked>(await SendAsync(apps.OnPrem, HttpMethod.Post, $"{Admin}/staff/{lost.Id}/desktop-sign-ins/revoke", token, null));
        Assert.Equal((0, "Dr. Lost Laptop had no desktop sign-in to revoke."), (none.Revoked, none.Message));

        // Their own: this token too is revoked, and says so.
        var own = await ReadAsync<DesktopSignInsRevoked>(await SendAsync(apps.OnPrem, HttpMethod.Post, $"{Admin}/staff/{adminAccount.Id}/desktop-sign-ins/revoke", token, null));
        Assert.Equal(1, own.Revoked);
        using var self = await SendAsync(apps.OnPrem, HttpMethod.Get, $"{Admin}/staff", token, null);
        Assert.Equal([DesktopTokenHandler.Revoked], self.Headers.GetValues(DesktopTokenHandler.SignInHeader));
    }

    // The audit route answers the audit page's rows for the same filter: the emergency access flagged for review with its
    // reason, the fields a change to patient data changed, and never a value of patient data; a desktop sign-in keeps its
    // details. The same off-site.
    [Fact]
    public async Task The_audit_log_is_the_audit_pages_and_holds_no_clinical_text()
    {
        const string reason = "Synthetic: called in to cover the ward overnight.";
        var clinician = await apps.CreateStaffAsync("Dr. Audit Fields", StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", "Desktop-audited");
        await apps.AssignAsync(clinician, patient);
        var session = await SignInAsync(apps.OnPrem, clinician);
        using (var added = await ChartListTests.SaveAsync(session.Client, patient, "diagnoses", null, ("Name", "Essential (primary) hypertension"), ("Status", "active")))
        {
            await Browser.ReadAsync(added);
        }

        var called = await SignInAsync(apps.OnPrem, await apps.CreateStaffAsync("Dr. Audit Called In", StaffRoles.Clinician));
        using (var opened = await PostFormAsync(called.Client, $"/patients/{patient}/reason", $"/patients/{patient}/reason", ("Reason", reason)))
        {
            await Browser.ReadAsync(opened);
        }

        await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        var adminAccount = await apps.CreateStaffAsync("Desktop Field Reader", StaffRoles.Admin);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, adminAccount);
        var page = await (await SignInAsync(apps.OnPrem, adminAccount)).Client.GetStringAsync($"/admin/audit?Patient={patient}", Cancel);

        foreach (var site in new[] { apps.OnPrem, apps.Cloud })
        {
            using var response = await SendAsync(site, HttpMethod.Get, $"{Admin}/audit?patient={patient}", token, null);
            var text = await response.Content.ReadAsStringAsync(Cancel);
            Assert.DoesNotContain("hypertension", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("I10", text);
            var log = JsonSerializer.Deserialize<AuditLogPage>(text, JsonSerializerOptions.Web)!;
            Assert.Equal(Count(page, "<tr"), log.Events.Count + 1);
            Assert.All(log.Events, e => Assert.Equal(patient, e.PatientId));
            Assert.Contains(log.Events, e => e.Fields == "clinical_status, code, display, id, patient_id, sensitive");
            foreach (var e in log.Events.Where(e => e.Fields is not null))
            {
                Assert.Contains($"data-audit-fields>{e.Fields}</span>", page);
            }

            var glass = Assert.Single(log.Events, e => e.Action == AuditActions.BreakGlass);
            Assert.Equal((reason, "Break the glass", "Dr. Audit Called In"), (glass.Reason, glass.ActionName, glass.Actor.Split(" (")[0]));
            Assert.NotNull(glass.Access);
            Assert.Null(glass.Access.Outcome);
            Assert.Contains($"/admin/emergency-access/{glass.Access.Id}", page);
            Assert.Contains(log.Actions, a => a.Value == AuditActions.BreakGlass && a.Name == "Break the glass");
            Assert.Contains(log.Staff, s => s.Value == adminAccount.Id.ToString());
        }

        var waiting = await ReadAsync<AuditLogPage>(await SendAsync(apps.OnPrem, HttpMethod.Get, $"{Admin}/audit?patient={patient}&review=waiting", token, null));
        Assert.Equal([AuditActions.BreakGlass], waiting.Events.Select(e => e.Action));
        var signIns = await ReadAsync<AuditLogPage>(await SendAsync(apps.OnPrem, HttpMethod.Get, $"{Admin}/audit?actor={clinician.Id}&action={AuditActions.SignIn}", token, null));
        Assert.Contains(signIns.Events, e => e.Details?.Contains("test desktop") == true);
    }

    // The audit route's filters each narrow the page, and its paging continues: a second page with `before` holds the
    // older events, none of the first's; a page before everything is empty, not an error.
    [Fact]
    public async Task The_audit_logs_filters_narrow_it_and_its_pages_continue()
    {
        var reader = await apps.CreateStaffAsync("Dr. Audit Pages", StaffRoles.Clinician);
        var other = await apps.CreateStaffAsync("Dr. Audit Other", StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", "Desktop-paged");
        // As the superuser, the way a seed would: 105 chart reads by one clinician and 3 offline reads by another.
        await apps.QueryAsync(
            """
            INSERT INTO ehr.audit_events (id, occurred_at, actor_id, action, table_name, row_id, patient_id, source, part)
            SELECT gen_random_uuid(), now() - g * interval '1 second', CASE WHEN g <= 105 THEN @reader ELSE @other END, 'read', 'patients', @patient,
                @patient, 'onprem', CASE WHEN g <= 105 THEN 'chart' ELSE 'offline' END
            FROM generate_series(1, 108) g RETURNING id
            """,
            ("reader", reader.Id), ("other", other.Id), ("patient", patient));
        var token = await apps.DesktopSignInAsync(apps.OnPrem, await apps.CreateStaffAsync("Desktop Page Reader", StaffRoles.Admin));
        async Task<AuditLogPage> PageAsync(string query) =>
            await ReadAsync<AuditLogPage>(await SendAsync(apps.OnPrem, HttpMethod.Get, $"{Admin}/audit?patient={patient}{query}", token, null));

        // Besides those, the patient's own row was recorded as it was inserted.
        var total = int.Parse((await apps.QueryAsync("SELECT count(*)::text FROM ehr.audit_events WHERE patient_id = @p", ("p", patient))).Single(),
            System.Globalization.CultureInfo.InvariantCulture);
        var first = await PageAsync("");
        Assert.Equal((100, true), (first.Events.Count, first.More));
        Assert.All(first.Events, e => Assert.Equal(patient, e.PatientId));
        var second = await PageAsync($"&before={Uri.EscapeDataString(first.OlderBefore!.Value.ToString("O"))}");
        Assert.Equal((total - 100, false), (second.Events.Count, second.More));
        Assert.True(total >= 108);
        Assert.Empty(first.Events.Select(e => e.Id).Intersect(second.Events.Select(e => e.Id)));

        Assert.Equal(3, (await PageAsync($"&actor={other.Id}")).Events.Count);
        Assert.Equal(3, (await PageAsync("&part=offline")).Events.Count);
        Assert.Equal(100, (await PageAsync($"&actor={reader.Id}&part=chart")).Events.Count);
        Assert.Empty((await PageAsync($"&action={AuditActions.Update}")).Events);
        Assert.Empty((await PageAsync("&flagged=true")).Events);
        Assert.Empty((await PageAsync("&review=waiting")).Events);
        var tomorrow = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var yesterday = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-2).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Empty((await PageAsync($"&from={tomorrow}")).Events);
        Assert.Empty((await PageAsync($"&to={yesterday}")).Events);

        var beforeEverything = await PageAsync("&before=2000-01-01T00:00:00Z");
        Assert.Equal((0, false), (beforeEverything.Events.Count, beforeEverything.More));
    }

    // A disabled administrator's token, issued before, is refused at the next call.
    [Fact]
    public async Task A_disabled_administrators_token_is_refused_at_the_next_call()
    {
        var leaving = await apps.CreateStaffAsync("Leaving Admin", StaffRoles.Admin);
        var leavingToken = await apps.DesktopSignInAsync(apps.OnPrem, leaving);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, await apps.CreateStaffAsync("Disabling Admin", StaffRoles.Admin));
        using (var before = await SendAsync(apps.OnPrem, HttpMethod.Get, $"{Admin}/staff", leavingToken, null))
        {
            Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        }

        await ReadAsync<AdminDone>(await SendAsync(apps.OnPrem, HttpMethod.Post, $"{Admin}/staff/{leaving.Id}/disable", token, null));

        foreach (var site in new[] { apps.OnPrem, apps.Cloud })
        {
            using var refused = await SendAsync(site, HttpMethod.Get, $"{Admin}/staff", leavingToken, null);
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        }
    }

    // The review page's access and its review, from the desktop: what the page shows, the review saved as the page saves
    // it, recorded the same, and every refusal in the page's words with nothing saved.
    [Fact]
    public async Task An_emergency_access_is_shown_and_reviewed_as_on_its_page()
    {
        var webAdmin = await apps.CreateStaffAsync("Web Reviewer", StaffRoles.Admin);
        var desktopAdmin = await apps.CreateStaffAsync("Desktop Reviewer", StaffRoles.Admin);
        var web = await SignInAsync(apps.OnPrem, webAdmin);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, desktopAdmin);
        var onWeb = await GrantAsync(apps, "Dr. Web Reviewed");
        var onDesktop = await GrantAsync(apps, "Dr. Desktop Reviewed");
        await EndAsync(apps, onWeb.Id);

        // Still in force: shown, and refused as the page refuses it.
        var inForce = await ReadAsync<EmergencyAccessView>(await SendAsync(apps.OnPrem, HttpMethod.Get, $"{Admin}/emergency-access/{onDesktop.Id}", token, null));
        Assert.False(inForce.Ended);
        using (var early = await SendAsync(apps.OnPrem, HttpMethod.Post, $"{Admin}/emergency-access/{onDesktop.Id}/review", token,
            new { outcome = EmergencyAccessOutcomes.Appropriate, note = Note }))
        {
            Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
            Assert.Equal("This access is still in force. Review it once it ends.", await ProblemAsync(early));
        }

        await EndAsync(apps, onDesktop.Id);
        var html = await web.Client.GetStringAsync($"/admin/emergency-access/{onDesktop.Id}", Cancel);
        var access = await ReadAsync<EmergencyAccessView>(await SendAsync(apps.OnPrem, HttpMethod.Get, $"{Admin}/emergency-access/{onDesktop.Id}", token, null));
        Assert.Equal((onDesktop.Patient, onDesktop.Clinician.Id, Reason, true, false, (string?)null), (access.PatientId, access.ClinicianId, access.Reason, access.Ended, access.Own, access.NotNow));
        Assert.Contains(WebUtility.HtmlEncode(access.Clinician), html);
        Assert.Contains(WebUtility.HtmlEncode(access.Reason), html);
        Assert.Contains(access.PatientId.ToString(), html);
        Assert.Equal(Count(html, "<tr>") - 1, access.Events.Count);
        Assert.All(access.Events, e => Assert.Contains($"<td>{WebUtility.HtmlEncode(e.ActionName)}</td>", html));
        Assert.DoesNotContain("Reviewedchart", JsonSerializer.Serialize(access));

        // The form's rules, then the review.
        using (var invalid = await SendAsync(apps.OnPrem, HttpMethod.Post, $"{Admin}/emergency-access/{onDesktop.Id}/review", token, new { note = "short" }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            var errors = (await invalid.Content.ReadFromJsonAsync<JsonElement>(JsonSerializerOptions.Web, Cancel)).GetProperty("errors");
            Assert.Equal("Select whether it was appropriate.", errors.GetProperty("outcome")[0].GetString());
            Assert.Equal("Note must be 10 to 500 characters.", errors.GetProperty("note")[0].GetString());
        }

        var since = DateTimeOffset.UtcNow;
        using (var reviewedOnWeb = await ReviewAsync(web.Client, onWeb.Id, EmergencyAccessOutcomes.Appropriate, Note))
        {
            Assert.Contains("data-review-saved", await Browser.ReadAsync(reviewedOnWeb));
        }

        var reviewed = await ReadAsync<EmergencyAccessView>(await SendAsync(apps.OnPrem, HttpMethod.Post, $"{Admin}/emergency-access/{onDesktop.Id}/review", token,
            new { outcome = EmergencyAccessOutcomes.Appropriate, note = $"  {Note}  " }));
        Assert.Equal((EmergencyAccessOutcomes.Appropriate, Note), (reviewed.Review!.Outcome, reviewed.Review.Note));
        Assert.StartsWith("Desktop Reviewer (", reviewed.Review.Reviewer);
        Assert.Equal([$"{desktopAdmin.Id} appropriate {Note}"], await ReviewsAsync(apps, onDesktop.Id));
        Assert.All((await ItemsAsync(apps, onDesktop.Id)).Values, Assert.True);
        Assert.Equal(await ShapesAsync(webAdmin.Id, since), await ShapesAsync(desktopAdmin.Id, since));

        // Twice, an unknown access, and their own: refused, nothing saved.
        using (var twice = await SendAsync(apps.OnPrem, HttpMethod.Post, $"{Admin}/emergency-access/{onDesktop.Id}/review", token,
            new { outcome = EmergencyAccessOutcomes.NotAppropriate, note = Note }))
        {
            Assert.Equal(HttpStatusCode.Conflict, twice.StatusCode);
            Assert.Equal("Someone reviewed this access first.", await ProblemAsync(twice));
        }

        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Post })
        {
            using var unknown = await SendAsync(apps.OnPrem, method, $"{Admin}/emergency-access/{Guid.CreateVersion7()}{(method == HttpMethod.Post ? "/review" : "")}",
                token, new { outcome = EmergencyAccessOutcomes.Appropriate, note = Note });
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        }

        var both = await apps.CreateStaffAsync("Dr. Admin Both", StaffRoles.Admin, StaffRoles.Clinician);
        var theirs = await GrantAsync(apps, "", clinician: both);
        await EndAsync(apps, theirs.Id);
        var bothToken = await apps.DesktopSignInAsync(apps.OnPrem, both);
        Assert.True((await ReadAsync<EmergencyAccessView>(await SendAsync(apps.OnPrem, HttpMethod.Get, $"{Admin}/emergency-access/{theirs.Id}", bothToken, null))).Own);
        using (var own = await SendAsync(apps.OnPrem, HttpMethod.Post, $"{Admin}/emergency-access/{theirs.Id}/review", bothToken,
            new { outcome = EmergencyAccessOutcomes.Appropriate, note = Note }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, own.StatusCode);
            Assert.Equal("This is your own access. Another administrator reviews it.", await ProblemAsync(own));
        }

        Assert.Empty(await ReviewsAsync(apps, theirs.Id));
    }

    // The administrator's inbox as the Inbox page builds it for them: the emergency access to review, by its patient's
    // ID and the way to its review, and no read recorded.
    [Fact]
    public async Task The_inbox_is_the_inbox_pages_for_an_administrator()
    {
        var adminAccount = await apps.CreateStaffAsync("Inbox Desktop Admin", StaffRoles.Admin);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, adminAccount);
        var access = await GrantAsync(apps, "Dr. Inbox Glass");
        var page = await (await SignInAsync(apps.OnPrem, adminAccount)).Client.GetStringAsync("/inbox", Cancel);

        var inbox = await ReadAsync<AdminInbox>(await SendAsync(apps.OnPrem, HttpMethod.Get, $"{Admin}/inbox", token, null));

        Assert.Equal(Count(page, "data-inbox-item="), inbox.Items.Count);
        Assert.Equal("UTC", inbox.ClinicTimeZone);
        var item = Assert.Single(inbox.Items, i => i.EmergencyAccessId == access.Id);
        Assert.Equal(("Break the glass to review", access.Patient), (item.KindName, item.PatientId));
        Assert.Contains(WebUtility.HtmlEncode(item.Summary), page);
        Assert.Contains($"<td class=\"sc-table__id\">{access.Patient}</td>", page);
        Assert.Contains($"/admin/emergency-access/{access.Id}", page);
        Assert.Equal(0, await apps.AuditEventsAsync(AuditActions.Read, actorId: adminAccount.Id));

        await EndAsync(apps, access.Id);
        using (var reviewed = await SendAsync(apps.OnPrem, HttpMethod.Post, $"{Admin}/emergency-access/{access.Id}/review", token,
            new { outcome = EmergencyAccessOutcomes.Appropriate, note = Note }))
        {
            Assert.Equal(HttpStatusCode.OK, reviewed.StatusCode);
        }

        var done = await ReadAsync<AdminInbox>(await SendAsync(apps.OnPrem, HttpMethod.Get, $"{Admin}/inbox?done=true", token, null));
        Assert.Contains(done.Items, i => i.EmergencyAccessId == access.Id && i.DoneAt is not null);
        Assert.DoesNotContain((await ReadAsync<AdminInbox>(await SendAsync(apps.OnPrem, HttpMethod.Get, $"{Admin}/inbox", token, null))).Items,
            i => i.EmergencyAccessId == access.Id);
    }

    // An administrator who is a clinician too gets their administrator's items alone here, whatever their clinician's
    // inbox holds: patients by ID, no name or MRN anywhere in the answer, and no read recorded. The Inbox page still shows
    // them everything, the patients by name, and records those reads, as before.
    [Fact]
    public async Task An_administrator_who_is_a_clinician_gets_only_the_administrators_items_by_patient_id()
    {
        var dual = await apps.CreateStaffAsync("Dr. Dual Inbox", StaffRoles.Admin, StaffRoles.Clinician);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, dual);
        var patient = await apps.InsertPatientAsync("Synthetic", "Dualinboxed");
        await apps.AssignAsync(dual, patient);
        var result = await InboxTests.AddAsync(apps, dual.Id, "Results are in", patient, InboxItemKind.Result);
        var message = await InboxTests.AddAsync(apps, dual.Id, "A message from the patient", patient, InboxItemKind.Message);
        var unrouted = await InboxTests.AddAsync(apps, dual.Id, "Results are in, and no clinician can receive them", patient, InboxItemKind.UnroutedResult);
        var access = await GrantAsync(apps, "Dr. Dual Glass");

        using var response = await SendAsync(apps.OnPrem, HttpMethod.Get, $"{Admin}/inbox", token, null);
        var text = await response.Content.ReadAsStringAsync(Cancel);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var inbox = JsonSerializer.Deserialize<AdminInbox>(text, JsonSerializerOptions.Web)!;
        Assert.Equal([InboxItemKind.EmergencyAccessReview, InboxItemKind.UnroutedResult], inbox.Items.Select(i => i.Kind).Order());
        Assert.Contains(inbox.Items, i => i.Id == unrouted && i.PatientId == patient);
        Assert.Contains(inbox.Items, i => i.EmergencyAccessId == access.Id && i.PatientId == access.Patient);
        Assert.DoesNotContain(inbox.Items, i => i.Id == result || i.Id == message);
        Assert.False(inbox.More);
        // The tests' MRNs are the end of the patient's ID (WebApps.MrnOf), so the MRN is looked for as a field.
        foreach (var named in new[] { "Dualinboxed", "Reviewedchart", "patientName", "patientMrn", "mrn" })
        {
            Assert.DoesNotContain(named, text, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(0, await apps.AuditEventsAsync(AuditActions.Read, actorId: dual.Id));
        var done = await ReadAsync<AdminInbox>(await SendAsync(apps.OnPrem, HttpMethod.Get, $"{Admin}/inbox?done=true", token, null));
        Assert.Empty(done.Items);

        // The web Inbox page, for the same account, as before: every item, the patient by name, and the reads recorded.
        var page = await (await SignInAsync(apps.OnPrem, dual)).Client.GetStringAsync("/inbox", Cancel);
        Assert.Equal(4, Count(page, "data-inbox-item="));
        Assert.Contains("Dualinboxed, Synthetic", page);
        Assert.Contains("Reviewedchart, Synthetic", page);
        Assert.True(await apps.AuditEventsAsync(AuditActions.Read, actorId: dual.Id, patientId: patient) > 0);
    }

    // Off-site the reads come from the cloud app's copy and the writes cross to the clinic's server; with it cut off the
    // reads still answer, the two pages that hide their form saying why, and the writes are refused with a Refusal,
    // nothing saved or recorded.
    [Fact]
    public async Task Off_site_reads_answer_and_writes_are_forwarded_or_refused()
    {
        var adminAccount = await apps.CreateStaffAsync("Remote Desktop Admin", StaffRoles.Admin);
        var token = await apps.DesktopSignInAsync(apps.Cloud, adminAccount);
        var target = await apps.CreateStaffAsync("Dr. Remote Target", StaffRoles.Clinician);
        var access = await GrantAsync(apps, "Dr. Remote Glass");
        await EndAsync(apps, access.Id);

        foreach (var (method, path, body) in Routes(target.Id, access.Id))
        {
            var forwarded = apps.Forwarded.Count;
            using var answered = await SendAsync(apps.Cloud, method, path, token, body);
            Assert.True(answered.StatusCode == HttpStatusCode.OK, $"{method} {path}: {(int)answered.StatusCode}");
            Assert.Equal(method == HttpMethod.Post ? [$"POST {path}"] : [], apps.Forwarded.Skip(forwarded).ToArray());
        }

        Assert.Equal(1, await apps.AuditEventsAsync(AuditActions.AccountDisabled, actorId: adminAccount.Id, source: AuditSources.OnPrem));
        Assert.StartsWith($"{adminAccount.Id} appropriate", (await ReviewsAsync(apps, access.Id)).Single());

        var other = await GrantAsync(apps, "Dr. Remote Glass Again");
        await EndAsync(apps, other.Id);
        var since = DateTimeOffset.UtcNow;
        foreach (var (method, path, body) in Routes(target.Id, other.Id))
        {
            using var response = await SendAsync(apps.CloudCutOff, method, path, token, body);
            if (method == HttpMethod.Get)
            {
                Assert.True(response.StatusCode == HttpStatusCode.OK, $"{method} {path}: {(int)response.StatusCode}");
            }
            else
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                Assert.Equal("Not saved. The clinic's server can't be reached.", await ProblemAsync(response));
            }
        }

        // The page says why only when there is a sign-in to revoke.
        var laptop = await apps.CreateStaffAsync("Dr. Remote Laptop", StaffRoles.Clinician);
        await apps.DesktopSignInAsync(apps.OnPrem, laptop);
        var summary = await ReadAsync<DesktopSignInsSummary>(await SendAsync(apps.CloudCutOff, HttpMethod.Get, $"{Admin}/staff/{laptop.Id}/desktop-sign-ins", token, null));
        Assert.Equal("Revoking needs the clinic's server.", summary.NotNow);
        var review = await ReadAsync<EmergencyAccessView>(await SendAsync(apps.CloudCutOff, HttpMethod.Get, $"{Admin}/emergency-access/{other.Id}", token, null));
        Assert.Equal("Marking an access reviewed needs the clinic's server.", review.NotNow);
        // The pages say the same, cut off.
        var cut = await SignInAsync(apps.Cloud, adminAccount);
        Assert.Contains(review.NotNow!, await Client(apps.CloudCutOff, cut.Jar).GetStringAsync($"/admin/emergency-access/{other.Id}", Cancel));
        Assert.Contains(summary.NotNow!, await Client(apps.CloudCutOff, cut.Jar).GetStringAsync($"/admin/staff/{laptop.Id}/desktop", Cancel));
        Assert.Empty(await ReviewsAsync(apps, other.Id));
        Assert.Empty(await apps.QueryAsync("SELECT action FROM ehr.audit_events WHERE actor_id = @a AND occurred_at >= @s AND action <> 'sign_in'",
            ("a", adminAccount.Id), ("s", since)));
    }

    // The audit rows the administrator recorded since a moment, but for their sign-ins, as "action table row details
    // source", the row "target" when it is the account acted on and "other" otherwise.
    async Task<List<string>> RowsAsync(Guid administrator, Guid target, DateTimeOffset since) => await apps.QueryAsync(
        """
        SELECT action || ' ' || coalesce(table_name, '-') || ' ' || CASE WHEN row_id = @t THEN 'target' WHEN row_id IS NULL THEN '-' ELSE 'other' END
            || ' ' || coalesce(details::text, '-') || ' ' || source
        FROM ehr.audit_events WHERE actor_id = @a AND occurred_at >= @s AND action NOT IN ('sign_in', 'mfa_verified')
        ORDER BY occurred_at, id
        """,
        ("a", administrator), ("t", target), ("s", since));

    // The same, by action and table alone, for a review's rows, whose rows are each its own.
    async Task<List<string>> ShapesAsync(Guid administrator, DateTimeOffset since) => await apps.QueryAsync(
        """
        SELECT action || ' ' || coalesce(table_name, '-') || ' ' || source FROM ehr.audit_events
        WHERE actor_id = @a AND occurred_at >= @s AND action NOT IN ('sign_in', 'mfa_verified') ORDER BY occurred_at, id
        """,
        ("a", administrator), ("s", since));

    static int Count(string text, string part) => (text.Length - text.Replace(part, "", StringComparison.Ordinal).Length) / part.Length;

    static Task<HttpResponseMessage> SendAsync(WebApplicationFactory<Program> app, HttpMethod method, string path, string? token, object? body) =>
        SendAsync(CreateClient(app), method, path, token, body);

    static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, string? token, object? body)
    {
        using var request = new HttpRequestMessage(method, path)
        {
            Content = body is null ? null : JsonContent.Create(body, options: JsonSerializerOptions.Web),
        };
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await client.SendAsync(request, Cancel);
    }

    static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        using (response)
        {
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Cancel)}");
            return (await response.Content.ReadFromJsonAsync<T>(JsonSerializerOptions.Web, Cancel))!;
        }
    }

    static async Task<string> ProblemAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<Refusal>(JsonSerializerOptions.Web, Cancel))!.Problem;
}
