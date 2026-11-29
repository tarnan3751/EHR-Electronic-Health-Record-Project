using Ehr.Data.Messaging;
using Ehr.Domain.Patients;
using Ehr.Domain.Phi;

namespace Ehr.Domain.Messaging;

// A clinician's side of the secure messages with a patient (FR-18), as the web's message pages
// (Areas/Clinical/Pages/Patients/Messages) and the desktop's messages API both follow them, so neither decides it alone.
// A conversation is open to whoever the patient's chart is open to (ChartAccess): a clinician with the patient on their
// panel, or under their emergency access to it. Only a panel clinician, one of the patient's care team, writes; the
// database refuses anyone else too (db/policies/30-rls.sql). Called inside the caller's one database transaction.
public sealed class ClinicianMessages(ChartAccess access, PhiReader phi, SecureMessages messages)
{
    // The words a reply refused by the database gets: nothing the person typed was wrong.
    public const string ReloadAndTryAgain = "Reload the page and try again.";

    // The chart's gate for this patient, read before anything about them is.
    public Task<ChartGate> GateAsync(Guid patientId, CancellationToken cancellationToken) => access.GateAsync(patientId, cancellationToken);

    // Whether the gate lets the clinician read the patient's conversations, or, writing, send one.
    public static bool Opens(ChartGate gate, bool writing) => writing ? gate.OnPanel : gate.Open;

    // A clinician opening a conversation has read the patient's messages in it: marked so only where there is a database
    // to write to (takesWrites, the on-site app), and only for the care team (the database refuses anyone else).
    public async Task MarkOpenedAsync(ThreadDetail thread, ChartGate gate, bool takesWrites, CancellationToken cancellationToken)
    {
        if (takesWrites && gate.OnPanel && thread.Unread.Count > 0)
        {
            await messages.MarkReadAsync(thread.Unread, cancellationToken);
        }
    }

    // A new conversation with its first message, by the page's rules (SecureMessages.Check): the errors by field and
    // nothing sent, or the database's answer, and when sent the patient is told by email (SecureMessages.NotifyPatientAsync)
    // with a link to the portal's messages.
    public async Task<MessageSent> StartAsync(Guid patientId, string? subject, string? body, string portalLink, CancellationToken cancellationToken)
    {
        var errors = SecureMessages.Check(subject, body, reply: false, staff: true);
        if (errors.Count > 0)
        {
            return new MessageSent(null, null, errors);
        }

        var (result, thread) = await messages.StartAsync(patientId, MessageSender.Staff, subject!, body!, cancellationToken);
        if (result == SendResult.Sent)
        {
            await NotifyAsync(patientId, portalLink, cancellationToken);
            return new MessageSent(result, thread, errors);
        }

        return new MessageSent(result, null, errors);
    }

    // A reply in one of the patient's conversations, by the same rules. A reply marks the thread's inbox items done for
    // the whole care team (the database does that).
    public async Task<MessageSent> ReplyAsync(Guid patientId, Guid threadId, string? body, string portalLink, CancellationToken cancellationToken)
    {
        var errors = SecureMessages.Check(subject: null, body, reply: true, staff: true);
        if (errors.Count > 0)
        {
            return new MessageSent(null, null, errors);
        }

        var result = await messages.ReplyAsync(threadId, patientId, MessageSender.Staff, body!, cancellationToken);
        if (result == SendResult.Sent)
        {
            await NotifyAsync(patientId, portalLink, cancellationToken);
            return new MessageSent(result, threadId, errors);
        }

        return new MessageSent(result, null, errors);
    }

    async Task NotifyAsync(Guid patientId, string portalLink, CancellationToken cancellationToken) =>
        await messages.NotifyPatientAsync(patientId, await phi.UnreadFromStaffAsync(patientId, cancellationToken), portalLink, cancellationToken);
}

// What sending came to: Errors by field (the pages' field names, "Subject" and "Body") when the message was refused
// before the database was asked, Result null then; otherwise the database's answer, and the thread when it was sent.
public sealed record MessageSent(SendResult? Result, Guid? Thread, IReadOnlyDictionary<string, string> Errors)
{
    public bool Sent => Result == SendResult.Sent;
}
