using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

internal static class StructuredEditingExample
{
    internal static async Task RunAsync(CancellationToken token)
    {
        foreach (var scenario in CreateScenarios())
        {
            await using var session = WorksSdk.FromDocument(scenario.Source);
            session.ApplyCommands(new(session.DocumentId, 0, Guid.NewGuid(), "sdk-sample", scenario.Edits));
            using var copy = new MemoryStream();
            await session.SaveCopyAsync(copy, scenario.Format, cancellationToken: token);
            copy.Position = 0;
            await using var reopened = await WorksSdk.OpenAsync(copy, new WorksOpenOptions("structure" + DocumentStore.Extension(scenario.Format)), token);
            Verify(reopened.GetSnapshot().Document);
        }
        Console.WriteLine("Reopened DOCX numbering and an XLSX structured table with filtering.");
        Console.WriteLine("Reopened Word section breaks and Excel page settings.");
        await VerifyIncrementalCalculationAsync(token);
        await VerifyConcurrentPdfAsync(token);
    }

    private static async Task VerifyConcurrentPdfAsync(CancellationToken token)
    {
        const int count = 12;
        var exports = await Task.WhenAll(Enumerable.Range(1, count).Select(ExportAsync));
        for (int index = 0; index < exports.Length; index++)
        {
            var hits = await DocumentOutput.FindPdfAsync(ImmutableArray.CreateRange(exports[index]), Label(index + 1), token);
            if (hits is not [{ PageNumber: 1, Count: 1 }])
                throw new InvalidDataException($"Concurrent PDF export did not retain searchable text on document {index + 1}.");
        }
        Console.WriteLine("Exported 12 PDFs concurrently and verified each document's searchable text.");

        static string Label(int number) => $"Concurrent export proof {number:D2}";

        async Task<byte[]> ExportAsync(int number)
        {
            var document = new TextDocument(Guid.NewGuid(), [TextParagraph.Create(Label(number))], new PageSetup());
            await using var session = WorksSdk.FromDocument(document);
            using var output = new MemoryStream();
            await session.ExportAsync(output, Label(number), cancellationToken: token);
            return output.ToArray();
        }
    }

    private static async Task VerifyIncrementalCalculationAsync(CancellationToken token)
    {
        var source = Worksheet.Create("Input");
        var report = Worksheet.Create("Report") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(default, new("=SUM(Input!$A:$A)"))
                .Add(new(1, 0), new("=A1*2"))
                .Add(new(2, 0), new("=12*7"))
        };
        await using var session = WorksSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [source, report]));
        var reportRange = new CellRange(default, new(2, 0));
        var original = await session.CalculateAsync(report.Id, reportRange, cancellationToken: token);
        var inputs = ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(CellAddress.RowCount - 1, 0), new("21"));
        var revision = session.ApplyCommands(new(session.DocumentId, original.Revision, Guid.NewGuid(), "sdk-sample", [new SetCells(source.Id, inputs)]));
        var current = await session.CalculateAsync(report.Id, reportRange, revision.Revision, token);
        var historical = await session.CalculateAsync(report.Id, reportRange, original.Revision, token);
        if (!current.Cells.Select(cell => cell.Value.Number).SequenceEqual([21d, 42d, 84d]) || !historical.Cells.SequenceEqual(original.Cells))
            throw new InvalidDataException("Incremental whole-column calculation disagrees with the original or edited revision.");
        Console.WriteLine("Recalculated a whole-column dependency and read the original revision.");

        var expected = new CellAddress(CellAddress.RowCount - 1, 0);
        var progress = new SearchProgress();
        var found = await ExcelSdk.FindNextAsync(session, source.Id, "21", default, revision.Revision, progress, token);
        var missing = await ExcelSdk.FindNextAsync(session, source.Id, "21", default, original.Revision, cancellationToken: token);
        if (found.Address != expected || found.Revision != revision.Revision || progress.Latest.ScannedCells != 1 || missing.Address is not null)
            throw new InvalidDataException("Worksheet search disagrees with the edited or historical revision.");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            await ExcelSdk.FindNextAsync(session, source.Id, "21", default, cancellationToken: cancelled.Token);
            throw new InvalidDataException("A cancelled worksheet search ran to completion.");
        }
        catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }
        Console.WriteLine("Searched the edited workbook revision with progress and respected cancellation.");
    }

    internal static async Task RunRemoteAsync(WorksDocumentClient client, CancellationToken token)
    {
        foreach (var scenario in CreateScenarios())
        {
            await using var session = WorksSdk.FromDocument(scenario.Source);
            using var source = new MemoryStream();
            await session.SaveCopyAsync(source, DocumentFormat.Works, cancellationToken: token);
            source.Position = 0;
            var document = await client.ImportAsync(source, "structure.jwork", Guid.NewGuid(), token);
            var request = new RemoteApplyRequest(document.CurrentVersion.Revision, Guid.NewGuid(), scenario.Edits);
            var committed = await client.ApplyCommandsAsync(document.Id, request, token);
            var retry = await client.ApplyCommandsAsync(document.Id, request, token);
            if (retry.Revision != committed.Revision || retry.Sha256 != committed.Sha256)
                throw new InvalidDataException("Replaying the structural edits returned a different revision.");
            using var copy = new MemoryStream();
            await client.DownloadAsync(document.Id, copy, committed.Revision, token);
            copy.Position = 0;
            await using var reopened = await WorksSdk.OpenAsync(copy, new WorksOpenOptions(committed.Name, ReadOnly: true), token);
            Verify(reopened.GetSnapshot().Document);
        }
        Console.WriteLine("Committed Word numbering and filtered Excel tables through the revision API.");
        Console.WriteLine("Committed Word section breaks and Excel page settings through the revision API.");
    }

    private static IEnumerable<Scenario> CreateScenarios()
    {
        var text = new TextDocument(Guid.NewGuid(),
            [TextParagraph.Create("Delivery plan"), TextParagraph.Create("Confirm quantities"), TextParagraph.Create("Release")], new PageSetup());
        var style = TextListStyle.Create(TextListFormat.Decimal);
        var list = new TextListInstance(Guid.NewGuid(), style.Id, []);
        var assignments = text.Paragraphs.Select((p, index) => (p.Id, Level: index == 1 ? 1 : 0))
            .ToImmutableDictionary(item => item.Id, item => (TextListAssignment?)new TextListAssignment(list.Id, item.Level));
        var section = new TextSectionBreak(text.Paragraphs[0].Id, TextSectionStart.EvenPage,
            new PageSetup(792, 612), PageNumberStart: 8);
        yield return new(text, DocumentFormat.Docx, [new SetTextList(assignments, style, list), new SetTextSectionBreak(section)]);

        var sheet = Worksheet.Create("Delivery") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(new(1, 0), new("Ready")).Add(new(1, 1), new("10"))
                .Add(new(2, 0), new("Waiting")).Add(new(2, 1), new("15"))
        };
        var book = new WorkbookDocument(Guid.NewGuid(), [sheet]);
        var range = new CellRange(new(0, 0), new(2, 2));
        var table = new WorkbookTable(Guid.NewGuid(), "OrderLines", range,
            [new("Stage"), new("Units"), new("Value", "=[@Units]*2")]);
        var values = ImmutableDictionary<CellAddress, Cell?>.Empty
            .Add(new(3, 0), new("Ready")).Add(new(3, 1), new("8"))
            .Add(new(1, 3), new("=SUBTOTAL(109,OrderLines[Value])"))
            .Add(new(0, 4), new("Filter stage")).Add(new(1, 4), new("=A2"))
            .Add(new(2, 4), new("=A3")).Add(new(3, 4), new("=A4"));
        var expanded = new CellRange(new(0, 0), new(3, 2));
        var filterRange = new CellRange(new(0, 4), new(3, 4));
        var printing = new WorksheetPrintSettings
        {
            Orientation = WorksheetPageOrientation.Landscape, FitToPages = true,
            PrintArea = new CellRange(new(0, 0), new(3, 4)), RepeatRows = new(0, 0), PrintGridLines = true
        };
        yield return new(book, DocumentFormat.Xlsx,
            [new SetWorkbookTable(sheet.Id, table), new SetCells(sheet.Id, values),
             new SetWorkbookTable(sheet.Id, table with { Name = "DeliveryLines", Range = expanded }),
             new SetWorksheetFilter(sheet.Id, new WorksheetFilter(filterRange, [new(0, new WorksheetValueFilter(["Ready"]))])),
             new SetWorksheetPrintSettings(sheet.Id, printing)]);
    }

    private static void Verify(OfficeDocument document)
    {
        if (document is TextDocument text)
        {
            var markers = TextNumbering.Resolve(text);
            if (!text.Paragraphs.Select(p => markers[p.Id].Text).SequenceEqual(["1.", "1.1.", "2."]) ||
                text.GetSectionLayouts() is not [{ }, { Start: TextSectionStart.EvenPage, Page.Width: 792, PageNumberStart: 8 }])
                throw new InvalidDataException("The reopened document changed its outline markers or section page settings.");
            return;
        }
        var book = (WorkbookDocument)document;
        var sheet = book.Sheets[0];
        var calculation = new WorkbookCalculation(book);
        if (sheet.Tables is not [{ Name: "DeliveryLines", LastDataRow: 3 }] || sheet.AutoFilter is null ||
            calculation.Value(sheet.Id, new CellAddress(3, 2)).Number != 16 ||
            calculation.Value(sheet.Id, new CellAddress(1, 3)).Number != 36 ||
            sheet.PrintSettings is not { Orientation: WorksheetPageOrientation.Landscape, FitToPages: true, RepeatRows.First: 0, PrintGridLines: true } ||
            sheet.PrintSettings.PrintArea?.ToString() != "A1:E4")
            throw new InvalidDataException("The reopened workbook changed its table, calculated column, filtered subtotal, or page settings.");
    }

    private sealed record Scenario(OfficeDocument Source, DocumentFormat Format, ImmutableArray<DocumentEdit> Edits);

    private sealed class SearchProgress : IProgress<WorksheetSearchProgress>
    {
        internal WorksheetSearchProgress Latest { get; private set; }
        public void Report(WorksheetSearchProgress value) => Latest = value;
    }
}
