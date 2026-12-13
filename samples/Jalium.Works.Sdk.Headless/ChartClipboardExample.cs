using System.Collections.Immutable;
using System.Globalization;
using System.IO.Compression;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

internal static class ChartClipboardExample
{
    private const string SourceColor = "#7355C6";
    private const string Description = "季度交付统计图表";

    internal static async Task VerifyAsync(CancellationToken token)
    {
        var sheet = Worksheet.Create("交付") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(new(0, 0), new("批次")).Add(new(0, 1), new("完成"))
                .Add(new(1, 0), new("准备")).Add(new(1, 1), new("=12+7"))
                .Add(new(2, 0), new("内部")).Add(new(2, 1), new("52", CellValueKind.Number))
                .Add(new(3, 0), new("交付")).Add(new(3, 1), new("35", CellValueKind.Number)),
            ManuallyHiddenRows = [2]
        };
        await using var excel = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var sourceChart = ExcelSdk.CreateChart(excel, sheet.Id, new(new(0, 0), new(3, 1)), WorksheetChartKind.Column, "年度交付");
        sourceChart = sourceChart with
        {
            Series = [sourceChart.Series[0] with { Formatting = new(SourceColor) }],
            Formatting = new(Description: Description)
        };
        excel.ApplyCommands(new(excel.DocumentId, 0, Guid.NewGuid(), "chart-clipboard-example", [new SetWorksheetChart(sheet.Id, sourceChart.Id, sourceChart)]));
        var copied = ExcelSdk.CopyChart(excel, sheet.Id, sourceChart.Id, culture: CultureInfo.InvariantCulture);
        var transfer = WorksClipboard.DecodeChart(WorksClipboard.EncodeChart(copied));
        if (!transfer.Chart.Categories.SequenceEqual(new[] { "准备", "交付" }) ||
            !transfer.Chart.Series[0].Values.SequenceEqual(new double?[] { 19, 35 }))
            throw new InvalidDataException("The chart clipboard lost calculated values or included the hidden row.");

        var first = TextParagraph.Create("交付纪要", ParagraphRole.Title);
        var anchor = TextParagraph.Create("以下栏目列出已完成的交付批次。");
        var destination = new TextDocument(Guid.NewGuid(), [first, anchor], new())
        {
            SectionBreaks = [new TextSectionBreak(first.Id) { Columns = new(Count: 2, Gap: 24) }]
        };
        await using var word = WordSdk.FromDocument(destination);
        var before = word.GetSnapshot();
        var preview = WordSdk.PreviewPasteChart(word, anchor.Id, transfer);
        var section = destination.GetSectionLayouts()[1];
        if (!ReferenceEquals(before, word.GetSnapshot()) || preview.AnchorParagraphId != anchor.Id ||
            preview.Bounds.Width > section.Columns.GetColumns(section.ResolvePage()).Min(column => column.Width) ||
            !preview.Notices.Any(item => item.Code == "CHART-LINKS"))
            throw new InvalidDataException("The Word preview lost the conversion notice, changed the document or extended beyond its column.");
        try
        {
            WordSdk.PasteChart(word, preview, WorksPasteFormatting.KeepSource);
            throw new InvalidDataException("An unconfirmed chart paste changed the document.");
        }
        catch (InvalidOperationException) { }

        if (!WordSdk.PasteChart(word, preview, WorksPasteFormatting.KeepSource, acceptChanges: true).Changed ||
            word.GetSnapshot().Revision != before.Revision + 1)
            throw new InvalidDataException("Word did not commit a single chart paste revision.");
        try
        {
            WordSdk.PasteChart(word, preview, WorksPasteFormatting.MatchDestination, acceptChanges: true);
            throw new InvalidDataException("Word accepted a chart paste preview from an earlier revision.");
        }
        catch (WorksSdkException error) when (error.Diagnostic.Code == "REVISION_CONFLICT") { }

        using var nativeWord = new MemoryStream();
        await word.SaveCopyAsync(nativeWord, Format.Docx, cancellationToken: token);
        VerifyEmbeddedWorkbook(nativeWord, "word/embeddings/");
        await using var report = await WordSdk.OpenAsync(nativeWord, new("交付纪要.docx"), token);
        var figure = WordSdk.GetFigures(report).Single();
        var placement = (await WordSdk.LayoutFiguresAsync(report, cancellationToken: token)).Placements.Single();
        if (figure.Root.Id != preview.FigureId || figure.Root.AlternateText != Description || figure.AnchorParagraphId != anchor.Id ||
            placement.Page != 2 || !transfer.Chart.HasSameData(figure.Root.Chart))
            throw new InvalidDataException("The DOCX lost the chart data, description or its placement in the second section.");
        if (!word.Undo() || !WordSdk.GetFigures(word).IsEmpty || !word.Redo() ||
            !transfer.Chart.HasSameData(WordSdk.GetChart(word, preview.FigureId)))
            throw new InvalidDataException("The Word chart paste did not undo and redo as one operation.");

        var linked = transfer.Chart with
        {
            WorkbookLink = new("交付.xlsx", [new("=交付!$B$2:$B$3", "=交付!$A$2:$A$3", "=交付!$B$1")])
        };
        WordSdk.SetChart(report, figure.Root.Id, linked);
        var fromWord = WordSdk.CopyChart(report, figure.Root.Id);
        if (!fromWord.Chart.HasSameData(transfer.Chart) || fromWord.Chart.WorkbookLink is not null ||
            fromWord.AlternateText != Description || !fromWord.Notices.Any(item => item.Code == "CHART-LINKS") ||
            WordSdk.GetChart(report, figure.Root.Id).WorkbookLink is null)
            throw new InvalidDataException("Copying a linked Word chart failed to preserve its data as a portable snapshot.");

        await using var deck = PowerPointSdk.Create();
        var slide = PowerPointSdk.GetDocument(deck).Slides.Single();
        var slidePreview = PowerPointSdk.PreviewPasteChart(deck, slide.Id, fromWord);
        PowerPointSdk.PasteChart(deck, slidePreview, WorksPasteFormatting.MatchDestination, acceptChanges: true);
        using var nativeDeck = new MemoryStream();
        await deck.SaveCopyAsync(nativeDeck, Format.Pptx, cancellationToken: token);
        VerifyEmbeddedWorkbook(nativeDeck, "ppt/embeddings/");
        await using var briefing = await PowerPointSdk.OpenAsync(nativeDeck, new("交付简报.pptx"), token);
        var fromSlide = PowerPointSdk.CopyChart(briefing, slide.Id, slidePreview.ObjectId);
        if (fromSlide.Chart.Series[0].Color is not null || fromSlide.AlternateText != Description ||
            !fromSlide.Chart.Series[0].Values.SequenceEqual(new double?[] { 19, 35 }))
            throw new InvalidDataException("The presentation lost the clipboard description or values when matching the destination theme.");

        var returned = WordSdk.PreviewPasteChart(report, anchor.Id, fromSlide);
        WordSdk.PasteChart(report, returned, WorksPasteFormatting.KeepSource, acceptChanges: true);
        if (returned.FigureId == figure.Root.Id || !fromSlide.Chart.HasSameData(WordSdk.GetChart(report, returned.FigureId)))
            throw new InvalidDataException("The returned chart did not become an independent, editable Word figure.");
        await VerifyWorksheetPasteAsync(fromSlide, token);
        Console.WriteLine("WORKS_CHART_CLIPBOARD_SDK_OK");
    }

    private static async Task VerifyWorksheetPasteAsync(WorksChartClipboard source, CancellationToken token)
    {
        var target = Worksheet.Create("报表") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(new(1, 3), new("原内容"))
        };
        await using var workbook = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [target, Worksheet.Create("附录")]));
        var before = workbook.GetSnapshot();
        var preview = ExcelSdk.PreviewPasteChart(workbook, target.Id, new(1, 3), source);
        if (!ReferenceEquals(before, workbook.GetSnapshot()) || preview.Destination != new CellAddress(1, 3))
            throw new InvalidDataException("The Excel chart preview changed the workbook or lost the selected cell.");
        ExcelSdk.PasteChart(workbook, preview, WorksPasteFormatting.MatchDestination);
        var pasted = ExcelSdk.GetDocument(workbook);
        if (workbook.GetSnapshot().Revision != before.Revision + 1 || pasted.Sheets.Length != 3 ||
            pasted.Sheets[2].Id != preview.DataSheetId || pasted.Sheets[0].Cells[new(1, 3)].Input != "原内容" ||
            ExcelSdk.CalculateChart(workbook, target.Id, preview.ChartId).Series[0].Values.Points[0].Value != FormulaValue.Numeric(19))
            throw new InvalidDataException("The chart and its named data sheet were not pasted together at the selected cell.");
        if (!workbook.Undo() || ExcelSdk.GetDocument(workbook).Sheets.Length != 2 ||
            !ExcelSdk.GetDocument(workbook).Sheets[0].Charts.IsEmpty || !workbook.Redo())
            throw new InvalidDataException("Excel did not undo and redo the chart and data sheet together.");

        var change = ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(1, 1), new("43", CellValueKind.Number));
        workbook.ApplyCommands(new(workbook.DocumentId, workbook.GetSnapshot().Revision, Guid.NewGuid(),
            "chart-clipboard-example", [new SetCells(preview.DataSheetId, change)]));
        foreach (var (format, filename) in new[] { (Format.Xlsx, "交付图表.xlsx"), (Format.Works, "交付图表.jwork") })
        {
            using var saved = new MemoryStream();
            await workbook.SaveCopyAsync(saved, format, cancellationToken: token);
            saved.Position = 0;
            await using var reloaded = await ExcelSdk.OpenAsync(saved, new(filename), token);
            var calculated = ExcelSdk.CalculateChart(reloaded, target.Id, preview.ChartId);
            if (calculated.Chart.Formatting?.Description != Description ||
                calculated.Series[0].Values.Points[0].Value != FormulaValue.Numeric(43) ||
                calculated.Series[0].Categories?.Points[0].Value != FormulaValue.String("准备"))
                throw new InvalidDataException("The saved worksheet chart lost its description or editable cell references.");
        }
    }

    private static void VerifyEmbeddedWorkbook(MemoryStream stream, string directory)
    {
        stream.Position = 0;
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true))
            if (zip.Entries.Count(entry => entry.FullName.StartsWith(directory, StringComparison.Ordinal) &&
                    entry.FullName.EndsWith(".xlsx", StringComparison.Ordinal)) != 1)
                throw new InvalidDataException("The native chart did not contain one editable embedded workbook.");
        stream.Position = 0;
    }
}
