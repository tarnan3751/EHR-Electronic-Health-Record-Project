using System.Globalization;
using System.Text.Json;
using Ehr.Data;
using Ehr.Data.Audit;
using Ehr.Data.Patients;
using Ehr.Domain.Audit;
using Ehr.Domain.Patients;
using Ehr.Domain.Phi;
using Ehr.Domain.Results;
using Ehr.Domain.Time;
using Ehr.Web.Areas.Clinical.Pages.Patients;
using Ehr.Web.Areas.Clinical.Pages.Patients.Lists;
using Ehr.Web.Forwarding;

namespace Ehr.Web.Api.Desktop;

// The desktop app's vital signs and the chart's lists: what the web's vital signs pages (Vitals/Index, Vitals/Error) and
// the lists' pages (Lists/Entry, Lists/Codes, Lists/History, and the chart's "Record no known allergies") offer a
// clinician, for the desktop to draw as its own screens. The JSON is in DesktopChartEditingContract.cs.
//
// Under the patients group (DesktopPatientsApi), so a clinician's token only, the minimum version, and never cached. Each
// route that reads or changes one patient's data asks the chart's gate first (ChartAccess), before anything is read or
// recorded, and answers the chart's 403 refusal when the chart isn't open to the clinician (DesktopPatientsApi.NotOpen),
// the same for an ID that is nobody's. A chart open only under emergency access reads, as on the web, and writes nothing:
// a write, or the form for one, is a 403 with the code read-only (ChartEditingRefusals) and the page's words. Every rule
// is the domain service the page calls (VitalSigns, VitalsFlowsheet, ChartEntries, ChartLists), and every read records
// what the page's read records, through PhiReader: the vital signs' part for the flowsheet and its set, the lists' part
// for the entry form and the history, the chart's for the lists as the chart shows them. A write reads what the page's
// post reads first, so the audit log reads the same whichever client did it.
//
//   GET  /{id}/vitals?earlier=&showErrors=        the flowsheet, trends and form (Vitals/Index)
//   POST /{id}/vitals                             record a set: "Saved.", or a 400 ValidationProblem with the page's words
//   GET  /{id}/vitals/set?at=yyyy-MM-ddTHH:mm:ss  a set's readings to mark entered in error (Vitals/Error)
//   POST /{id}/vitals/set/in-error?at=...         mark the chosen readings, with the reason
//   GET  /{id}/lists?sensitive=                   the three lists with their entries' IDs, as the chart lists them
//   GET  /{id}/lists/{list}/entry[/{entryId}]     the entry form, new or for an entry (Lists/Entry)
//   POST /{id}/lists/{list}/entry[/{entryId}]     add or change it
//   POST /{id}/no-known-allergies                 the chart's "Record no known allergies"
//   GET  /{id}/lists/history?sensitive=           the lists' history (Lists/History)
//   GET  /codes?kind=&q=                          reference codes as the clinician types (Lists/Codes): no patient, nothing recorded
//
// Reads are GETs in one repeatable-read snapshot that names its copy (DesktopPatientsApi.InSnapshotAsync), which the
// cloud app answers from its copy when the clinic can't be reached; writes are POSTs in one transaction, which it
// forwards to the clinic's server, a 503 Refusal while it can't (CloudForwardingMiddleware).
static class DesktopChartEditingApi
{
    const string Vitals = "To record vital signs, add this patient to My patients.";
    const string NotYours = "This isn't one of your patients.";
    const string NoKnownAllergiesRefused = "You can't change this patient's allergies now.";

    public static void MapDesktopChartEditing(this RouteGroupBuilder patients)
    {
        patients.MapGet("/{id:guid}/vitals", FlowsheetAsync);
        patients.MapPost("/{id:guid}/vitals", RecordAsync);
        patients.MapGet("/{id:guid}/vitals/set", SetAsync);
        patients.MapPost("/{id:guid}/vitals/set/in-error", MarkAsync);
        patients.MapGet("/{id:guid}/lists", ListsAsync);
        patients.MapGet("/{id:guid}/lists/history", HistoryAsync);
        patients.MapGet("/{id:guid}/lists/{list}/entry/{entryId:guid?}", EntryAsync);
        patients.MapPost("/{id:guid}/lists/{list}/entry/{entryId:guid?}", SaveEntryAsync);
        patients.MapPost("/{id:guid}/no-known-allergies", NoKnownAllergiesAsync);
        patients.MapGet("/codes", CodesAsync);
    }

    // The chart's gate: null when the request may go on, otherwise the refusal, given the copy that refused when a read
    // knows it. Not open: the chart's refusal. Open only under emergency access, for a write or its form: read-only, in
    // the page's words.
    static async Task<Func<CopyOf?, IResult>?> RefusedAsync(Guid id, ChartAccess access, OnPremStatus onPrem, string? writing, CancellationToken cancellationToken)
    {
        var gate = await access.GateAsync(id, cancellationToken);
        return !gate.Open ? copy => DesktopPatientsApi.NotOpen(onPrem, copy)
            : writing is not null && !gate.OnPanel ? _ => Results.Json(new Refusal(writing, ChartEditingRefusals.ReadOnly), statusCode: StatusCodes.Status403Forbidden)
            : null;
    }

    static string NameOf(Patient patient) => $"{patient.GivenName} {patient.FamilyName}";

    static Dictionary<string, string[]> Problems(IReadOnlyDictionary<string, string> errors, Func<string, string> key) =>
        errors.ToDictionary(error => key(error.Key), error => new[] { error.Value });

    static string Camel(string field) => JsonNamingPolicy.CamelCase.ConvertName(field);

    static string Number(decimal value) => value.ToString("0.#", CultureInfo.InvariantCulture);

    // A trend's chart as the page's _Trend draws it, in its coordinates.
    static TrendChart Chart(Trend trend) =>
        new(Trend.Width, Trend.Height, trend.HasRange ? new TrendBand(trend.Band.Y, trend.Band.Height) : null, trend.Line,
            [.. trend.Points.Select((point, index) => new TrendMark(Trend.Number(trend.X(index)), Trend.Number(trend.Y(point.Value)), point.IsOutside))]);

    // The vital signs page.
    static Task<IResult> FlowsheetAsync(
        Guid id, bool? earlier, bool? showErrors, EhrDbContext db, PhiReader phi, ChartAccess access, AuditSource site, ClinicTime clinic, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        DesktopPatientsApi.InSnapshotAsync(db, site, async () =>
        {
            var gate = await access.GateAsync(id, cancellationToken);
            if (!gate.Open || await phi.VitalsAsync(id, cancellationToken) is not { } read)
            {
                return copy => DesktopPatientsApi.NotOpen(onPrem, copy);
            }

            var sheet = new VitalsFlowsheet(read, earlier == true, showErrors == true);
            var sets = sheet.Times.Select(time => new FlowsheetSet(time, time.UtcDateTime.ToString(VitalSigns.SetMomentFormat, CultureInfo.InvariantCulture), sheet.Markable(time))).ToList();
            var rows = sheet.Rows.Select(code => VitalSign.BloodPressure.Contains(code)
                ? new FlowsheetRow(code, "Blood pressure", Units.Shown(sheet.Names[code].Unit), [.. sheet.Times.Select(time => new FlowsheetCell(
                    sheet.PressureAt(time)?.Text, sheet.PressureAt(time)?.Flags ?? [],
                    sheet.ShowErrors ? [.. sheet.PressureErrorsAt(time).Select(wrong => new StruckValue(VitalsFlowsheet.PressureShown(wrong), wrong[0].EnteredInErrorReason))] : []))])
                : new FlowsheetRow(code, VitalSigns.Name(code, sheet.Names[code].Display), Units.Shown(sheet.Names[code].Unit), [.. sheet.Times.Select(time =>
                {
                    var sign = sheet.At(code, time);
                    return new FlowsheetCell(
                        sign?.Value is { } value ? Number(value) : null, sign is not null && VitalFlag.Of(sign) is { } flag ? [flag] : [],
                        sheet.ShowErrors ? [.. sheet.ErrorsAt(code, time).Select(wrong => new StruckValue(Number(wrong.Value!.Value), wrong.EnteredInErrorReason))] : []);
                })])).ToList();
            var trends = sheet.Trends.Select(trend => new VitalTrend(
                trend.Code, trend.Title, trend.Unit, clinic.IsUtc ? trend.Summary : trend.SummaryIn(clinic),
                [.. trend.Points.Reverse().Select(point => new TrendValue(point.At, point.Value.ToString("0.####", CultureInfo.InvariantCulture),
                    point.Flag is null ? null : point.Flag == VitalFlag.FollowUp ? "needs follow-up" : "outside the range"))],
                Chart(trend),
                trend.HasRange ? trend.IsScreening ? "Values at or above the shaded band need follow-up and are diamonds." : "Values outside the shaded reference range are diamonds." : null)).ToList();
            return copy => Results.Ok(new VitalsAnswer(
                NameOf(read.Patient), sets, rows, trends, [.. VitalSigns.Fields.Select(field => new VitalField(field.Code, field.Label, field.Unit))],
                clinic.Now.ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture), gate.OnPanel, gate.OnPanel && onPrem.IsReachable,
                gate.OnPanel && !onPrem.IsReachable, sheet.InError, sheet.ShowErrors, earlier == true, sheet.MoreSets, VitalsFlowsheet.Columns,
                clinic.ClockName, clinic.Id, copy));
        }, cancellationToken);

    // The vital signs page's post: the gate, its read, then the set's rules and recording (VitalSigns.RecordTypedAsync).
    static Task<IResult> RecordAsync(
        Guid id, RecordVitals request, EhrDbContext db, PhiReader phi, ChartAccess access, VitalSigns vitals, ClinicTime clinic, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        DesktopPatientsApi.InTransactionAsync(db, async () =>
        {
            if (await RefusedAsync(id, access, onPrem, Vitals, cancellationToken) is { } refused)
            {
                return refused(null);
            }

            if (await phi.VitalsAsync(id, cancellationToken) is not { } read)
            {
                return DesktopPatientsApi.NotOpen(onPrem);
            }

            var errors = await vitals.RecordTypedAsync(id, read.Signs, request.Values ?? new Dictionary<string, string?>(), request.TakenAt, clinic, cancellationToken);
            return errors.Count == 0
                ? Results.Ok(new VitalsRecorded("Saved."))
                : Results.ValidationProblem(Problems(errors, key => key == VitalSigns.TakenAtField ? Camel(key) : key));
        }, cancellationToken);

    // Marking a set entered in error: its readings. Reading the set to mark it is part of writing, as on the web.
    static Task<IResult> SetAsync(
        Guid id, string? at, EhrDbContext db, PhiReader phi, ChartAccess access, AuditSource site, ClinicTime clinic, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        DesktopPatientsApi.InSnapshotAsync(db, site, async () =>
        {
            if (await RefusedAsync(id, access, onPrem, Vitals, cancellationToken) is { } refused)
            {
                return refused;
            }

            if (VitalSigns.SetMoment(at) is not { } taken)
            {
                return _ => Results.NotFound();
            }

            if (await phi.VitalsAsync(id, cancellationToken) is not { } read)
            {
                return copy => DesktopPatientsApi.NotOpen(onPrem, copy);
            }

            var set = VitalSigns.SetAt(read.Signs, taken);
            return copy => Results.Ok(new VitalSetAnswer(NameOf(read.Patient), set.Taken, at!, [.. set.Readings.Select(reading =>
                reading.ReadingId is { } pressure && set.Diastolic.GetValueOrDefault(pressure) is { } diastolic
                    ? new SetReading(reading.Id, "Blood pressure", $"{Number(reading.Value!.Value)}/{Number(diastolic.Value!.Value)}", Units.Shown(reading.Unit))
                    : new SetReading(reading.Id, VitalSigns.Name(reading.Code!, reading.Display), Number(reading.Value!.Value), Units.Shown(reading.Unit)))],
                clinic.ClockName, clinic.Id, copy));
        }, cancellationToken);

    static Task<IResult> MarkAsync(
        Guid id, string? at, MarkInError request, EhrDbContext db, PhiReader phi, ChartAccess access, VitalSigns vitals, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        DesktopPatientsApi.InTransactionAsync(db, async () =>
        {
            if (await RefusedAsync(id, access, onPrem, Vitals, cancellationToken) is { } refused)
            {
                return refused(null);
            }

            if (VitalSigns.SetMoment(at) is not { } taken)
            {
                return Results.NotFound();
            }

            if (await phi.VitalsAsync(id, cancellationToken) is not { } read)
            {
                return DesktopPatientsApi.NotOpen(onPrem);
            }

            var (errors, marked) = await vitals.MarkChosenAsync(VitalSigns.SetAt(read.Signs, taken), request.Chosen ?? [], request.Reason, cancellationToken);
            return errors.Count == 0 ? Results.Ok(new MarkedInError(marked)) : Results.ValidationProblem(Problems(errors, Camel));
        }, cancellationToken);

    // The three lists as the web chart lists them, with the chart's read: sensitive items only when asked for.
    static Task<IResult> ListsAsync(
        Guid id, bool? sensitive, EhrDbContext db, PhiReader phi, ChartAccess access, AuditSource site, ClinicTime clinic, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        DesktopPatientsApi.InSnapshotAsync(db, site, async () =>
        {
            var gate = await access.GateAsync(id, cancellationToken);
            if (!gate.Open || await phi.ChartAsync(id, 0, AuditParts.Chart, cancellationToken, sensitive: sensitive == true, desktop: true, emergencyAccess: !gate.OnPanel) is not { } chart)
            {
                return copy => DesktopPatientsApi.NotOpen(onPrem, copy);
            }

            var known = chart.Allergies.Where(a => a.Code != AllergyIntolerance.NoKnownAllergy).ToList();
            var noneKnown = known.Count == 0 ? chart.Allergies.FirstOrDefault(a => a.Code == AllergyIntolerance.NoKnownAllergy) : null;
            return copy => Results.Ok(new ChartListsAnswer(
                NameOf(chart.Patient),
                [.. known.Select(a => new ListedAllergy(a.Id, a.Display, a.Reaction, a.Criticality == AllergyCriticality.High))],
                [.. chart.Medications.Select(m => new ListedMedication(m.Id, m.Display, m.Dosage, m.Sensitive))],
                [.. chart.Conditions.Select(c => new ListedDiagnosis(c.Id, c.Display, c.Code, c.OnsetDate, c.Sensitive))],
                known.Count > 0 ? "listed" : noneKnown is not null ? "none-known" : "not-recorded", noneKnown?.RecordedAt,
                noneKnown is null ? null : chart.NoKnownAllergiesRecordedBy, chart.SensitiveHidden, chart.SensitiveShown, gate.OnPanel,
                gate.OnPanel && onPrem.IsReachable, clinic.Id, copy));
        }, cancellationToken);

    // The entry form. Only for a patient on the clinician's panel, as on the web.
    static Task<IResult> EntryAsync(
        Guid id, string list, Guid? entryId, EhrDbContext db, PhiReader phi, ChartAccess access, ChartLists lists, AuditSource site, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        DesktopPatientsApi.InSnapshotAsync(db, site, async () =>
        {
            if (!ChartEntries.Lists.TryGetValue(list, out var about))
            {
                return _ => Results.NotFound();
            }

            if (await RefusedAsync(id, access, onPrem, NotYours, cancellationToken) is { } refused)
            {
                return refused;
            }

            if (await phi.ChartEntryAsync(id, about.Table, entryId, cancellationToken) is not { } form)
            {
                return copy => DesktopPatientsApi.NotOpen(onPrem, copy);
            }

            if (entryId is not null && form.Allergy is null && form.Medication is null && form.Condition is null)
            {
                // Not this patient's entry, or none.
                return _ => Results.NotFound();
            }

            var statuses = ChartListWords.Statuses(about.Table);
            var fields = entryId is null ? new ChartEntryTyped(null, statuses[0].Code) : ChartEntries.Filled(form);
            var newEntryId = entryId is null ? Guid.CreateVersion7() : (Guid?)null;
            var sensitiveByCode = form.Condition is { } condition && await lists.IsSensitiveDiagnosisAsync(condition.Code, cancellationToken);
            return copy => Results.Ok(new ChartEntryAnswer(
                NameOf(form.Patient), list, $"{(entryId is null ? "Add" : "Change")} {about.One}", about.One, about.Label,
                list == "diagnoses" ? "Search by name or ICD-10-CM code." : "Type at least two letters to search.", about.Kind, entryId is null, newEntryId,
                new ChartEntryFields(fields.Name, fields.Status, fields.Reaction, fields.Severity, fields.Criticality, fields.Dosage, fields.Started, fields.Stopped,
                    fields.Onset, fields.Sensitive),
                Choices(statuses), Choices(ChartListWords.Severities), Choices(ChartListWords.Criticalities), ChartLists.Reactions,
                sensitiveByCode, ChartLists.MaximumLength, copy));
        }, cancellationToken);

    static IReadOnlyList<Choice> Choices(IReadOnlyList<(string Code, string Name)> choices) => [.. choices.Select(choice => new Choice(choice.Code, choice.Name))];

    // The entry form's post: the gate, the form's read, then its rules and the save (ChartEntries).
    static Task<IResult> SaveEntryAsync(
        Guid id, string list, Guid? entryId, ChartEntryFields request, EhrDbContext db, PhiReader phi, ChartAccess access, ChartEntries entries,
        OnPremStatus onPrem, CancellationToken cancellationToken) =>
        DesktopPatientsApi.InTransactionAsync(db, async () =>
        {
            if (!ChartEntries.Lists.TryGetValue(list, out var about))
            {
                return Results.NotFound();
            }

            if (await RefusedAsync(id, access, onPrem, NotYours, cancellationToken) is { } refused)
            {
                return refused(null);
            }

            if (await phi.ChartEntryAsync(id, about.Table, entryId, cancellationToken) is not { } form)
            {
                return DesktopPatientsApi.NotOpen(onPrem);
            }

            if (entryId is not null && form.Allergy is null && form.Medication is null && form.Condition is null)
            {
                return Results.NotFound();
            }

            // As the page's binding has them: an empty choice is "Not recorded"; Sensitive not sent is the entry's own, as
            // the form shows it, and false for a new entry.
            var sensitive = request.Sensitive ?? form.Medication?.Sensitive ?? form.Condition?.Sensitive ?? false;
            var typed = new ChartEntryTyped(request.Name, request.Status, request.Reaction, ChartEntries.Blank(request.Severity), ChartEntries.Blank(request.Criticality),
                request.Dosage, request.Started, request.Stopped, request.Onset, sensitive);
            var check = await entries.CheckAsync(list, form, typed, ChartListWords.Statuses(about.Table), cancellationToken);
            if (check.Errors.Count > 0)
            {
                return Results.ValidationProblem(Problems(check.Errors, Camel));
            }

            // A new entry keeps the ID its form was opened with, so sending it twice saves one entry.
            var saved = entryId ?? (request.NewEntryId is { } given && given != Guid.Empty ? given : Guid.CreateVersion7());
            return await entries.SaveAsync(list, id, saved, entryId is null, form, typed, check, cancellationToken) == ChartSave.Saved
                ? Results.Ok(new ChartEntrySaved(saved, list, ChartModel.SavedState(about.Table)))
                : Results.Json(new Refusal("The entry changed, or this isn't one of your patients."), statusCode: StatusCodes.Status409Conflict);
        }, cancellationToken);

    // The chart's "Record no known allergies", for a patient on the clinician's panel. A second press finds it recorded:
    // the same answer as the first.
    static Task<IResult> NoKnownAllergiesAsync(
        Guid id, EhrDbContext db, ChartAccess access, ChartLists lists, OnPremStatus onPrem, CancellationToken cancellationToken) =>
        DesktopPatientsApi.InTransactionAsync(db, async () =>
        {
            if (await RefusedAsync(id, access, onPrem, NoKnownAllergiesRefused, cancellationToken) is { } refused)
            {
                return refused(null);
            }

            return await lists.RecordNoKnownAllergiesAsync(id, cancellationToken) switch
            {
                ChartSave.Saved or ChartSave.AlreadyRecorded => Results.Ok(new NoKnownAllergiesSaved("No known allergies.")),
                ChartSave.AllergyRecorded => Results.Json(new Refusal("An allergy is already recorded."), statusCode: StatusCodes.Status409Conflict),
                _ => Results.Json(new Refusal(NoKnownAllergiesRefused), statusCode: StatusCodes.Status409Conflict),
            };
        }, cancellationToken);

    // The lists' history, open to whoever the chart is open to.
    static Task<IResult> HistoryAsync(
        Guid id, bool? sensitive, EhrDbContext db, PhiReader phi, ChartAccess access, AuditSource site, ClinicTime clinic, OnPremStatus onPrem,
        CancellationToken cancellationToken) =>
        DesktopPatientsApi.InSnapshotAsync(db, site, async () =>
        {
            if (await RefusedAsync(id, access, onPrem, writing: null, cancellationToken) is { } refused)
            {
                return refused;
            }

            if (await phi.ChartHistoryAsync(id, HistoryModel.Limit, sensitive == true, cancellationToken) is not { } history)
            {
                return copy => DesktopPatientsApi.NotOpen(onPrem, copy);
            }

            return copy => Results.Ok(new ChartHistoryAnswer(
                NameOf(history.Patient),
                [.. history.Changes.Select(change => new HistoryChange(
                    change.ChangedAt, change.ChangedBy ?? "The system", HistoryModel.ListNames.GetValueOrDefault(change.TableName, change.TableName),
                    HistoryModel.Name(change), HistoryModel.Describe(change)))],
                history.More, HistoryModel.Limit, history.SensitiveHidden, history.SensitiveShown, clinic.ClockName, clinic.Id, copy));
        }, cancellationToken);

    // Reference codes, not PHI: nothing about a patient is read or sent, so nothing is recorded (Lists/Codes). The three
    // lists' kinds only.
    static Task<IResult> CodesAsync(string? kind, string? q, EhrDbContext db, ChartLists lists, CancellationToken cancellationToken) =>
        DesktopPatientsApi.InTransactionAsync(db, async () =>
            Results.Ok((await lists.SearchAsync(kind ?? "", q, cancellationToken))
                .Select(code => new CodeOption(code.Display, code.Kind == ClinicalCodeKind.Condition ? code.Code : null)).ToList()), cancellationToken);
}
