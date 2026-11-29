using System.Text.Json.Serialization;

namespace Ehr.Web.Api.Desktop;

// The JSON of the desktop's chart access routes (DesktopChartAccessApi), camelCase on the wire. Times are UTC; each read
// names the clinic's time zone, which the desktop writes them in, as the web's pages write them.

// A patient's pre-visit forms, as the clinician's forms page shows them (Areas/Clinical/Pages/Patients/Forms/Index).
// SensitiveShown: the forms were asked to be shown (?sensitive=true), and the read was recorded as a view of sensitive
// items; otherwise Forms and Trends are empty and Hidden says how many there are. Ask: whether "Ask for a form" can be
// offered, and if not why, in the page's terms: "yes", "not-on-panel" ("To ask for a pre-visit form, add this patient to
// My patients."), "needs-server" ("Asking for a pre-visit form needs the clinic's server.") or "no-appointments" ("No
// upcoming appointments."). Upcoming and Questionnaires: the form's two choices.
public sealed record DesktopPatientForms(
    bool OnPanel, bool SensitiveShown, int Hidden, string Ask, IReadOnlyList<DesktopUpcomingAppointment> Upcoming,
    IReadOnlyList<DesktopQuestionnaire> Questionnaires, IReadOnlyList<DesktopForm> Forms, IReadOnlyList<FormTrend> Trends,
    string ClinicTimeZone, CopyOf Copy);

public static class FormAsk
{
    public const string Yes = "yes";
    public const string NotOnPanel = "not-on-panel";
    public const string NeedsServer = "needs-server";
    public const string NoAppointments = "no-appointments";
}

// An appointment still to come, as the form's choice says it: "<starts at> with <clinician>".
public sealed record DesktopUpcomingAppointment(Guid Id, DateTimeOffset StartsAt, string Clinician);

public sealed record DesktopQuestionnaire(string Code, string Title);

// One form, newest appointment first, grouped by the desktop by AppointmentId as the page groups them by visit.
// AppointmentStatus: the appointment's status in the page's words ("Booked", "Checked in", ...). State: "answered"
// (Response set), "closed" ("Not answered. Closed.") or "open" ("Not answered. Open from <OpensAt> until <ClosesAt>",
// with ", while the visit is in progress" when VisitUnderWay).
public sealed record DesktopForm(
    Guid Id, Guid AppointmentId, DateTimeOffset AppointmentStartsAt, string AppointmentClinician, string AppointmentStatus, string QuestionnaireCode,
    string Title, string State, DateTimeOffset OpensAt, DateTimeOffset ClosesAt, bool VisitUnderWay, string RequestedBy, DateTimeOffset RequestedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DesktopFormResponse? Response = null);

// A form's answers as the list shows them: "Score <Score> of <Max> · <Band>", "Needs follow-up", "An answer needs review:
// question <n>" for each of NeedsReview, and "Answered <AnsweredAt> by <AnsweredBy>": "the patient", or "<name> (proxy),
// not the patient".
public sealed record DesktopFormResponse(
    Guid Id, int? Score, int? Max, string? Band, bool FollowUp, IReadOnlyList<int> NeedsReview, DateTimeOffset AnsweredAt, string AnsweredBy);

// "Scores over time", drawn as the forms page draws it (_Trend.cshtml, docs/brand: sc-trend), every place on the chart
// worked out by the server (Trend): the title, the chart's size, the band under the follow-up value (absent without
// one), the line's points as an SVG polyline's, each point and whether it needs follow-up (a diamond), the sentence
// under it with the screen reader's note, and every score for the table, newest first, on the clinic's clock.
public sealed record FormTrend(
    string Code, string Title, int Width, int Height, FormTrendBand? Band, string Line, IReadOnlyList<FormTrendMark> Points, string Summary,
    string? Note, string ClockName, IReadOnlyList<FormTrendRow> Rows);

public sealed record FormTrendBand(string Y, string Height);

public sealed record FormTrendMark(string X, string Y, bool Outside);

// A row of the trend's table: when, as the page writes it, and the score with its flag's words.
public sealed record FormTrendRow(string Taken, string Value);

// "Ask for form": an appointment from Upcoming and a questionnaire's code.
public sealed record AskForFormRequest(Guid? AppointmentId, string? Questionnaire);

// One pre-visit form's answers, as the clinician's Response page shows them: always a view of sensitive items.
// NeedsReview: "Needs review. Question <Number>, "<Text>"." for each.
public sealed record DesktopFormAnswers(
    Guid Id, string Title, DateTimeOffset AppointmentStartsAt, string AppointmentClinician, DateTimeOffset AnsweredAt, string AnsweredBy,
    int? Score, int? Max, string? Band, bool FollowUp, IReadOnlyList<DesktopReviewedQuestion> NeedsReview, string Prompt,
    IReadOnlyList<DesktopFormAnswer> Answers, string? Attribution, string ClinicTimeZone, CopyOf Copy);

public sealed record DesktopReviewedQuestion(int Number, string Text);

// A question, the answer chosen ("Not answered" when none) and, for a scored question answered, its score.
public sealed record DesktopFormAnswer(
    string Question, string Answer, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Score = null);

// Who can use the portal for the patient, as "People who can see this record" lists them
// (Areas/Clinical/Pages/Patients/Proxies). Change: whether access can be given or removed, and if not why: "yes",
// "not-on-panel" ("To give or remove access, add this patient to My patients.") or "needs-server" ("Access can't be
// given or removed until the clinic's server is back."). Scopes and Durations: the form's choices, in its order.
public sealed record DesktopProxies(
    bool OnPanel, string Change, IReadOnlyList<DesktopProxyGrant> Grants, IReadOnlyList<DesktopChoice> Scopes, IReadOnlyList<DesktopDuration> Durations,
    string ClinicTimeZone, CopyOf Copy);

public static class ProxyChange
{
    public const string Yes = "yes";
    public const string NotOnPanel = "not-on-panel";
    public const string NeedsServer = "needs-server";
}

// A grant, those in force first. ScopeLabel: "Can see" in the page's words. Status: "in-force" (until ExpiresAt),
// "removed" (RevokedAt) or "expired" (ExpiresAt).
public sealed record DesktopProxyGrant(
    Guid Id, string Email, string Scope, string ScopeLabel, bool IncludeSensitive, bool ByClinic, DateTimeOffset GrantedAt, DateTimeOffset ExpiresAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? RevokedAt, string Status);

public sealed record DesktopChoice(string Value, string Label);

public sealed record DesktopDuration(int Days, string Label);

// "Give access": the person's portal email, what they can see (a Scopes value) and for how many days (a Durations value).
public sealed record GiveProxyAccessRequest(string? Email, string? Scope, int? Days);

// A change made, and the page's notice for it, its state words: "Form asked for.", "Access given.", "Access removed.".
public sealed record ChartAccessDone(string Message);

// A portal enrollment code, shown only once: single use, valid for ValidDays days.
public sealed record EnrollmentCode(string Code, int ValidDays);
