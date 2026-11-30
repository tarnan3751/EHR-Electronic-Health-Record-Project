using System.Net;
using Ehr.Data.Accounts;
using Ehr.Data.Audit;
using Ehr.Web.CloudAudit;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Ehr.Web.Tests.Browser;

namespace Ehr.Web.Tests;

// Emergency access (Areas/Clinical/Pages/Patients/Reason, BreakGlass): a chart off the clinician's panel asks for a
// reason, records it, and stays open to them afterwards; a chart on their panel never asks. Off-site, while the clinic's
// server can't be reached, nothing can be recorded, so emergency access isn't offered.
public class BreakGlassTests(WebApps apps) : IClassFixture<WebApps>
{
    [Fact]
    public async Task A_chart_off_the_panel_asks_for_a_reason_records_it_and_stays_open()
    {
        var clinician = await apps.CreateStaffAsync("Dr. Covering", StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Indy", "Emergency");
        var session = await SignInAsync(apps.OnPrem, clinician);

        using var chart = await Client(apps.OnPrem, session.Jar, followRedirects: false).GetAsync($"/patients/{patient}", Cancel);
        Assert.Equal(HttpStatusCode.Redirect, chart.StatusCode);
        Assert.Equal($"/patients/{patient}/reason", new Uri(Base, chart.Headers.Location!).AbsolutePath);
        Assert.Equal(0, await apps.AuditEventsAsync(AuditActions.Read, actorId: clinician.Id, patientId: patient));

        using var tooShort = await PostFormAsync(session.Client, $"/patients/{patient}/reason", $"/patients/{patient}/reason", ("Reason", "ER"));
        Assert.Contains("Reason must be 10 to 500 characters.", await ReadAsync(tooShort));
        Assert.Equal(0, await apps.AuditEventsAsync(AuditActions.BreakGlass, actorId: clinician.Id, patientId: patient));

        using var opened = await PostFormAsync(session.Client, $"/patients/{patient}/reason", $"/patients/{patient}/reason", ("Reason", "Covering the night shift"));
        var html = await ReadAsync(opened);
        Assert.Equal($"/patients/{patient}", PathOf(opened));
        Assert.Contains("Emergency, Indy", html);
        Assert.Contains("Break-the-glass access until", html);

        // Open to them now without asking again, and every step is in the log: the grant with its reason, the trigger's
        // record of the grant row, and the two chart views. (Since step 18 the grant also writes each administrator's
        // inbox item to review it, which TC-UC12-04 counts.)
        using var again = await Client(apps.OnPrem, session.Jar, followRedirects: false).GetAsync($"/patients/{patient}", Cancel);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(1, await apps.AuditEventsAsync(AuditActions.BreakGlass, actorId: clinician.Id, patientId: patient));
        Assert.Equal(1, await apps.AuditEventsAsync(AuditActions.Insert, actorId: clinician.Id, patientId: patient, table: "break_glass_accesses"));
        Assert.Equal(2, await apps.AuditEventsAsync(AuditActions.Read, actorId: clinician.Id, patientId: patient));
        Assert.Equal(["Covering the night shift"], await apps.ReasonsAsync(AuditActions.BreakGlass, clinician.Id, patient));
    }

    [Fact]
    public async Task A_chart_on_the_panel_opens_without_a_reason()
    {
        var clinician = await apps.CreateStaffAsync("Dr. Own", StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Jules", "Paneled");
        await apps.AssignAsync(clinician, patient);
        var session = await SignInAsync(apps.OnPrem, clinician);

        using var chart = await Client(apps.OnPrem, session.Jar, followRedirects: false).GetAsync($"/patients/{patient}", Cancel);

        Assert.Equal(HttpStatusCode.OK, chart.StatusCode);
        var ownChart = await chart.Content.ReadAsStringAsync(Cancel);
        Assert.DoesNotContain("Emergency access", ownChart);
        Assert.DoesNotContain("Break-the-glass access", ownChart);
        Assert.Equal(0, await apps.AuditEventsAsync(AuditActions.BreakGlass, actorId: clinician.Id, patientId: patient));
    }

    // A code lets whoever holds it register the patient's portal account, so the chart issues one only for a patient on
    // the clinician's panel, as the desktop's route does: under emergency access the button isn't offered, the panel
    // says why, and a post goes back to the chart, issuing and recording nothing; after "Add to my patients" it issues.
    [Fact]
    public async Task Under_emergency_access_the_chart_issues_no_enrollment_code_until_the_patient_is_added()
    {
        const string words = "To issue an enrollment code, add this patient to My patients.";
        var clinician = await apps.CreateStaffAsync("Dr. Covering Codes", StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Lane", "Uncoded");
        var session = await SignInAsync(apps.OnPrem, clinician);
        using (var reasoned = await PostFormAsync(session.Client, $"/patients/{patient}/reason", $"/patients/{patient}/reason", ("Reason", "Covering the night shift")))
        {
            var opened = await ReadAsync(reasoned);
            Assert.Equal($"/patients/{patient}", PathOf(reasoned));
            Assert.DoesNotContain("handler=Enroll", opened);
            Assert.Contains(words, opened);
        }

        var noRedirects = Client(apps.OnPrem, session.Jar, followRedirects: false);
        var chart = await session.Client.GetStringAsync($"/patients/{patient}", Cancel);
        var reads = await apps.AuditEventsAsync(AuditActions.Read, clinician.Id, patient);
        using (var refused = await noRedirects.PostAsync($"/patients/{patient}?handler=Enroll", Form(("__RequestVerificationToken", Token(chart))), Cancel))
        {
            Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
            Assert.Equal($"/patients/{patient}", new Uri(Base, refused.Headers.Location!).AbsolutePath);
        }

        // Nothing read or recorded by the post; the chart it goes back to is the one recorded read, and says why.
        Assert.Equal(reads, await apps.AuditEventsAsync(AuditActions.Read, clinician.Id, patient));
        using (var back = await PostFormAsync(session.Client, $"/patients/{patient}?handler=Enroll", $"/patients/{patient}"))
        {
            var html = await ReadAsync(back);
            Assert.Equal((HttpStatusCode.OK, $"/patients/{patient}"), (back.StatusCode, PathOf(back)));
            Assert.Contains(words, html);
            Assert.DoesNotContain("mono-code", html);
        }

        Assert.Equal(reads + 2, await apps.AuditEventsAsync(AuditActions.Read, clinician.Id, patient));
        Assert.Equal(0, await apps.AuditEventsAsync(AuditActions.EnrollmentIssued, actorId: clinician.Id, patientId: patient));
        Assert.Empty(await apps.QueryAsync("SELECT id::text FROM ehr.patient_enrollments WHERE patient_id = @p", ("p", patient)));

        using (var added = await PostFormAsync(session.Client, $"/patients/{patient}?handler=Assign", $"/patients/{patient}"))
        {
            var html = await ReadAsync(added);
            Assert.Contains("handler=Enroll", html);
            Assert.DoesNotContain(words, html);
        }

        using var issued = await PostFormAsync(session.Client, $"/patients/{patient}?handler=Enroll", $"/patients/{patient}");
        Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
        Assert.Matches("<p class=\"mono-code\">[A-Z2-9]{4}-[A-Z2-9]{4}-[A-Z2-9]{4}</p>", await ReadAsync(issued));
        Assert.Equal(1, await apps.AuditEventsAsync(AuditActions.EnrollmentIssued, actorId: clinician.Id, patientId: patient));
        Assert.Single(await apps.QueryAsync("SELECT id::text FROM ehr.patient_enrollments WHERE patient_id = @p", ("p", patient)));
    }

    [Fact]
    public async Task A_reason_for_a_patient_that_does_not_exist_is_not_found()
    {
        var session = await SignInAsync(apps.OnPrem, await apps.ClinicianAsync());
        var nobody = Guid.CreateVersion7();

        using var response = await PostFormAsync(session.Client, $"/patients/{nobody}/reason", $"/patients/{nobody}/reason", ("Reason", "Looking for a record"));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task With_the_on_prem_app_unreachable_emergency_access_is_not_offered()
    {
        var clinician = await apps.CreateStaffAsync("Dr. Away", StaffRoles.Clinician);
        var patient = await apps.InsertPatientAsync("Kit", "Elsewhere");
        var session = await SignInAsync(apps.OnPrem, clinician);
        // The cloud app finds out within a couple of seconds; this is that check, now.
        Assert.False(await apps.CloudCutOff.Services.GetRequiredService<CloudAuditShipper>().ShipAsync(Cancel));

        // The chart sends them here, as on-site.
        using var response = await Client(apps.CloudCutOff, session.Jar).GetAsync($"/patients/{patient}", Cancel);

        var html = await ReadAsync(response);
        Assert.Equal($"/patients/{patient}/reason", PathOf(response));
        Assert.Contains("Breaking the glass needs the clinic's server.", html);
        Assert.DoesNotContain("<textarea", html);
        Assert.DoesNotContain(">Break the glass</button>", html);
    }
}
