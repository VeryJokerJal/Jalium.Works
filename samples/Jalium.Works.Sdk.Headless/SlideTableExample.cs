using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

internal static class SlideTableExample
{
    private const string Heading = "Delivery milestones";
    private const string Notes = "Review signed dates before presenting.";

    internal static async Task RunAsync(CancellationToken token)
    {
        var (deck, edit) = Create();
        await using var session = PowerPointSdk.FromDocument(deck);
        var result = session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "sdk-sample", [edit]));
        if (result.Revision != 1)
            throw new InvalidDataException("The slide table edit did not commit.");
        using var copy = new MemoryStream();
        await session.SaveCopyAsync(copy, DocumentFormat.Pptx, cancellationToken: token);
        copy.Position = 0;
        await using var opened = await PowerPointSdk.OpenAsync(copy, new WorksOpenOptions("milestones.pptx"), token);
        Verify(opened);
        await VerifyClipboardAsync(opened, token);

        var layout = await opened.LayoutAsync(cancellationToken: token);
        var cells = WorksLayout.GetAccessibilityTree(layout, 1, layout.Pages[0].Bounds).Children.Single(node => node.Role == LayoutRole.Table).Children;
        if (cells.Length != 9 || cells[0].Name != $"A1 {Heading}" ||
            (await DocumentOutput.FindPdfAsync(layout.FixedPagePdf, Heading, token)).IsDefaultOrEmpty)
            throw new InvalidDataException("The table layout did not expose its merged heading.");
        Console.WriteLine("Edited a slide table and reopened its PPTX and searchable PDF layout.");

        var slide = PowerPointSdk.GetDocument(opened).Slides[0];
        var updated = opened.ApplyCommands(new(opened.DocumentId, layout.Revision, Guid.NewGuid(), "sdk-sample",
            [new SetSlides([slide with { Notes = "Check the final copy." }])]));
        using var png = new MemoryStream();
        var image = await opened.RenderPagePngAsync(png, new PngPageOptions(Dpi: 72), cancellationToken: token);
        if (image.Revision != updated.Revision || png.Length == 0 ||
            PowerPointSdk.GetPageRenderStatistics(opened) is not { RecordedPages: 1, ReusedPages: 1 })
            throw new InvalidDataException("The PNG export did not reuse the unchanged slide scene after editing notes.");
        Console.WriteLine("Reused a fixed presentation page across PDF and PNG revisions.");
    }

    internal static async Task RunRemoteAsync(WorksDocumentClient client, CancellationToken token)
    {
        var (deck, edit) = Create();
        await using var session = PowerPointSdk.FromDocument(deck);
        using var source = new MemoryStream();
        await session.SaveCopyAsync(source, DocumentFormat.Pptx, cancellationToken: token);
        source.Position = 0;
        var document = await client.ImportAsync(source, "milestones.pptx", Guid.NewGuid(), token);
        var result = await client.ApplyCommandsAsync(document.Id, new RemoteApplyRequest(document.CurrentVersion.Revision, Guid.NewGuid(), [edit]), token);
        using var copy = new MemoryStream();
        await client.DownloadAsync(document.Id, copy, result.Revision, token);
        copy.Position = 0;
        await using var opened = await PowerPointSdk.OpenAsync(copy, new WorksOpenOptions(result.Name, ReadOnly: true), token);
        Verify(opened);
        Console.WriteLine("Committed a slide table edit through the revision API.");
    }

    private static (PresentationDocument Deck, SetSlideTable Edit) Create()
    {
        var table = SlideTable.Create(3, 3, 480, 180);
        var item = new SlideObject(Guid.NewGuid(), SlideObjectKind.Table, new(90, 125, table.Width, table.Height),
            AlternateText: "Delivery timeline") { Table = table };
        var slide = DocumentFactory.CreateSlide() with { Objects = [item], Notes = Notes };
        var updated = table.WithCell(0, 0, table.Rows[0].Cells[0] with { Text = Heading, Alignment = ParagraphAlignment.Center })
            .WithCell(2, 0, table.Rows[2].Cells[0] with { Text = "0012" })
            .WithCell(2, 1, table.Rows[2].Cells[1] with { Text = "=1+2" })
            .WithCell(2, 2, table.Rows[2].Cells[2].WithRichText(new([
                new([new("Pilot", new(Bold: true)), new(" ready", new(Bold: false, Italic: true))])
            ])))
            .Merge(new(0, 0, 1, 1)).InsertRow(3, 36);
        return (new PresentationDocument(Guid.NewGuid(), [slide]), new SetSlideTable(slide.Id, item.Id, updated));
    }

    private static async Task VerifyClipboardAsync(WorksSession source, CancellationToken token)
    {
        var revision = source.GetSnapshot().Revision;
        var slide = PowerPointSdk.GetDocument(source).Slides[0];
        var copied = PowerPointSdk.CopyTable(source, slide.Id, slide.Objects[0].Id, revision);
        var transfer = WorksClipboard.DecodeTable(WorksClipboard.EncodeTable(copied));

        await using var workbook = ExcelSdk.Create();
        var sheetId = ExcelSdk.GetDocument(workbook).Sheets[0].Id;
        var initial = workbook.GetSnapshot();
        var preview = ExcelSdk.PreviewPasteTable(workbook, sheetId, new(1, 1), transfer, initial.Revision);
        if (preview.Range != new CellRange(new(1, 1), new(4, 3)) || !ReferenceEquals(initial, workbook.GetSnapshot()))
            throw new InvalidDataException("The slide table paste preview changed the workbook or sized the range incorrectly.");
        var pasted = ExcelSdk.PasteTable(workbook, preview, WorksPasteFormatting.KeepSource, acceptChanges: true);
        if (!pasted.Changed || pasted.Revision != initial.Revision + 1)
            throw new InvalidDataException("Pasting the slide table did not commit a single workbook revision.");

        using var copy = new MemoryStream();
        await workbook.SaveCopyAsync(copy, DocumentFormat.Xlsx, cancellationToken: token);
        copy.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(copy, new WorksOpenOptions("milestones.xlsx"), token);
        var sheet = ExcelSdk.GetDocument(reopened).Sheets[0];
        if (sheet.Merges.Length != 1 || sheet.Merges[0].Range != new CellRange(new(1, 1), new(2, 2)) ||
            sheet.Cells.GetValueOrDefault(new(1, 1)) is not { Input: Heading } ||
            sheet.Cells.GetValueOrDefault(new(3, 1)) is not { Input: "0012", ValueKind: CellValueKind.Text } ||
            sheet.Cells.GetValueOrDefault(new(3, 2)) is not { Input: "=1+2", ValueKind: CellValueKind.Text, IsFormula: false })
            throw new InvalidDataException("The workbook lost the slide table's merged heading or literal cell values.");
        if (sheet.Cells.GetValueOrDefault(new(3, 3)) is not { Input: "Pilot ready", RichText.Runs.Length: 2 } mixed ||
            mixed.RichText.Runs[1].Style?.Italic != true)
            throw new InvalidDataException("The workbook lost the slide table's mixed character formatting.");
        Console.WriteLine("WORKS_PRESENTATION_TABLE_CLIPBOARD_OK");
        await VerifySlidePasteAsync(transfer, token);

        var selected = ExcelSdk.CopyTable(reopened, sheet.Id, preview.Range);
        var grid = WorksClipboard.DecodeTable(WorksClipboard.EncodeTable(selected));
        var target = DocumentFactory.CreateSlide();
        await using var slides = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [target]));
        var review = PowerPointSdk.PreviewPasteTable(slides, target.Id, grid);
        PowerPointSdk.PasteTable(slides, review, WorksPasteFormatting.KeepSource, acceptChanges: true);
        var table = PowerPointSdk.GetDocument(slides).Slides[0].Objects.Single().Table;
        if (table is not { RowCount: 4, ColumnCount: 3 } ||
            !table.Merges.SequenceEqual([new SlideTableRange(0, 0, 1, 1)]) ||
            table.Rows[2].Cells[0].Text != "0012" || table.Rows[2].Cells[1].Text != "=1+2" ||
            table.Rows[2].Cells[2].RichText?.Paragraphs[0].Runs[1].Style?.Italic != true)
            throw new InvalidDataException("Copying the spreadsheet back into a presentation lost the editable cells.");
        Console.WriteLine("WORKS_SHEET_TO_SLIDE_TABLE_OK");
    }

    private static async Task VerifySlidePasteAsync(WorksTableClipboard transfer, CancellationToken token)
    {
        if (transfer.Presentation is not { Width: 480, Height: 216, AlternateText: "Delivery timeline" })
            throw new InvalidDataException("The clipboard lost the original slide table frame.");
        var slide = DocumentFactory.CreateSlide();
        await using var destination = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [slide]));
        var initial = destination.GetSnapshot();
        var preview = PowerPointSdk.PreviewPasteTable(destination, slide.Id, transfer, initial.Revision);
        if (!ReferenceEquals(initial, destination.GetSnapshot()) || !preview.RequiresConfirmation)
            throw new InvalidDataException("The table review did not stay bound to the unchanged destination.");
        var result = PowerPointSdk.PasteTable(destination, preview, WorksPasteFormatting.KeepSource, acceptChanges: true);
        if (!result.Changed || result.Revision != initial.Revision + 1)
            throw new InvalidDataException("Pasting a native table into the slide did not commit one revision.");

        using var file = new MemoryStream();
        await destination.SaveCopyAsync(file, DocumentFormat.Pptx, cancellationToken: token);
        file.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(file, new WorksOpenOptions("pasted-milestones.pptx"), token);
        var shape = PowerPointSdk.GetDocument(reopened).Slides[0].Objects.Single();
        var pasted = shape.Table;
        if (pasted is not { RowCount: 4, ColumnCount: 3 } ||
            shape.Bounds.Width != 480 || shape.Bounds.Height != 216 || shape.AlternateText != "Delivery timeline" ||
            !pasted.Rows.Select(row => row.Height).SequenceEqual([60d, 60d, 60d, 36d]) ||
            pasted.Rows[0].Cells[0].Borders?.Left?.Width != .75 ||
            !pasted.Merges.SequenceEqual([new SlideTableRange(0, 0, 1, 1)]) ||
            pasted.Rows[0].Cells[0] is not { Text: Heading, Alignment: ParagraphAlignment.Center } ||
            pasted.Rows[2].Cells[0].Text != "0012" || pasted.Rows[2].Cells[1].Text != "=1+2" ||
            pasted.Rows[2].Cells[2] is not { Text: "Pilot ready", RichText: { } rich } ||
            rich.Paragraphs[0].Runs.Length != 2 || rich.Paragraphs[0].Runs[1].Style?.Italic != true)
            throw new InvalidDataException("The saved presentation lost table geometry, borders, content, merges or run formatting.");
        Console.WriteLine("WORKS_SLIDE_NATIVE_TABLE_PASTE_OK");
    }

    private static void Verify(WorksSession session)
    {
        var slide = PowerPointSdk.GetDocument(session).Slides[0];
        var item = slide.Objects[0];
        if (slide.Notes != Notes || item.Bounds.Height != 216 || item.Table is not { RowCount: 4, ColumnCount: 3 } table ||
            !table.Merges.SequenceEqual([new SlideTableRange(0, 0, 1, 1)]) ||
            table.Rows[0].Cells[0] is not { Text: Heading, Alignment: ParagraphAlignment.Center })
            throw new InvalidDataException("The saved slide table changed its content, merge or geometry.");
    }
}
