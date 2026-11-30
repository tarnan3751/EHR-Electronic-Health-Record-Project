using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Ehr.Data.Accounts;
using Ehr.Data.Audit;
using Ehr.Web.Api.Desktop;
using Ehr.Web.Forwarding;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Ehr.Web.Tests.Browser;

namespace Ehr.Web.Tests;

// The desktop app sees its own last save off-site, as a browser does (CloudForwardingTests): the cloud app hands it the
// save's WAL position, protected, in the Ehr-Last-Save header rather than a cookie, and until the replica has replayed
// that far the desktop's reads that send it back go to the on-prem app. The tests' cloud app reads the same database as
// the on-prem app, so its "replica" has every real save: a position no WAL reaches (FFFFFFFF/FFFFFFFF) stands for a
// replica that is behind, and 0/0 for one that has caught up, protected as the cloud app protects them.
public class DesktopLastSaveTests(WebApps apps) : IClassFixture<WebApps>
{
    const string LastSave = "Ehr-Last-Save";

    static string Chart(Guid patient) => $"/api/desktop/patients/{patient}/chart";

    static string Assign(Guid patient) => $"/api/desktop/patients/{patient}/assign";

    [Fact]
    public async Task A_desktop_write_straight_to_the_on_prem_app_reports_its_wal_position()
    {
        var (token, patient) = await ClinicianWithPatientAsync("Dr. Desktop Onprem Save", "Onpremsavedesk");

        using var response = await SendAsync(apps.OnPrem, HttpMethod.Post, Assign(patient), token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Matches("^[0-9A-F]+/[0-9A-F]+$", Assert.Single(response.Headers.GetValues("Ehr-Wal-Position")));
        Assert.False(response.Headers.Contains(LastSave));
    }

    [Fact]
    public async Task A_desktop_write_through_the_cloud_is_answered_with_the_protected_position_and_no_cookie()
    {
        var (token, patient) = await ClinicianWithPatientAsync("Dr. Desktop Cloud Save", "Cloudsavedesk");

        using var response = await SendAsync(apps.Cloud, HttpMethod.Post, Assign(patient), token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.Contains("Ehr-Wal-Position"));
        Assert.False(response.Headers.Contains("Set-Cookie"));
        var value = Assert.Single(response.Headers.GetValues(LastSave));
        Assert.DoesNotContain("/", value);
        Assert.True(Cookie.TryUnprotect(value, out var position));
        Assert.Matches("^[0-9A-F]+/[0-9A-F]+$", position);

        // Sent back at once: the tests' copy has the save already, so the cloud answers and says to forget it.
        using var read = await SendAsync(apps.Cloud, HttpMethod.Get, Chart(patient), token, value);
        Assert.Equal(AuditSources.Cloud, (await ChartAsync(read)).Copy.Site);
        Assert.Equal([""], read.Headers.GetValues(LastSave));
    }

    [Fact]
    public async Task A_read_after_a_save_the_replica_lacks_is_answered_and_recorded_once_by_the_on_prem_app()
    {
        var (token, patient) = await ClinicianWithPatientAsync("Dr. Desktop Behind", "Behinddesk");
        var forwarded = apps.Forwarded.Count;

        using var response = await SendAsync(apps.Cloud, HttpMethod.Get, Chart(patient), token, Cookie.Protect("FFFFFFFF/FFFFFFFF"));

        Assert.Equal(AuditSources.OnPrem, (await ChartAsync(response)).Copy.Site);
        Assert.Equal([$"GET {Chart(patient)}"], apps.Forwarded.Skip(forwarded));
        Assert.False(response.Headers.Contains(LastSave), "kept until the replica has the save");
        await apps.ShipCloudAuditAsync();
        Assert.Equal([$"patients offline {AuditSources.OnPrem}"], await ReadsAsync(patient));
    }

    [Fact]
    public async Task Once_the_replica_has_the_save_the_cloud_answers_and_says_to_forget_it()
    {
        var (token, patient) = await ClinicianWithPatientAsync("Dr. Desktop Caught Up", "Caughtupdesk");
        var forwarded = apps.Forwarded.Count;

        using var response = await SendAsync(apps.Cloud, HttpMethod.Get, Chart(patient), token, Cookie.Protect("0/0"));

        Assert.Equal(AuditSources.Cloud, (await ChartAsync(response)).Copy.Site);
        Assert.Empty(apps.Forwarded.Skip(forwarded));
        Assert.Equal([""], response.Headers.GetValues(LastSave));
    }

    // Only a value the cloud app protected counts: an altered one, or a raw position, can't push reads across the WAN.
    [Theory]
    [InlineData("altered")]
    [InlineData("raw")]
    public async Task A_forged_last_save_is_ignored_and_forgotten(string forgery)
    {
        var (token, patient) = await ClinicianWithPatientAsync("Dr. Desktop Forged", "Forgeddesk" + forgery);
        var forwarded = apps.Forwarded.Count;
        var value = forgery == "raw" ? "FFFFFFFF/FFFFFFFF" : Cookie.Protect("FFFFFFFF/FFFFFFFF") + "x";

        using var response = await SendAsync(apps.Cloud, HttpMethod.Get, Chart(patient), token, value);

        Assert.Equal(AuditSources.Cloud, (await ChartAsync(response)).Copy.Site);
        Assert.Empty(apps.Forwarded.Skip(forwarded));
        Assert.Equal([""], response.Headers.GetValues(LastSave));
    }

    [Fact]
    public async Task With_the_on_prem_app_unreachable_the_cloud_answers_and_the_last_save_is_kept()
    {
        var (token, patient) = await ClinicianWithPatientAsync("Dr. Desktop Cut Off", "Cutoffdesk");

        using var response = await SendAsync(apps.CloudCutOff, HttpMethod.Get, Chart(patient), token, Cookie.Protect("FFFFFFFF/FFFFFFFF"));

        Assert.Equal(AuditSources.Cloud, (await ChartAsync(response)).Copy.Site);
        Assert.False(response.Headers.Contains(LastSave));
    }

    LastSaveCookie Cookie => apps.Cloud.Services.GetRequiredService<LastSaveCookie>();

    async Task<(string Token, Guid Patient)> ClinicianWithPatientAsync(string name, string family)
    {
        var clinician = await apps.CreateStaffAsync(name, StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", family);
        await apps.AssignAsync(clinician, patient);
        return (await apps.DesktopSignInAsync(apps.OnPrem, clinician), patient);
    }

    // "table part source" for each read of the patient, as the audit log holds them.
    async Task<List<string>> ReadsAsync(Guid patient) => await apps.QueryAsync(
        "SELECT table_name || ' ' || coalesce(part, 'none') || ' ' || source FROM ehr.audit_events WHERE patient_id = @patient AND action = ANY(@reads)",
        ("patient", patient), ("reads", AuditActions.Reads));

    static async Task<ChartAnswer> ChartAsync(HttpResponseMessage response)
    {
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Cancel)}");
        return (await response.Content.ReadFromJsonAsync<ChartAnswer>(JsonSerializerOptions.Web, Cancel))!;
    }

    static async Task<HttpResponseMessage> SendAsync(
        WebApplicationFactory<Program> app, HttpMethod method, string path, string token, string? lastSave = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (lastSave is not null)
        {
            request.Headers.TryAddWithoutValidation(LastSave, lastSave);
        }

        // Cookies not handled, so a Set-Cookie would be seen: the desktop app has none.
        return await CreateClient(app, handleCookies: false).SendAsync(request, Cancel);
    }
}
