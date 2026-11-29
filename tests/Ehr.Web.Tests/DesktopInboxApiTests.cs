using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Ehr.Data.Accounts;
using Ehr.Data.Audit;
using Ehr.Data.Inbox;
using Ehr.Domain.Accounts;
using Ehr.Domain.Inbox;
using Ehr.Domain.Phi;
using Ehr.Web.Api.Desktop;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;
using static Ehr.Web.Tests.Browser;
using static Ehr.Web.Tests.MessageTests;

namespace Ehr.Web.Tests;

// The desktop's inbox and messages for a clinician (Api/Desktop/DesktopInboxApi.cs): the inbox page's items, "Mark
// done", and a clinician's conversations with a patient, each by the web's rules (InboxActions, StaffInbox,
// ClinicianMessages and the chart's gate), with the pages' words and the same audit rows as the pages leave.
public class DesktopInboxApiTests(WebApps apps) : IClassFixture<WebApps>
{
    const string Inbox = "/api/desktop/inbox";

    const string InboxCount = "/api/desktop/inbox/count";

    static string Threads(Guid patient) => $"/api/desktop/patients/{patient}/messages";

    static string Thread(Guid patient, Guid thread) => $"/api/desktop/patients/{patient}/messages/{thread}";

    static string Reply(Guid patient, Guid thread) => $"/api/desktop/patients/{patient}/messages/{thread}/reply";

    static readonly string NotYours =
        "Not one of your patients. Break the glass to open their chart: access is audited and lasts 4 hours. The patient can see this access in the portal.";

    // The inbox lists what the page lists for a clinician, names the patient as it does, and records the same reads; each
    // item says where it opens and whether "Mark done" is offered, as the page does.
    [Fact]
    public async Task The_inbox_lists_the_pages_items_and_records_the_same_reads()
    {
        var (clinician, patient, staff, portal) = await CareAsync(apps, "Dr. Desk Inbox");
        var thread = await StartAsync(portal.Client, "Synthetic: a desk question", "Synthetic: is my appointment still on?");
        var other = await apps.InsertPatientAsync("Synthetic", "Deskinboxed");
        await InboxTests.AddAsync(apps, clinician.Id, "Synthetic: something to see", other, InboxItemKind.Addendum, minutesAgo: 5);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);

        var page = await staff.Client.GetStringAsync("/inbox", Cancel);
        Assert.Contains("Messaged, Synthetic", page);
        var pageReads = await InboxReadsAsync(clinician.Id);

        var inbox = await DesktopPatientsApiTests.ReadAsync<ClinicianInbox>(apps.OnPrem, Inbox, token);

        Assert.Equal(2, inbox.Items.Count);
        Assert.False(inbox.More);
        Assert.Equal(50, inbox.Limit);
        Assert.Null(inbox.NotNow);
        Assert.Equal((AuditSources.OnPrem, "UTC"), (inbox.Copy.Site, inbox.ClinicTimeZone));
        // Oldest first, as the page.
        var (first, message) = (inbox.Items[0], inbox.Items[1]);
        Assert.Equal(("addendum", "Addendum to your note", "Synthetic: something to see"), (first.Kind, first.KindName, first.Summary));
        Assert.Null(first.Opens);
        Assert.Equal(("message", "Message", "A patient sent a message"), (message.Kind, message.KindName, message.Summary));
        Assert.Equal((patient, "Messaged, Synthetic"), (message.PatientId, message.PatientName));
        Assert.False(string.IsNullOrEmpty(message.PatientMrn));
        Assert.Equal(new InboxOpens(InboxLink.Conversation, patient, thread, "Open the conversation", null), message.Opens);
        Assert.True(message.MarkDone && first.MarkDone);
        Assert.False(message.Abnormal || message.NeedsReview);
        Assert.Null(message.DoneAt);

        // The same reads, one more of each patient named, with the inbox's part.
        var reads = await InboxReadsAsync(clinician.Id);
        Assert.Equal(pageReads.Count * 2, reads.Count);
        Assert.Equal(pageReads.Distinct(), reads.Distinct());
        Assert.Equal(new[] { $"{other} patients inbox", $"{patient} patients inbox" }.Order(), pageReads);
    }

    // "Mark done": as the page's, the item done and the same write recorded; done again, or not theirs, the page's words.
    [Fact]
    public async Task Marking_done_records_what_the_page_records_and_says_when_there_was_nothing_to_mark()
    {
        var (clinician, patient, staff, _) = await CareAsync(apps, "Dr. Desk Done");
        var byPage = await InboxTests.AddAsync(apps, clinician.Id, "Synthetic: done on the page", patient);
        var byApi = await InboxTests.AddAsync(apps, clinician.Id, "Synthetic: done on the desktop", patient);
        var someoneElses = await InboxTests.AddAsync(apps, (await apps.CreateStaffAsync("Dr. Desk Else", StaffRoles.Clinician)).Id, "Synthetic: not yours", patient);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);

        using (var marked = await InboxTests.MarkDoneAsync(staff.Client, byPage))
        {
            Assert.Equal("/inbox", PathOf(marked));
        }

        using (var done = await PostAsync(apps.OnPrem, $"{Inbox}/{byApi}/done", token, null))
        {
            Assert.Equal(HttpStatusCode.OK, done.StatusCode);
            Assert.Equal(byApi, (await done.Content.ReadFromJsonAsync<InboxItemDone>(JsonSerializerOptions.Web, Cancel))!.Id);
            Assert.Equal("no-store", done.Headers.CacheControl?.ToString());
        }

        Assert.True(await InboxTests.IsDoneAsync(apps, byApi));
        Assert.Equal(await WritesAsync(clinician.Id, byPage), await WritesAsync(clinician.Id, byApi));
        Assert.Equal(["update inbox_items"], await WritesAsync(clinician.Id, byApi));

        foreach (var item in new[] { byApi, someoneElses, Guid.NewGuid() })
        {
            using var again = await PostAsync(apps.OnPrem, $"{Inbox}/{item}/done", token, null);
            Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
            Assert.Equal("Nothing to mark. That item may already be done.", await ProblemAsync(again));
        }

        Assert.False(await InboxTests.IsDoneAsync(apps, someoneElses));
        var done2 = await DesktopPatientsApiTests.ReadAsync<ClinicianInbox>(apps.OnPrem, $"{Inbox}?done=true", token);
        // Newest first, as the page.
        Assert.Equal([byApi, byPage], done2.Items.Select(i => i.Id));
        Assert.All(done2.Items, item => Assert.False(item.MarkDone));
        Assert.All(done2.Items, item => Assert.NotNull(item.DoneAt));
        Assert.Empty((await DesktopPatientsApiTests.ReadAsync<ClinicianInbox>(apps.OnPrem, Inbox, token)).Items);
    }

    // An account with both roles: its administrator's items are the administration's, its clinician's items here, each
    // once, and together what the web inbox lists. An administrator's token is refused here; no token is sent to sign in.
    [Fact]
    public async Task Each_role_has_its_own_items_and_an_administrators_token_is_refused()
    {
        var dual = await apps.CreateStaffAsync("Dr. Desk Dual", StaffRoles.Clinician, StaffRoles.Admin);
        var patient = await apps.InsertPatientAsync("Synthetic", "Dualdesk");
        await apps.AssignAsync(dual, patient);
        var mine = await InboxTests.AddAsync(apps, dual.Id, "Synthetic: a clinician's item", patient);
        var review = await InboxTests.AddAsync(apps, dual.Id, "Synthetic: an administrator's item", patient, InboxItemKind.EmergencyAccessReview);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, dual);

        var clinicianItems = await DesktopPatientsApiTests.ReadAsync<ClinicianInbox>(apps.OnPrem, Inbox, token);
        var adminItems = await DesktopPatientsApiTests.ReadAsync<AdminInbox>(apps.OnPrem, DesktopAdminApi.Path + "/inbox", token);

        Assert.Equal([mine], clinicianItems.Items.Select(i => i.Id));
        Assert.Equal([review], adminItems.Items.Select(i => i.Id));
        var page = await (await SignInAsync(apps.OnPrem, dual)).Client.GetStringAsync("/inbox", Cancel);
        Assert.Contains("Synthetic: a clinician&#x27;s item", page);
        Assert.Contains("Synthetic: an administrator&#x27;s item", page);

        var admin = await apps.CreateStaffAsync("Desk Admin Only", StaffRoles.Admin);
        var adminToken = await apps.DesktopSignInAsync(apps.OnPrem, admin);
        foreach (var (method, path) in new[] { (HttpMethod.Get, Inbox), (HttpMethod.Post, $"{Inbox}/{mine}/done"), (HttpMethod.Get, Threads(patient)) })
        {
            using var refused = await SendAsync(apps.OnPrem, method, path, adminToken, null);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            using var anonymous = await SendAsync(apps.OnPrem, method, path, null, null);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        }

        Assert.False(await InboxTests.IsDoneAsync(apps, mine));
    }

    // The app bar's count: what the web's app bar shows the same account, for a clinician, an administrator and an
    // account with both roles (every item once); it drops when an item is marked done, and it records nothing, as on the
    // web. Uncacheable, and refused to a build older than the minimum.
    [Fact]
    public async Task The_inbox_count_is_the_web_app_bars_for_either_role_and_records_nothing()
    {
        var (clinician, patient, staff, _) = await CareAsync(apps, "Dr. Desk Count");
        var first = await InboxTests.AddAsync(apps, clinician.Id, "Synthetic: one to count", patient);
        await InboxTests.AddAsync(apps, clinician.Id, "Synthetic: two to count", patient);
        var done = await InboxTests.AddAsync(apps, clinician.Id, "Synthetic: already done", patient);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(apps.OnPrem, $"{Inbox}/{done}/done", await apps.DesktopSignInAsync(apps.OnPrem, clinician), null)).StatusCode);
        var admin = await apps.CreateStaffAsync("Desk Count Admin", StaffRoles.Admin);
        await InboxTests.AddAsync(apps, admin.Id, "Synthetic: an access to review", patient, InboxItemKind.EmergencyAccessReview);
        var dual = await apps.CreateStaffAsync("Dr. Desk Count Dual", StaffRoles.Clinician, StaffRoles.Admin);
        await InboxTests.AddAsync(apps, dual.Id, "Synthetic: a clinician's item", patient);
        await InboxTests.AddAsync(apps, dual.Id, "Synthetic: an administrator's item", patient, InboxItemKind.UnroutedResult);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);

        foreach (var (account, expected) in new[] { (clinician, 2), (admin, 1), (dual, 2) })
        {
            var accountToken = account == clinician ? token : await apps.DesktopSignInAsync(apps.OnPrem, account);
            var before = await EventsByAsync(account.Id);
            using (var answered = await SendAsync(apps.OnPrem, HttpMethod.Get, InboxCount, accountToken, null))
            {
                Assert.Equal(HttpStatusCode.OK, answered.StatusCode);
                Assert.Equal("no-store", answered.Headers.CacheControl?.ToString());
                Assert.Equal($$"""{"waiting":{{expected}}}""", await answered.Content.ReadAsStringAsync(Cancel));
            }

            Assert.Equal(before, await EventsByAsync(account.Id));
            var page = await (account == clinician ? staff : await SignInAsync(apps.OnPrem, account)).Client.GetStringAsync("/inbox", Cancel);
            Assert.Contains($"""<span class="sc-visually-hidden">, </span>{expected}<span class="sc-visually-hidden"> to do</span>""", page);
        }

        using (var marked = await PostAsync(apps.OnPrem, $"{Inbox}/{first}/done", token, null))
        {
            Assert.Equal(HttpStatusCode.OK, marked.StatusCode);
        }

        Assert.Equal(1, (await DesktopPatientsApiTests.ReadAsync<InboxCount>(apps.OnPrem, InboxCount, token)).Waiting);

        await using var minimum = apps.OnPrem.WithWebHostBuilder(builder => builder.UseSetting("Ehr:Desktop:MinimumVersion", "99.0.0"));
        using var old = await SendAsync(minimum, HttpMethod.Get, InboxCount, token, null);
        Assert.Equal(HttpStatusCode.UpgradeRequired, old.StatusCode);
    }

    // The count is refused as the desktop's other routes refuse: no token, a bad one, a staff or portal cookie, each a
    // 401 and no redirect; a signed-out or revoked token a 401 with the sign-in's marker.
    [Fact]
    public async Task The_inbox_count_is_refused_without_a_desktop_token_that_works()
    {
        var (clinician, patient, staff, portal) = await CareAsync(apps, "Dr. Desk Count Refused");
        await InboxTests.AddAsync(apps, clinician.Id, "Synthetic: not to be counted", patient);
        foreach (var refused in new[]
        {
            await SendAsync(apps.OnPrem, HttpMethod.Get, InboxCount, null, null),
            await SendAsync(apps.OnPrem, HttpMethod.Get, InboxCount, "not-a-token", null),
            await Client(apps.OnPrem, staff.Jar, followRedirects: false).GetAsync(InboxCount, Cancel),
            await Client(apps.OnPrem, portal.Jar, followRedirects: false).GetAsync(InboxCount, Cancel),
        })
        {
            using (refused)
            {
                Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
                Assert.Null(refused.Headers.Location);
            }
        }

        var signedOut = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(apps.OnPrem, "/api/desktop/sign-out", signedOut, null)).StatusCode);
        var revoked = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        var admin = await apps.DesktopSignInAsync(apps.OnPrem, await apps.CreateStaffAsync("Desk Count Revoker", StaffRoles.Admin));
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(apps.OnPrem, $"{DesktopAdminApi.Path}/staff/{clinician.Id}/desktop-sign-ins/revoke", admin, null)).StatusCode);
        foreach (var (token, marker) in new[] { (signedOut, (string?)null), (revoked, DesktopTokenHandler.Revoked) })
        {
            using var refused = await SendAsync(apps.OnPrem, HttpMethod.Get, InboxCount, token, null);
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
            Assert.Equal(marker, refused.Headers.TryGetValues(DesktopTokenHandler.SignInHeader, out var values) ? values.Single() : null);
        }
    }

    // "Mark done" only for an item this list offers it for: an administrator's kind, the account's own though it is, is
    // the administration's to mark, and is refused as an item done already is, nothing changed.
    [Fact]
    public async Task Marking_an_administrators_item_done_here_is_refused_and_changes_nothing()
    {
        var dual = await apps.CreateStaffAsync("Dr. Desk Dual Mark", StaffRoles.Clinician, StaffRoles.Admin);
        var patient = await apps.InsertPatientAsync("Synthetic", "Dualmark");
        var review = await InboxTests.AddAsync(apps, dual.Id, "Synthetic: an access to review", patient, InboxItemKind.EmergencyAccessReview);
        var unrouted = await InboxTests.AddAsync(apps, dual.Id, "Synthetic: results with no clinician", patient, InboxItemKind.UnroutedResult);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, dual);

        foreach (var item in new[] { review, unrouted })
        {
            using var refused = await PostAsync(apps.OnPrem, $"{Inbox}/{item}/done", token, null);
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Equal("Nothing to mark. That item may already be done.", await ProblemAsync(refused));
            Assert.False(await InboxTests.IsDoneAsync(apps, item));
            Assert.Empty(await WritesAsync(dual.Id, item));
        }
    }

    // A conversation asked for under another patient's ID is not found, on reading and on replying, and nothing is read,
    // recorded or sent.
    [Fact]
    public async Task A_conversation_under_another_patients_id_is_not_found_and_nothing_is_recorded()
    {
        var (clinician, patient, _, portal) = await CareAsync(apps, "Dr. Desk Mixed");
        var thread = await StartAsync(portal.Client, "Synthetic: patient A's", "Synthetic: A writes.");
        var other = await apps.InsertPatientAsync("Synthetic", "Otherdesk");
        await apps.AssignAsync(clinician, other);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        var since = DateTimeOffset.UtcNow;

        using (var read = await SendAsync(apps.OnPrem, HttpMethod.Get, Thread(other, thread), token, null))
        {
            Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
        }

        using (var reply = await PostAsync(apps.OnPrem, Reply(other, thread), token, new { body = "Synthetic: to the wrong patient." }))
        {
            Assert.Equal(HttpStatusCode.NotFound, reply.StatusCode);
        }

        foreach (var who in new[] { patient, other })
        {
            Assert.Empty(await ReadsSinceAsync(clinician.Id, who, since));
            Assert.Empty(await WritesSinceAsync(clinician.Id, who, since));
        }

        Assert.Equal(["patient unread"], await RowsAsync(apps, patient, "sender_kind || CASE WHEN read_at IS NULL THEN ' unread' ELSE ' read' END"));
        Assert.Empty(await RowsAsync(apps, other, "id::text"));
    }

    // Off-site the cloud app answers a conversation from its copy, where nothing can be written: the patient's messages
    // are left unread, as the web conversation page leaves them there, and the answer is the copy's.
    [Fact]
    public async Task Off_site_a_conversation_is_read_without_marking_it_read()
    {
        var (clinician, patient, _, portal) = await CareAsync(apps, "Dr. Desk Cloud Read");
        var thread = await StartAsync(portal.Client, "Synthetic: read off-site", "Synthetic: from home.");
        var token = await apps.DesktopSignInAsync(apps.Cloud, clinician);

        var conversation = await DesktopPatientsApiTests.ReadAsync<Conversation>(apps.Cloud, Thread(patient, thread), token);

        Assert.Equal((AuditSources.Cloud, true), (conversation.Copy.Site, conversation.MayReply));
        Assert.Single(conversation.Messages);
        Assert.Equal(["patient unread"], await RowsAsync(apps, patient, "sender_kind || CASE WHEN read_at IS NULL THEN ' unread' ELSE ' read' END"));
        // As the web page off-site.
        var cloudPage = await SignInAsync(apps.Cloud, clinician);
        Assert.Contains("Synthetic: from home.", await cloudPage.Client.GetStringAsync($"/patients/{patient}/messages/{thread}", Cancel));
        Assert.Equal(["patient unread"], await RowsAsync(apps, patient, "sender_kind || CASE WHEN read_at IS NULL THEN ' unread' ELSE ' read' END"));
    }

    // The patient is told by email as the pages tell them: once for a start or a reply when they had no other unread
    // message from the clinic, never for a second before they have read the first, and never for anything refused.
    [Fact]
    public async Task The_patient_is_emailed_once_and_never_for_a_refusal()
    {
        var (clinician, patient, _, portal) = await CareAsync(apps, "Dr. Desk Email");
        var thread = await StartAsync(portal.Client, "Synthetic: an email question", "Synthetic: will I hear back?");
        var stranger = await apps.CreateStaffAsync("Dr. Desk Email Stranger", StaffRoles.Clinician);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        var strangers = await apps.DesktopSignInAsync(apps.OnPrem, stranger);
        var emails = apps.Emails.Sent.Count;

        foreach (var (path, by, body, status) in new (string, string, object, HttpStatusCode)[]
        {
            (Reply(patient, thread), token, new { body = " " }, HttpStatusCode.BadRequest),
            (Threads(patient), token, new { subject = "", body = "Synthetic: no subject." }, HttpStatusCode.BadRequest),
            (Reply(patient, thread), strangers, new { body = "Synthetic: not mine." }, HttpStatusCode.Forbidden),
            (Threads(patient), strangers, new { subject = "Synthetic: s", body = "Synthetic: b" }, HttpStatusCode.Forbidden),
            (Reply(patient, Guid.NewGuid()), token, new { body = "Synthetic: nowhere." }, HttpStatusCode.NotFound),
        })
        {
            using var refused = await PostAsync(apps.OnPrem, path, by, body);
            Assert.Equal(status, refused.StatusCode);
        }

        Assert.Equal(emails, apps.Emails.Sent.Count);

        await AnswerAsync<ConversationSent>(await PostAsync(apps.OnPrem, Reply(patient, thread), token, new { body = "Synthetic: yes, soon." }));
        Assert.Equal(emails + 1, apps.Emails.Sent.Count);
        Assert.Equal("New message from your clinic", apps.Emails.Sent.Last().Subject);
        Assert.DoesNotContain("soon", apps.Emails.Sent.Last().Body);
        await AnswerAsync<ConversationSent>(await PostAsync(apps.OnPrem, Reply(patient, thread), token, new { body = "Synthetic: and again." }));
        await AnswerAsync<ConversationSent>(await PostAsync(apps.OnPrem, Threads(patient), token, new { subject = "Synthetic: more", body = "Synthetic: unread still." }));
        Assert.Equal(emails + 1, apps.Emails.Sent.Count);

        // Once the patient has read them, a new conversation tells them again.
        Assert.Contains("Synthetic: unread still.", await portal.Client.GetStringAsync(
            $"/portal/messages/{(await RowsAsync(apps, patient, "id::text", "message_threads", "id", "subject = 'Synthetic: more'")).Single()}", Cancel));
        Assert.Contains("Synthetic: and again.", await portal.Client.GetStringAsync($"/portal/messages/{thread}", Cancel));
        await AnswerAsync<ConversationSent>(await PostAsync(apps.OnPrem, Threads(patient), token, new { subject = "Synthetic: later", body = "Synthetic: after reading." }));
        Assert.Equal(emails + 2, apps.Emails.Sent.Count);
    }

    // A reply in a real conversation is held to the page's rules, with its words, and nothing is sent or told.
    [Fact]
    public async Task A_reply_the_page_refuses_is_refused_with_its_words()
    {
        var (clinician, patient, _, portal) = await CareAsync(apps, "Dr. Desk Reply Rules");
        var thread = await StartAsync(portal.Client, "Synthetic: rules", "Synthetic: a question.");
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        var emails = apps.Emails.Sent.Count;

        foreach (var (body, problem) in new[] { ("", "Write your message."), ("   ", "Write your message."), (new string('a', 4001), "Shorten the message to 4000 characters or fewer.") })
        {
            using var refused = await PostAsync(apps.OnPrem, Reply(patient, thread), token, new { body });
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            var errors = (await refused.Content.ReadFromJsonAsync<JsonElement>(JsonSerializerOptions.Web, Cancel)).GetProperty("errors");
            Assert.Equal([problem], errors.GetProperty("body").EnumerateArray().Select(e => e.GetString()));
        }

        Assert.Equal(["patient"], await RowsAsync(apps, patient, "sender_kind"));
        Assert.Equal(emails, apps.Emails.Sent.Count);
        Assert.Empty(await WritesSinceAsync(clinician.Id, patient, DateTimeOffset.MinValue));
    }

    // Under emergency access a clinician reads but never starts a conversation: the page's words, nothing saved.
    [Fact]
    public async Task Starting_a_conversation_under_emergency_access_is_refused()
    {
        var access = await EmergencyAccessFlows.GrantAsync(apps, "Dr. Desk Covering Start");
        var token = await apps.DesktopSignInAsync(apps.OnPrem, access.Clinician);

        using var refused = await PostAsync(apps.OnPrem, Threads(access.Patient), token, new { subject = "Synthetic: s", body = "Synthetic: b" });

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("To reply, add this patient to My patients.", await ProblemAsync(refused));
        Assert.Empty(await RowsAsync(apps, access.Patient, "id::text", "message_threads", "id"));
        Assert.Empty(await apps.QueryAsync(
            "SELECT id::text FROM ehr.audit_events WHERE actor_id = @a AND patient_id = @p AND table_name IN ('message_threads', 'messages')",
            ("a", access.Clinician.Id), ("p", access.Patient)));
    }

    // An item the inbox doesn't mark done by hand, an order's results to acknowledge, is refused here as the page offers
    // no button for it, and stays to do.
    [Fact]
    public async Task An_item_done_elsewhere_is_not_marked_done_here()
    {
        var (clinician, patient, _, _) = await CareAsync(apps, "Dr. Desk Results");
        var results = Guid.CreateVersion7();
        await using (var db = await apps.OpenDatabaseAsync())
        {
            await using var command = new Npgsql.NpgsqlCommand(
                """
                INSERT INTO ehr.inbox_items (id, recipient_id, kind, patient_id, summary, created_at, source_table, source_id)
                VALUES (@id, @recipient, 'result', @patient, 'Synthetic: results to acknowledge', now(), 'orders', @source)
                """, db);
            command.Parameters.AddWithValue("id", results);
            command.Parameters.AddWithValue("recipient", clinician.Id);
            command.Parameters.AddWithValue("patient", patient);
            command.Parameters.AddWithValue("source", Guid.NewGuid());
            await command.ExecuteNonQueryAsync(Cancel);
        }

        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        var listed = Assert.Single((await DesktopPatientsApiTests.ReadAsync<ClinicianInbox>(apps.OnPrem, Inbox, token)).Items);
        Assert.Equal((false, "results", "Open the results"), (listed.MarkDone, listed.Opens!.Target, listed.Opens.Words));

        using var refused = await PostAsync(apps.OnPrem, $"{Inbox}/{results}/done", token, null);

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.False(await InboxTests.IsDoneAsync(apps, results));
        Assert.Empty(await WritesAsync(clinician.Id, results));
    }

    // Two of the care team opening the same unread conversation at once both have it: each read recorded, and the
    // patient's message marked read once, by whichever came first.
    [Fact]
    public async Task Two_of_the_care_team_opening_a_conversation_at_once_both_have_it()
    {
        for (var round = 0; round < 3; round++)
        {
            var (first, patient, _, portal) = await CareAsync(apps, $"Dr. Desk Together {round}");
            var second = await apps.CreateStaffAsync($"Dr. Desk Together Too {round}", StaffRoles.Clinician);
            await apps.AssignAsync(second, patient);
            var thread = await StartAsync(portal.Client, "Synthetic: for both", "Synthetic: whoever is free.");
            var tokens = new[] { await apps.DesktopSignInAsync(apps.OnPrem, first), await apps.DesktopSignInAsync(apps.OnPrem, second) };

            var answers = await Task.WhenAll(tokens.Select(token => SendAsync(apps.OnPrem, HttpMethod.Get, Thread(patient, thread), token, null)));

            foreach (var answer in answers)
            {
                using (answer)
                {
                    Assert.True(answer.StatusCode == HttpStatusCode.OK, $"{(int)answer.StatusCode}: {await answer.Content.ReadAsStringAsync(Cancel)}");
                }
            }

            foreach (var clinician in new[] { first, second })
            {
                Assert.Equal([$"{thread} message_threads conversations"],
                    (await ReadsSinceAsync(clinician.Id, patient, DateTimeOffset.MinValue)).Where(r => r.Contains("message_threads")));
            }

            Assert.Equal(["patient read"], await RowsAsync(apps, patient, "sender_kind || CASE WHEN read_at IS NULL THEN ' unread' ELSE ' read' END"));
            Assert.Equal(["1"], await apps.QueryAsync(
                "SELECT count(*)::text FROM ehr.audit_events WHERE patient_id = @p AND table_name = 'messages' AND action = 'update'", ("p", patient)));
        }
    }

    // Where each kind opens and whether it is marked done in the inbox: the page's rules, which the API gives as they are.
    [Fact]
    public void Each_kind_opens_where_the_page_links_it()
    {
        var patient = Guid.NewGuid();
        var source = Guid.NewGuid();
        InboxEntry Item(string kind, string table, DateTimeOffset? done = null) =>
            new(Guid.NewGuid(), kind, "Synthetic", DateTimeOffset.UtcNow, done, patient, "Synthetic, Name", "MRN", table, source);

        Assert.Equal(new InboxLink("form-answers", source, "Open the answers"), InboxActions.ClinicianLink(Item(InboxItemKind.FormAlert, "questionnaire_responses")));
        Assert.Null(InboxActions.ClinicianLink(Item(InboxItemKind.FormAlert, "questionnaire_responses", DateTimeOffset.UtcNow)));
        Assert.Equal(new InboxLink("results", source, "Open the results"), InboxActions.ClinicianLink(Item(InboxItemKind.Result, "orders")));
        Assert.Equal(new InboxLink("note", source, "Open the note", "addenda"), InboxActions.ClinicianLink(Item(InboxItemKind.Addendum, "clinical_notes")));
        Assert.Equal(new InboxLink("note", source, "Open the note", "summary"), InboxActions.ClinicianLink(Item(InboxItemKind.SummaryWithdrawn, "clinical_notes")));
        Assert.Equal(new InboxLink("refill", source, "Review the request"), InboxActions.ClinicianLink(Item(InboxItemKind.RefillRequest, "refill_requests")));
        Assert.Equal(new InboxLink("conversation", source, "Open the conversation"), InboxActions.ClinicianLink(Item(InboxItemKind.Message, "message_threads")));
        Assert.Null(InboxActions.ClinicianLink(Item(InboxItemKind.EmergencyAccessReview, "break_glass_accesses")));
        Assert.Null(InboxActions.ClinicianLink(Item(InboxItemKind.Result, "observations")));

        Assert.False(InboxActions.MarkedHere(Item(InboxItemKind.Result, "orders")));
        Assert.False(InboxActions.MarkedHere(Item(InboxItemKind.UnroutedResult, "orders")));
        Assert.False(InboxActions.MarkedHere(Item(InboxItemKind.RefillRequest, "refill_requests")));
        Assert.False(InboxActions.MarkedHere(Item(InboxItemKind.EmergencyAccessReview, "break_glass_accesses")));
        Assert.True(InboxActions.MarkedHere(Item(InboxItemKind.Result, "observations")));
        Assert.True(InboxActions.MarkedHere(Item(InboxItemKind.Message, "message_threads")));
        Assert.True(InboxActions.MarkedHere(Item(InboxItemKind.FormAlert, "questionnaire_responses")));
    }

    // A conversation, as the page shows it: the chart's list, the messages in order, a recorded read of the thread and the
    // patient's message marked read, as the page; then a reply recorded and told to the patient as the page's, and the
    // care team's inbox items done.
    [Fact]
    public async Task A_conversation_reads_and_replies_as_the_page_does()
    {
        var (clinician, patient, staff, portal) = await CareAsync(apps, "Dr. Desk Thread");
        var byPage = await StartAsync(portal.Client, "Synthetic: answered on the page", "Synthetic: first question.");
        var byApi = await StartAsync(portal.Client, "Synthetic: answered on the desktop", "Synthetic: second question.");
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);

        var list = await DesktopPatientsApiTests.ReadAsync<PatientConversations>(apps.OnPrem, Threads(patient), token);
        Assert.Equal((patient, "Messaged, Synthetic", true), (list.PatientId, list.PatientName, list.MayWrite));
        Assert.Equal([(byApi, "Synthetic: answered on the desktop", true), (byPage, "Synthetic: answered on the page", true)],
            list.Threads.Select(t => (t.Id, t.Subject, t.New)));
        // One recorded read of the patient with the conversations' part (the web sign-in read the panel).
        Assert.Equal([$"{patient} patients conversations"],
            (await ReadsSinceAsync(clinician.Id, patient, DateTimeOffset.MinValue)).Where(r => !r.EndsWith(" panel", StringComparison.Ordinal)));

        var since = DateTimeOffset.UtcNow;
        Assert.Contains("Synthetic: first question.", await staff.Client.GetStringAsync($"/patients/{patient}/messages/{byPage}", Cancel));
        var middle = DateTimeOffset.UtcNow;
        var conversation = await DesktopPatientsApiTests.ReadAsync<Conversation>(apps.OnPrem, Thread(patient, byApi), token);
        Assert.Equal(("Synthetic: answered on the desktop", true, null), (conversation.Subject, conversation.MayReply, conversation.CannotReply));
        var only = Assert.Single(conversation.Messages);
        Assert.Equal(("patient", "Synthetic Messaged", "Synthetic: second question.", false), (only.Sender, only.From, only.Body, only.Mine));
        // The same read of the thread, and each patient's message marked read alike.
        Assert.Equal(["message_threads conversations"], Shapes(await ReadsSinceAsync(clinician.Id, patient, since, middle)));
        Assert.Equal(["message_threads conversations"], Shapes(await ReadsSinceAsync(clinician.Id, patient, middle)));
        Assert.Equal(["patient read", "patient read"], await RowsAsync(apps, patient, "sender_kind || CASE WHEN read_at IS NULL THEN ' unread' ELSE ' read' END"));
        Assert.Equal(await WritesSinceAsync(clinician.Id, patient, since, middle), await WritesSinceAsync(clinician.Id, patient, middle));

        var emails = apps.Emails.Sent.Count;
        var beforeReplies = DateTimeOffset.UtcNow;
        using (var reply = await PostFormAsync(staff.Client, $"/patients/{patient}/messages/{byPage}", $"/patients/{patient}/messages/{byPage}",
            ("Body", "Synthetic: answered here.")))
        {
            Assert.Contains("Sent.", Words(await ReadAsync(reply)));
        }

        var between = DateTimeOffset.UtcNow;
        var sent = await AnswerAsync<ConversationSent>(await PostAsync(apps.OnPrem, Reply(patient, byApi), token, new { body = "  Synthetic: answered on the desktop.  " }));
        Assert.Equal(byApi, sent.ThreadId);
        Assert.Equal(emails + 1, apps.Emails.Sent.Count);
        Assert.Equal(await WritesSinceAsync(clinician.Id, patient, beforeReplies, between), await WritesSinceAsync(clinician.Id, patient, between));
        // The post's own read of the conversation; the page's is followed by the page it is sent back to, which reads it again.
        Assert.Equal(["message_threads conversations"], Shapes(await ReadsSinceAsync(clinician.Id, patient, between)));
        Assert.Contains("message_threads conversations", Shapes(await ReadsSinceAsync(clinician.Id, patient, beforeReplies, between)));
        Assert.Empty(await OpenInboxAsync(apps, patient));
        var after = await DesktopPatientsApiTests.ReadAsync<Conversation>(apps.OnPrem, Thread(patient, byApi), token);
        Assert.Equal(("staff", "Dr. Desk Thread", "Synthetic: answered on the desktop.", true),
            (after.Messages[^1].Sender, after.Messages[^1].From, after.Messages[^1].Body, after.Messages[^1].Mine));
    }

    // A new conversation through the API: the page's rules and words by field, nothing sent; then sent, as the page's,
    // with its read of the patient for the banner, and the patient told.
    [Fact]
    public async Task A_new_conversation_is_held_to_the_pages_rules_and_recorded_as_the_page_records_it()
    {
        var (clinician, patient, staff, _) = await CareAsync(apps, "Dr. Desk New");
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);

        using (var empty = await PostAsync(apps.OnPrem, Threads(patient), token, new { subject = " ", body = "" }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
            var errors = (await empty.Content.ReadFromJsonAsync<JsonElement>(JsonSerializerOptions.Web, Cancel)).GetProperty("errors");
            Assert.Equal(["Enter a subject."], errors.GetProperty("subject").EnumerateArray().Select(e => e.GetString()));
            Assert.Equal(["Write your message."], errors.GetProperty("body").EnumerateArray().Select(e => e.GetString()));
        }

        using (var tooLong = await PostAsync(apps.OnPrem, Reply(patient, Guid.NewGuid()), token, new { body = new string('a', 5001) }))
        {
            Assert.Equal(HttpStatusCode.NotFound, tooLong.StatusCode);
        }

        Assert.Empty(await RowsAsync(apps, patient, "id::text", "message_threads", "id"));

        var since = DateTimeOffset.UtcNow;
        using (var page = await PostFormAsync(staff.Client, $"/patients/{patient}/messages/new", $"/patients/{patient}/messages/new",
            ("Subject", "Synthetic: on the page"), ("Body", "Synthetic: from the page.")))
        {
            Assert.Contains("Sent.", Words(await ReadAsync(page)));
        }

        var middle = DateTimeOffset.UtcNow;
        var sent = await AnswerAsync<ConversationSent>(await PostAsync(apps.OnPrem, Threads(patient), token,
            new { subject = "Synthetic: on the desktop", body = "Synthetic: from the desktop." }));
        Assert.Equal([sent.ThreadId.ToString()], await RowsAsync(apps, patient, "id::text", "message_threads", "id", "subject = 'Synthetic: on the desktop'"));
        Assert.Equal(await WritesSinceAsync(clinician.Id, patient, since, middle), await WritesSinceAsync(clinician.Id, patient, middle));
        // The page's post reads the patient for the banner, then shows the thread it was sent to; the API reads the first.
        Assert.Equal(["patients conversations"], Shapes(await ReadsSinceAsync(clinician.Id, patient, middle)));
        Assert.Contains("patients conversations", Shapes(await ReadsSinceAsync(clinician.Id, patient, since, middle)));
    }

    // The chart's gate: a patient off the panel with no emergency access, or an ID that is nobody's, gets the chart's 403
    // and nothing read or recorded; under emergency access the conversation reads, the reply refused with the page's words.
    [Fact]
    public async Task The_charts_gate_comes_first_and_emergency_access_reads_but_never_writes()
    {
        var (owner, patient, _, portal) = await CareAsync(apps, "Dr. Desk Owner");
        var thread = await StartAsync(portal.Client, "Synthetic: for the care team", "Synthetic: a question.");
        var stranger = await apps.CreateStaffAsync("Dr. Desk Stranger", StaffRoles.Clinician);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, stranger);

        foreach (var (method, path, body) in new (HttpMethod, string, object?)[]
        {
            (HttpMethod.Get, Threads(patient), null), (HttpMethod.Get, Thread(patient, thread), null),
            (HttpMethod.Post, Threads(patient), new { subject = "Synthetic: s", body = "Synthetic: b" }),
            (HttpMethod.Post, Reply(patient, thread), new { body = "Synthetic: b" }), (HttpMethod.Get, Threads(Guid.NewGuid()), null),
        })
        {
            using var refused = await SendAsync(apps.OnPrem, method, path, token, body);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            var refusal = (await refused.Content.ReadFromJsonAsync<Refusal>(JsonSerializerOptions.Web, Cancel))!;
            Assert.Equal((NotYours, RefusalCodes.NotOnPanel), (refusal.Problem, refusal.Code));
        }

        Assert.Empty(await ReadsSinceAsync(stranger.Id, patient, DateTimeOffset.MinValue));
        Assert.Empty(await WritesSinceAsync(stranger.Id, patient, DateTimeOffset.MinValue));

        var access = await EmergencyAccessFlows.GrantAsync(apps, "Dr. Desk Covering");
        var covering = await apps.DesktopSignInAsync(apps.OnPrem, access.Clinician);
        await apps.AssignAsync(owner, access.Patient);
        var portalCovered = await PortalResultsTests.SignInPatientAsync(apps, apps.OnPrem, access.Patient);
        var covered = await StartAsync(portalCovered.Client, "Synthetic: covered", "Synthetic: while covered.");

        var list = await DesktopPatientsApiTests.ReadAsync<PatientConversations>(apps.OnPrem, Threads(access.Patient), covering);
        Assert.False(list.MayWrite);
        var conversation = await DesktopPatientsApiTests.ReadAsync<Conversation>(apps.OnPrem, Thread(access.Patient, covered), covering);
        Assert.Equal((false, "To reply, add this patient to My patients."), (conversation.MayReply, conversation.CannotReply));
        // Not the care team's: the patient's message stays unread for them.
        Assert.Equal(["patient unread"], await RowsAsync(apps, access.Patient, "sender_kind || CASE WHEN read_at IS NULL THEN ' unread' ELSE ' read' END"));
        var page = await access.Session.Client.GetStringAsync($"/patients/{access.Patient}/messages/{covered}", Cancel);
        Assert.Contains(conversation.CannotReply!, page);

        using var reply = await PostAsync(apps.OnPrem, Reply(access.Patient, covered), covering, new { body = "Synthetic: not mine to answer." });
        Assert.Equal(HttpStatusCode.Forbidden, reply.StatusCode);
        Assert.Equal("To reply, add this patient to My patients.", await ProblemAsync(reply));
        Assert.Single(await RowsAsync(apps, access.Patient, "id::text"));
    }

    // Off-site the reads come from the cloud app's copy and the writes cross to the clinic's server; cut off, the reads
    // still answer and say what can't be done, in the pages' words, and the writes are refused with a Refusal.
    [Fact]
    public async Task Off_site_reads_answer_and_writes_are_forwarded_or_refused()
    {
        var (clinician, patient, _, portal) = await CareAsync(apps, "Dr. Desk Remote");
        var thread = await StartAsync(portal.Client, "Synthetic: remote", "Synthetic: from afar.");
        var item = Guid.Parse((await apps.QueryAsync("SELECT id::text FROM ehr.inbox_items WHERE recipient_id = @r AND done_at IS NULL", ("r", clinician.Id))).Single());
        var token = await apps.DesktopSignInAsync(apps.Cloud, clinician);

        var inbox = await DesktopPatientsApiTests.ReadAsync<ClinicianInbox>(apps.Cloud, Inbox, token);
        Assert.Equal((AuditSources.Cloud, null), (inbox.Copy.Site, inbox.NotNow));
        var cutInbox = await DesktopPatientsApiTests.ReadAsync<ClinicianInbox>(apps.CloudCutOff, Inbox, token);
        Assert.Equal("Marking an item done needs the clinic's server.", cutInbox.NotNow);
        Assert.False(Assert.Single(cutInbox.Items).MarkDone);
        var cutThread = await DesktopPatientsApiTests.ReadAsync<Conversation>(apps.CloudCutOff, Thread(patient, thread), token);
        Assert.Equal((false, "Messages can't be sent until the clinic's server is back."), (cutThread.MayReply, cutThread.CannotReply));
        Assert.False((await DesktopPatientsApiTests.ReadAsync<PatientConversations>(apps.CloudCutOff, Threads(patient), token)).MayWrite);

        foreach (var (path, body) in new (string, object?)[]
        {
            (Reply(patient, thread), new { body = "Synthetic: cut off." }), (Threads(patient), new { subject = "Synthetic: s", body = "Synthetic: b" }),
            ($"{Inbox}/{item}/done", null),
        })
        {
            using var refused = await PostAsync(apps.CloudCutOff, path, token, body);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            Assert.Equal("Not saved. The clinic's server can't be reached.", await ProblemAsync(refused));
        }

        Assert.Single(await RowsAsync(apps, patient, "id::text"));
        var forwarded = apps.Forwarded.Count;
        await AnswerAsync<ConversationSent>(await PostAsync(apps.Cloud, Reply(patient, thread), token, new { body = "Synthetic: through the cloud." }));
        using (var done = await PostAsync(apps.Cloud, $"{Inbox}/{item}/done", token, null))
        {
            // The reply marked the conversation's item done already, as the page's does.
            Assert.Equal(HttpStatusCode.Conflict, done.StatusCode);
        }

        Assert.Equal([$"POST {Reply(patient, thread)}", $"POST {Inbox}/{item}/done"], apps.Forwarded.Skip(forwarded).ToArray());
        Assert.Equal(1, await apps.AuditEventsAsync(AuditActions.Insert, actorId: clinician.Id, patientId: patient, source: AuditSources.OnPrem, table: "messages"));
    }

    static List<string> Shapes(IEnumerable<string> reads) => [.. reads.Select(r => string.Join(' ', r.Split(' ').Skip(1)))];

    // "patient table part" for each read with the inbox's part by the account, sorted.
    Task<List<string>> InboxReadsAsync(Guid actor) => apps.QueryAsync(
        "SELECT patient_id::text || ' ' || table_name || ' ' || part FROM ehr.audit_events WHERE actor_id = @a AND action = ANY(@reads) AND part = 'inbox' ORDER BY 1",
        ("a", actor), ("reads", AuditActions.Reads));

    // "row table part" for each read of the patient by the account in a window, in order.
    Task<List<string>> ReadsSinceAsync(Guid actor, Guid patient, DateTimeOffset since, DateTimeOffset? until = null) => apps.QueryAsync(
        """
        SELECT row_id::text || ' ' || table_name || ' ' || coalesce(part, 'none') FROM ehr.audit_events
        WHERE actor_id = @a AND patient_id = @p AND action = ANY(@reads) AND occurred_at >= @since AND occurred_at < @until ORDER BY occurred_at, id
        """,
        ("a", actor), ("p", patient), ("reads", AuditActions.Reads), ("since", since), ("until", until ?? DateTimeOffset.MaxValue));

    // "action table" for each event by the account about the patient that isn't a read, in a window, sorted.
    Task<List<string>> WritesSinceAsync(Guid actor, Guid patient, DateTimeOffset since, DateTimeOffset? until = null) => apps.QueryAsync(
        """
        SELECT action || ' ' || coalesce(table_name, '-') FROM ehr.audit_events
        WHERE actor_id = @a AND patient_id = @p AND NOT action = ANY(@reads) AND occurred_at >= @since AND occurred_at < @until ORDER BY 1
        """,
        ("a", actor), ("p", patient), ("reads", AuditActions.Reads), ("since", since), ("until", until ?? DateTimeOffset.MaxValue));

    // How many audit events the account has, by anyone's request.
    async Task<string> EventsByAsync(Guid actor) =>
        (await apps.QueryAsync("SELECT count(*)::text FROM ehr.audit_events WHERE actor_id = @a", ("a", actor))).Single();

    // "action table" for each event by the account about one inbox item that isn't a read.
    Task<List<string>> WritesAsync(Guid actor, Guid item) => apps.QueryAsync(
        "SELECT action || ' ' || coalesce(table_name, '-') FROM ehr.audit_events WHERE actor_id = @a AND row_id = @i AND NOT action = ANY(@reads) ORDER BY 1",
        ("a", actor), ("i", item), ("reads", AuditActions.Reads));

    static Task<HttpResponseMessage> PostAsync(WebApplicationFactory<Program> app, string path, string token, object? body) =>
        SendAsync(app, HttpMethod.Post, path, token, body);

    static async Task<HttpResponseMessage> SendAsync(WebApplicationFactory<Program> app, HttpMethod method, string path, string? token, object? body)
    {
        using var request = new HttpRequestMessage(method, path)
        {
            Content = body is null ? null : JsonContent.Create(body, options: JsonSerializerOptions.Web),
        };
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await CreateClient(app).SendAsync(request, Cancel);
    }

    static async Task<T> AnswerAsync<T>(HttpResponseMessage response)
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
