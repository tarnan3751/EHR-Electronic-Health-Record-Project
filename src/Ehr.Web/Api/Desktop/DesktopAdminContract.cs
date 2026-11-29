namespace Ehr.Web.Api.Desktop;

// The JSON that DesktopAdminApi receives and sends (camelCase on the wire): what the web's admin pages show, field for
// field, so the desktop app's administration reads the same. Times are UTC, as the audit pages give them.

// A staff account as the staff page lists it. Status is the page's words for it ("Active", "Disabled", "Locked until
// …", "Invited, not set up", "Authenticator not set up"). Disabled: locked out with no end, until enabled again.
// LockedUntil: the end of a lockout for wrong passwords still running, when not disabled. SetUp: the person has chosen
// a password through their setup link. Authenticator: enrolled, which is when the page offers "Reset authenticator".
// Own: the caller's own account, on which the page offers no action but its desktop sign-ins.
public sealed record StaffMember(
    Guid Id, string DisplayName, string Email, IReadOnlyList<string> Roles, string Status, bool Disabled, DateTimeOffset? LockedUntil,
    bool SetUp, bool Authenticator, bool Own);

// A new staff account, as the staff page's form asks for it: at least one of the two roles.
public sealed record NewStaffMember(string? Email, string? DisplayName, bool Clinician, bool Admin);

// The one-time setup link of an account just created or given a new one, exactly as the staff page shows it, and as
// once: it is never shown again. Id is the account's.
public sealed record SetupLink(Guid Id, string Link);

// What the staff page says once an action on an account is done.
public sealed record AdminDone(string Message);

// An account's desktop sign-ins as their page shows them: how many haven't ended (expired ones included), what revoking
// them loses and why now, in the page's words; and, off-site while the clinic's server can't be reached, why revoking
// can't be done yet (NotNow; null when it can).
public sealed record DesktopSignInsSummary(Guid Id, string DisplayName, int Unended, string WhatIsLost, string RevokeNow, string? NotNow);

// How many desktop sign-ins were revoked, and what the staff page then says.
public sealed record DesktopSignInsRevoked(int Revoked, string Message);

// A page of the audit log, newest first, as the audit page shows it; More when older events remain, which the same
// query with before=OlderBefore lists. Actions, Parts and Staff are the choices of the page's filters: an action's code
// and its name, the parts of the record, and the staff accounts by ID and name.
public sealed record AuditLogPage(
    IReadOnlyList<AuditRow> Events, bool More, DateTimeOffset? OlderBefore, IReadOnlyList<AuditChoice> Actions, IReadOnlyList<string> Parts,
    IReadOnlyList<AuditChoice> Staff);

public sealed record AuditChoice(string Value, string Name);

// One event as the audit page's row shows it: never a value of patient data. Actor is the account's name, "Lab" or
// "System". The patient by ID only. Fields: the names of the fields a write to patient data changed, comma-separated,
// never their values, and none for a sensitive item (Sensitive) or the lists' history. Details: an event about no
// patient's details, such as a desktop sign-in's device. Access: for an emergency access (break_glass), its ID, for
// its review, and its review's outcome, or null while it waits for one.
public sealed record AuditRow(
    Guid Id, DateTimeOffset OccurredAt, Guid? ActorId, string Actor, string Action, string ActionName, Guid? PatientId, string? Table, Guid? RowId,
    string? Part, string? Reason, bool Sensitive, string? Fields, string? Details, string Source, AuditAccess? Access);

public sealed record AuditAccess(Guid Id, string? Outcome);

// One emergency access as its review page shows it: the clinician by name and email, the patient by ID, the reason
// given, when it began and ends or ended, what the clinician did under it from the audit log (the first
// EmergencyAccessReviews.EventLimit, and whether there are more), and its review once made. Own: the caller's own
// access, which another administrator reviews. NotNow: off-site while the clinic's server can't be reached, why a
// review can't be made yet; null when it can.
public sealed record EmergencyAccessView(
    Guid Id, string Clinician, Guid ClinicianId, Guid PatientId, string Reason, DateTimeOffset GrantedAt, DateTimeOffset ExpiresAt, bool Ended,
    bool Own, IReadOnlyList<EmergencyAccessEvent> Events, bool MoreEvents, EmergencyAccessReviewed? Review, string? NotNow);

// Site: "On-site" or "Off-site", as the page says where it was done.
public sealed record EmergencyAccessEvent(DateTimeOffset OccurredAt, string Action, string ActionName, string? Part, string? Table, Guid? RowId, string Site);

// Outcome is one of EmergencyAccessOutcomes, OutcomeName the page's words for it; the reviewer by name and email.
public sealed record EmergencyAccessReviewed(string Outcome, string OutcomeName, string Reviewer, DateTimeOffset ReviewedAt, string Note);

// A review, as the review page's form sends it: an outcome, one of EmergencyAccessOutcomes, and a note.
public sealed record ReviewRequest(string? Outcome, string? Note);

// The administrator's inbox: the Inbox page's items of the kinds an administrator is given as one (an emergency
// access to review, results no clinician could receive), whatever other roles the account holds; what needs action, or
// with done=true what was done, in the page's order, up to Limit, and More when there are more of those.
// ClinicTimeZone: the clinic's time zone, an IANA name, which the desktop writes the items' times in, as the page does.
public sealed record AdminInbox(IReadOnlyList<AdminInboxItem> Items, bool More, int Limit, string ClinicTimeZone);

// One item. KindName is the page's tag for its kind. The patient by ID only, never by name or MRN. EmergencyAccessId:
// the access an emergency access item asks to be reviewed, which reviewing marks done. Note: what the page says beside
// the item, for results no clinician could receive.
public sealed record AdminInboxItem(
    Guid Id, string Kind, string KindName, string Summary, DateTimeOffset CreatedAt, DateTimeOffset? DoneAt, Guid? PatientId,
    Guid? EmergencyAccessId, string? Note);
