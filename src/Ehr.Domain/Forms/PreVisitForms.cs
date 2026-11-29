using System.Text.Json;
using Ehr.Data;
using Ehr.Data.Forms;
using Ehr.Data.Patients;
using Ehr.Domain.Phi;
using Ehr.Domain.Results;
using Ehr.Domain.Scheduling;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Ehr.Domain.Forms;

// Asking for a pre-visit form and sending its answers (the expansion plan's step 13e). Called inside the page's
// database transaction. Reads nothing: forms are read through PhiReader. Who may ask (a clinician, for a patient on their
// panel, before a booked appointment ends) and who may answer (the portal session of the record, with sensitive items,
// while the form is open) is the pages' rule and the database's, which also fills in every other column, scores the
// answers and refuses any change afterwards (db/policies/85-pre-visit-forms.sql). Each write is in a savepoint of its
// own, so a refusal leaves the page's transaction usable.
public sealed class PreVisitForms(EhrDbContext db)
{
    // A form opens this many days before its appointment, and closes at the appointment's scheduled end, or, once checked
    // in, when its visit ends, at the latest this many hours after the scheduled end: the database's rule
    // (db/policies/85-pre-visit-forms.sql), which this only shows. The hours are the window the vital-signs rule gives a
    // visit; the database can't hold "the end of the clinic's day", since it isn't given the clinic's time zone.
    public const int OpenDays = 7;

    public const int LateVisitHours = 12;

    // The questionnaires a clinician can ask for, by code and title: reference data, not PHI.
    public async Task<IReadOnlyList<(string Code, string Title)>> QuestionnairesAsync(CancellationToken cancellationToken) =>
        [.. (await db.Questionnaires.AsNoTracking().OrderBy(q => q.Title).Select(q => new { q.Code, q.Title }).ToListAsync(cancellationToken))
            .Select(q => (q.Code, q.Title))];

    // A clinician asks for a questionnaire before an appointment. The patient sent is the page's; the database takes the
    // appointment's, and the questionnaire's definition as it is now.
    public Task<FormResult> AskAsync(Guid patient, Guid appointment, string questionnaire, CancellationToken cancellationToken) =>
        SaveAsync(new QuestionnaireRequest
        {
            Id = Guid.CreateVersion7(),
            PatientId = patient,
            AppointmentId = appointment,
            QuestionnaireCode = questionnaire,
        }, cancellationToken);

    // "Ask for form", as the clinician's forms page and the desktop's forms route both offer it: the appointment must be
    // one of the patient's upcoming ones as just read (PhiReader.FormsAsync) and the questionnaire one the clinic has,
    // or nothing is sent; then the database decides (AskAsync). Who may ask, a clinician with the patient on their panel,
    // the caller has checked first, as MessagePage's gate does.
    public async Task<AskOutcome> AskCheckedAsync(
        Guid patient, IReadOnlyList<AppointmentEntry> upcoming, Guid appointment, string? questionnaire, CancellationToken cancellationToken)
    {
        if (!upcoming.Any(booked => booked.Id == appointment) || !(await QuestionnairesAsync(cancellationToken)).Any(q => q.Code == questionnaire))
        {
            return AskOutcome.Missing;
        }

        return await AskAsync(patient, appointment, questionnaire!, cancellationToken) switch
        {
            FormResult.Saved => AskOutcome.Asked,
            FormResult.AlreadyDone => AskOutcome.AlreadyAsked,
            _ => AskOutcome.Changed,
        };
    }

    // The forms page's words for a form not asked for.
    public static string AskProblem(AskOutcome outcome) => outcome switch
    {
        AskOutcome.Missing => "Appointment and questionnaire are required.",
        AskOutcome.AlreadyAsked => "That questionnaire is already asked for at that appointment.",
        _ => "The appointment may have changed. Reload the page and try again.",
    };

    // One trend for each questionnaire scored at least twice, its follow-up value as the line to stay under, ordered by
    // title: the forms page's "Scores over time", and the desktop's.
    public static IReadOnlyList<Trend> Trends(IEnumerable<FormEntry> forms) =>
        [.. forms.Where(form => form.Response?.Score is not null)
            .GroupBy(form => form.QuestionnaireCode)
            .Where(group => group.Count() >= 2)
            .OrderBy(group => group.First().Title, StringComparer.Ordinal)
            .Select(group =>
            {
                var followUp = group.First().Definition.FollowUpAt;
                var kind = followUp is null ? ReferenceKind.Normal : ReferenceKind.Screening;
                return new Trend(group.Key, $"{group.First().Title}: total score", null, null, followUp,
                    group.Select(form => new TrendPoint(form.Response!.AnsweredAt, form.Response.Score!.Value, null, followUp, kind)), kind);
            })];

    // The portal session sends a form's answers: each question's code and the code of the answer chosen. The patient
    // sent is the session's; the database takes the request's, and works out the score.
    public Task<FormResult> SendAsync(Guid patient, Guid request, IReadOnlyDictionary<string, string> answers, CancellationToken cancellationToken) =>
        SaveAsync(new QuestionnaireResponse
        {
            Id = Guid.CreateVersion7(),
            RequestId = request,
            PatientId = patient,
            QuestionnaireCode = "",
            Answers = JsonSerializer.Serialize(answers),
        }, cancellationToken);

    async Task<FormResult> SaveAsync(object row, CancellationToken cancellationToken)
    {
        const string savepoint = "pre_visit_form";
        var transaction = db.Database.CurrentTransaction!;
        await transaction.CreateSavepointAsync(savepoint, cancellationToken);
        var entry = db.Add(row);
        var result = FormResult.Saved;
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // That questionnaire is already asked for at that appointment, or the form's answers were already sent.
            result = FormResult.AlreadyDone;
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException
        {
            // Refused by row-level security or a guard: not the reader's to ask or answer, not open, or answers that
            // aren't the form's. The database's refusal never says which.
            SqlState: PostgresErrorCodes.InsufficientPrivilege or PostgresErrorCodes.CheckViolation or PostgresErrorCodes.ForeignKeyViolation,
        })
        {
            result = FormResult.Refused;
        }
        finally
        {
            entry.State = EntityState.Detached;
        }

        if (result == FormResult.Saved)
        {
            await transaction.ReleaseSavepointAsync(savepoint, cancellationToken);
        }
        else
        {
            await transaction.RollbackToSavepointAsync(savepoint, cancellationToken);
        }

        return result;
    }
}

public enum AskOutcome
{
    Asked,

    // No such upcoming appointment, or no such questionnaire.
    Missing,

    AlreadyAsked,

    // Refused by the database: the appointment changed, or the patient left the panel.
    Changed,
}

public enum FormResult
{
    Saved,

    // Already asked for at that appointment, or already answered.
    AlreadyDone,

    Refused,
}
