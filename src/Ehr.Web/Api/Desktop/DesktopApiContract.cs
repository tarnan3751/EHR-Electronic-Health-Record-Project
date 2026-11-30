using System.Text.Json.Serialization;

namespace Ehr.Web.Api.Desktop;

// The JSON that DesktopApi receives and sends (camelCase on the wire).

// Code is the 6-digit code from the authenticator app, or a recovery code. Device is a short name for the computer.
public sealed record SignInRequest(string? Email, string? Password, string? Code, string? Device);

// Token is what the app keeps, and sends as "Authorization: Bearer <token>"; it is never shown again. Roles are the
// account's StaffRoles: the app offers the offline charts only to a clinician. A build from before Roles ignores it,
// and a build with it takes a sign-in without it, from an older server, for a clinician's, the only kind there was.
public sealed record SignInResponse(string Token, DateTimeOffset ExpiresAt, string DisplayName, OfflineAccess OfflineAccess, IReadOnlyList<string> Roles);

// Why a sign-in or an unlock was refused, in words for the person.
public sealed record Refusal(string Problem);

// The password the app's lock asks for (step 19a). No email: the account is the token's.
public sealed record UnlockRequest(string? Password);

// Whose the app's offline copy and lock are, and until when the lock may open without a server: the session's 30 days.
// ClinicianId is the account's id, an administrator's too, named so for the builds that read it: the app keys its lock,
// and a clinician's offline charts and drafts, by it. An administrator's account has no charts or drafts: their token
// is refused where those are downloaded and sent.
public sealed record OfflineAccess(Guid ClinicianId, long ExpiresUnixSeconds);

public sealed record CachedChart(
    Guid Id, string Name, string Mrn, DateOnly BirthDate, string Gender,
    IReadOnlyList<CachedAllergy> Allergies, IReadOnlyList<CachedMedication> Medications,
    IReadOnlyList<CachedCondition> Conditions, IReadOnlyList<CachedVisit> Visits,
    // How many sensitive diagnoses, medications and signed notes the chart has that aren't in this copy: they are
    // never kept offline.
    int SensitiveNotKept = 0,
    // What the allergy list is: "listed" (Allergies holds them), "none-known" (asked, and none) or "not-recorded".
    string AllergyStatus = "listed",
    // The latest signed notes that aren't sensitive, newest first, each with its addenda in order (step 10).
    IReadOnlyList<CachedNote>? Notes = null,
    // The clinic's time zone, an IANA name (step 10d): the desktop shows this copy's times in it, labeled.
    string? ClinicTimeZone = null,
    // The newest value of each vital sign, as the web chart shows them (step 9), on the patients route's chart only:
    // the offline copy leaves it out, as before.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<CachedVital>? LatestVitals = null);

// A vital sign's newest value, formatted and flagged by the server, so the desktop never works out a reference range.
// Display: the chart's short name ("Blood pressure" for the one reading's two numbers). Shown: the value as the chart
// shows it ("126/80"), and Unit as it shows the unit ("mmHg"). Flags: "High", "Low" or "Needs follow-up", each once.
// Direction: "up" or "down" from the reading before, PreviousShown, when the chart's query held one.
public sealed record CachedVital(
    string Code, string Display, string Shown, string? Unit, DateTimeOffset TakenAt, IReadOnlyList<string> Flags, string? Direction,
    string? PreviousShown);

// A patient as the desktop's panel and search list them. OnPanel: on the clinician's panel, so its chart opens in the
// desktop app; a patient off it is listed by a search, and their chart opens only in the web app.
public sealed record ListedPatient(Guid Id, string FamilyName, string GivenName, string Mrn, DateOnly BirthDate, bool OnPanel);

// The patients route's panel or search: the patients listed, whether more matched than the limit, and which copy answered.
public sealed record PatientList(IReadOnlyList<ListedPatient> Patients, bool More, CopyOf Copy);

// The patients route's chart, and which copy answered.
public sealed record ChartAnswer(CachedChart Chart, CopyOf Copy);

// Which copy answered (the audit source names for on-prem and cloud) and that snapshot's watermark, as text
// (ChangeLog.WatermarkAsync). The watermark only orders answers: the cloud's copy replays the clinic database's own
// transactions, so a copy that lags answers with a watermark no higher than a newer one's, and the desktop need not
// let it overwrite what it keeps.
public sealed record CopyOf(string Site, string Watermark);

// History: the note's History as signed or, for a note signed in Subjective, Objective, Assessment and Plan (step 14),
// its Subjective and Objective, each under its heading, so a build that knows only History shows all of it.
// SensitiveAddendaNotKept: how many sensitive addenda the note has that aren't in this copy.
// Subjective and Objective: a note signed in four sections has them, which a build that knows them shows in place of
// History (step 14); null for a note signed before then.
public sealed record CachedNote(
    DateTimeOffset SignedAt, string Signer, string History, string Assessment, string Plan, IReadOnlyList<CachedAddendum> Addenda,
    int SensitiveAddendaNotKept = 0, string? Subjective = null, string? Objective = null);

// NotNoteAuthor: written by someone other than the note's signer (step 10b); the desktop labels it so.
public sealed record CachedAddendum(DateTimeOffset SignedAt, string Author, string Text, bool NotNoteAuthor = false);

public sealed record CachedAllergy(string Display, string? Reaction, string? Criticality);

public sealed record CachedMedication(string Display, string? Dosage);

public sealed record CachedCondition(string Display, DateOnly? OnsetDate);

public sealed record CachedVisit(DateTimeOffset PeriodStart, string? Reason, short? SystolicMmHg, short? DiastolicMmHg, short? HeartRatePerMinute);
