using System.Globalization;
using Ehr.Domain.Phi;

namespace Ehr.Domain.Patients;

// A patient search's criteria, checked before anything is read: the clinic's search page and the desktop app's search
// (Ehr.Web's Api/Desktop) take the same criteria, by the same rules, with the same words for what can't be searched.
// Every patient a search lists is a recorded read, so criteria that can't be searched as given read nothing.
public sealed record PatientSearchCriteria(string? Name, DateOnly? BirthDate, string? Mrn)
{
    // A search can be narrowed, and each patient it lists is a recorded read, most of a broad search's time (NFR-01).
    public const int Limit = 50;

    // As the clinician types, each pause lists patients again, and each one listed is a recorded read: so fewer.
    public const int LiveLimit = 20;

    // A panel can't be narrowed, so it lists more: a lower cap would hide the clinician's own patients.
    public const int PanelLimit = 100;

    // The longest a name can be (PatientConfiguration); an MRN's is PhiReader's.
    public const int MaximumNameLength = 100;

    // What a search with nothing to search by is told.
    public const string NothingToSearch = "Enter a name, date of birth or MRN.";

    // The latest date of birth a search takes: today, with a day's slack for the clinic's time zone.
    public static DateOnly LatestBirthDate => DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);

    // The criteria as typed, each trimmed, and a field left empty taken as not given: the criteria to search with, or,
    // when they can't be searched as given, why, each problem with the field it is about (name, birthdate, mrn, or
    // criteria when none was given).
    public static (PatientSearchCriteria? Criteria, IReadOnlyList<SearchProblem> Problems) Check(string? name, string? birthdate, string? mrn)
    {
        var givenName = name?.Trim() is { Length: > 0 } trimmedName ? trimmedName : null;
        var givenMrn = mrn?.Trim() is { Length: > 0 } trimmedMrn ? trimmedMrn : null;
        var givenBirthdate = birthdate?.Trim() is { Length: > 0 } trimmedBirthdate ? trimmedBirthdate : null;
        if (givenName is null && givenMrn is null && givenBirthdate is null)
        {
            return (null, [new SearchProblem("criteria", NothingToSearch)]);
        }

        DateOnly? birthDate = null;
        var problems = new List<SearchProblem>();
        if (givenName is { Length: < PhiReader.MinimumNameLength })
        {
            problems.Add(new("name", $"Name must be at least {PhiReader.MinimumNameLength} letters."));
        }
        else if (givenName is { Length: > MaximumNameLength })
        {
            problems.Add(new("name", $"Name must be {MaximumNameLength} characters or fewer."));
        }
        else if (givenName?.Any(char.IsControl) == true)
        {
            // Such as a NUL, which PostgreSQL refuses in text.
            problems.Add(new("name", "Name contains an unsupported character."));
        }

        if (givenBirthdate is not null)
        {
            if (!DateOnly.TryParseExact(givenBirthdate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                problems.Add(new("birthdate", "Date of birth must be a full date, such as 1980-05-02."));
            }
            else if (date > LatestBirthDate)
            {
                problems.Add(new("birthdate", "Date of birth must be in the past."));
            }
            else
            {
                birthDate = date;
            }
        }

        if (givenMrn is not null && !PhiReader.CouldBeMrn(givenMrn))
        {
            problems.Add(new("mrn", givenMrn.Length > PhiReader.MaximumMrnLength
                ? $"MRN must be {PhiReader.MaximumMrnLength} characters or fewer."
                : "MRN contains an unsupported character."));
        }

        return problems.Count > 0 ? (null, problems) : (new PatientSearchCriteria(givenName, birthDate, givenMrn), []);
    }
}

// Why a search can't run as given, and the field it is about.
public sealed record SearchProblem(string Field, string Message);
