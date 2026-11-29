using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Ehr.Data.Accounts;
using Ehr.Data.Audit;
using Ehr.Web.Api.Desktop;
using Xunit;
using static Ehr.Web.Tests.Browser;

namespace Ehr.Web.Tests;

// The desktop's orders, results and refill requests (Api/Desktop/DesktopOrdersApi.cs): each route by the web page's rules
// and words (OrderSigning, ClinicalOrders, LabResults, RefillRequests), recording what the page records, as the same
// clinician; the chart's gate before anything is read; and the page's checks as field errors with nothing saved.
public class DesktopOrdersApiTests(WebApps apps) : IClassFixture<WebApps>
{
    static string Orders(Guid patient) => $"/api/desktop/patients/{patient}/orders";

    static readonly Dictionary<string, string?> CbcDetails = new() { ["indication"] = "Synthetic fatigue" };

    static readonly Dictionary<string, string?> MedicationDetails = new() { ["dose"] = "50 mg", ["route"] = "By mouth", ["frequency"] = "Once a day" };

    // One CBC signed on the web's form and one through the API leave the same audit rows, reads and writes, by the same
    // clinician; the API answers the order, and the form the desktop opens first is the page's one recorded read.
    [Fact]
    public async Task Signing_an_order_records_what_the_order_form_records()
    {
        var (clinician, web, session) = await OrderTests.OnPanelAsync(apps);
        var desktop = await PatientAsync(clinician, "Signdesk");
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);

        await OrderTests.SignedAsync(session.Client, web, "lab", "Complete blood count (CBC)", OrderTests.Cbc);
        var form = await ReadAsync<OrderFormAnswer>($"{Orders(desktop)}/form?type=lab", token);
        var signed = await AnswerAsync<OrderSigned>(await PostAsync($"{Orders(desktop)}", token, Lab("Complete blood count (CBC)")));

        Assert.Equal("lab", form.Type);
        Assert.Contains("Complete blood count (CBC)", form.Catalog);
        Assert.Equal([("indication", "Reason for the test", true), ("notes", "Notes for the lab", false)],
            form.Fields.Select(f => (f.Name, f.Label, f.Required)));
        Assert.Equal(["Lab", "Imaging", "Medication", "Referral"], form.Types.Select(t => t.Name));
        Assert.Null(form.Check);
        Assert.Equal(("Complete blood count (CBC)", false, false), (signed.Display, signed.Changed, signed.RefillApproved));
        Assert.Equal(await WritesAsync(clinician.Id, web), await WritesAsync(clinician.Id, desktop));
        Assert.Contains("insert orders", await WritesAsync(clinician.Id, desktop));
        // The web's sign-in lands on the clinic's home, which lists the panel: the order form's reads beside it are the API's.
        Assert.Equal((await ReadsAsync(clinician.Id, web)).Where(read => read != "patients panel"), await ReadsAsync(clinician.Id, desktop));
        Assert.Equal(["patients orders", "patients orders"], await ReadsAsync(clinician.Id, desktop));
        Assert.Equal(await OrderRowsAsync(web), await OrderRowsAsync(desktop));

        var listed = await ReadAsync<OrdersAnswer>(Orders(desktop), token);
        var order = Assert.Single(listed.Active);
        Assert.Equal((signed.Id, "Lab", "Reason for the test: Synthetic fatigue"), (order.Id, order.TypeName, order.Summary));
        Assert.True(listed.OnPanel && listed.Writable);
        Assert.Equal("UTC", listed.ClinicTimeZone);
    }

    // The form's rules, each a field error with the page's words; nothing saved and no write recorded.
    [Theory]
    [InlineData("lab", "", "indication", "Synthetic fatigue", "item", "Item is required.")]
    [InlineData("lab", "Not a real test", "indication", "Synthetic fatigue", "item", "Item must be selected from the list.")]
    [InlineData("lab", "Complete blood count (CBC)", "indication", "", "indication", "Reason for the test is required.")]
    [InlineData("lab", "Complete blood count (CBC)", "indication", "LONG", "indication", "Reason for the test must be 200 characters or less.")]
    [InlineData("medication", "Metformin 500 mg tablet", "dose", "", "dose", "Dose is required.")]
    [InlineData("nothing", "Complete blood count (CBC)", "indication", "Synthetic", "type", "Select an order type.")]
    public async Task Each_rule_of_the_form_is_a_field_error_in_its_words_and_nothing_is_saved(
        string type, string item, string detail, string value, string field, string problem)
    {
        var clinician = await apps.ClinicianAsync();
        var patient = await PatientAsync(clinician, "Ruledesk");
        var token = await apps.DesktopTokenAsync();
        var details = new Dictionary<string, string?>(type == "medication" ? MedicationDetails : CbcDetails)
        {
            [detail] = value == "LONG" ? new string('a', 201) : value,
        };

        using var response = await PostAsync(Orders(patient), token, new { type, item, details });

        Assert.Equal([problem], await ErrorsAsync(response, field));
        Assert.Empty(await WritesAsync(clinician.Id, patient));
        Assert.Equal(0, await OrderTests.OrdersAsync(apps, patient));
    }

    // A duplicate needs its reason, and a change's reason has the page's limit: field errors, nothing saved.
    [Fact]
    public async Task A_duplicate_needs_a_reason_and_a_reason_has_the_pages_limit()
    {
        var clinician = await apps.ClinicianAsync();
        var patient = await PatientAsync(clinician, "Dupdesk");
        var token = await apps.DesktopTokenAsync();
        var first = await AnswerAsync<OrderSigned>(await PostAsync(Orders(patient), token, Lab("Complete blood count (CBC)")));

        using (var duplicate = await PostAsync(Orders(patient), token, Lab("complete blood count (cbc)")))
        {
            Assert.Equal(["Reason for duplicate order is required."], await ErrorsAsync(duplicate, "duplicateReason"));
        }

        // The form with the item shows the duplicate, as the page does with its error.
        var form = await ReadAsync<OrderFormAnswer>($"{Orders(patient)}/form?type=lab&item=Complete%20blood%20count%20(CBC)", token);
        Assert.Equal("Complete blood count (CBC)", Assert.Single(form.Check!.Duplicates).Display);
        Assert.Empty(form.Check.Warnings);

        using (var tooLong = await PostAsync(Orders(patient), token, Lab("Complete blood count (CBC)", duplicateReason: new string('a', 501))))
        {
            Assert.Equal(["Reason must be 500 characters or less."], await ErrorsAsync(tooLong, "duplicateReason"));
        }

        using (var change = await PostAsync(Orders(patient), token, Lab("Complete blood count (CBC)", replaces: first.Id, changeReason: new string('a', 501))))
        {
            Assert.Equal(["Reason must be 500 characters or less."], await ErrorsAsync(change, "changeReason"));
        }

        Assert.Equal(1, await OrderTests.OrdersAsync(apps, patient));
        var again = await AnswerAsync<OrderSigned>(await PostAsync(Orders(patient), token, Lab("Complete blood count (CBC)", duplicateReason: "Synthetic: repeat")));
        Assert.NotEqual(first.Id, again.Id);
        Assert.Equal(2, await OrderTests.ActiveAsync(apps, patient));
    }

    // An allergy stops the order until an override reason is given; the warning is the server's, in the page's words,
    // from the form read with the item; signed with the reason, the order keeps it and what was found.
    [Fact]
    public async Task An_allergy_stops_the_order_until_a_reason_and_its_warning_is_the_servers()
    {
        var clinician = await apps.ClinicianAsync();
        var patient = await PatientAsync(clinician, "Allergydesk");
        await SafetyTests.AllergyAsync(apps, patient, "amoxicillin");
        var token = await apps.DesktopTokenAsync();

        using (var stopped = await PostAsync(Orders(patient), token, Medication("Amoxicillin 500 mg capsule")))
        {
            Assert.Equal(["Override reason is required."], await ErrorsAsync(stopped, "safetyReason"));
        }

        Assert.Empty(await SafetyTests.OrdersAsync(apps, patient));
        var form = await ReadAsync<OrderFormAnswer>($"{Orders(patient)}/form?type=medication&item=Amoxicillin%20500%20mg%20capsule", token);
        var check = form.Check!;
        Assert.True(check.Stops);
        var warning = Assert.Single(check.Warnings);
        Assert.Equal(("allergy", "Allergy: Amoxicillin", "Major", true), (warning.Kind, warning.Heading, warning.Severity, warning.NeedsReason));
        Assert.StartsWith("Recorded allergy to Amoxicillin.", warning.Advice);
        Assert.Equal("Source: The patient's chart.", warning.Source);

        await AnswerAsync<OrderSigned>(await PostAsync(Orders(patient), token, Medication("Amoxicillin 500 mg capsule", safetyReason: "Synthetic: allergy ruled out by testing")));
        Assert.Equal(["Synthetic: allergy ruled out by testing|allergy:major:chart"], await SafetyTests.OrdersAsync(apps, patient));
    }

    // A note that doesn't stop the order is shown once first: a 409 with its code and nothing saved; then signed, the
    // note kept on the order and no reason asked.
    [Fact]
    public async Task A_note_that_does_not_stop_the_order_is_shown_once_first()
    {
        var clinician = await apps.ClinicianAsync();
        var patient = await PatientAsync(clinician, "Notedesk");
        var token = await apps.DesktopTokenAsync();
        await AnswerAsync<OrderSigned>(await PostAsync(Orders(patient), token, Medication("Metformin 500 mg tablet") with { SafetySeen = true }));

        using (var first = await PostAsync(Orders(patient), token, Medication("Lisinopril 10 mg tablet")))
        {
            Assert.Equal(HttpStatusCode.Conflict, first.StatusCode);
            var refusal = (await first.Content.ReadFromJsonAsync<Refusal>(JsonSerializerOptions.Web, Cancel))!;
            Assert.Equal(("Not signed. These don't stop the order. Sign again to continue.", OrderRefusalCodes.Notes), (refusal.Problem, refusal.Code));
        }

        var check = (await ReadAsync<OrderFormAnswer>($"{Orders(patient)}/form?type=medication&item=Lisinopril%2010%20mg%20tablet", token)).Check!;
        Assert.False(check.Stops);
        var note = Assert.Single(check.Warnings);
        Assert.Equal(("Moderate", false, "Source: DDInter 2.0."), (note.Severity, note.NeedsReason, note.Source));
        Assert.NotNull(note.LookUp);
        Assert.Equal(1, await OrderTests.OrdersAsync(apps, patient));

        await AnswerAsync<OrderSigned>(await PostAsync(Orders(patient), token, Medication("Lisinopril 10 mg tablet") with { SafetySeen = true }));
        Assert.Equal(["-|-", "-|interaction:moderate:ddinter"], await SafetyTests.OrdersAsync(apps, patient));
    }

    // A change signs a new order and discontinues the old as replaced; discontinuing takes the page's reason rule; both
    // are listed as discontinued; and an order no longer active is a 409, nothing saved. The discontinuation records
    // what the page's does.
    [Fact]
    public async Task Changing_and_discontinuing_follow_the_pages_rules_and_record_what_they_record()
    {
        var (clinician, web, session) = await OrderTests.OnPanelAsync(apps);
        var patient = await PatientAsync(clinician, "Changedesk");
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        var original = await AnswerAsync<OrderSigned>(await PostAsync(Orders(patient), token, Lab("Complete blood count (CBC)")));

        var changeForm = await ReadAsync<OrderFormAnswer>($"{Orders(patient)}/form?type=imaging&replaces={original.Id}", token);
        Assert.Equal(("lab", "Complete blood count (CBC)", "Synthetic fatigue"), (changeForm.Type, changeForm.Item, changeForm.Details["indication"]));
        Assert.Empty(changeForm.Types);
        Assert.Equal(original.Id, changeForm.Replaced!.Id);

        var changed = await AnswerAsync<OrderSigned>(await PostAsync(Orders(patient), token,
            Lab("Complete blood count (CBC)", replaces: original.Id) with { Details = new() { ["indication"] = "Synthetic: repeat" } }));
        Assert.True(changed.Changed);
        Assert.StartsWith($"revoked|Replaced by a changed order|{clinician.Id}|-|{changed.Id}", await OrderTests.RowAsync(apps, original.Id));

        using (var gone = await PostAsync($"{Orders(patient)}/{original.Id}/discontinue", token, new { reason = "Synthetic: no longer needed" }))
        {
            await AssertRefusedAsync(gone, HttpStatusCode.Conflict, "Not saved. This order is no longer active.", OrderRefusalCodes.Gone);
        }

        using (var missing = await PostAsync($"{Orders(patient)}/{changed.Id}/discontinue", token, new { reason = "   " }))
        {
            Assert.Equal(["Reason for discontinuing is required."], await ErrorsAsync(missing, "reason"));
        }

        var webOrder = await OrderTests.SignedAsync(session.Client, web, "lab", "Complete blood count (CBC)", OrderTests.Cbc);
        using (var page = await OrderTests.DiscontinueAsync(session.Client, web, webOrder, "Synthetic: no longer needed"))
        {
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        }

        var before = DateTimeOffset.UtcNow;
        await AnswerAsync<OrderDiscontinued>(await PostAsync($"{Orders(patient)}/{changed.Id}/discontinue", token, new { reason = "Synthetic: no longer needed" }));
        Assert.Equal(await LatestWriteAsync(clinician.Id, web), await LatestWriteAsync(clinician.Id, patient));
        Assert.Equal(["update orders"], await WritesSinceAsync(clinician.Id, patient, before));

        var discontinued = await ReadAsync<DiscontinuedAnswer>($"{Orders(patient)}/discontinued", token);
        Assert.Equal([(changed.Id, false, "Synthetic: no longer needed"), (original.Id, true, "Replaced by a changed order")],
            discontinued.Orders.Select(o => (o.Id, o.Changed, o.Reason)));
        Assert.Equal((false, 100), (discontinued.More, discontinued.Limit));
        Assert.Empty((await ReadAsync<OrdersAnswer>(Orders(patient), token)).Active);
    }

    // Results: filed with the page's rules, flagged against the range, acknowledged once, with the page's words; the
    // writes are the page's.
    [Fact]
    public async Task Results_are_filed_flagged_and_acknowledged_as_the_page_does()
    {
        var (clinician, web, session) = await OrderTests.OnPanelAsync(apps);
        var patient = await PatientAsync(clinician, "Resultdesk");
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        var webOrder = await OrderTests.SignedAsync(session.Client, web, "lab", "Complete blood count (CBC)", OrderTests.Cbc);
        var order = (await AnswerAsync<OrderSigned>(await PostAsync(Orders(patient), token, Lab("Complete blood count (CBC)")))).Id;
        var path = $"{Orders(patient)}/{order}/results";

        var empty = await ReadAsync<ResultsAnswer>(path, token);
        Assert.Empty(empty.Filed);
        Assert.True(empty.OpenToResults && empty.CanEnter && !empty.CanAcknowledge);
        Assert.Contains(empty.Waiting, test => test.Code == ResultTests.Hemoglobin && test.Hint == "(g/dL; reference range 12 to 17.5)");
        Assert.Equal("UTC", empty.ClockName);

        var collected = (await apps.Database.NowAsync()).AddMinutes(-5).ToString("yyyy-MM-ddTHH:mm");
        using (var notANumber = await PostAsync(path, token, new { values = new Dictionary<string, string> { [ResultTests.Hemoglobin] = "ten" }, collectedAt = collected }))
        {
            Assert.Equal(["Result must be a number."], await ErrorsAsync(notANumber, ResultTests.Hemoglobin));
        }

        using (var none = await PostAsync(path, token, new { values = new Dictionary<string, string>(), collectedAt = "" }))
        {
            Assert.Equal(["At least one result is required."], await ErrorsAsync(none, "values"));
        }

        Assert.Empty(await WritesSinceAsync(clinician.Id, patient, DateTimeOffset.UtcNow.AddSeconds(-30), "observations"));
        using (var page = await ResultTests.FileAsync(apps, session.Client, web, webOrder, (ResultTests.Hemoglobin, "10"), (ResultTests.Platelets, "250")))
        {
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        }

        Assert.Equal("filed", (await AnswerAsync<ResultsSaved>(await PostAsync(path, token,
            new { values = new Dictionary<string, string> { [ResultTests.Hemoglobin] = "10", [ResultTests.Platelets] = "250" }, collectedAt = collected }))).Done);

        var filed = await ReadAsync<ResultsAnswer>(path, token);
        Assert.Equal(1, filed.Abnormal);
        var hemoglobin = filed.Filed[0];
        Assert.Equal((ResultTests.Hemoglobin, "10 g/dL", "Low", "12 to 17.5 g/dL"), (hemoglobin.Code, hemoglobin.Value, hemoglobin.Flag, hemoglobin.Range));
        Assert.True(filed.CanAcknowledge);

        using (var stale = await PostAsync($"{path}/acknowledge", token, new { seen = "0-0" }))
        {
            await AssertRefusedAsync(stale, HttpStatusCode.Conflict, "Not saved. This order changed while the page was open.", OrderRefusalCodes.Stale);
        }

        using (var page = await ResultTests.AcknowledgeAsync(session.Client, web, webOrder))
        {
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        }

        Assert.Equal("acknowledged", (await AnswerAsync<ResultsSaved>(await PostAsync($"{path}/acknowledge", token, new { seen = filed.Seen }))).Done);
        Assert.Equal(await WritesAsync(clinician.Id, web), await WritesAsync(clinician.Id, patient));
        var acknowledged = await ReadAsync<ResultsAnswer>(path, token);
        Assert.Equal(("Dr. Test", false), (acknowledged.AcknowledgedBy, acknowledged.CanAcknowledge));
        using (var again = await PostAsync($"{path}/acknowledge", token, new { seen = acknowledged.Seen }))
        {
            Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        }

        var listed = Assert.Single((await ReadAsync<OrdersAnswer>(Orders(patient), token)).Resulted);
        Assert.Equal((order, "Complete blood count (CBC)", 1, true), (listed.Id, listed.Name, listed.Abnormal, listed.Acknowledged));
        Assert.Empty(filed.Trends!);

        // A second CBC's results: each test filed twice now has its trend, as the page draws it.
        var repeat = (await AnswerAsync<OrderSigned>(await PostAsync(Orders(patient), token, Lab("Complete blood count (CBC)", duplicateReason: "Synthetic: repeat")))).Id;
        await AnswerAsync<ResultsSaved>(await PostAsync($"{Orders(patient)}/{repeat}/results", token,
            new { values = new Dictionary<string, string> { [ResultTests.Hemoglobin] = "13" }, collectedAt = (await apps.Database.NowAsync()).AddMinutes(-1).ToString("yyyy-MM-ddTHH:mm") }));
        var trend = Assert.Single((await ReadAsync<ResultsAnswer>($"{Orders(patient)}/{repeat}/results", token)).Trends!);
        Assert.Equal((ResultTests.Hemoglobin, 320, 120), (trend.Code, trend.Width, trend.Height));
        Assert.Equal("g/dL", trend.Unit);
        Assert.Equal([true, false], trend.Points.Select(p => p.Outside));
        Assert.NotNull(trend.Band);
        Assert.Contains("2 values from", trend.Summary);
        Assert.Contains("Latest 13 g/dL. First 10 g/dL. Reference range 12 to 17.5.", trend.Summary);
        Assert.Equal("Values outside the shaded reference range are diamonds.", trend.Note);
        Assert.Equal(["13", "10, outside the range"], trend.Rows.Select(r => r.Value));
    }

    // A refill request: shown as its page shows it, approved by an order for its own product through the form's rules,
    // and a second one declined with the page's rules; each answer recorded as the page's.
    [Fact]
    public async Task A_refill_request_is_approved_through_the_order_form_or_declined_as_the_page_does()
    {
        var (clinician, session, person) = await VisitSummaryTests.PortalPatientAsync(apps, "Refilldesk");
        var patient = person.Patient;
        await RefillRequestTests.MedicationAsync(apps, patient);
        using (var asked = await RefillRequestTests.AskAsync(person.Client, RefillRequestTests.Lisinopril, "Synthetic: running low"))
        {
            Assert.Equal(RefillRequestTests.PortalPath, PathOf(asked));
        }

        var request = await RefillRequestTests.RequestIdAsync(apps, patient);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        var shown = await ReadAsync<RefillAnswer>($"/api/desktop/patients/{patient}/refills/{request}", token);
        Assert.Equal(("waiting", true, null, "Synthetic: running low"), (shown.State, shown.Renewable, shown.NotRenewable, shown.Note));
        Assert.Equal("lisinopril 10 MG Oral Tablet, 1 tablet by mouth daily · Active", shown.OnChart);

        var form = await ReadAsync<OrderFormAnswer>($"{Orders(patient)}/form?refill={request}", token);
        Assert.Equal(("medication", RefillRequestTests.Lisinopril, true), (form.Type, form.Item, form.ItemFixed));
        Assert.Equal("Synthetic: running low", form.Refill!.Note);

        using (var wrong = await PostAsync(Orders(patient), token, Medication("Metformin 500 mg tablet") with { Refill = request, SafetySeen = true }))
        {
            Assert.Equal([$"Item must be {RefillRequestTests.Lisinopril} for this refill."], await ErrorsAsync(wrong, "item"));
        }

        var approved = await AnswerAsync<OrderSigned>(await PostAsync(Orders(patient), token,
            Medication(RefillRequestTests.Lisinopril) with { Refill = request, SafetySeen = true }));
        Assert.True(approved.RefillApproved);
        Assert.StartsWith("completed|", Assert.Single(await RefillRequestTests.RequestsAsync(apps, patient)));
        using (var twice = await PostAsync(Orders(patient), token, Medication(RefillRequestTests.Lisinopril) with { Refill = request, SafetySeen = true }))
        {
            await AssertRefusedAsync(twice, HttpStatusCode.Conflict, "Not saved. This refill request was already answered.", OrderRefusalCodes.RefillClosed);
        }

        // A second request, declined: the page's rules for the message, then its answer, recorded as the page's.
        using (var asked = await RefillRequestTests.AskAsync(person.Client, RefillRequestTests.Lisinopril))
        {
            Assert.Equal(RefillRequestTests.PortalPath, PathOf(asked));
        }

        var second = await RefillRequestTests.RequestIdAsync(apps, patient);
        var decline = $"/api/desktop/patients/{patient}/refills/{second}/decline";
        using (var blank = await PostAsync(decline, token, new { message = "  " }))
        {
            Assert.Equal(["Message to the patient is required."], await ErrorsAsync(blank, "message"));
        }

        using (var tooLong = await PostAsync(decline, token, new { message = new string('a', 1001) }))
        {
            Assert.Equal(["Message to the patient must be 1,000 characters or fewer."], await ErrorsAsync(tooLong, "message"));
        }

        var before = DateTimeOffset.UtcNow;
        await AnswerAsync<RefillDeclinedAnswer>(await PostAsync(decline, token, new { message = "Synthetic: please book a visit first." }));
        Assert.Equal(["update refill_requests"], await WritesSinceAsync(clinician.Id, patient, before, "refill_requests"));
        var declined = await ReadAsync<RefillAnswer>($"/api/desktop/patients/{patient}/refills/{second}", token);
        Assert.Equal(("declined", "Synthetic: please book a visit first."), (declined.State, declined.DeclineMessage));
        using (var again = await PostAsync(decline, token, new { message = "Synthetic: again" }))
        {
            await AssertRefusedAsync(again, HttpStatusCode.Conflict, "Not saved. Someone answered this request first.", OrderRefusalCodes.RefillClosed);
        }

        // The web page's decline of a third records the same write.
        using (var asked = await RefillRequestTests.AskAsync(person.Client, RefillRequestTests.Lisinopril))
        {
            Assert.Equal(RefillRequestTests.PortalPath, PathOf(asked));
        }

        var third = await RefillRequestTests.RequestIdAsync(apps, patient);
        var webBefore = DateTimeOffset.UtcNow;
        using (var page = await RefillRequestTests.DeclineAsync(session.Client, patient, third))
        {
            Assert.Equal(RefillRequestTests.ReviewPath(patient, third), PathOf(page));
        }

        Assert.Equal(["update refill_requests"], await WritesSinceAsync(clinician.Id, patient, webBefore, "refill_requests"));
    }

    // An order the dictation proposed: the form shows the clinician's words and fills in nothing; signing it decides the
    // proposal, recording what the page's post records; once decided, nothing more is saved.
    [Fact]
    public async Task An_order_from_a_dictation_proposal_decides_it_as_the_page_does()
    {
        var dictated = await DictationProposalTests.DictateAsync(apps);
        var token = await apps.DesktopTokenAsync();
        var clinicianId = (await apps.ClinicianAsync()).Id;
        var form = await ReadAsync<OrderFormAnswer>($"{Orders(dictated.Patient)}/form?type=lab&proposal={dictated.Order}", token);
        var proposed = form.Proposed!;
        Assert.Equal((dictated.Order, dictated.Draft, dictated.Review), (proposed.Id, proposed.DraftId, proposed.ReviewId));
        Assert.NotEmpty(proposed.Words);
        Assert.Null(form.Item);
        Assert.Empty(form.Details);
        Assert.Equal(4, form.Types.Count);

        using (var mixed = await PostAsync(Orders(dictated.Patient), token, Lab("Lipid panel", replaces: Guid.NewGuid()) with { Proposal = dictated.Order }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, mixed.StatusCode);
        }

        var before = DateTimeOffset.UtcNow;
        var signed = await AnswerAsync<OrderSigned>(await PostAsync(Orders(dictated.Patient), token, Lab("Lipid panel") with { Proposal = dictated.Order }));
        Assert.True(signed.ProposalOrdered);
        Assert.Equal($"ordered|{signed.Id}|-", await DictationProposalTests.StateAsync(apps, dictated.Order));
        var apiWrites = await WritesSinceAsync(clinicianId, dictated.Patient, before);

        using (var again = await PostAsync(Orders(dictated.Patient), token, Lab("Lipid panel", duplicateReason: "Synthetic: again") with { Proposal = dictated.Order }))
        {
            await AssertRefusedAsync(again, HttpStatusCode.Conflict, "Not saved. This proposal was already decided.", OrderRefusalCodes.ProposalDecided);
        }

        using (var decided = await SendAsync(HttpMethod.Get, $"{Orders(dictated.Patient)}/form?type=lab&proposal={dictated.Order}", token, null))
        {
            await AssertRefusedAsync(decided, HttpStatusCode.Conflict, "Not saved. This proposal was already decided.", OrderRefusalCodes.ProposalDecided);
        }

        // The page's post for a second dictation's proposal records the same writes.
        var second = await DictationProposalTests.DictateAsync(apps, dictated.Session, dictated.Patient);
        var webBefore = DateTimeOffset.UtcNow;
        using (var page = await DictationProposalTests.UC1OrderAsync(second, "Basic metabolic panel (BMP)"))
        {
            Assert.Equal(second.ReviewPath, PathOf(page));
        }

        Assert.Equal(apiWrites, await WritesSinceAsync(clinicianId, dictated.Patient, webBefore));
        Assert.StartsWith("ordered|", await DictationProposalTests.StateAsync(apps, second.Order), StringComparison.Ordinal);
    }

    // Every object a route names (an order, its results, a refill request, a dictation's proposal) must be the patient's
    // in the path: patient A's chart with patient B's object is refused, nothing is written, and nothing about B is read
    // or recorded; B's order, results, request and proposal stay as they were. Where the page reads A's form before it
    // finds the object isn't A's (OrderFormAsync), the API records that same read of A, as the page does.
    [Fact]
    public async Task Another_patients_order_request_or_proposal_is_refused_and_nothing_about_them_is_recorded()
    {
        var (clinician, session, person) = await VisitSummaryTests.PortalPatientAsync(apps, "Otherdesk");
        var b = person.Patient;
        var a = await PatientAsync(clinician, "Pathdesk");
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);

        // B's active order with a result filed, a refill request waiting, and a dictation's proposal waiting.
        var bOrder = (await AnswerAsync<OrderSigned>(await PostAsync(Orders(b), token, Lab("Complete blood count (CBC)")))).Id;
        var collected = (await apps.Database.NowAsync()).AddMinutes(-5).ToString("yyyy-MM-ddTHH:mm");
        await AnswerAsync<ResultsSaved>(await PostAsync($"{Orders(b)}/{bOrder}/results", token,
            new { values = new Dictionary<string, string> { [ResultTests.Hemoglobin] = "13" }, collectedAt = collected }));
        var bResults = await ReadAsync<ResultsAnswer>($"{Orders(b)}/{bOrder}/results", token);
        await RefillRequestTests.MedicationAsync(apps, b);
        using (var asked = await RefillRequestTests.AskAsync(person.Client, RefillRequestTests.Lisinopril))
        {
            Assert.Equal(RefillRequestTests.PortalPath, PathOf(asked));
        }

        var bRequest = await RefillRequestTests.RequestIdAsync(apps, b);
        var bProposal = (await DictationProposalTests.DictateAsync(apps, session, b)).Order;
        var since = DateTimeOffset.UtcNow;
        var bOrderRow = await OrderTests.RowAsync(apps, bOrder);
        var bRows = (string.Join(";", await RefillRequestTests.RequestsAsync(apps, b)), await DictationProposalTests.StateAsync(apps, bProposal), await ResultTests.StatusAsync(apps, b));

        // Refused with nothing read: the results, the acknowledgment, the request and its decline find nothing of A's.
        foreach (var (method, path, body) in new (HttpMethod, string, object?)[]
        {
            (HttpMethod.Get, $"{Orders(a)}/{bOrder}/results", null),
            (HttpMethod.Post, $"{Orders(a)}/{bOrder}/results", new { values = new Dictionary<string, string> { [ResultTests.Platelets] = "250" }, collectedAt = collected }),
            (HttpMethod.Post, $"{Orders(a)}/{bOrder}/results/acknowledge", new { seen = bResults.Seen }),
            (HttpMethod.Get, $"/api/desktop/patients/{a}/refills/{bRequest}", null),
            (HttpMethod.Post, $"/api/desktop/patients/{a}/refills/{bRequest}/decline", new { message = "Synthetic: no." }),
        })
        {
            using var response = await SendAsync(method, path, token, body);
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{method} {path}: {(int)response.StatusCode}");
        }

        Assert.Empty(await ReadsSinceAsync(clinician.Id, a, since));

        // Refused after the form's read of A, as the page's: changing, discontinuing, approving or ordering from B's.
        foreach (var (method, path, body, status) in new (HttpMethod, string, object?, HttpStatusCode)[]
        {
            (HttpMethod.Get, $"{Orders(a)}/form?type=lab&replaces={bOrder}", null, HttpStatusCode.Conflict),
            (HttpMethod.Post, Orders(a), Lab("Complete blood count (CBC)", replaces: bOrder), HttpStatusCode.Conflict),
            (HttpMethod.Post, $"{Orders(a)}/{bOrder}/discontinue", new { reason = "Synthetic: not needed" }, HttpStatusCode.Conflict),
            (HttpMethod.Get, $"{Orders(a)}/form?refill={bRequest}", null, HttpStatusCode.NotFound),
            (HttpMethod.Post, Orders(a), Medication(RefillRequestTests.Lisinopril) with { Refill = bRequest, SafetySeen = true }, HttpStatusCode.NotFound),
            (HttpMethod.Get, $"{Orders(a)}/form?type=lab&proposal={bProposal}", null, HttpStatusCode.NotFound),
            (HttpMethod.Post, Orders(a), Lab("Lipid panel") with { Proposal = bProposal }, HttpStatusCode.NotFound),
        })
        {
            using var response = await SendAsync(method, path, token, body);
            Assert.True(response.StatusCode == status, $"{method} {path}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Cancel)}");
        }

        Assert.All(await ReadsSinceAsync(clinician.Id, a, since), read => Assert.StartsWith("patients ", read, StringComparison.Ordinal));
        Assert.Empty(await WritesSinceAsync(clinician.Id, a, since));
        Assert.Empty(await WritesSinceAsync(clinician.Id, b, since));
        Assert.Empty(await ReadsSinceAsync(clinician.Id, b, since));
        Assert.Equal(0, await OrderTests.OrdersAsync(apps, a));
        Assert.Equal(bOrderRow, await OrderTests.RowAsync(apps, bOrder));
        Assert.Equal(bRows, (string.Join(";", await RefillRequestTests.RequestsAsync(apps, b)), await DictationProposalTests.StateAsync(apps, bProposal), await ResultTests.StatusAsync(apps, b)));
        Assert.Equal(["718-7 13 normal"], await ResultTests.FiledAsync(apps, b));
        Assert.Empty(await ResultTests.FiledAsync(apps, a));
    }

    // A chart not open to the clinician, and an ID that is nobody's: every route answers the chart's 403 and reads and
    // records nothing. Under emergency access the lists and results are open, as their pages are; the form, the writes
    // and the refill request need the patient on the panel.
    [Fact]
    public async Task The_charts_gate_comes_first_and_the_form_and_writes_need_the_panel()
    {
        var clinician = await apps.CreateStaffAsync("Dr. Desktop Gate", StaffRoles.Clinician);
        var owner = await apps.ClinicianAsync();
        var patient = await PatientAsync(owner, "Gatedesk");
        var ownerToken = await apps.DesktopTokenAsync();
        var order = (await AnswerAsync<OrderSigned>(await PostAsync(Orders(patient), ownerToken, Lab("Complete blood count (CBC)")))).Id;
        var token = await apps.DesktopSignInAsync(apps.OnPrem, clinician);
        var nobody = Guid.NewGuid();

        foreach (var id in new[] { patient, nobody })
        {
            foreach (var (method, path) in Routes(id, order))
            {
                using var response = await SendAsync(method, path, token, method == HttpMethod.Post ? Lab("Complete blood count (CBC)") : null);
                var refusal = await RefusalAsync(response, HttpStatusCode.Forbidden);
                Assert.Equal(RefusalCodes.NotOnPanel, refusal.Code);
            }
        }

        Assert.Empty(await ReadsAsync(clinician.Id, patient));
        Assert.Empty(await WritesAsync(clinician.Id, patient));

        await AnswerAsync<EmergencyAccessStarted>(await PostAsync($"/api/desktop/patients/{patient}/emergency-access", token, new { reason = EmergencyAccessFlows.Reason }));
        var listed = await ReadAsync<OrdersAnswer>(Orders(patient), token);
        Assert.Equal((false, false, order), (listed.OnPanel, listed.Writable, Assert.Single(listed.Active).Id));
        await ReadAsync<DiscontinuedAnswer>($"{Orders(patient)}/discontinued", token);
        var results = await ReadAsync<ResultsAnswer>($"{Orders(patient)}/{order}/results", token);
        Assert.False(results.CanEnter || results.CanAcknowledge || results.OnPanel);
        var readsUnderAccess = await ReadsAsync(clinician.Id, patient);
        foreach (var (method, path) in Routes(patient, order).Where(r => r.Method == HttpMethod.Post || r.Path.Contains("/form") || r.Path.Contains("/refills/")
            || r.Path.Contains("/catalog")))
        {
            using var response = await SendAsync(method, path, token, method == HttpMethod.Post ? Lab("Complete blood count (CBC)") : null);
            var refusal = await RefusalAsync(response, HttpStatusCode.Forbidden);
            Assert.Equal(("To place an order, add this patient to My patients.", OrderRefusalCodes.NotOnPanel), (refusal.Problem, refusal.Code));
        }

        Assert.Equal(readsUnderAccess, await ReadsAsync(clinician.Id, patient));
        Assert.DoesNotContain(await WritesAsync(clinician.Id, patient), write => write != "break_glass break_glass_accesses" && !write.StartsWith("insert ", StringComparison.Ordinal));
        Assert.Equal(1, await OrderTests.OrdersAsync(apps, patient));
    }

    // An administrator's token is refused at the orders routes before anything runs.
    [Fact]
    public async Task An_administrators_token_is_refused()
    {
        var admin = await apps.CreateStaffAsync("Desktop Orders Admin", StaffRoles.Admin);
        var token = await apps.DesktopSignInAsync(apps.OnPrem, admin);
        var patient = await apps.InsertPatientAsync("Synthetic", "Admindesk");
        foreach (var (method, path) in Routes(patient, Guid.NewGuid()))
        {
            using var response = await SendAsync(method, path, token, method == HttpMethod.Post ? new { } : null);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
    }

    static IEnumerable<(HttpMethod Method, string Path)> Routes(Guid patient, Guid order) =>
    [
        (HttpMethod.Get, Orders(patient)), (HttpMethod.Get, $"{Orders(patient)}/discontinued"), (HttpMethod.Get, $"{Orders(patient)}/form?type=lab"),
        (HttpMethod.Get, $"{Orders(patient)}/catalog?type=lab&q=complete"), (HttpMethod.Post, Orders(patient)),
        (HttpMethod.Post, $"{Orders(patient)}/{order}/discontinue"), (HttpMethod.Get, $"{Orders(patient)}/{order}/results"),
        (HttpMethod.Post, $"{Orders(patient)}/{order}/results"), (HttpMethod.Post, $"{Orders(patient)}/{order}/results/acknowledge"),
        (HttpMethod.Get, $"/api/desktop/patients/{patient}/refills/{order}"), (HttpMethod.Post, $"/api/desktop/patients/{patient}/refills/{order}/decline"),
    ];

    static OrderRequest Lab(string item, string? duplicateReason = null, Guid? replaces = null, string? changeReason = null) =>
        new("lab", item, new(CbcDetails), duplicateReason, null, false, changeReason, replaces, null);

    static OrderRequest Medication(string item, string? safetyReason = null) =>
        new("medication", item, new(MedicationDetails), null, safetyReason, false, null, null, null);

    async Task<Guid> PatientAsync(StaffAccount clinician, string family)
    {
        var patient = await apps.InsertPatientAsync("Synthetic", family);
        await apps.AssignAsync(clinician, patient);
        return patient;
    }

    // "type|catalog item|details|duplicate reason" for each of the patient's orders.
    Task<List<string>> OrderRowsAsync(Guid patient) => apps.QueryAsync(
        "SELECT type || '|' || catalog_code || '|' || details::text || '|' || coalesce(duplicate_reason, '-') FROM ehr.orders WHERE patient_id = @p ORDER BY 1",
        ("p", patient));

    // "action table" for each event by the account about the patient that isn't a read, sorted.
    Task<List<string>> WritesAsync(Guid actor, Guid patient) => WritesSinceAsync(actor, patient, DateTimeOffset.MinValue);

    Task<List<string>> WritesSinceAsync(Guid actor, Guid patient, DateTimeOffset since, string? table = null) => apps.QueryAsync(
        """
        SELECT action || ' ' || coalesce(table_name, '-') FROM ehr.audit_events
        WHERE actor_id = @a AND patient_id = @p AND NOT action = ANY(@reads) AND occurred_at >= @since AND (@t::text IS NULL OR table_name = @t) ORDER BY 1
        """,
        ("a", actor), ("p", patient), ("reads", AuditActions.Reads), ("since", since), ("t", (object?)table ?? DBNull.Value));

    // The account's latest write about the patient: "action table".
    async Task<string> LatestWriteAsync(Guid actor, Guid patient) => (await apps.QueryAsync(
        "SELECT action || ' ' || coalesce(table_name, '-') FROM ehr.audit_events WHERE actor_id = @a AND patient_id = @p AND NOT action = ANY(@reads) ORDER BY occurred_at DESC, id DESC LIMIT 1",
        ("a", actor), ("p", patient), ("reads", AuditActions.Reads))).Single();

    // "table part" for each read of the patient by the account, sorted.
    Task<List<string>> ReadsAsync(Guid actor, Guid patient) => ReadsSinceAsync(actor, patient, DateTimeOffset.MinValue);

    Task<List<string>> ReadsSinceAsync(Guid actor, Guid patient, DateTimeOffset since) => apps.QueryAsync(
        "SELECT table_name || ' ' || coalesce(part, 'none') FROM ehr.audit_events WHERE actor_id = @a AND patient_id = @p AND action = ANY(@reads) AND occurred_at >= @since ORDER BY 1",
        ("a", actor), ("p", patient), ("reads", AuditActions.Reads), ("since", since));

    static async Task<List<string>> ErrorsAsync(HttpResponseMessage response, string field)
    {
        var body = await response.Content.ReadAsStringAsync(Cancel);
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{(int)response.StatusCode}: {body}");
        var errors = JsonDocument.Parse(body).RootElement.GetProperty("errors");
        Assert.True(errors.TryGetProperty(field, out var messages), body);
        return [.. messages.EnumerateArray().Select(e => e.GetString()!)];
    }

    static async Task<Refusal> RefusalAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        var body = await response.Content.ReadAsStringAsync(Cancel);
        Assert.True(response.StatusCode == status, $"{response.RequestMessage?.RequestUri}: {(int)response.StatusCode}: {body}");
        return JsonSerializer.Deserialize<Refusal>(body, JsonSerializerOptions.Web)!;
    }

    static async Task AssertRefusedAsync(HttpResponseMessage response, HttpStatusCode status, string problem, string code)
    {
        var refusal = await RefusalAsync(response, status);
        Assert.Equal((problem, code), (refusal.Problem, refusal.Code));
    }

    async Task<T> ReadAsync<T>(string path, string token) => await AnswerAsync<T>(await SendAsync(HttpMethod.Get, path, token, null));

    Task<HttpResponseMessage> PostAsync(string path, string token, object body) => SendAsync(HttpMethod.Post, path, token, body);

    async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string token, object? body)
    {
        using var request = new HttpRequestMessage(method, path)
        {
            Content = body is null ? null : JsonContent.Create(body, body.GetType(), options: JsonSerializerOptions.Web),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await CreateClient(apps.OnPrem).SendAsync(request, Cancel);
    }

    static async Task<T> AnswerAsync<T>(HttpResponseMessage response)
    {
        using (response)
        {
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Cancel)}");
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            return (await response.Content.ReadFromJsonAsync<T>(JsonSerializerOptions.Web, Cancel))!;
        }
    }
}
