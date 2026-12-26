using System.IO.Compression;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Mail;
using Jalium.Works.Notes;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

internal static class OfficeAuthoringExample
{
    internal static async Task<int> RunAsync(string directory, CancellationToken token)
    {
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        await VerifyFormulaAsync(directory, token);
        await VerifyProofingAsync(directory, token);
        await VerifyWordPackageSaveAsync(directory, token);
        await VerifyInkAsync(directory, token);
        await VerifyCalendarAsync(directory, token);
        Console.WriteLine("OFFICE_AUTHORING_OK");
        return 0;
    }

    private static async Task VerifyFormulaAsync(string directory, CancellationToken token)
    {
        await using var workbook = ExcelSdk.Create();
        Guid sheetId = ExcelSdk.GetDocument(workbook).Sheets[0].Id;
        var cell = new CellAddress(0, 0);
        const string german = "=WENN(WAHR;SUMME(3;1,25);\"Text;1,25\")";
        const string canonical = "=IF(TRUE,SUM(3,1.25),\"Text;1,25\")";
        ExcelSdk.SetLocalizedFormula(workbook, sheetId, cell, german, WorksheetFormulaLocale.DeDe);
        string path = Path.Combine(directory, "Localized.xlsx");
        await workbook.SaveAsync(path, cancellationToken: token);
        await using var reopened = await ExcelSdk.OpenAsync(path, token);
        sheetId = ExcelSdk.GetDocument(reopened).Sheets[0].Id;
        var result = await reopened.CalculateAsync(sheetId, new(cell, cell), cancellationToken: token);
        if (ExcelSdk.GetLocalizedFormula(reopened, sheetId, cell, WorksheetFormulaLocale.DeDe) != german ||
            ExcelSdk.GetLocalizedFormula(reopened, sheetId, cell, WorksheetFormulaLocale.EnUs) != canonical ||
            ExcelSdk.GetLocalizedFormula(reopened, sheetId, cell, WorksheetFormulaLocale.ZhCn) != canonical ||
            result.Cells.Single().Value.Number != 4.25)
            throw new InvalidDataException("The localized formula changed after the XLSX round-trip.");

        string ods = Path.Combine(directory, "Localized.ods");
        await reopened.SaveAsync(ods, cancellationToken: token);
        await using var converted = await ExcelSdk.OpenAsync(ods, token);
        var odfResult = await converted.CalculateAsync(sheetId, new(cell, cell), cancellationToken: token);
        if (converted.SourceFormat != DocumentFormat.Ods || converted.DocumentId != reopened.DocumentId ||
            odfResult.Cells.Single().Value.Number != 4.25)
            throw new InvalidDataException("The ODS copy lost the workbook identity or the OpenFormula result.");
        var query = new ExcelSearchOptions("s[uU]m", ExcelSearchTarget.Formulas, sheetId)
        {
            UseRegularExpression = true, MatchWholeWord = true
        };
        var hits = await ExcelSdk.FindMatchesAsync(converted, query, cancellationToken: token);
        var preview = await ExcelSdk.PreviewReplaceAsync(converted, query, "MAX", revision: hits.Revision, cancellationToken: token);
        if (hits.Matches.Single().Address != cell || preview.ChangeCount != 1 || !ExcelSdk.ApplyReplace(converted, preview).Changed ||
            (await converted.CalculateAsync(sheetId, new(cell, cell), cancellationToken: token)).Cells.Single().Value.Number != 3 ||
            !converted.Undo() ||
            (await converted.CalculateAsync(sheetId, new(cell, cell), cancellationToken: token)).Cells.Single().Value.Number != 4.25)
            throw new InvalidDataException("Regular expression search did not preserve formula calculation and undo.");
        Console.WriteLine("WORKS_EXCEL_REGEX_SEARCH_SDK_OK");
    }

    private static async Task VerifyProofingAsync(string directory, CancellationToken token)
    {
        var paragraph = TextParagraph.Create("Please recieve the files.") with { Proofing = new("en-US") };
        await using var document = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], new()));
        var report = await WordSdk.ProofreadAsync(document, cancellationToken: token);
        var suggestion = report.Suggestions.Single();
        if (suggestion.OriginalText != "recieve" || WordSdk.GetDocument(document).Paragraphs[0].Text != paragraph.Text ||
            !WordSdk.AcceptProofingSuggestion(document, suggestion).Changed || !document.Undo() ||
            WordSdk.GetDocument(document).Paragraphs[0].Text != paragraph.Text)
            throw new InvalidDataException("Word proofing did not preserve text until acceptance or undo the correction.");
        suggestion = (await WordSdk.ProofreadAsync(document, cancellationToken: token)).Suggestions.Single();
        WordSdk.AcceptProofingSuggestion(document, suggestion);
        string path = Path.Combine(directory, "Proofed.docx");
        await document.SaveAsync(path, cancellationToken: token);
        await using var reopened = await WordSdk.OpenAsync(path, token);
        if (WordSdk.GetDocument(reopened).Paragraphs[0] is not { Text: "Please receive the files.", Proofing.Language: "en-US" })
            throw new InvalidDataException("The corrected DOCX lost its text or proofreading language.");
    }

    private static async Task VerifyWordPackageSaveAsync(string directory, CancellationToken token)
    {
        var paragraph = TextParagraph.Create("Quarterly budget review");
        var table = new TextTable(Guid.NewGuid(), paragraph.Id, [130], [TextTableRow.Create(1)]);
        var source = new TextDocument(Guid.NewGuid(), [paragraph], new()) { Tables = [table] };
        await using var seed = WordSdk.FromDocument(source);
        string path = Path.Combine(directory, "Budget.dotx");
        await seed.SaveAsync(path, cancellationToken: token);
        byte[] originalStyles = ReadStyles(path);

        await using var template = await WordSdk.OpenAsync(path, token);
        var replacement = new ReplaceTextRanges([new(paragraph.Id, 10, "budget", "forecast")], "SDK example", DateTimeOffset.UnixEpoch);
        var command = new ApplyRequest(template.DocumentId, template.GetSnapshot().Revision, Guid.NewGuid(), "authoring", [replacement]);
        var changed = template.ApplyCommands(command);
        var cellChanged = WordSdk.SetTableCellText(template, table.Id, new(0, 0), "Forecast pending");
        var followUp = TextParagraph.Create("Review agenda");
        var revision = template.GetSnapshot();
        var paragraphs = WordSdk.GetDocument(template, revision.Revision).Paragraphs.Add(followUp);
        var inserted = template.ApplyCommands(new ApplyRequest(template.DocumentId, revision.Revision, Guid.NewGuid(), "authoring",
            [new ReplaceParagraphs(paragraphs)]));
        var preview = template.PreviewSave(path);
        if (!changed.Changed || !cellChanged.Changed || !inserted.Changed || preview.RequiresConfirmation ||
            !preview.Notices.Any(notice => notice.Code == "DOC-PACKAGE-PRESERVED"))
            throw new InvalidDataException("Paragraph and table edits in a Word template must preserve the original package.");
        await template.SaveAsync(path, cancellationToken: token);

        await using var reopened = await WordSdk.OpenAsync(path, token);
        var saved = WordSdk.GetDocument(reopened);
        if (reopened.SourceFormat != DocumentFormat.Dotx || saved.Paragraphs is not
            [{ Text: "Quarterly forecast review", Id: var id }, { Text: "Review agenda", Id: var agenda }] ||
            id != paragraph.Id || agenda != followUp.Id || !ReadStyles(path).AsSpan().SequenceEqual(originalStyles))
            throw new InvalidDataException("The Word template lost its format, paragraph identity, or original styles.");
        if (saved.Tables.Single().Rows.Single().Cells.Single().Paragraphs.Single().Text != "Forecast pending")
            throw new InvalidDataException("The Word template lost the edited table cell.");

        string odt = Path.Combine(directory, "Review.odt");
        var odtPreview = reopened.PreviewSave(odt);
        if (odtPreview.Notices.Any(notice =>
            notice.Impact == CompatibilityImpact.PotentialLoss && notice.Code != "EXPORT-ODT-TABLE-STYLE"))
            throw new InvalidDataException("The OpenDocument copy has an unexpected compatibility loss.");
        await reopened.SaveAsync(odt, new SaveOptions(AllowLoss: odtPreview.RequiresConfirmation), token);
        await using var openDocument = await WordSdk.OpenAsync(odt, token);
        var edit = WordSdk.PreviewReplace(openDocument, new("pending"), "approved", cancellationToken: token);
        if (openDocument.SourceFormat != DocumentFormat.Odt || !WordSdk.ApplyReplace(openDocument, edit).Changed)
            throw new InvalidDataException("The OpenDocument text copy could not be edited.");
        await openDocument.SaveAsync(odt, cancellationToken: token);
        await using var current = await WordSdk.OpenAsync(odt, token);
        if (WordSdk.GetDocument(current).Paragraphs[^1].Id != followUp.Id ||
            WordSdk.GetTable(current, table.Id).Rows[0].Cells[0].Paragraphs[0].Text != "Forecast approved")
            throw new InvalidDataException("The OpenDocument text copy lost its paragraph identity or table edit.");

        static byte[] ReadStyles(string path)
        {
            using var zip = ZipFile.OpenRead(path);
            using var source = zip.GetEntry("word/styles.xml")!.Open();
            using var bytes = new MemoryStream();
            source.CopyTo(bytes);
            return bytes.ToArray();
        }
    }

    private static async Task VerifyInkAsync(string directory, CancellationToken token)
    {
        var notes = NotesSdk.Create();
        Guid page = notes.Snapshot.Nodes.Single(node => node.Kind == NotesNodeKind.Page).Id;
        Guid moving = Guid.NewGuid(), untouched = Guid.NewGuid();
        var original = new NotesStroke(Guid.NewGuid(), "#367D60", 4, [new(20, 45, .17f), new(80, 110, .81f)]);
        var other = new NotesStroke(Guid.NewGuid(), "#914D5B", 5, [new(210, 333, .42f)]);
        var snapshot = notes.Apply(0, new AddNotesInkStroke(moving, page, original), new AddNotesInkStroke(untouched, page, other));
        snapshot = notes.Apply(snapshot.Revision, new TransformNotesStrokes(moving, [original with { Points = [new(40, 65, .17f), new(100, 130, .81f)] }]));
        snapshot = notes.Apply(snapshot.Revision, new EraseNotesStrokes(moving, [original.Id]));
        string path = Path.Combine(directory, "Ink.jnotes");
        await NotesSdk.SaveCopyAsync(snapshot, path, token);
        var loaded = (await NotesSdk.OpenAsync(path, token)).Snapshot;
        var recognition = await NotesSdk.RecognizeInkAsync(loaded, page, [new(untouched, other.Id)],
            NotesInkRecognitionKind.Mathematics, "en-US", new FixtureInkRecognizer(), token);
        if (loaded.Objects.Single().Id != untouched || recognition.Value != "x²" ||
            !recognition.Request.Samples.Single().Stroke.Points.SequenceEqual(other.Points))
            throw new InvalidDataException("An unrelated pressure stroke changed, or ink recognition lost its selection.");
    }

    private static async Task VerifyCalendarAsync(string directory, CancellationToken token)
    {
        string path = Path.Combine(directory, "Calendar");
        var calendar = await CalendarSdk.OpenAsync(path, token);
        const string invitation = """
            BEGIN:VCALENDAR
            VERSION:2.0
            PRODID:-//Jalium Works//SDK Example//EN
            METHOD:REQUEST
            BEGIN:VEVENT
            UID:weekly-review@example.test
            DTSTAMP:20260201T100000Z
            SEQUENCE:1
            ORGANIZER:mailto:planner@example.test
            DTSTART;TZID=America/New_York:20260307T090000
            DTEND;TZID=America/New_York:20260307T093000
            RRULE:FREQ=WEEKLY;COUNT=3
            SUMMARY:Design review
            END:VEVENT
            END:VCALENDAR
            """;
        var initial = await ImportAsync(invitation);
        var repeated = await ImportAsync(invitation);
        var range = new CalendarViewRange(new(2026, 3, 6), new(2026, 3, 23));
        var occurrences = await calendar.GetOccurrencesAsync(range, "UTC", cancellationToken: token);
        if (initial.SeriesIds.Length != 1 || repeated.Ignored != 1 || occurrences.Length != 3 ||
            occurrences[0].Timing.Start.Local.Hour != 9 || occurrences[1].Timing.Start.Local.Hour != 9 ||
            occurrences[0].Timing.Start.Instant.Hour != 14 || occurrences[1].Timing.Start.Instant.Hour != 13)
            throw new InvalidDataException("The recurring invitation changed local time across DST or imported twice.");
        var series = (await calendar.SnapshotAsync(token)).Events.Single();
        await calendar.SetOccurrenceAsync(occurrences[1].Key, series.Revision, null, token);
        await ImportAsync(invitation.Replace("SEQUENCE:1", "SEQUENCE:2", StringComparison.Ordinal));
        var reopened = await CalendarSdk.OpenAsync(path, token);
        var remaining = await reopened.GetOccurrencesAsync(range, "Asia/Shanghai", cancellationToken: token);
        if (remaining.Length != 2 || remaining.Any(value => value.Key == occurrences[1].Key) ||
            remaining[0].Timing.Start.Instant != occurrences[0].Timing.Start.Instant)
            throw new InvalidDataException("Calendar reopen revived a deleted event or changed its instant on zone switch.");

        var start = new DateTime(2026, 3, 16, 9, 0, 0);
        var local = await reopened.CreateEventAsync(CalendarSdk.LocalCalendarId,
            new("Local dispatch", CalendarTiming.Timed(start, start.AddHours(1), "UTC"), new(CalendarFrequency.Daily, Count: 3), ReminderMinutes: 10), token);
        var cutoff = new CalendarOccurrenceKey(local.Id, new(2026, 3, 17));
        await reopened.DeleteLocalEventAsync(cutoff, local.Revision, CalendarEditScope.Following, token);
        var beforeReminder = new DateTimeOffset(2026, 3, 16, 8, 35, 0, TimeSpan.Zero);
        var throughReminder = beforeReminder.AddMinutes(20);
        var inbox = await reopened.RefreshReminderInboxAsync(beforeReminder, throughReminder, "UTC", token);
        var afterRestart = await CalendarSdk.OpenAsync(path, token);
        var retained = await afterRestart.RefreshReminderInboxAsync(beforeReminder, throughReminder, "UTC", token);
        if (inbox.Length != 1 || retained.Length != 1 || retained[0].Occurrence.Key != inbox[0].Occurrence.Key ||
            !await afterRestart.DismissReminderAsync(retained[0].Occurrence.Key, token) ||
            !(await reopened.RefreshReminderInboxAsync(beforeReminder, throughReminder, "UTC", token)).IsEmpty ||
            await afterRestart.GetEventAsync(cutoff, "UTC", token) is not null)
            throw new InvalidDataException("Calendar did not persist the future deletion and the deduplicated reminder.");

        async Task<CalendarImportResult> ImportAsync(string value)
        {
            using var source = new MemoryStream(Encoding.UTF8.GetBytes(value), writable: false);
            return await calendar.ImportIcsAsync(source, CalendarSdk.LocalCalendarId, cancellationToken: token);
        }
    }

    private sealed class FixtureInkRecognizer : INotesInkRecognizer
    {
        public ValueTask<string?> RecognizeAsync(NotesInkRecognitionRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<string?>(request.Kind == NotesInkRecognitionKind.Mathematics ? "x²" : null);
    }
}
