using Ehr.Data.Accounts;
using Ehr.Web.Api.Desktop;
using Xunit;
using static Ehr.Web.Tests.Browser;
using static Ehr.Web.Tests.EmergencyAccessFlows;

namespace Ehr.Web.Tests.TestCases.UC24;

// Test Case ID: TC-UC24-07
// Purpose / scenario: An emergency access is reviewed only once it has ended. While it is still in force its item is on
//   the administrator's inbox list, which says until when it runs, but it isn't in the app bar's count, on the web or
//   through the desktop API; once the access has ended it is counted and the note is gone.
// Type: Functional (alternative flow)
// Requirements: proposed FR-64, FR-06
// Use case: UC 24, Review an emergency access
// Preconditions: Reviewer Waiting, an administrator, and Dr. Still There, a clinician, on the on-site app. The patient
//   is on nobody's panel.
// Inputs and system conditions: the reason page; GET /inbox as the administrator; GET /api/desktop/inbox/count and
//   /api/desktop/admin/inbox with the administrator's desktop token; the access ended.
// Test data: Patient "Synthetic Reviewedchart". Reason "Synthetic: covering the ward tonight, asked by the charge
//   nurse."
// Steps:
//   1. As Dr. Still There, open the chart through emergency access.
//   2. As Reviewer Waiting, open the inbox, and ask the desktop API for the count and the administrator's list.
//   3. End the access; do step 2 again.
// Expected result: Step 2: the item is listed with "Review the access" and "In force until" its end on the clinic's
//   clock; the app bar shows no count and the desktop count is 0; the desktop list's item carries the same note. Step 3:
//   no note; the app bar reads "Inbox, 1 to do" and the desktop count is 1.
// Creator: Tahseen Arnan
public class TC_UC24_07_InForceNotCounted(WebApps apps) : IClassFixture<WebApps>
{
    const string Count = "/api/desktop/inbox/count";

    const string List = "/api/desktop/admin/inbox";

    [Fact]
    public async Task An_access_still_in_force_is_listed_with_its_end_and_counted_only_once_it_has_ended()
    {
        var reviewer = await apps.CreateStaffAsync("Reviewer Waiting", StaffRoles.Admin);

        // 1.
        var access = await GrantAsync(apps, "Dr. Still There");

        // 2.
        var session = await SignInAsync(apps.OnPrem, reviewer);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, reviewer);
        var inbox = await session.Client.GetStringAsync("/inbox", Cancel);
        Assert.Contains($"<a data-inbox-source href=\"/admin/emergency-access/{access.Id}\">Review the access</a>", inbox);
        Assert.Matches("<p class=\"sc-muted\" data-inbox-in-force-note>In force until [A-Z][a-z]{2} \\d{1,2}, \\d{4} \\d{2}:\\d{2} [A-Z]{3,4}\\.</p>", inbox);
        Assert.DoesNotMatch(@"Inbox\s*,\s*\d+\s*to do", Words(inbox));
        Assert.Equal(0, (await DesktopHttp.ReadAsync<InboxCount>(apps.OnPrem, Count, token)).Waiting);
        var listed = Assert.Single((await DesktopHttp.ReadAsync<AdminInbox>(apps.OnPrem, List, token)).Items);
        Assert.Equal(access.Id, listed.EmergencyAccessId);
        Assert.StartsWith("In force until ", listed.Note, StringComparison.Ordinal);

        // 3.
        await EndAsync(apps, access.Id);
        var after = await session.Client.GetStringAsync("/inbox", Cancel);
        Assert.Contains($"<a data-inbox-source href=\"/admin/emergency-access/{access.Id}\">Review the access</a>", after);
        Assert.DoesNotContain("data-inbox-in-force-note", after);
        Assert.Matches(@"Inbox\s*,\s*1\s*to do", Words(after));
        Assert.Equal(1, (await DesktopHttp.ReadAsync<InboxCount>(apps.OnPrem, Count, token)).Waiting);
        Assert.Null(Assert.Single((await DesktopHttp.ReadAsync<AdminInbox>(apps.OnPrem, List, token)).Items).Note);
    }
}
