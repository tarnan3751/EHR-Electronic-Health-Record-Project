using System.Text.Json.Serialization;

namespace Ehr.Web.Api.Desktop;

// The JSON that DesktopApi receives and sends (camelCase on the wire).

// Code is the 6-digit code from the authenticator app, or a recovery code. Device is a short name for the computer.
public sealed record SignInRequest(string? Email, string? Password, string? Code, string? Device);

// Token is what the app keeps, and sends as "Authorization: Bearer <token>"; it is never shown again. Roles are the
// account's StaffRoles: the app offers the offline charts only to a clinician. A build from before Roles ignores it,
// and a build with it takes a sign-in without it, from an older server, for a clinician's, the only kind there was.
// ClinicTimeZone: the clinic's time zone, an IANA name, which the desktop writes its own times in (when it last synced).
public sealed record SignInResponse(
    string Token, DateTimeOffset ExpiresAt, string DisplayName, OfflineAccess OfflineAccess, IReadOnlyList<string> Roles,
    string? ClinicTimeZone = null);

// How many items in the signed-in staff member's inbox still need action, for the app bar (GET /api/desktop/inbox/count).
public sealed record InboxCount(int Waiting);

// Why a sign-in, an unlock or a request was refused, in words for the person. Code: a stable name for the refusal, for
// the desktop to act on rather than the words, given only where one is said here (RefusalCodes); absent otherwise, so
// every other refusal is as it was.
// Copy: the copy that refused, where the refusal depends on what that copy holds (the chart's), so the desktop drops what
// it keeps only when this copy would replace it (CopyOf.Position); absent otherwise.
public sealed record Refusal(
    string Problem, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Code = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CopyOf? Copy = null);

public static class RefusalCodes
{
    // The patients routes: the chart isn't open to this clinician, the patient off their panel with no emergency access
    // of theirs in force, or the ID nobody's. Emergency access can be started (POST .../emergency-access), unless the
    // words say it needs the clinic's server.
    public const string NotOnPanel = "not-on-panel";
}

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
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<CachedVital>? LatestVitals = null,
    // The patient's family and given names apart, as the web lists them ("Family, Given"); Name is given name first.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FamilyName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? GivenName = null,
    // With AllergyStatus "none-known" only: when "No known allergies" was recorded, and by whom when its history says
    // (seeded entries have none), as the web chart shows it: "No known allergies (recorded Mar 4, 2026 by Dr. Hale)".
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? NoKnownAllergiesRecordedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NoKnownAllergiesRecordedBy = null);

// A vital sign's newest value, formatted and flagged by the server, so the desktop never works out a reference range.
// Display: the chart's short name ("Blood pressure" for the one reading's two numbers). Shown: the value as the chart
// shows it ("126/80"), and Unit as it shows the unit ("mmHg"). Flags: "High", "Low" or "Needs follow-up", each once.
// Direction: "up" or "down" from the reading before, PreviousShown, when the chart's query held one.
public sealed record CachedVital(
    string Code, string Display, string Shown, string? Unit, DateTimeOffset TakenAt, IReadOnlyList<string> Flags, string? Direction,
    string? PreviousShown);

// A patient as the desktop's panel and search list them. OnPanel: on the clinician's panel, so its chart opens; a patient
// off it is listed by a search, and their chart opens only under emergency access (POST .../emergency-access).
public sealed record ListedPatient(Guid Id, string FamilyName, string GivenName, string Mrn, DateOnly BirthDate, bool OnPanel);

// The patients route's panel or search: the patients listed, whether more matched than the limit, and which copy answered.
// ClinicTimeZone: the clinic's time zone, an IANA name, which the desktop writes times in.
public sealed record PatientList(
    IReadOnlyList<ListedPatient> Patients, bool More, CopyOf Copy,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ClinicTimeZone = null);

// The patients route's chart, and which copy answered. EmergencyAccess: set when the chart is open only under the
// clinician's emergency access, absent for a chart on their panel. Such a chart is answered only to a request that says
// it will show it and never keep it (emergencyAccess=true): the desktop draws it while it is open and writes none of it
// to its store, so it never enters the offline copy (which the server's offline panel never includes either), and it
// asks again for each view, so the access's end closes it. A build that doesn't send the parameter keeps every chart it
// is answered, and is never answered one under emergency access.
public sealed record ChartAnswer(
    CachedChart Chart, CopyOf Copy,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EmergencyAccess? EmergencyAccess = null);

// Emergency access in force to a chart off the clinician's panel, and until when (UTC): the web chart's "Break the
// glass. Not one of your patients. Access is audited until …", which the desktop writes on the clinic's clock.
public sealed record EmergencyAccess(DateTimeOffset Until);

// Starting emergency access: the reason, 10 to 500 characters once trimmed (the Reason page's rules).
public sealed record EmergencyAccessRequest(string? Reason);

// Emergency access started: until when, and the clinic's time zone to write it in. The chart is then open (GET .../chart).
public sealed record EmergencyAccessStarted(DateTimeOffset Until, string ClinicTimeZone);

// After "Add to my patients" or "Remove from my patients": whether the patient is on the clinician's panel now, and,
// off it, the emergency access still in force that keeps the chart open, if any (absent otherwise).
public sealed record PanelChange(
    bool OnPanel, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EmergencyAccess? EmergencyAccess = null);

// Which copy answered (the audit source names for on-prem and cloud), that snapshot's watermark as text
// (ChangeLog.WatermarkAsync), kept for the builds that read it, and Position, a PostgreSQL WAL position as text
// ("16/B374D848", WalPosition.OfThisCopyAsync), which is what decides: the watermark moves with transactions that touch
// nothing the answer holds, so it is no version. On the clinic's server Position is read once the answer's snapshot is
// taken (the offline copy's, after its reads), an upper bound on what it holds, and an answer from there always replaces
// a kept one; on the cloud's copy it is read
// before the snapshot is taken, a lower bound on what the replica's snapshot holds, and a cloud answer replaces a kept
// one only when its Position is at least the kept one's. Absent when unknown (a standby that has replayed nothing).
public sealed record CopyOf(
    string Site, string Watermark, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Position = null);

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

// Code: the diagnosis's code (ICD-10-CM), which the web chart shows after its name, "(J30.2)"; absent when it has none.
public sealed record CachedCondition(
    string Display, DateOnly? OnsetDate, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Code = null);

public sealed record CachedVisit(DateTimeOffset PeriodStart, string? Reason, short? SystolicMmHg, short? DiastolicMmHg, short? HeartRatePerMinute);
