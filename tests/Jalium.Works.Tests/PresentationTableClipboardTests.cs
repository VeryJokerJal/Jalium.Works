using System.Collections.Immutable;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;
using Spreadsheet = DocumentFormat.OpenXml.Packaging.SpreadsheetDocument;

namespace Jalium.Works.Tests;

public sealed class PresentationTableClipboardTests
{
    [Fact]
    public async Task SlideTablePastesAsEditableXlsxCellsWithLiteralTextStylesAndMerges()
    {
        var (document, slide, shape) = Example();
        await using var deck = PowerPointSdk.FromDocument(document);
        var beforeCopy = deck.GetSnapshot();
        var source = PowerPointSdk.CopyTable(deck, slide.Id, shape.Id);
        Assert.Same(beforeCopy, deck.GetSnapshot());
        var transfer = WorksClipboard.DecodeTable(WorksClipboard.EncodeTable(source));

        Assert.True(shape.Table!.ColumnWidths.SequenceEqual(transfer.ColumnWidths));
        Assert.Equal(new CellRange(new(0, 0), new(1, 1)), Assert.Single(transfer.VerticalMerges));
        Assert.Equal(2, transfer.Rows[0].Cells[0].ColumnSpan);
        var continuation = transfer.Rows[1].Cells[0];
        Assert.Equal(2, continuation.ColumnSpan);
        Assert.Equal("", continuation.Text);
        Assert.Null(continuation.Style);
        Assert.Null(continuation.RichText);
        Assert.Empty(continuation.Pictures);
        Assert.Equal(2, transfer.Rows[2].Cells[1].ColumnSpan);
        var mixed = transfer.Rows[0].Cells[1];
        CheckMixedRuns(mixed.RichText, mixed.Style);
        Assert.Contains(transfer.Notices, notice => notice.Code == "PRESENTATION-TABLE-LAYOUT");
        var html = WorksClipboard.TableHtml(transfer);
        Assert.Contains("rowspan=\"2\"", html);
        Assert.Contains("colspan=\"2\"", html);
        Assert.Contains("001", WorksClipboard.TableText(transfer));
        Assert.Contains("=2+3", WorksClipboard.TableText(transfer));

        await using var excel = ExcelSdk.Create();
        var original = excel.GetSnapshot();
        var sheetId = Assert.Single(ExcelSdk.GetDocument(excel).Sheets).Id;
        var preview = ExcelSdk.PreviewPasteTable(excel, sheetId, new(1, 1), transfer);
        Assert.Equal(new CellRange(new(1, 1), new(3, 3)), preview.Range);
        Assert.True(preview.RequiresConfirmation);
        Assert.Contains(preview.Notices, notice => notice.Code == "PRESENTATION-TABLE-LAYOUT");
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.PasteTable(excel, preview, WorksPasteFormatting.KeepSource));
        Assert.Same(original, excel.GetSnapshot());
        var applied = ExcelSdk.PasteTable(excel, preview, WorksPasteFormatting.KeepSource, acceptChanges: true);
        Assert.True(applied.Changed);
        Assert.Equal(original.Revision + 1, applied.Revision);
        CheckPastedSheet(Assert.Single(ExcelSdk.GetDocument(excel).Sheets));

        using var xlsx = new MemoryStream();
        await excel.SaveCopyAsync(xlsx, EngineFormat.Xlsx);
        xlsx.Position = 0;
        using (var native = Spreadsheet.Open(xlsx, false))
            Assert.Empty(new OpenXmlValidator().Validate(native).Select(error => error.Description));
        xlsx.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(xlsx, new WorksOpenOptions("slide-table.xlsx"));
        CheckPastedSheet(Assert.Single(ExcelSdk.GetDocument(reopened).Sheets));

        Assert.True(excel.Undo());
        var blank = Assert.Single(ExcelSdk.GetDocument(excel).Sheets);
        Assert.Empty(blank.Merges);
        Assert.Empty(blank.Cells);
        Assert.False(excel.Undo());
    }

    [Fact]
    public async Task CopyPinsTheSourceRevisionAndPasteCanKeepTargetStylesAtTheReviewedRevision()
    {
        var (document, slide, shape) = Example();
        await using var deck = PowerPointSdk.FromDocument(document);
        long revision = deck.GetSnapshot().Revision;
        var copied = PowerPointSdk.CopyTable(deck, slide.Id, shape.Id);
        var changed = shape.Table!.WithCell(1, 2, new("999"));
        deck.ApplyCommands(new(deck.DocumentId, revision, Guid.NewGuid(), "table edit",
            [new SetSlideTable(slide.Id, shape.Id, changed)]));
        Assert.Equal("999", PowerPointSdk.CopyTable(deck, slide.Id, shape.Id).Rows[1].Cells[1].Text);
        Assert.Equal("001", PowerPointSdk.CopyTable(deck, slide.Id, shape.Id, revision).Rows[1].Cells[1].Text);
        Assert.Equal("001", copied.Rows[1].Cells[1].Text);

        var address = new CellAddress(0, 0);
        var style = new CellStyle(Color: "#346390", Fill: "#FEF3D9") { HorizontalAlignment = CellHorizontalAlignment.Right };
        var sheet = Worksheet.Create("Target") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(address, new("Original", CellValueKind.Text, style))
        };
        await using var excel = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var stale = ExcelSdk.PreviewPasteTable(excel, sheet.Id, address, copied);
        Assert.Equal(1, stale.OverwrittenCells);

        var updatedCells = ImmutableDictionary<CellAddress, Cell?>.Empty.Add(address, new("Newer", CellValueKind.Text, style));
        excel.ApplyCommands(new(excel.DocumentId, stale.Revision, Guid.NewGuid(), "intervening edit",
            [new SetCells(sheet.Id, updatedCells)]));
        var newer = excel.GetSnapshot();
        var conflict = Assert.Throws<WorksSdkException>(() =>
            ExcelSdk.PasteTable(excel, stale, WorksPasteFormatting.MatchDestination, acceptChanges: true));
        Assert.Equal("REVISION_CONFLICT", conflict.Diagnostic.Code);
        Assert.Same(newer, excel.GetSnapshot());
        Assert.Equal("Newer", Assert.Single(ExcelSdk.GetDocument(excel).Sheets).Cells[address].Input);

        var current = ExcelSdk.PreviewPasteTable(excel, sheet.Id, address, copied);
        Assert.True(ExcelSdk.PasteTable(excel, current, WorksPasteFormatting.MatchDestination, acceptChanges: true).Changed);
        var pasted = Assert.Single(ExcelSdk.GetDocument(excel).Sheets);
        Assert.Equal("Region", pasted.Cells[address].Input);
        Assert.Equal(style, pasted.Cells[address].Style);
        var plain = pasted.Cells[new(0, 2)];
        Assert.Equal("Mixed", plain.Input);
        Assert.Null(plain.RichText);
        Assert.Equal("001", pasted.Cells[new(1, 2)].Input);
        Assert.Equal(2, pasted.Merges.Length);
        Assert.True(excel.Undo());
        var undone = Assert.Single(ExcelSdk.GetDocument(excel).Sheets);
        Assert.Equal("Newer", undone.Cells[address].Input);
        Assert.Empty(undone.Merges);
        Assert.Single(undone.Cells);
    }

    [Fact]
    public async Task NativeSlidePastePreservesBothMergeAxesAndUsesTheReviewedFormatting()
    {
        var (document, sourceSlide, sourceShape) = Example();
        await using var source = PowerPointSdk.FromDocument(document);
        var copied = PowerPointSdk.CopyTable(source, sourceSlide.Id, sourceShape.Id);
        var transfer = WorksClipboard.DecodeTable(WorksClipboard.EncodeTable(copied));
        var slide = DocumentFactory.CreateSlide();
        await using var destination = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [slide]));
        var initial = destination.GetSnapshot();
        var preview = PowerPointSdk.PreviewPasteTable(destination, slide.Id, transfer, initial.Revision);
        Assert.Same(initial, destination.GetSnapshot());
        Assert.DoesNotContain(preview.Notices, notice => notice.Code == "PRESENTATION-TABLE-LAYOUT");
        Assert.Throws<InvalidOperationException>(() => PowerPointSdk.PasteTable(destination, preview, WorksPasteFormatting.KeepSource));
        Assert.Same(initial, destination.GetSnapshot());

        var result = PowerPointSdk.PasteTable(destination, preview, WorksPasteFormatting.KeepSource, acceptChanges: true);
        Assert.Equal(initial.Revision + 1, result.Revision);
        var item = Assert.Single(PowerPointSdk.GetDocument(destination).Slides[0].Objects);
        Assert.Equal(preview.ObjectId, item.Id);
        var table = Assert.IsType<SlideTable>(item.Table);
        Assert.Equal(sourceShape.Table!.Merges.ToArray(), table.Merges.ToArray());
        Assert.Equal(sourceShape.Table.Height, table.Height);
        Assert.Equal(sourceShape.Table.Rows[2].Cells[1].Margins, table.Rows[2].Cells[1].Margins);
        Assert.Equal("001", table.Rows[1].Cells[2].Text);
        Assert.Equal("=2+3", table.Rows[2].Cells[0].Text);
        Assert.Equal("#D8E9DA", table.Rows[0].Cells[0].Fill);
        Assert.Equal(ParagraphAlignment.Center, table.Rows[0].Cells[0].Alignment);
        Assert.Equal(SlideCellDirection.VerticalReversed, table.Rows[2].Cells[1].Direction);
        var text = Assert.IsType<SlideRichText>(table.Rows[0].Cells[2].RichText);
        Assert.Collection(Assert.Single(text.Paragraphs).Runs,
            first => Assert.True(first.Style?.Bold == true),
            second =>
            {
                Assert.True(second.Style?.Italic == true);
                Assert.Equal("#2266AA", second.Style?.Color);
            });

        Assert.True(destination.Undo());
        Assert.Empty(PowerPointSdk.GetDocument(destination).Slides[0].Objects);
        var stale = Assert.Throws<WorksSdkException>(() =>
            PowerPointSdk.PasteTable(destination, preview, WorksPasteFormatting.MatchDestination, acceptChanges: true));
        Assert.Equal("REVISION_CONFLICT", stale.Diagnostic.Code);
        var fresh = PowerPointSdk.PreviewPasteTable(destination, slide.Id, transfer);
        Assert.True(PowerPointSdk.PasteTable(destination, fresh, WorksPasteFormatting.MatchDestination, acceptChanges: true).Changed);
        var matched = Assert.IsType<SlideTable>(Assert.Single(PowerPointSdk.GetDocument(destination).Slides[0].Objects).Table);
        Assert.Equal(table.Merges.ToArray(), matched.Merges.ToArray());
        Assert.Equal("Mixed", matched.Rows[0].Cells[2].Text);
        Assert.Null(matched.Rows[0].Cells[2].RichText);
        Assert.NotEqual(table.Rows[0].Cells[0].Fill, matched.Rows[0].Cells[0].Fill);
    }

    [Fact]
    public async Task PresentationTableRetainsExactEdgesParagraphsAndEmbeddedMarkersAfterPptxSave()
    {
        var image = RasterAsset.Read(PngPageWriter.EncodeRgba(1, 1, [35, 93, 70, 255]));
        var contents = new SlideRichText([
            new([new("排期", new(Underline: true, LatinFont: "Arial", EastAsianFont: "SimSun"))],
                LeftIndent: 20, FirstLineIndent: -16, Bullet: SlideBulletKind.Picture)
            {
                PictureBullet = SlidePictureBullet.FromAsset(image)
            },
            new([new("Review", new(Italic: true))], ParagraphAlignment.Right, SpaceBefore: 5, LineSpacingRatio: 1.25)
        ]);
        var cell = new SlideTableCell(Borders: SlideTableBorders.Uniform("#115599", 1.37),
            Margins: new(5, 6, 7, 8)).WithRichText(contents);
        var table = SlideTable.Create(2, 2, 320, 140).WithCell(0, 0, cell).WithRowHeight(0, 91);
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Table, new(19, 29, table.Width, table.Height),
            AlternateText: "审核安排", Rotation: 15) { Table = table };
        var slide = DocumentFactory.CreateSlide() with { Objects = [shape] };
        await using var source = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [slide])
        {
            Assets = ImmutableDictionary<Guid, RasterAsset>.Empty.Add(image.Id, image)
        });
        var transfer = WorksClipboard.DecodeTable(WorksClipboard.EncodeTable(PowerPointSdk.CopyTable(source, slide.Id, shape.Id)));
        Assert.Throws<InvalidDataException>(() => WorksClipboard.EncodeTable(transfer with { Assets = transfer.Assets.Clear() }));
        var target = DocumentFactory.CreateSlide();
        await using var destination = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [target]));
        var preview = PowerPointSdk.PreviewPasteTable(destination, target.Id, transfer);
        Assert.DoesNotContain(preview.Notices, notice => notice.Code == "PRESENTATION-TABLE-BORDER");
        PowerPointSdk.PasteTable(destination, preview, WorksPasteFormatting.KeepSource, acceptChanges: true, position: (400, 260));
        using var copy = new MemoryStream();
        await destination.SaveCopyAsync(copy, EngineFormat.Pptx);
        copy.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(copy, new WorksOpenOptions("copied-table.pptx"));
        var deck = PowerPointSdk.GetDocument(reopened);
        var pasted = Assert.Single(deck.Slides[0].Objects);
        Assert.Equal("审核安排", pasted.AlternateText);
        Assert.Equal(15, pasted.Rotation);
        Assert.Equal(400, pasted.Bounds.X + pasted.Bounds.Width / 2, 4);
        Assert.Equal(260, pasted.Bounds.Y + pasted.Bounds.Height / 2, 4);
        var firstRow = Assert.IsType<SlideTable>(pasted.Table).Rows[0];
        Assert.Equal(91, firstRow.Height);
        Assert.Equal(cell.Margins, firstRow.Cells[0].Margins);
        Assert.Equal(cell.Borders, firstRow.Cells[0].Borders);
        var paragraphs = Assert.IsType<SlideRichText>(firstRow.Cells[0].RichText).Paragraphs;
        Assert.Equal(2, paragraphs.Length);
        Assert.Equal(image.Id, paragraphs[0].PictureBullet?.AssetId);
        Assert.Contains(image.Id, deck.Assets.Keys);
        Assert.Equal("SimSun", paragraphs[0].Runs[0].Style?.EastAsianFont);
        Assert.True(paragraphs[0].Runs[0].Style?.Underline);
        Assert.Equal(ParagraphAlignment.Right, paragraphs[1].Alignment);
        Assert.Equal(5, paragraphs[1].SpaceBefore);
        Assert.Equal(1.25, paragraphs[1].LineSpacingRatio);
        Assert.True(destination.Undo());
        Assert.Empty(PowerPointSdk.GetDocument(destination).Assets);
    }

    [Fact]
    public async Task OversizedRotatedTableFitsTheTargetAndScalesItsContentOnce()
    {
        var (document, slide, shape) = Example();
        var table = Assert.IsType<SlideTable>(shape.Table);
        var bordered = table.Rows[1].Cells[2] with { Borders = SlideTableBorders.Uniform("#23675B", .75) };
        var rotated = shape with { Rotation = 90, Table = table.WithCell(1, 2, bordered) };
        await using var source = PowerPointSdk.FromDocument(document with { Slides = [slide with { Objects = [rotated] }] });
        var transfer = PowerPointSdk.CopyTable(source, slide.Id, shape.Id);
        var target = DocumentFactory.CreateSlide();
        await using var destination = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [target], 180, 135));
        var preview = PowerPointSdk.PreviewPasteTable(destination, target.Id, transfer);
        Assert.Contains(preview.Notices, notice => notice.Code == "SLIDE-TABLE-FIT");
        PowerPointSdk.PasteTable(destination, preview, WorksPasteFormatting.KeepSource, acceptChanges: true, position: (500, -10));
        var placed = Assert.Single(PowerPointSdk.GetDocument(destination).Slides[0].Objects);
        Assert.Equal(90, placed.Rotation);
        Assert.Equal(147, placed.Bounds.X + placed.Bounds.Width / 2, 6);
        Assert.Equal(67.5, placed.Bounds.Y + placed.Bounds.Height / 2, 6);
        var pasted = Assert.IsType<SlideTable>(placed.Table);
        Assert.Equal(135, pasted.Width, 6);
        Assert.Equal(66, pasted.Height, 6);
        var cell = pasted.Rows[2].Cells[1];
        Assert.Equal(table.Rows[2].Cells[1].PointSize / 2, cell.PointSize, 6);
        Assert.Equal(2.5, cell.Margins!.Left, 6);
        var edge = Assert.IsType<SlideTableBorder>(pasted.Rows[1].Cells[2].Borders?.Left);
        Assert.Equal("#23675B", edge.Color);
        Assert.Equal(.375, edge.Width, 6);
        Assert.Null(pasted.Rows[2].Cells[0].Borders);
    }

    [Fact]
    public async Task SlideSourceMustAgreeWithThePortableGridAndOlderTransfersStillPaste()
    {
        var (document, slide, shape) = Example();
        await using var session = PowerPointSdk.FromDocument(document);
        var copy = PowerPointSdk.CopyTable(session, slide.Id, shape.Id);
        var frame = Assert.IsType<WorksSlideTableSource>(copy.Presentation);
        Assert.Throws<InvalidDataException>(() => WorksClipboard.EncodeTable(copy with
        {
            Presentation = frame with { Table = frame.Table.WithCell(1, 2, new("different")) }
        }));
        Assert.Throws<InvalidDataException>(() => WorksClipboard.EncodeTable(copy with
        {
            Presentation = frame with { Table = frame.Table.Split(0, 0) }
        }));
        var legacy = WorksClipboard.DecodeTable(WorksClipboard.EncodeTable(copy with { Presentation = null }));
        var preview = PowerPointSdk.PreviewPasteTable(session, slide.Id, legacy);
        Assert.Contains(preview.Notices, notice => notice.Code == "SLIDE-TABLE-POSITION");
        PowerPointSdk.PasteTable(session, preview, WorksPasteFormatting.KeepSource, acceptChanges: true);
        var pasted = Assert.IsType<SlideTable>(PowerPointSdk.GetDocument(session).Slides[0].Objects[^1].Table);
        Assert.Equal(frame.Table.Merges.ToArray(), pasted.Merges.ToArray());
        Assert.Equal("001", pasted.Rows[1].Cells[2].Text);
        Assert.Equal(2, pasted.Rows[0].Cells[2].RichText?.Paragraphs[0].Runs.Length);
    }

    [Fact]
    public void ClipboardRejectsRichRunsThatDisagreeWithTheLiteral()
    {
        var cell = new WorksTableClipboardCell("Shown", 1, null, [])
        {
            RichText = WorksheetRichText.FromPlainText("Different")
        };
        var table = new WorksTableClipboard([72], [new([cell], false)],
            ImmutableDictionary<Guid, RasterAsset>.Empty, []);

        Assert.Throws<InvalidDataException>(() => WorksClipboard.EncodeTable(table));
    }

    private static void CheckPastedSheet(Worksheet sheet)
    {
        var merged = new CellRange(new(1, 1), new(2, 2));
        var horizontal = new CellRange(new(3, 2), new(3, 3));
        Assert.Equal(2, sheet.Merges.Length);
        Assert.Contains(sheet.Merges, item => item.Range == merged);
        Assert.Contains(sheet.Merges, item => item.Range == horizontal);

        var heading = sheet.Cells[merged.Start];
        Assert.Equal("Region", heading.Input);
        var style = Assert.IsType<CellStyle>(heading.Style);
        Assert.Equal("#D8E9DA", style.Fill);
        Assert.Equal("#156753", style.Color);
        Assert.True(style.Bold);
        Assert.True(style.Italic);
        Assert.Equal(CellHorizontalAlignment.Center, style.HorizontalAlignment);

        var number = sheet.Cells[new(2, 3)];
        var formula = sheet.Cells[new(3, 1)];
        Assert.Equal("001", number.Input);
        Assert.Equal(CellValueKind.Text, number.ValueKind);
        Assert.Equal("=2+3", formula.Input);
        Assert.Equal(CellValueKind.Text, formula.ValueKind);
        Assert.False(formula.IsFormula);
        var mixed = sheet.Cells[new(1, 3)];
        Assert.Equal("Mixed", mixed.Input);
        CheckMixedRuns(mixed.RichText, mixed.Style);
        Assert.Equal("Summary", sheet.Cells[horizontal.Start].Input);
        Assert.Equal("", sheet.Cells.GetValueOrDefault(new(2, 1))?.Input ?? "");
    }

    private static void CheckMixedRuns(WorksheetRichText? rich, CellStyle? cellStyle)
    {
        var runs = Assert.IsType<WorksheetRichText>(rich).Runs;
        Assert.Collection(runs,
            first =>
            {
                Assert.Equal("Mix", first.Text);
                Assert.True(first.Style?.Bold ?? cellStyle?.Bold ?? false);
                Assert.False(first.Style?.Italic ?? cellStyle?.Italic ?? false);
            },
            second =>
            {
                Assert.Equal("ed", second.Text);
                Assert.False(second.Style?.Bold ?? cellStyle?.Bold ?? false);
                Assert.True(second.Style?.Italic ?? cellStyle?.Italic ?? false);
                Assert.Equal("#2266AA", second.Style?.Color?.Rgb ?? cellStyle?.Color);
            });
    }

    private static (PresentationDocument Deck, Slide Slide, SlideObject Shape) Example()
    {
        var table = SlideTable.Create(3, 3, 270, 132)
            .WithCell(0, 0, new("Region", Fill: "#D8E9DA", Color: "#156753", Bold: true, Italic: true,
                Alignment: ParagraphAlignment.Center))
            .WithCell(0, 2, new SlideTableCell().WithRichText(new([
                new([new("Mix", new(Bold: true)), new("ed", new(Color: "#2266AA", Italic: true))])
            ])))
            .WithCell(1, 2, new("001"))
            .WithCell(2, 0, new("=2+3"))
            .WithCell(2, 1, new("Summary", Alignment: ParagraphAlignment.Right,
                Direction: SlideCellDirection.VerticalReversed, Margins: new(5, 4, 7, 6)))
            .Merge(new(0, 0, 1, 1))
            .Merge(new(2, 1, 2, 2));
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Table, new(20, 24, table.Width, table.Height)) { Table = table };
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [shape]);
        return (new(Guid.NewGuid(), [slide]), slide, shape);
    }
}
