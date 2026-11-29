using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Ehr.Data;
using Ehr.Data.Accounts;
using Ehr.Data.Audit;
using Ehr.Domain.Orders;
using Ehr.Domain.Phi;
using Ehr.Web.Api.Desktop;
using Ehr.Web.CloudAudit;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Ehr.Web.Tests.Browser;

namespace Ehr.Web.Tests;

// The desktop's orders API (Api/Desktop/DesktopOrdersApi.cs) at its edges, beside DesktopOrdersApiTests: a change's form
// whatever type its address names; off-site, through the cloud app's copy, forwarded and cut off; what each route
// records, against the page's; a refill request no longer renewable and the patient's one email; the database's own
// late refusals; and the collection time on a clinic clock that isn't UTC.
public class DesktopOrdersApiEdgeTests(WebApps apps) : IClassFixture<WebApps>
{
    static string Orders(Guid patient) => $"/api/desktop/patients/{patient}/orders";

    static readonly Dictionary<string, string?> MedicationDetails = new() { ["dose"] = "50 mg", ["route"] = "By mouth", ["frequency"] = "Once a day" };

    static OrderRequest Lab(string item, Guid? replaces = null, string? duplicateReason = null) =>
        new("lab", item, new() { ["indication"] = "Synthetic fatigue" }, duplicateReason, null, false, null, replaces, null);

    static OrderRequest Medication(string item, bool seen = true, Guid? replaces = null) =>
        new("medication", item, new(MedicationDetails), null, null, seen, null, replaces, null);

    // A change's form reads the item under the replaced order's type, whatever type its address names or none: the
    // interaction note shows alike for no type, another type and the right one.
    [Fact]
    public async Task A_changes_form_reads_the_item_under_the_replaced_orders_type()
    {
        var (clinician, patient, token) = await OnPanelAsync("Typedesk");
        await SignedAsync(patient, token, Medication("Metformin 500 mg tablet"));
        var lisinopril = await SignedAsync(patient, token, Medication("Lisinopril 10 mg tablet"));

        foreach (var type in new[] { "", "&type=lab", "&type=medication" })
        {
            var form = await ReadAsync<OrderFormAnswer>(apps.OnPrem, $"{Orders(patient)}/form?replaces={lisinopril}&item=Lisinopril%2010%20mg%20tablet{type}", token);
            Assert.Equal("medication", form.Type);
            var note = Assert.Single(form.Check!.Warnings);
            Assert.Equal(("Moderate", false), (note.Severity, note.NeedsReason));
            Assert.Empty(form.Check.Duplicates);
        }

        // An item of another type is no item of a change's form.
        var other = await ReadAsync<OrderFormAnswer>(apps.OnPrem, $"{Orders(patient)}/form?replaces={lisinopril}&item=Lipid%20panel&type=lab", token);
        Assert.Null(other.Check);

        // A change whose type differs from the replaced order's is refused, nothing saved.
        var before = DateTimeOffset.UtcNow;
        using var differs = await SendAsync(apps.OnPrem, HttpMethod.Post, Orders(patient), token, Lab("Lipid panel", replaces: lisinopril));
        Assert.Equal(HttpStatusCode.BadRequest, differs.StatusCode);
        Assert.Equal(2, await OrderTests.ActiveAsync(apps, patient));
        Assert.Empty(await WritesSinceAsync(clinician.Id, patient, before));
    }

    // Off-site: every read is answered from the cloud's copy, naming it, and its reads reach the clinic's log through
    // the audit queue with the pages' parts; a write is forwarded and saved on site. Cut off, a write is the 503 Refusal,
    // and the screens are told nothing can be written (writable, canEnter, canAcknowledge, a refill's writable).
    [Fact]
    public async Task Off_site_reads_come_from_the_cloud_copy_writes_are_forwarded_and_cut_off_refused()
    {
        var (clinician, session, person) = await VisitSummaryTests.PortalPatientAsync(apps, "Clouddeskorders");
        var patient = person.Patient;
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        var forwarded = apps.Forwarded.Count;

        var signed = await AnswerAsync<OrderSigned>(await SendAsync(apps.Cloud, HttpMethod.Post, Orders(patient), token, Lab("Complete blood count (CBC)")));
        Assert.Contains($"POST {Orders(patient)}", apps.Forwarded.Skip(forwarded));
        Assert.Equal(1, await OrderTests.ActiveAsync(apps, patient));
        await AnswerAsync<ResultsSaved>(await SendAsync(apps.Cloud, HttpMethod.Post, $"{Orders(patient)}/{signed.Id}/results", token,
            new { values = new Dictionary<string, string> { [ResultTests.Hemoglobin] = "13" }, collectedAt = await CollectedAsync() }));
        await RefillRequestTests.MedicationAsync(apps, patient);
        using (var asked = await RefillRequestTests.AskAsync(person.Client, RefillRequestTests.Lisinopril))
        {
            Assert.Equal(RefillRequestTests.PortalPath, PathOf(asked));
        }

        var request = await RefillRequestTests.RequestIdAsync(apps, patient);
        var since = DateTimeOffset.UtcNow;

        var orders = await ReadAsync<OrdersAnswer>(apps.Cloud, Orders(patient), token);
        var discontinued = await ReadAsync<DiscontinuedAnswer>(apps.Cloud, $"{Orders(patient)}/discontinued", token);
        var form = await ReadAsync<OrderFormAnswer>(apps.Cloud, $"{Orders(patient)}/form?type=lab", token);
        var results = await ReadAsync<ResultsAnswer>(apps.Cloud, $"{Orders(patient)}/{signed.Id}/results", token);
        var refill = await ReadAsync<RefillAnswer>(apps.Cloud, $"/api/desktop/patients/{patient}/refills/{request}", token);
        await apps.ShipCloudAuditAsync();

        Assert.All(new[] { orders.Copy, discontinued.Copy, form.Copy, results.Copy, refill.Copy }, copy => Assert.Equal(AuditSources.Cloud, copy.Site));
        Assert.True(orders.Writable && results.CanAcknowledge && refill.Writable);
        Assert.Equal(["read patients orders cloud", "read patients orders cloud", "read patients orders cloud", "read patients refills cloud", "read patients results cloud"],
            await ReadRowsSinceAsync(clinician.Id, patient, since, withSource: true));

        // The clinic cut off: the cloud app finds out within a couple of seconds; this is that check, now.
        Assert.False(await apps.CloudCutOff.Services.GetRequiredService<CloudAuditShipper>().ShipAsync(Cancel));
        foreach (var (path, body) in new (string, object)[]
        {
            (Orders(patient), Lab("Lipid panel")),
            ($"{Orders(patient)}/{signed.Id}/discontinue", new { reason = "Synthetic: not needed" }),
            ($"{Orders(patient)}/{signed.Id}/results/acknowledge", new { seen = results.Seen }),
            ($"/api/desktop/patients/{patient}/refills/{request}/decline", new { message = "Synthetic: no." }),
        })
        {
            using var refused = await SendAsync(apps.CloudCutOff, HttpMethod.Post, path, token, body);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            Assert.Equal("""{"problem":"Not saved. The clinic's server can't be reached."}""", await refused.Content.ReadAsStringAsync(Cancel));
        }

        var cutOrders = await ReadAsync<OrdersAnswer>(apps.CloudCutOff, Orders(patient), token);
        Assert.Equal((true, false), (cutOrders.OnPanel, cutOrders.Writable));
        var cutResults = await ReadAsync<ResultsAnswer>(apps.CloudCutOff, $"{Orders(patient)}/{signed.Id}/results", token);
        Assert.False(cutResults.CanEnter || cutResults.CanAcknowledge);
        Assert.True(cutResults.OpenToResults);
        Assert.False((await ReadAsync<RefillAnswer>(apps.CloudCutOff, $"/api/desktop/patients/{patient}/refills/{request}", token)).Writable);
        Assert.Equal(1, await OrderTests.OrdersAsync(apps, patient));
        Assert.StartsWith("requested|", Assert.Single(await RefillRequestTests.RequestsAsync(apps, patient)));
    }

    // What each read records, as its page's records it: the action (a sensitive refill request is a view of sensitive
    // items), the table and the part; the proposal's form its two reads; a stale acknowledgment its second read; and
    // the reads under emergency access.
    [Fact]
    public async Task Each_route_records_what_its_page_records()
    {
        var (clinician, session, person) = await VisitSummaryTests.PortalPatientAsync(apps, "Auditdeskorders");
        var patient = person.Patient;
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        var order = await SignedAsync(patient, token, Lab("Complete blood count (CBC)"));
        await AnswerAsync<ResultsSaved>(await SendAsync(apps.OnPrem, HttpMethod.Post, $"{Orders(patient)}/{order}/results", token,
            new { values = new Dictionary<string, string> { [ResultTests.Hemoglobin] = "13" }, collectedAt = await CollectedAsync() }));
        await RefillRequestTests.MedicationAsync(apps, patient, sensitive: true);
        using (var asked = await RefillRequestTests.AskAsync(person.Client, RefillRequestTests.Lisinopril, sensitive: true))
        {
            Assert.Equal(RefillRequestTests.PortalPath, PathOf(asked));
        }

        var request = await RefillRequestTests.RequestIdAsync(apps, patient);
        var proposal = (await DictationProposalTests.DictateAsync(apps, session, patient)).Order;

        // Each page's read, then the API's, recorded alike.
        foreach (var (page, api, expected) in new (string, string, string[])[]
        {
            ($"/patients/{patient}/orders/discontinued", $"{Orders(patient)}/discontinued", ["read patients orders"]),
            (OrderTests.FormPath(patient, "lab"), $"{Orders(patient)}/form?type=lab", ["read patients orders"]),
            (ResultTests.Path(patient, order), $"{Orders(patient)}/{order}/results", ["read patients results"]),
            (RefillRequestTests.ReviewPath(patient, request), $"/api/desktop/patients/{patient}/refills/{request}", ["read_sensitive patients refills"]),
            (RefillRequestTests.ApprovePath(patient, request), $"{Orders(patient)}/form?refill={request}", ["read_sensitive patients refills"]),
            (DictationProposalTests.OrderFormPath(patient, proposal, "lab"), $"{Orders(patient)}/form?type=lab&proposal={proposal}", []),
        })
        {
            var before = DateTimeOffset.UtcNow;
            Assert.Equal(HttpStatusCode.OK, (await session.Client.GetAsync(page, Cancel)).StatusCode);
            var pageReads = await ReadRowsSinceAsync(clinician.Id, patient, before);
            var between = DateTimeOffset.UtcNow;
            using (var answered = await SendAsync(apps.OnPrem, HttpMethod.Get, api, token, null))
            {
                Assert.True(answered.StatusCode == HttpStatusCode.OK, $"{api}: {(int)answered.StatusCode}");
            }

            var apiReads = await ReadRowsSinceAsync(clinician.Id, patient, between);
            Assert.Equal(pageReads, apiReads);
            if (expected.Length > 0)
            {
                Assert.Equal(expected, apiReads);
            }
            else
            {
                // The proposal's form: the patient's read and the proposal's own reads, as the page records them.
                Assert.Contains("read patients orders", apiReads);
                Assert.True(apiReads.Count > 1, string.Join(", ", apiReads));
            }
        }

        // The orders list: one read with the orders' part, as the discontinued list's.
        var listed = DateTimeOffset.UtcNow;
        await ReadAsync<OrdersAnswer>(apps.OnPrem, Orders(patient), token);
        Assert.Equal(["read patients orders"], await ReadRowsSinceAsync(clinician.Id, patient, listed));

        // A stale acknowledgment: acknowledged first on the page, then the API's, with what it was shown, reads the
        // order again to say how it stands, as the page's post does.
        var shown = await ReadAsync<ResultsAnswer>(apps.OnPrem, $"{Orders(patient)}/{order}/results", token);
        using (var acknowledged = await ResultTests.AcknowledgeAsync(session.Client, patient, order))
        {
            Assert.Equal(HttpStatusCode.OK, acknowledged.StatusCode);
        }

        var stale = DateTimeOffset.UtcNow;
        using (var late = await SendAsync(apps.OnPrem, HttpMethod.Post, $"{Orders(patient)}/{order}/results/acknowledge", token, new { seen = shown.Seen }))
        {
            Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        }

        Assert.Equal(["read patients results", "read patients results"], await ReadRowsSinceAsync(clinician.Id, patient, stale));
        Assert.Empty(await WritesSinceAsync(clinician.Id, patient, stale));

        // Under emergency access, a colleague's reads of the lists and results, with the pages' parts.
        var covering = await apps.CreateStaffAsync("Dr. Desktop Covering Orders", StaffRoles.Clinician);
        var coveringToken = await apps.DesktopSignInAsync(apps.OnPrem, covering);
        await AnswerAsync<EmergencyAccessStarted>(await SendAsync(apps.OnPrem, HttpMethod.Post, $"/api/desktop/patients/{patient}/emergency-access", coveringToken,
            new { reason = EmergencyAccessFlows.Reason }));
        await ReadAsync<OrdersAnswer>(apps.OnPrem, Orders(patient), coveringToken);
        await ReadAsync<DiscontinuedAnswer>(apps.OnPrem, $"{Orders(patient)}/discontinued", coveringToken);
        await ReadAsync<ResultsAnswer>(apps.OnPrem, $"{Orders(patient)}/{order}/results", coveringToken);
        Assert.Equal(["read patients orders", "read patients orders", "read patients results"],
            await ReadRowsSinceAsync(covering.Id, patient, DateTimeOffset.MinValue));
    }

    // A request whose medication was stopped can't be approved: the request says why in the page's words, and the form
    // and signing refuse it with nothing saved. An approval and a decline each email the patient once.
    [Fact]
    public async Task A_refill_no_longer_renewable_is_refused_and_each_answer_emails_the_patient_once()
    {
        var (clinician, _, person) = await VisitSummaryTests.PortalPatientAsync(apps, "Stoppeddesk");
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        var medication = await RefillRequestTests.MedicationAsync(apps, person.Patient);
        using (var asked = await RefillRequestTests.AskAsync(person.Client, RefillRequestTests.Lisinopril))
        {
            Assert.Equal(RefillRequestTests.PortalPath, PathOf(asked));
        }

        var request = await RefillRequestTests.RequestIdAsync(apps, person.Patient);
        await apps.QueryAsync("UPDATE ehr.medication_statements SET status = 'stopped' WHERE id = @id RETURNING id::text", ("id", medication));
        var shown = await ReadAsync<RefillAnswer>(apps.OnPrem, $"/api/desktop/patients/{person.Patient}/refills/{request}", token);
        Assert.Equal((false, "The medication is no longer active on the chart (Stopped)."), (shown.Renewable, shown.NotRenewable));
        const string words = "Not saved. This refill request can't be approved. The medication is no longer active or doesn't match.";
        using (var form = await SendAsync(apps.OnPrem, HttpMethod.Get, $"{Orders(person.Patient)}/form?refill={request}", token, null))
        {
            await AssertRefusedAsync(form, HttpStatusCode.Conflict, words, OrderRefusalCodes.RefillClosed);
        }

        using (var sign = await SendAsync(apps.OnPrem, HttpMethod.Post, Orders(person.Patient), token,
            Medication(RefillRequestTests.Lisinopril) with { Refill = request }))
        {
            await AssertRefusedAsync(sign, HttpStatusCode.Conflict, words, OrderRefusalCodes.RefillClosed);
        }

        Assert.Equal(0, await OrderTests.OrdersAsync(apps, person.Patient));
        Assert.StartsWith("requested|", Assert.Single(await RefillRequestTests.RequestsAsync(apps, person.Patient)));

        // Approved: one email to the patient. Declined, for another: one email to that patient.
        var (_, _, approving) = await VisitSummaryTests.PortalPatientAsync(apps, "Emaildesk");
        await RefillRequestTests.MedicationAsync(apps, approving.Patient);
        using (var asked = await RefillRequestTests.AskAsync(approving.Client, RefillRequestTests.Lisinopril))
        {
            Assert.Equal(RefillRequestTests.PortalPath, PathOf(asked));
        }

        var approve = await RefillRequestTests.RequestIdAsync(apps, approving.Patient);
        var emails = EmailsTo(approving.Email);
        await AnswerAsync<OrderSigned>(await SendAsync(apps.OnPrem, HttpMethod.Post, Orders(approving.Patient), token,
            Medication(RefillRequestTests.Lisinopril) with { Refill = approve }));
        Assert.Equal(emails + 1, EmailsTo(approving.Email));

        var (_, _, declining) = await VisitSummaryTests.PortalPatientAsync(apps, "Emaildeskdecline");
        await RefillRequestTests.MedicationAsync(apps, declining.Patient);
        using (var asked = await RefillRequestTests.AskAsync(declining.Client, RefillRequestTests.Lisinopril))
        {
            Assert.Equal(RefillRequestTests.PortalPath, PathOf(asked));
        }

        var decline = await RefillRequestTests.RequestIdAsync(apps, declining.Patient);
        var declineEmails = EmailsTo(declining.Email);
        await AnswerAsync<RefillDeclinedAnswer>(await SendAsync(apps.OnPrem, HttpMethod.Post, $"/api/desktop/patients/{declining.Patient}/refills/{decline}/decline", token,
            new { message = "Synthetic: please book a visit first." }));
        Assert.Equal(declineEmails + 1, EmailsTo(declining.Email));
    }

    // The database's own late refusals, found after the form was read: another order of the same item signed at the
    // same moment (a 400 asking for the duplicate's reason), and the order to change discontinued at the same moment (a
    // 409, gone); nothing saved. A warning that appeared since (Unsafe) is the domain's refusal, with the form's words.
    [Fact]
    public async Task The_databases_late_refusals_are_answered_with_the_pages_words_and_nothing_saved()
    {
        var (clinician, patient, token) = await OnPanelAsync("Latedesk");

        // A colleague's session signs the same item, and holds its transaction open while the API's request waits.
        await using (var scope = apps.OnPrem.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<UserContext>().UserId = clinician.Id;
            var db = scope.ServiceProvider.GetRequiredService<EhrDbContext>();
            var orders = scope.ServiceProvider.GetRequiredService<ClinicalOrders>();
            var item = await db.OrderCatalogItems.AsNoTracking().SingleAsync(i => i.Display == "Lipid panel", Cancel);
            await using var held = await db.Database.BeginTransactionAsync(Cancel);
            var (first, _) = await orders.SignAsync(patient, item, """{"indication":"Synthetic"}""", null, Cancel);
            Assert.NotNull(first);

            var signing = SendAsync(apps.OnPrem, HttpMethod.Post, Orders(patient), token, Lab("Lipid panel"));
            await WaitingForALockAsync();
            await held.CommitAsync(Cancel);
            using var duplicate = await signing;
            Assert.Equal(["Reason for duplicate order is required."], await ErrorsAsync(duplicate, "duplicateReason"));
        }

        Assert.Equal(1, await OrderTests.OrdersAsync(apps, patient));

        // The order to change, discontinued by a colleague at the same moment.
        var replaced = Guid.Parse((await apps.QueryAsync("SELECT id::text FROM ehr.orders WHERE patient_id = @p", ("p", patient))).Single());
        await using (var scope = apps.OnPrem.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<UserContext>().UserId = clinician.Id;
            var db = scope.ServiceProvider.GetRequiredService<EhrDbContext>();
            var orders = scope.ServiceProvider.GetRequiredService<ClinicalOrders>();
            await using var held = await db.Database.BeginTransactionAsync(Cancel);
            Assert.True(await orders.DiscontinueAsync(replaced, patient, "lab", "Synthetic: stopped by a colleague", Cancel));

            var changing = SendAsync(apps.OnPrem, HttpMethod.Post, Orders(patient), token, Lab("Lipid panel", replaces: replaced));
            await WaitingForALockAsync();
            await held.CommitAsync(Cancel);
            using var gone = await changing;
            await AssertRefusedAsync(gone, HttpStatusCode.Conflict, "Not saved. This order is no longer active.", OrderRefusalCodes.Gone);
        }

        Assert.Equal(1, await OrderTests.OrdersAsync(apps, patient));
        Assert.Equal(0, await OrderTests.ActiveAsync(apps, patient));

        // Unsafe: a form read before the allergy was recorded holds no warning; the database finds it when it signs.
        await SafetyTests.AllergyAsync(apps, patient, "amoxicillin");
        await using (var scope = apps.OnPrem.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<UserContext>().UserId = clinician.Id;
            var db = scope.ServiceProvider.GetRequiredService<EhrDbContext>();
            var orders = scope.ServiceProvider.GetRequiredService<ClinicalOrders>();
            var phi = scope.ServiceProvider.GetRequiredService<PhiReader>();
            await using var transaction = await db.Database.BeginTransactionAsync(Cancel);
            var entry = new OrderEntry("medication", "Amoxicillin 500 mg capsule", MedicationDetails, null, null, true, null);
            var (item, errors) = await orders.CheckAsync("medication", entry.Item, entry.Details, Cancel);
            Assert.Empty(errors);
            var form = (await phi.OrderFormAsync(patient, catalogCode: null, replaces: null, Cancel))!;
            var (order, refusal) = await OrderSigning.SignAsync(orders, patient, item!, form, entry, null, null, null, Cancel);
            Assert.Equal((null, SignRefusal.Unsafe), (order, refusal));
            Assert.Equal(new Dictionary<string, string> { ["SafetyReason"] = "Override reason is required." }, OrderSigning.AfterRefusal(refusal!.Value));
            await transaction.RollbackAsync(Cancel);
        }

        // Through the API, the same order is refused with the field's words until the reason is given.
        using var unsafeOrder = await SendAsync(apps.OnPrem, HttpMethod.Post, Orders(patient), token, Medication("Amoxicillin 500 mg capsule"));
        Assert.Equal(["Override reason is required."], await ErrorsAsync(unsafeOrder, "safetyReason"));
    }

    // On a clinic clock that isn't UTC, the collection time is read on it: a time in the future, and one the clocks skip
    // that day, are refused with the page's words, and nothing is filed.
    [Fact]
    public async Task The_collection_time_is_read_on_the_clinics_clock()
    {
        var (_, patient, token) = await OnPanelAsync("Clockdesk");
        using var chicago = ClinicTimeTests.Chicago(apps);
        var order = await SignedAsync(patient, token, Lab("Complete blood count (CBC)"));
        var path = $"{Orders(patient)}/{order}/results";

        var shown = await ReadAsync<ResultsAnswer>(chicago, path, token);
        Assert.Equal(("clinic time", "America/Chicago"), (shown.ClockName, shown.ClinicTimeZone));

        foreach (var (collected, words) in new[]
        {
            (ClinicTimeTests.ChicagoClock.Now.AddHours(2).ToString("yyyy-MM-ddTHH:mm"), "Sample collected must not be in the future."),
            ("2026-03-08T02:30", "The clocks go forward that day, so that time doesn't exist. Enter another time."),
        })
        {
            using var refused = await SendAsync(chicago, HttpMethod.Post, path, token,
                new { values = new Dictionary<string, string> { [ResultTests.Hemoglobin] = "13" }, collectedAt = collected });
            Assert.Equal([words], await ErrorsAsync(refused, "collectedAt"));
        }

        Assert.Empty(await ResultTests.FiledAsync(apps, patient));
        await AnswerAsync<ResultsSaved>(await SendAsync(chicago, HttpMethod.Post, path, token,
            new { values = new Dictionary<string, string> { [ResultTests.Hemoglobin] = "13" }, collectedAt = ClinicTimeTests.ChicagoClock.Now.AddMinutes(-5).ToString("yyyy-MM-ddTHH:mm") }));
        Assert.Equal(["718-7 13 normal"], await ResultTests.FiledAsync(apps, patient));
    }

    async Task<(StaffAccount Clinician, Guid Patient, string Token)> OnPanelAsync(string family)
    {
        var clinician = await apps.CreateStaffAsync($"Dr. {family}", StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Synthetic", family);
        await apps.AssignAsync(clinician, patient);
        return (clinician, patient, await apps.DesktopSignInAsync(apps.OnPrem, clinician));
    }

    async Task<Guid> SignedAsync(Guid patient, string token, OrderRequest order) =>
        (await AnswerAsync<OrderSigned>(await SendAsync(apps.OnPrem, HttpMethod.Post, Orders(patient), token, order))).Id;

    async Task<string> CollectedAsync() => (await apps.Database.NowAsync()).AddMinutes(-5).ToString("yyyy-MM-ddTHH:mm");

    int EmailsTo(string address) => apps.Emails.Sent.Count(email => email.To == address);

    // Until a connection waits for a lock another holds: the API's request, behind the colleague's transaction.
    async Task WaitingForALockAsync()
    {
        for (var tries = 0; tries < 400; tries++)
        {
            if ((await apps.QueryAsync("SELECT count(*)::text FROM pg_stat_activity WHERE wait_event_type = 'Lock' AND datname = current_database()")).Single() != "0")
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), Cancel);
        }

        Assert.Fail("The API's request never waited for the colleague's transaction.");
    }

    // "action table part" (and the source, when asked) for each read of the patient by the account since the moment.
    Task<List<string>> ReadRowsSinceAsync(Guid actor, Guid patient, DateTimeOffset since, bool withSource = false) => apps.QueryAsync(
        $"""
        SELECT action || ' ' || table_name || ' ' || coalesce(part, 'none'){(withSource ? " || ' ' || source" : "")} FROM ehr.audit_events
        WHERE actor_id = @a AND patient_id = @p AND action = ANY(@reads) AND occurred_at >= @since ORDER BY 1
        """,
        ("a", actor), ("p", patient), ("reads", AuditActions.Reads), ("since", since));

    Task<List<string>> WritesSinceAsync(Guid actor, Guid patient, DateTimeOffset since) => apps.QueryAsync(
        "SELECT action || ' ' || coalesce(table_name, '-') FROM ehr.audit_events WHERE actor_id = @a AND patient_id = @p AND NOT action = ANY(@reads) AND occurred_at >= @since ORDER BY 1",
        ("a", actor), ("p", patient), ("reads", AuditActions.Reads), ("since", since));

    static async Task<List<string>> ErrorsAsync(HttpResponseMessage response, string field)
    {
        var body = await response.Content.ReadAsStringAsync(Cancel);
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{(int)response.StatusCode}: {body}");
        var errors = JsonDocument.Parse(body).RootElement.GetProperty("errors");
        Assert.True(errors.TryGetProperty(field, out var messages), body);
        return [.. messages.EnumerateArray().Select(e => e.GetString()!)];
    }

    static async Task AssertRefusedAsync(HttpResponseMessage response, HttpStatusCode status, string problem, string code)
    {
        var body = await response.Content.ReadAsStringAsync(Cancel);
        Assert.True(response.StatusCode == status, $"{(int)response.StatusCode}: {body}");
        var refusal = JsonSerializer.Deserialize<Refusal>(body, JsonSerializerOptions.Web)!;
        Assert.Equal((problem, code), (refusal.Problem, refusal.Code));
    }

    static async Task<T> ReadAsync<T>(WebApplicationFactory<Program> app, string path, string token) =>
        await AnswerAsync<T>(await SendAsync(app, HttpMethod.Get, path, token, null));

    static async Task<HttpResponseMessage> SendAsync(WebApplicationFactory<Program> app, HttpMethod method, string path, string token, object? body)
    {
        using var request = new HttpRequestMessage(method, path)
        {
            Content = body is null ? null : JsonContent.Create(body, body.GetType(), options: JsonSerializerOptions.Web),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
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
}
