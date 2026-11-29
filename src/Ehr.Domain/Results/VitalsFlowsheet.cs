using Ehr.Data.Patients;

namespace Ehr.Domain.Results;

// What the vital signs flowsheet shows of a patient's vital signs as read (PhiReader.VitalsAsync): the sets listed, the
// value of each sign at each, the entries in error when they are shown, and the trends. The vital signs page and the
// desktop's vital signs screen both draw it, so which sets are shown and how a blood pressure reads is decided once.
public sealed class VitalsFlowsheet
{
    // How many sets the flowsheet shows side by side, and how many with "Show earlier sets": as many as a trend draws.
    public const int Columns = 6;
    public const int EarlierColumns = Trend.Most;

    readonly IReadOnlyList<BloodPressure> pressures;

    public VitalsFlowsheet(PatientVitals read, bool earlier, bool showErrors)
    {
        Vitals = read;
        ShowErrors = showErrors;
        // A blood pressure entered in error counts once: it is one reading (step 9c).
        InError = read.Signs.Where(sign => sign.Status == ObservationStatus.EnteredInError).DistinctBy(sign => sign.ReadingId ?? sign.Id).Count();
        pressures = BloodPressure.Readings(read.Signs);
        // The sets shown: those with a value that stands, and, when entries in error are shown, theirs too.
        var times = read.Signs.Where(sign => showErrors ? sign.Status == ObservationStatus.EnteredInError || ObservationStatus.Released.Contains(sign.Status) : ObservationStatus.Released.Contains(sign.Status))
            .Select(sign => sign.EffectiveAt).Distinct().OrderByDescending(time => time).ToList();
        // With entries in error shown, the earlier sets are too: an entry in error is never out of reach.
        var columns = earlier || showErrors ? EarlierColumns : Columns;
        Times = [.. times.Take(columns)];
        MoreSets = times.Count > columns;
        // A blood pressure's two numbers are charted for each whole reading read (step 9c).
        Trends = Trend.From(BloodPressure.Whole(read.Signs), VitalSign.All);
        var names = read.Signs.GroupBy(sign => sign.Code!).ToDictionary(group => group.Key, group => group.First());
        Names = names;
        // The signs with something to show in the sets listed: a value that stands, or, when they are shown, one in error.
        Recorded = [.. VitalSign.All.Where(code => names.ContainsKey(code) && Times.Any(time => At(code, time) is not null || (showErrors && ErrorsAt(code, time).Any())))];
    }

    public PatientVitals Vitals { get; }

    public bool ShowErrors { get; }

    // How many of the patient's vital signs are marked entered in error.
    public int InError { get; }

    // The latest times a set was taken, newest first.
    public IReadOnlyList<DateTimeOffset> Times { get; }

    // Whether there are sets beyond the ones shown.
    public bool MoreSets { get; }

    public IReadOnlyList<Trend> Trends { get; }

    // The first value read of each sign, for its name and unit.
    public IReadOnlyDictionary<string, Observation> Names { get; }

    // The signs with something to show in the sets listed, in the flowsheet's order.
    public IReadOnlyList<string> Recorded { get; }

    // The rows: each sign recorded, a blood pressure's two numbers as one row under its systolic code (step 9c).
    public IEnumerable<string> Rows => Recorded.Where(code => code != VitalSign.Diastolic || !Recorded.Contains(VitalSign.Systolic));

    public Observation? At(string code, DateTimeOffset time) =>
        Vitals.Signs.FirstOrDefault(sign => sign.Code == code && sign.EffectiveAt == time && ObservationStatus.Released.Contains(sign.Status));

    // The entries in error at a time, for the flowsheet when they are shown.
    public IEnumerable<Observation> ErrorsAt(string code, DateTimeOffset time) =>
        Vitals.Signs.Where(sign => sign.Code == code && sign.EffectiveAt == time && sign.Status == ObservationStatus.EnteredInError);

    // The blood pressure that stands at a time, its two numbers from one reading (step 9c).
    public BloodPressure? PressureAt(DateTimeOffset time) => pressures.FirstOrDefault(pressure => pressure.TakenAt == time && pressure.Stands);

    // The blood pressures entered in error at a time, each its reading's values, systolic first.
    public IEnumerable<IReadOnlyList<Observation>> PressureErrorsAt(DateTimeOffset time) =>
        Vitals.Signs.Where(sign => VitalSign.BloodPressure.Contains(sign.Code) && sign.EffectiveAt == time && sign.Status == ObservationStatus.EnteredInError)
            .GroupBy(sign => sign.ReadingId)
            .Select(reading => (IReadOnlyList<Observation>)[.. reading.OrderBy(sign => Array.IndexOf(VitalSign.All, sign.Code))]);

    // Whether a set can be marked entered in error: it has a value that stands.
    public bool Markable(DateTimeOffset time) => Recorded.Any(code => At(code, time) is not null);

    // A blood pressure's values in error as one value, "120/80"; a half marked alone before readings existed shows a
    // dash for the other, "120/—".
    public static string PressureShown(IReadOnlyList<Observation> values) =>
        string.Join("/", VitalSign.BloodPressure.Select(code => values.FirstOrDefault(value => value.Code == code)?.Value?.ToString("0.#") ?? "—"));
}
