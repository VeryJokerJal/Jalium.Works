using System.Collections.Immutable;
using System.Globalization;
using System.IO.Compression;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Deck = Jalium.Works.Engine.PresentationDocument;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class CrossApplicationClipboardTests
{
    [Fact]
    public async Task ExcelSelectionPastesDisplayedValuesAndColumnProportionsIntoEditablePptx()
    {
        var accent = new WorksheetCellColor(WorksheetColorSource.Theme, Index: 4);
        var palette = WorkbookCellPalette.Default with
        {
            ThemeColors = WorkbookCellPalette.Default.ThemeColors.SetItem(4, "#23675B")
        };
        var rich = new Cell("").WithRichText(new([
            new("Pilot", new(Bold: true)), new(" ready", new(Italic: true, Color: accent))
        ]));
        var heading = new Cell("001", CellValueKind.Text, new CellStyle
        {
            Borders = new(Left: new(WorksheetBorderLine.Medium, accent)),
            PatternFill = new(WorksheetFillPattern.Solid, accent)
        });
        var sheet = new Worksheet(Guid.NewGuid(), "Schedule", ImmutableDictionary<CellAddress, Cell>.Empty
            .Add(new(0, 0), heading).Add(new(0, 1), new("hidden")).Add(new(0, 2), new("=7*3")).Add(new(1, 2), rich))
        {
            ColumnWidths = ImmutableDictionary<int, double>.Empty.Add(0, 12).Add(2, 28),
            ManuallyHiddenColumns = [1],
            Merges = [new(Guid.NewGuid(), new(new(0, 0), new(1, 0)))]
        };
        await using var workbook = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]) { CellPalette = palette });
        var before = workbook.GetSnapshot();
        var selection = new CellRange(new(0, 0), new(1, 2));
        var copied = ExcelSdk.CopyTable(workbook, sheet.Id, selection, revision: before.Revision);
        var transfer = WorksClipboard.DecodeTable(WorksClipboard.EncodeTable(copied));
        Assert.Same(before, workbook.GetSnapshot());
        Assert.Equal(2, transfer.ColumnWidths.Length);
        Assert.Equal(ExcelSdk.GetEffectiveColumnWidth(workbook, sheet.Id, 0) * .75, transfer.ColumnWidths[0]);
        Assert.Equal(ExcelSdk.GetEffectiveColumnWidth(workbook, sheet.Id, 2) * .75, transfer.ColumnWidths[1]);
        Assert.Contains(transfer.Notices, item => item.Code == "SHEET-TABLE-VALUES");
        Assert.Equal("21", transfer.Rows[0].Cells[1].Text);
        Assert.Equal("hidden", ExcelSdk.CopyTable(workbook, sheet.Id, selection, visibleOnly: false).Rows[0].Cells[1].Text);

        var slide = DocumentFactory.CreateSlide();
        await using var destination = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [slide]));
        var preview = PowerPointSdk.PreviewPasteTable(destination, slide.Id, transfer);
        PowerPointSdk.PasteTable(destination, preview, WorksPasteFormatting.KeepSource, acceptChanges: true);
        using var file = new MemoryStream();
        await destination.SaveCopyAsync(file, Format.Pptx);
        file.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(file, new WorksOpenOptions("sheet.pptx"));
        var shape = Assert.Single(PowerPointSdk.GetDocument(reopened).Slides[0].Objects);
        var table = Assert.IsType<SlideTable>(shape.Table);
        Assert.Equal(transfer.ColumnWidths[1] / transfer.ColumnWidths[0], table.ColumnWidths[1] / table.ColumnWidths[0], 5);
        Assert.Equal(new SlideTableRange(0, 0, 1, 0), Assert.Single(table.Merges));
        Assert.Equal("001", table.Rows[0].Cells[0].Text);
        Assert.Equal("#23675B", table.Rows[0].Cells[0].Fill);
        Assert.Equal("#23675B", table.Rows[0].Cells[0].Borders?.Left?.Color);
        Assert.Equal("21", table.Rows[0].Cells[1].Text);
        var runs = Assert.Single(Assert.IsType<SlideRichText>(table.Rows[1].Cells[1].RichText).Paragraphs).Runs;
        Assert.True(runs[0].Style?.Bold);
        Assert.True(runs[1].Style?.Italic);
        Assert.Equal("#23675B", runs[1].Style?.Color);
    }

    [Fact]
    public async Task WordTablePastesFromDocxIntoEditableXlsx()
    {
        var asset = RasterAsset.Read(PngPageWriter.EncodeRgba(1, 1, [23, 92, 66, 255]));
        var picture = new TextPicture(Guid.NewGuid(), asset.Id, 118, 34, new(.25, 0, 0, 0), 90, "样本");
        var text = DocumentFactory.Create(DocumentKind.Text) as TextDocument ?? throw new InvalidOperationException();
        var table = new TextTable(Guid.NewGuid(), text.Paragraphs[0].Id, [75, 92], [
            new(Guid.NewGuid(), [
                new(Guid.NewGuid(), [new(Guid.NewGuid(), [new TextRun("物料 <A>", new(Bold: true, Color: "#156753")),
                    new TextRun("目录")], Alignment: ParagraphAlignment.Center)], 2, "#D8E9DA")
            ], Header: true),
            new(Guid.NewGuid(), [
                MakeCell("0012", TextRun.FromPicture(picture)),
                MakeCell("=1+2")
            ])
        ]);
        await using var word = WordSdk.FromDocument(text with { Tables = [table], Assets = text.Assets.Add(asset.Id, asset) });
        using var docx = new MemoryStream();
        await word.SaveCopyAsync(docx, Format.Docx);
        docx.Position = 0;
        await using var reopenedWord = await WordSdk.OpenAsync(docx, new WorksOpenOptions("source.docx"));
        var loaded = Assert.Single(WordSdk.GetDocument(reopenedWord).Tables);
        var source = WordSdk.CopyTable(reopenedWord, loaded.Id);
        var encoded = WorksClipboard.EncodeTable(source);
        var transfer = WorksClipboard.DecodeTable(encoded);
        Assert.Contains("colspan=\"2\"", WorksClipboard.TableHtml(transfer));
        Assert.Contains("&lt;A&gt;", WorksClipboard.TableHtml(transfer));
        Assert.Contains("0012\t=1+2", WorksClipboard.TableText(transfer));
        Assert.Contains(transfer.Notices, item => item.Code == "TABLE-MIXED-STYLE");

        await using var excel = ExcelSdk.Create();
        var sheetId = ExcelSdk.GetDocument(excel).Sheets[0].Id;
        var preview = ExcelSdk.PreviewPasteTable(excel, sheetId, new(1, 1), transfer);
        Assert.True(preview.RequiresConfirmation);
        Assert.Contains(preview.Notices, item => item.Code == "TABLE-PICTURES");
        Assert.True(ExcelSdk.PasteTable(excel, preview, WorksPasteFormatting.KeepSource, acceptChanges: true).Changed);
        using var xlsx = new MemoryStream();
        await excel.SaveCopyAsync(xlsx, Format.Xlsx);
        xlsx.Position = 0;
        using (var native = SpreadsheetDocument.Open(xlsx, false))
            Assert.Empty(new OpenXmlValidator().Validate(native).Select(error => error.Description));
        xlsx.Position = 0;
        await using var workbook = await ExcelSdk.OpenAsync(xlsx, new WorksOpenOptions("pasted.xlsx"));
        var sheet = Assert.Single(ExcelSdk.GetDocument(workbook).Sheets);
        Assert.Equal(new CellRange(new(1, 1), new(1, 2)), Assert.Single(sheet.Merges).Range);
        Assert.Equal("物料 <A>目录", sheet.Cells[new(1, 1)].Input);
        Assert.Equal("#D8E9DA", sheet.Cells[new(1, 1)].Style!.Fill);
        Assert.True(sheet.Cells[new(1, 1)].Style!.Bold);
        Assert.Equal(CellHorizontalAlignment.Center, sheet.Cells[new(1, 1)].Style!.HorizontalAlignment);
        Assert.Equal("0012", sheet.Cells[new(2, 1)].Input);
        Assert.Equal(CellValueKind.Text, sheet.Cells[new(2, 1)].ValueKind);
        Assert.Equal("=1+2", sheet.Cells[new(2, 2)].Input);
        Assert.False(sheet.Cells[new(2, 2)].IsFormula);
        var drawing = Assert.Single(sheet.Drawings);
        Assert.Equal(new CellAddress(2, 1), drawing.Anchor.From.Cell);
        Assert.Equal(picture.Rotation, drawing.Rotation);
        Assert.Equal(picture.Crop, drawing.Crop);
        Assert.Equal(picture.AlternateText, drawing.AlternateText);
        Assert.True(drawing.Picture!.Bytes.AsSpan().SequenceEqual(asset.Bytes.AsSpan()));
        Assert.True(sheet.RowHeights[2] > WorksheetGridLayout.DefaultRowHeightPoints);
        Assert.True(excel.Undo());
        var blank = Assert.Single(ExcelSdk.GetDocument(excel).Sheets);
        Assert.Empty(blank.Merges);
        Assert.Empty(blank.Drawings);
        Assert.Empty(blank.Cells);
        Assert.Empty(blank.RowHeights);

        static TextTableCell MakeCell(string s, params TextRun[] more) =>
            new(Guid.NewGuid(), [new(Guid.NewGuid(), [new TextRun(s), .. more])]);
    }

    [Fact]
    public async Task DestinationFormattingRequiresACurrentConfirmedRevisionAndValidationCanRejectTheWholePaste()
    {
        var targetStyle = new CellStyle(Color: "#114477", NumberFormat: CellNumberFormat.Percent)
            { HorizontalAlignment = CellHorizontalAlignment.Right };
        var target = new CellAddress(0, 0);
        var side = new CellAddress(0, 1);
        var sheet = Worksheet.Create("目标") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(target, new("旧", CellValueKind.Text, targetStyle))
        };
        var table = new WorksTableClipboard([83.25, 83.25], [
            new([new("新", 1, new CellStyle(Bold: true, Fill: "#CCDDFF"), []), new("内容", 1, null, [])], false)
        ], ImmutableDictionary<Guid, RasterAsset>.Empty, []);
        await using var excel = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var preview = ExcelSdk.PreviewPasteTable(excel, sheet.Id, target, table);
        Assert.Equal(1, preview.OverwrittenCells);
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.PasteTable(excel, preview, WorksPasteFormatting.MatchDestination));
        Assert.Equal(0, excel.GetSnapshot().Revision);
        var rule = new WorksheetValidation(Guid.NewGuid(), new(side, side), WorksheetValidationKind.List) { Choices = ["允许"] };
        Apply(excel, new SetWorksheetValidation(sheet.Id, rule));
        Assert.Equal("REVISION_CONFLICT", Assert.Throws<WorksSdkException>(() =>
            ExcelSdk.PasteTable(excel, preview, WorksPasteFormatting.MatchDestination, acceptChanges: true)).Diagnostic.Code);
        preview = ExcelSdk.PreviewPasteTable(excel, sheet.Id, target, table);
        Assert.Equal("CELL_VALIDATION_FAILED", Assert.Throws<WorksSdkException>(() =>
            ExcelSdk.PasteTable(excel, preview, WorksPasteFormatting.MatchDestination, acceptChanges: true)).Diagnostic.Code);
        Assert.Equal(1, excel.GetSnapshot().Revision);
        Assert.Equal("旧", ExcelSdk.GetDocument(excel).Sheets[0].Cells[target].Input);
        Assert.True(excel.Undo());
        preview = ExcelSdk.PreviewPasteTable(excel, sheet.Id, target, table);
        ExcelSdk.PasteTable(excel, preview, WorksPasteFormatting.MatchDestination, acceptChanges: true);
        var cells = ExcelSdk.GetDocument(excel).Sheets[0].Cells;
        Assert.Equal(targetStyle, cells[target].Style);
        Assert.Equal("新", cells[target].Input);
        Assert.Equal("内容", cells[side].Input);
    }

    [Fact]
    public async Task ExcelChartPasteDetachesFormulasAndKeepsEditableDataThroughPptx()
    {
        var cells = new Dictionary<CellAddress, Cell>
        {
            [new(0, 0)] = new("阶段"), [new(0, 1)] = new("实际"), [new(0, 2)] = new("计划"),
            [new(1, 0)] = new("一季度"), [new(1, 1)] = new("=2+3"), [new(1, 2)] = new("7"),
            [new(2, 0)] = new("隐藏"), [new(2, 1)] = new("11"), [new(2, 2)] = new("16"),
            [new(3, 0)] = new("三季度"), [new(3, 2)] = new("22")
        }.ToImmutableDictionary();
        var worksheet = Worksheet.Create("季度") with { Cells = cells, ManuallyHiddenRows = [2] };
        await using var excel = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [worksheet]));
        var chart = ExcelSdk.CreateChart(excel, worksheet.Id, new(new(0, 0), new(3, 2)), WorksheetChartKind.Column, "Delivery");
        chart = chart with
        {
            Series = chart.Series.SetItem(0, chart.Series[0] with { Formatting = new("#718357") }),
            Formatting = new(CategoryAxis: new("Quarter"), ValueAxis: new("Units", Minimum: 0),
                LegendPosition: WorksheetChartLegendPosition.Right, Description: "Quarterly delivery chart")
        };
        Apply(excel, new SetWorksheetChart(worksheet.Id, chart.Id, chart));
        var source = ExcelSdk.CopyChart(excel, worksheet.Id, chart.Id, culture: CultureInfo.InvariantCulture);
        var transfer = WorksClipboard.DecodeChart(WorksClipboard.EncodeChart(source));
        Assert.Equal(new[] { "一季度", "三季度" }, transfer.Chart.Categories.ToArray());
        Assert.Equal(new double?[] { 5, null }, transfer.Chart.Series[0].Values.ToArray());
        Assert.Equal(new double?[] { 7, 22 }, transfer.Chart.Series[1].Values.ToArray());
        Assert.Contains(transfer.Notices, item => item.Code == "CHART-LINKS");
        Assert.Contains(transfer.Notices, item => item.Code == "CHART-FORMATTING");
        Assert.Contains("三季度\t\t22", WorksClipboard.ChartText(transfer));
        Apply(excel, new SetCells(worksheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(1, 1), new("=2+30"))));

        await using var deck = PowerPointSdk.Create();
        var slide = Assert.Single(PowerPointSdk.GetDocument(deck).Slides);
        var preview = PowerPointSdk.PreviewPasteChart(deck, slide.Id, transfer);
        Assert.Throws<InvalidOperationException>(() => PowerPointSdk.PasteChart(deck, preview, WorksPasteFormatting.KeepSource));
        Assert.True(PowerPointSdk.PasteChart(deck, preview, WorksPasteFormatting.KeepSource, acceptChanges: true).Changed);
        Assert.True(transfer.Chart.HasSameData(PowerPointSdk.GetChart(deck, slide.Id, preview.ObjectId)));
        Assert.Equal("#718357", PowerPointSdk.GetChart(deck, slide.Id, preview.ObjectId).Series[0].Color);
        using var saved = new MemoryStream();
        await deck.SaveCopyAsync(saved, Format.Pptx);
        saved.Position = 0;
        using (var zip = new ZipArchive(saved, ZipArchiveMode.Read, leaveOpen: true))
            Assert.Single(zip.Entries, entry => entry.FullName.StartsWith("ppt/embeddings/", StringComparison.Ordinal) &&
                entry.FullName.EndsWith(".xlsx", StringComparison.Ordinal));
        saved.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(saved, new WorksOpenOptions("pasted.pptx"));
        var shape = Assert.Single(Assert.Single(PowerPointSdk.GetDocument(reopened).Slides).Objects);
        Assert.Equal("Quarterly delivery chart", shape.AlternateText);
        Assert.True(transfer.Chart.HasSameData(shape.Chart));
        Assert.Equal(5, shape.Chart!.Series[0].Values[0]);
        Assert.True(deck.Undo());
        Assert.Empty(Assert.Single(PowerPointSdk.GetDocument(deck).Slides).Objects);
        var match = PowerPointSdk.PreviewPasteChart(deck, slide.Id, transfer);
        PowerPointSdk.PasteChart(deck, match, WorksPasteFormatting.MatchDestination, acceptChanges: true);
        var recolored = PowerPointSdk.GetChart(deck, slide.Id, match.ObjectId);
        Assert.Null(recolored.Series[0].Color);
        Assert.Equal(transfer.Chart.Series[0].Values.ToArray(), recolored.Series[0].Values.ToArray());
        Assert.Equal("REVISION_CONFLICT", Assert.Throws<WorksSdkException>(() =>
            PowerPointSdk.PasteChart(deck, match, WorksPasteFormatting.MatchDestination, acceptChanges: true)).Diagnostic.Code);
    }

    [Fact]
    public async Task WorksheetPasteUsesLinkedChartSnapshotAndPreservesThreeDimensionalSum()
    {
        var value = new CellAddress(1, 1);
        var first = Worksheet.Create("First") with { Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(value, new("5")) };
        var last = Worksheet.Create("Last") with { Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(value, new("8")) };
        var totals = Worksheet.Create("Totals") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(default, new("=SUM(First:Last!B2)"))
        };
        await using var workbook = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [first, last, totals]));
        var chart = new SlideChart(WorksheetChartKind.Column, "Cached", ["One", "Two"], [new("Value", [25, 50])])
        {
            WorkbookLink = new("offline-source.xlsx", [new("=Data!$B$2:$B$3", "=Data!$A$2:$A$3", "=Data!$B$1")])
        };
        var original = workbook.GetSnapshot();
        var before = new WorkbookCalculation(ExcelSdk.GetDocument(workbook));
        Assert.Equal(FormulaValue.Numeric(13), before.Value(totals.Id, default));
        var preview = ExcelSdk.PreviewPasteChart(workbook, first.Id, new(4, 4), new(chart, 400, 250, "", []));
        Assert.Null(preview.Chart.WorkbookLink);
        Assert.Contains(preview.Notices, item => item.Code == "CHART-LINKS");
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.PasteChart(workbook, preview, WorksPasteFormatting.KeepSource));
        Assert.Same(original, workbook.GetSnapshot());
        ExcelSdk.PasteChart(workbook, preview, WorksPasteFormatting.KeepSource, acceptChanges: true);
        var pasted = ExcelSdk.GetDocument(workbook);
        Assert.Equal(preview.DataSheetId, pasted.Sheets[^1].Id);
        Assert.Equal(FormulaValue.Numeric(13), new WorkbookCalculation(pasted).Value(totals.Id, default));
        Assert.Equal(FormulaValue.Numeric(25), ExcelSdk.CalculateChart(workbook, first.Id, preview.ChartId).Series[0].Values.Points[0].Value);
        Assert.Equal("REVISION_CONFLICT", Assert.Throws<WorksSdkException>(() =>
            ExcelSdk.PasteChart(workbook, preview, WorksPasteFormatting.KeepSource, acceptChanges: true)).Diagnostic.Code);
    }

    [Fact]
    public async Task WordGroupMovesThroughPowerPointAndFinishesAsEditableWorksheetShapes()
    {
        await using var word = WordSdk.Create();
        var paragraph = WordSdk.GetDocument(word).Paragraphs[0];
        var label = new TextFigureNode(Guid.NewGuid(), TextFigureKind.Rectangle, new(10, 10, 110, 60), "说明",
            Fill: "#D3E6D7", Stroke: "#437865", Text: "交付计划") { AlternateText = "项目说明" };
        var badge = new TextFigureNode(Guid.NewGuid(), TextFigureKind.Ellipse, new(140, 20, 52, 52), "进度",
            Rotation: 30, Fill: "#725ADD", Stroke: "#5940B4");
        var group = new TextFigureNode(Guid.NewGuid(), TextFigureKind.Group, new(0, 0, 200, 90), "计划组合",
            Rotation: 10)
        {
            ChildSpace = new LogicalBounds(0, 0, 200, 90),
            Children = [label, badge]
        };
        Apply(word, new SetTextFigure(new(paragraph.Id, new(TextPictureHorizontalReference.Column,
            TextPictureVerticalReference.Paragraph, 10, 8), group)));
        var source = WorksClipboard.DecodeShape(WorksClipboard.EncodeShape(WordSdk.CopyShape(word, group.Id)));
        Assert.Equal("交付计划", WorksClipboard.ShapeText(source));

        await using var deck = PowerPointSdk.Create();
        var slideId = PowerPointSdk.GetDocument(deck).Slides[0].Id;
        var paste = PowerPointSdk.PreviewPasteShape(deck, slideId, source);
        Assert.NotEqual(group.Id, paste.Shape.Id);
        Assert.NotEqual(label.Id, paste.Shape.Children[0].Id);
        Assert.True(PowerPointSdk.PasteShape(deck, paste, WorksPasteFormatting.KeepSource).Changed);
        using var presentation = new MemoryStream();
        await deck.SaveCopyAsync(presentation, Format.Pptx);
        presentation.Position = 0;
        await using var reopenedDeck = await PowerPointSdk.OpenAsync(presentation, new WorksOpenOptions("shapes.pptx"));
        var slide = Assert.Single(PowerPointSdk.GetDocument(reopenedDeck).Slides);
        var shape = Assert.Single(slide.Objects);
        Assert.Equal("计划组合", shape.Group!.Name);
        Assert.Equal(10, shape.Rotation);
        Assert.Equal("项目说明", shape.Group.Children[0].AlternateText);
        Assert.Equal("#D3E6D7", shape.Group.Children[0].Fill);
        var copied = PowerPointSdk.CopyShapes(reopenedDeck, slide.Id, [shape.Id]);

        await using var workbook = ExcelSdk.Create();
        var sheet = ExcelSdk.GetDocument(workbook).Sheets[0];
        var target = new CellAddress(6, 4);
        var preview = ExcelSdk.PreviewPasteShape(workbook, sheet.Id, target, copied);
        Assert.Contains(preview.Notices, item => item.Code == "SHAPE-GROUP");
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.PasteShape(workbook, preview, WorksPasteFormatting.KeepSource));
        Assert.True(ExcelSdk.PasteShape(workbook, preview, WorksPasteFormatting.KeepSource, acceptChanges: true).Changed);
        var shapes = ExcelSdk.GetDocument(workbook).Sheets[0].Drawings;
        Assert.Equal(preview.DrawingIds.ToArray(), shapes.Select(item => item.Id));
        Assert.Equal((uint)0xFFD3E6D7, shapes[0].Fill);
        Assert.Equal("交付计划", shapes[0].Text);
        Assert.Equal("项目说明", shapes[0].AlternateText);
        Assert.Equal(WorksheetDrawingKind.Ellipse, shapes[1].Kind);
        Assert.Equal(40, shapes[1].Rotation, 4);
        Assert.True(shapes.All(item => item.Anchor.From.Cell.Row >= target.Row && item.Anchor.From.Cell.Column >= target.Column));
        Assert.True(workbook.Undo());
        Assert.Empty(ExcelSdk.GetDocument(workbook).Sheets[0].Drawings);
        Assert.True(workbook.Redo());
        using var spreadsheet = new MemoryStream();
        await workbook.SaveCopyAsync(spreadsheet, Format.Xlsx);
        spreadsheet.Position = 0;
        await using var reopenedWorkbook = await ExcelSdk.OpenAsync(spreadsheet, new WorksOpenOptions("shapes.xlsx"));
        var reopenedShape = ExcelSdk.GetDocument(reopenedWorkbook).Sheets[0].Drawings.First();
        Assert.Equal(shapes[0].Id, reopenedShape.Id);
        Assert.Equal(shapes[0].Fill, reopenedShape.Fill);
        Assert.Equal("交付计划", reopenedShape.Text);
    }

    [Fact]
    public async Task WorksheetShapePastesIntoWordWithDestinationsColorsAndRevisionChecks()
    {
        await using var workbook = ExcelSdk.Create();
        var sheet = ExcelSdk.GetDocument(workbook).Sheets[0];
        var name = new WorksheetDrawing(Guid.NewGuid(), "路线", WorksheetDrawingKind.TextBox, new(new(new(0, 0))))
        {
            Text = "上线评审", Fill = 0xFFDA6D40U, Stroke = 0xFF643024U, AlternateText = "评审节点"
        };
        Apply(workbook, new SetWorksheetDrawing(sheet.Id, name.Id, name));
        var transfer = ExcelSdk.CopyShape(workbook, sheet.Id, name.Id);
        Assert.Equal("#DA6D40", transfer.Root.Fill);
        await using var word = WordSdk.Create();
        var paragraphId = WordSdk.GetDocument(word).Paragraphs[0].Id;
        var preview = WordSdk.PreviewPasteShape(word, paragraphId, transfer);
        Assert.True(WordSdk.PasteShape(word, preview, WorksPasteFormatting.MatchDestination).Changed);
        var inserted = Assert.Single(WordSdk.GetDocument(word).Figures);
        Assert.Equal(paragraphId, inserted.AnchorParagraphId);
        Assert.Equal("上线评审", inserted.Root.Text);
        Assert.NotEqual(transfer.Root.Fill, inserted.Root.Fill);
        Assert.Equal("REVISION_CONFLICT", Assert.Throws<WorksSdkException>(() =>
            WordSdk.PasteShape(word, preview, WorksPasteFormatting.MatchDestination)).Diagnostic.Code);
        using var saved = new MemoryStream();
        await word.SaveCopyAsync(saved, Format.Docx);
        saved.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(saved, new WorksOpenOptions("shapes.docx"));
        var savedShape = Assert.Single(WordSdk.GetDocument(reopened).Figures).Root;
        Assert.Equal(inserted.Root.Id, savedShape.Id);
        Assert.Equal("评审节点", savedShape.AlternateText);
        Assert.Equal(inserted.Root.Fill, savedShape.Fill);
    }

    [Fact]
    public async Task ShapeClipboardRejectsMalformedPayloadsAndUnrepresentableWorksheetTransforms()
    {
        Assert.Throws<InvalidDataException>(() => WorksClipboard.DecodeShape("{}"u8));
        var leaf = new TextFigureNode(Guid.NewGuid(), TextFigureKind.Rectangle, new(3, 4, 50, 70), Rotation: 35, Fill: "#E4E9F1");
        var group = new TextFigureNode(Guid.NewGuid(), TextFigureKind.Group, new(0, 0, 200, 100))
        {
            ChildSpace = new LogicalBounds(0, 0, 100, 100), Children = [leaf]
        };
        Assert.Throws<InvalidDataException>(() => WorksClipboard.EncodeShape(new(group with { Children = [leaf, leaf] }, [])));
        var packet = WorksClipboard.DecodeShape(WorksClipboard.EncodeShape(new(group, [])));
        await using var workbook = ExcelSdk.Create();
        var sheet = ExcelSdk.GetDocument(workbook).Sheets[0];
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.PreviewPasteShape(workbook, sheet.Id, new(0, 0), packet));
        Assert.Empty(ExcelSdk.GetDocument(workbook).Sheets[0].Drawings);
    }

    [Fact]
    public async Task UnsupportedChartAndInvalidClipboardPayloadReportFailure()
    {
        Assert.Throws<InvalidDataException>(() => WorksClipboard.DecodeTable("{bad}"u8));
        Assert.Throws<InvalidDataException>(() => WorksClipboard.DecodeChart("{}"u8));
        var chart = new WorksheetChart(Guid.NewGuid(), "Points", WorksheetChartKind.Scatter,
            new(new(default)), [new(Guid.NewGuid(), "XY", new(null) { Cache = [FormulaValue.Numeric(2)] },
                new(null) { Cache = [FormulaValue.Numeric(1)] })]);
        var sheet = Worksheet.Create("Scatter") with { Charts = [chart] };
        await using var excel = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        Assert.Throws<NotSupportedException>(() => ExcelSdk.CopyChart(excel, sheet.Id, chart.Id));
        Assert.Equal(0, excel.GetSnapshot().Revision);
    }

    private static EditResult Apply(WorksSession session, DocumentEdit edit) =>
        session.ApplyCommands(new ApplyRequest(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "clipboard-test", [edit]));
}
