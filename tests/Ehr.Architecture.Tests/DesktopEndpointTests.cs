using Ehr.Domain.Accounts;
using Ehr.Domain.Authorization;
using Ehr.Web.Api.Desktop;
using Ehr.Web.Api.Sync;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ehr.Architecture.Tests;

// The desktop app's API (Ehr.Web's Api/Desktop and Api/Sync) as it is mapped. Every endpoint but the sign-in and the
// updates, which are anonymous, takes only policies of the desktop's token. Every route under /api/desktop is a
// clinician's patient data, and takes DesktopClinician, a clinician's token only, unless it is listed here as not: the
// sign-in and the updates, the lock and sign-out and the app bar's inbox count, which either token may use (the count
// takes the Desktop policy alone), and the administration under /api/desktop/admin, which takes DesktopAdmin, an
// administrator's token only, and nothing else does. Quick text sync, under /api/sync, takes neither. So a route added under /api/desktop is checked as patient data until someone decides
// otherwise here. Everything but the sign-in, the lock and sign-out refuses a build older than the minimum
// (DesktopVersionFilter, marked by DesktopVersionRequired). A route added without these turns this red.
public class DesktopEndpointTests
{
    // Anonymous: the sign-in, and the updates, which a copy signed out or wiped fetches too.
    static readonly string[] Anonymous = ["/api/desktop/sign-in", "/api/desktop/updates/files/{name}", "/api/desktop/updates/{platform}/{version}"];

    // Signed in, and never refused for the version: so an old build's lock opens and it can sign out.
    static readonly string[] Unversioned = ["/api/desktop/unlock", "/api/desktop/sign-out"];

    // Signed in with either role's token, and refused to an old build: the app bar's count of the account's own inbox,
    // which says nothing about any patient (DesktopInboxApi.MapDesktopInboxCount).
    static readonly string[] EitherRole = ["/api/desktop/inbox/count"];

    // Under /api/desktop and not patient data: the anonymous routes, those either token may use, and the administration.
    static readonly string[] NotPatientData = [.. Anonymous, .. Unversioned, .. EitherRole];

    // What the web's admin pages offer: an administrator's token only (DesktopAdmin).
    const string AdministrationPrefix = DesktopAdminApi.Path + "/";

    [Fact]
    public void Every_desktop_endpoint_takes_the_desktop_token_and_each_role_only_its_own_routes()
    {
        var endpoints = new Endpoints();
        endpoints.MapDesktopApi(reportWalPosition: true);
        endpoints.MapQuickTextSync();
        var routes = endpoints.DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>().ToList();
        var policies = new AuthorizationOptions().AddEhrPolicies();

        var problems = new List<string>();
        foreach (var route in routes)
        {
            var path = route.RoutePattern.RawText!;
            var anonymous = route.Metadata.GetMetadata<IAllowAnonymous>() is not null;
            if (Anonymous.Contains(path))
            {
                if (!anonymous)
                {
                    problems.Add($"{path} should be anonymous.");
                }

                continue;
            }

            var named = route.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(data => data.Policy).ToList();
            if (anonymous || named.Count == 0 || named.Any(name => name is null || policies.GetPolicy(name) is not { } policy
                || !policy.AuthenticationSchemes.SequenceEqual([AccountSchemes.Desktop])))
            {
                problems.Add($"{path} takes a policy that isn't the desktop's token's: {string.Join(", ", named)}.");
            }

            var administration = path.StartsWith(AdministrationPrefix, StringComparison.Ordinal);
            var patientData = path.StartsWith("/api/desktop/", StringComparison.Ordinal) && !administration && !NotPatientData.Contains(path);
            if (patientData != named.Contains(EhrPolicies.DesktopClinician))
            {
                problems.Add(patientData ? $"{path} is patient data without DesktopClinician." : $"{path} takes DesktopClinician, which an administrator's token can't pass.");
            }

            if (administration != named.Contains(EhrPolicies.DesktopAdmin))
            {
                problems.Add(administration ? $"{path} is the administration without DesktopAdmin." : $"{path} takes DesktopAdmin, which a clinician's token can't pass.");
            }

            if (EitherRole.Contains(path) && !named.SequenceEqual([EhrPolicies.Desktop]))
            {
                problems.Add($"{path} is either role's and should take the Desktop policy alone: {string.Join(", ", named)}.");
            }

            if (!Unversioned.Contains(path) && route.Metadata.GetMetadata<DesktopVersionRequired>() is null)
            {
                problems.Add($"{path} isn't refused to a build older than the minimum (RequireDesktopVersion).");
            }
        }

        foreach (var expected in new[]
        {
            "/api/desktop/patients/{id:guid}/chart", "/api/desktop/patients/{id:guid}/emergency-access", "/api/desktop/patients/{id:guid}/assign",
            "/api/desktop/patients/{id:guid}/unassign", "/api/desktop/offline-panel", "/api/desktop/drafts/pull", "/api/sync/quick-texts/", "/api/desktop/admin/staff",
            "/api/desktop/inbox/", "/api/desktop/inbox/{id:guid}/done", "/api/desktop/inbox/count", "/api/desktop/patients/{id:guid}/messages", "/api/desktop/patients/{id:guid}/messages/{thread:guid}",
            "/api/desktop/patients/{id:guid}/messages/{thread:guid}/reply",
            "/api/desktop/schedule/", "/api/desktop/patients/{patientId:guid}/appointments/{id:guid}", "/api/desktop/patients/{patientId:guid}/appointments/",
            "/api/desktop/patients/{patientId:guid}/appointments/new", "/api/desktop/patients/{patientId:guid}/appointments/{id:guid}/check-in",
            "/api/desktop/patients/{patientId:guid}/appointments/{id:guid}/no-show", "/api/desktop/patients/{patientId:guid}/appointments/{id:guid}/reschedule",
            "/api/desktop/patients/{patientId:guid}/appointments/{id:guid}/cancel",
        })
        {
            Assert.Contains(routes, route => route.RoutePattern.RawText == expected);
        }

        Assert.All(routes, route => Assert.Matches("^/api/(desktop|sync)/", route.RoutePattern.RawText!));
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    // Enough of an app to map the endpoints and read what they carry. Nothing is ever resolved from it: the handlers'
    // parameters not bound from the request are taken as services, as the app's would be.
    sealed class Endpoints : IEndpointRouteBuilder, IServiceProvider, IServiceProviderIsService
    {
        public IServiceProvider ServiceProvider => this;

        public ICollection<EndpointDataSource> DataSources { get; } = [];

        public IApplicationBuilder CreateApplicationBuilder() => throw new NotSupportedException();

        public object? GetService(Type serviceType) => serviceType == typeof(IServiceProviderIsService) ? this : null;

        public bool IsService(Type serviceType) => true;
    }
}
