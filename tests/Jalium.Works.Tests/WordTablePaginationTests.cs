using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordTablePaginationTests
{
    [Fact]
    public async Task TableLayoutEditsAreAtomicAndRetainedInDocxAndJwork()
    {
        var first = Row(Cell("Territory"), Cell("Details"));
        var second = Row(TextTableCell.Create(), Cell("Total")) with { CellMargins = new(Top: 9, Right: 11) };
        var (document, table) = MakeTable([90, 90], [first, second, Row(Cell("Value"), Cell("Closing"))], "Table layout");
        table = table with { VerticalMerges = [new(new(0, 0), new(1, 0))] };
        await using var word = WordSdk.FromDocument(document with { Tables = [table] });
        var selectedContinuation = new CellRange(new(1, 0), new(1, 0));
        var cellMargins = new TextTableMargins(Left: 0, Bottom: 14.5);
        var tableMargins = new TextTableMargins(Left: 12, Top: 2, Right: 3, Bottom: 4);

        Assert.True(WordSdk.SetTableHeaderRows(word, table.Id, 2, revision: 0).Changed);
        Assert.Throws<WorksSdkException>(() => WordSdk.SetTableHeaderRows(word, table.Id, 0, revision: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => WordSdk.SetTableHeaderRows(word, table.Id, 4));
        WordSdk.SetTableRowKeepTogether(word, table.Id, 0, 1, true);
        WordSdk.SetTableRowKeepTogether(word, table.Id, 2, 2, false);
        WordSdk.SetTableDefaultCellMargins(word, table.Id, tableMargins);
        WordSdk.SetTableCellMargins(word, table.Id, selectedContinuation, cellMargins);
        WordSdk.SetTableCellVerticalAlignment(word, table.Id, selectedContinuation, TextTableVerticalAlignment.Bottom);
        Assert.True(word.Undo());
        Assert.Equal(TextTableVerticalAlignment.Top, WordSdk.GetTable(word, table.Id).Rows[0].Cells[0].VerticalAlignment);
        WordSdk.SetTableCellVerticalAlignment(word, table.Id, selectedContinuation, TextTableVerticalAlignment.Bottom);
        Assert.False(WordSdk.SetTableCellMargins(word, table.Id, selectedContinuation, cellMargins).Changed);
        Assert.Throws<ArgumentOutOfRangeException>(() => WordSdk.SetTableCellMargins(word, table.Id, selectedContinuation, new(Top: double.NaN)));

        using var docx = new MemoryStream();
        await word.SaveCopyAsync(docx, Format.Docx);
        docx.Position = 0;
        using (var native = WordprocessingDocument.Open(docx, false))
        {
            var issues = new OpenXmlValidator().Validate(native).Select(error => $"{error.Path?.XPath} {error.Description}").ToArray();
            Assert.True(issues.Length == 0, string.Join('\n', issues));
        }
        docx.Position = 0;
        await using var fromDocx = await WordSdk.OpenAsync(docx, new("table-layout.docx"));
        Check(WordSdk.GetTable(fromDocx, table.Id));
        Assert.DoesNotContain(fromDocx.Compatibility, item => item.Code == "DOC-TABLE-LAYOUT");
        using var jwork = new MemoryStream();
        await fromDocx.SaveCopyAsync(jwork, Format.Works);
        jwork.Position = 0;
        await using var fromWorks = await WordSdk.OpenAsync(jwork, new("table-layout.jwork"));
        Check(WordSdk.GetTable(fromWorks, table.Id));
        WordSdk.InsertTableRow(fromWorks, table.Id, 1);
        Assert.Equal(3, WordSdk.GetTable(fromWorks, table.Id).RepeatingHeaderRowCount);
        WordSdk.DeleteTableRow(fromWorks, table.Id, 1);
        Check(WordSdk.GetTable(fromWorks, table.Id));

        void Check(TextTable reopened)
        {
            Assert.Equal(2, reopened.RepeatingHeaderRowCount);
            Assert.Equal(new bool?[] { true, true, false }, reopened.Rows.Select(row => row.KeepTogether));
            Assert.Equal(tableMargins, reopened.CellMargins);
            Assert.Equal(second.CellMargins, reopened.Rows[1].CellMargins);
            var owner = reopened.Rows[0].Cells[0];
            Assert.Equal(first.Cells[0].Id, owner.Id);
            Assert.Equal(cellMargins, owner.Margins);
            Assert.Equal(TextTableVerticalAlignment.Bottom, owner.VerticalAlignment);
            Assert.Null(reopened.Rows[1].Cells[0].Margins);
        }
    }

    [Fact]
    public async Task ExternalOnOffFlagsAndLogicalMarginsImportWithoutLosingTheOriginalCells()
    {
        var (document, _) = MakeTable([110], [Row(Cell("Trading region")), Row(Cell("Summary")), Row(Cell("Notes"))], "External table");
        await using var initial = WordSdk.FromDocument(document);
        using var source = new MemoryStream();
        await initial.SaveCopyAsync(source, Format.Docx);
        using (var archive = new ZipArchive(source, ZipArchiveMode.Update, leaveOpen: true))
        {
            var entry = archive.GetEntry("word/document.xml")!;
            XDocument xml;
            using (var stream = entry.Open()) xml = XDocument.Load(stream);
            var w = xml.Root!.Name.Namespace;
            var table = xml.Descendants(w + "tbl").Single();
            table.Element(w + "tblPr")!.Add(new XElement(w + "tblCellMar", Edge("top", "dxa", "180"), Edge("end", "dxa", "120")));
            var rows = table.Elements(w + "tr").ToArray();
            rows[0].AddFirst(new XElement(w + "trPr", Flag("tblHeader", "on")));
            rows[1].AddFirst(new XElement(w + "tblPrEx", new XElement(w + "tblCellMar", Edge("top", "dxa", "220"))),
                new XElement(w + "trPr", Flag("cantSplit", "off"), Flag("tblHeader", "false")));
            rows[2].AddFirst(new XElement(w + "trPr", Flag("cantSplit", "1"), Flag("tblHeader", "true")));
            rows[1].Descendants(w + "tcPr").Single().Add(new XElement(w + "tcMar", Edge("start", "nil", "0")), Flag("vAlign", "center"));
            entry.Delete();
            using var updated = archive.CreateEntry("word/document.xml").Open();
            xml.Save(updated);

            XElement Edge(string name, string type, string width) => new(w + name, new XAttribute(w + "type", type), new XAttribute(w + "w", width));
            XElement Flag(string name, string value) => new(w + name, new XAttribute(w + "val", value));
        }
        source.Position = 0;
        await using var imported = await WordSdk.OpenAsync(source, new("external-table.docx"));
        var model = Assert.Single(WordSdk.GetDocument(imported).Tables);
        Assert.Equal(1, model.RepeatingHeaderRowCount);
        Assert.True(model.Rows[2].Header);
        Assert.Equal(new bool?[] { null, false, true }, model.Rows.Select(row => row.KeepTogether));
        var middle = model.Rows[1].Cells[0];
        Assert.Equal(TextTableVerticalAlignment.Center, middle.VerticalAlignment);
        Assert.Equal(new TextTableMargins(Left: 0), middle.Margins);
        Assert.Equal(new TextTableMargins(Top: 11), model.Rows[1].CellMargins);
        Assert.Equal(new TextTableMargins(Top: 9, Right: 6), model.CellMargins);
        Assert.Equal("Summary", Assert.Single(middle.Paragraphs).Text);
        Assert.DoesNotContain(imported.Compatibility, item => item.Code == "DOC-TABLE-LAYOUT");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RowPaginationKeepsAWholeRowWhenItFitsAndFlowsEveryLineOfAnOversizedRow(bool oversized)
    {
        int count = oversized ? 29 : 7;
        string[] entries = Enumerable.Range(1, count).Select(index => $"entry{index:000}").ToArray();
        var row = Row(Cell(entries));
        var (document, table) = MakeTable([150], [row], "Context", "Scope", "Owner", "Revision");
        var split = await Render(document with { Tables = [table with { Rows = [row with { KeepTogether = false }] }] });
        var kept = await Render(document with { Tables = [table with { Rows = [row with { KeepTogether = true }] }] });
        Assert.True(split.PageCount > 1);
        Assert.Equal(1, (await Hit(split, entries[0])).PageNumber);
        Assert.Equal(2, (await Hit(kept, entries[0])).PageNumber);
        int previous = 2;
        foreach (string entry in entries)
        {
            var hit = await Hit(kept, entry);
            Assert.Equal(1, hit.Count);
            Assert.InRange(hit.PageNumber, previous, kept.PageCount);
            previous = hit.PageNumber;
        }
        Assert.Equal(oversized, previous > 2);
    }

    [Fact]
    public async Task EditableKeepWithNextMovesTheWholeRowAndSurvivesSaveAndUndo()
    {
        var (document, table) = MakeRowFlowDocument(10);
        await using var word = WordSdk.FromDocument(document);
        Assert.Equal(1, (await Hit(await Render(document), "AlphaStart")).PageNumber);

        Assert.True(WordSdk.SetTableRowKeepWithNext(word, table.Id, 0, 0, true).Changed);
        Assert.True(WordSdk.GetTableRowPagination(word, table.Id, 0).KeepWithNext);
        var linked = await Render(WordSdk.GetDocument(word));
        Assert.Equal(2, (await Hit(linked, "AlphaStart")).PageNumber);
        Assert.Equal(2, (await Hit(linked, "BetaStart")).PageNumber);
        Assert.Equal(1, (await Hit(linked, "AlphaEnd")).Count);
        Assert.True(word.Undo());
        Assert.Equal(1, (await Hit(await Render(WordSdk.GetDocument(word)), "AlphaStart")).PageNumber);
        Assert.True(word.Redo());

        foreach (var format in new[] { Format.Docx, Format.Works })
        {
            using var saved = new MemoryStream();
            await word.SaveCopyAsync(saved, format);
            saved.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(saved, new("row-keep" + DocumentStore.Extension(format)));
            Assert.True(WordSdk.GetTableRowPagination(reopened, table.Id, 0).KeepWithNext);
            var render = await Render(WordSdk.GetDocument(reopened));
            Assert.Equal(2, (await Hit(render, "AlphaStart")).PageNumber);
            Assert.Equal(2, (await Hit(render, "BetaStart")).PageNumber);
        }
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    public async Task NonControllingParagraphsRetainFlagsWithoutMovingARow(int column, int paragraph)
    {
        var (document, table) = MakeRowFlowDocument(4);
        var row = table.Rows[1];
        var cell = row.Cells[column];
        var marked = cell.Paragraphs[paragraph] with { Pagination = new(KeepWithNext: true, PageBreakBefore: true) };
        cell = cell with { Paragraphs = cell.Paragraphs.SetItem(paragraph, marked) };
        var rendered = await Render(document with
        {
            Tables = [table with { Rows = table.Rows.SetItem(1, row with { Cells = row.Cells.SetItem(column, cell) }) }]
        });
        Assert.Equal(1, rendered.PageCount);
        Assert.Equal(1, (await Hit(rendered, "BetaStart")).PageNumber);
    }

    [Fact]
    public async Task InheritedBreakWinsOverAnAdjacentKeepAndSupportsExplicitOverride()
    {
        var (document, table) = MakeRowFlowDocument(4);
        var row = table.Rows[1];
        var first = row.Cells[0];
        first = first with { Paragraphs = first.Paragraphs.SetItem(0, first.Paragraphs[0] with { StyleId = "StartNextPage" }) };
        table = table with { Rows = table.Rows.SetItem(1, row with { Cells = row.Cells.SetItem(0, first) }) };
        document = document with
        {
            Tables = [table],
            Styles = new([new("Normal", "Normal"),
                new("StartNextPage", "Start on a new page", "Normal", new() { Pagination = new(PageBreakBefore: true) })], "Normal")
        };
        await using var word = WordSdk.FromDocument(document);
        WordSdk.SetTableRowKeepWithNext(word, table.Id, 0, 0, true);
        Assert.True(WordSdk.GetTableRowPagination(word, table.Id, 1).PageBreakBefore);
        var forced = await Render(WordSdk.GetDocument(word));
        Assert.Equal(1, (await Hit(forced, "AlphaStart")).PageNumber);
        Assert.Equal(2, (await Hit(forced, "BetaStart")).PageNumber);

        WordSdk.SetTableRowPageBreakBefore(word, table.Id, 1, 1, false);
        Assert.False(WordSdk.GetTableRowPagination(word, table.Id, 1).PageBreakBefore);
        Assert.Equal(1, (await Render(WordSdk.GetDocument(word))).PageCount);
        WordSdk.SetTableRowPageBreakBefore(word, table.Id, 1, 1, null);
        Assert.True(WordSdk.GetTableRowPagination(word, table.Id, 1).PageBreakBefore);
    }

    [Fact]
    public async Task OversizedKeepRunStartsOnceAndProgressesAcrossPages()
    {
        var (document, table) = MakeRowFlowDocument(10);
        var original = table.Rows[0];
        var rows = Enumerable.Range(1, 19).Select(index =>
            Row(Cell($"Part{index:00}"), Cell($"Value{index:00}")) with { KeepTogether = false }).ToImmutableArray();
        table = table with { Rows = [original, .. rows] };
        await using var word = WordSdk.FromDocument(document with { Tables = [table] });
        WordSdk.SetTableRowKeepWithNext(word, table.Id, 0, table.Rows.Length - 2, true);
        var pdf = await Render(WordSdk.GetDocument(word));
        Assert.Equal(2, (await Hit(pdf, "AlphaStart")).PageNumber);
        Assert.InRange(pdf.PageCount, 3, 5);
        for (int index = 1; index <= rows.Length; index++)
            Assert.Equal(1, (await Hit(pdf, $"Part{index:00}")).Count);
    }

    [Fact]
    public async Task CaptionKeepWithNextAccountsForTheTableFirstRowRun()
    {
        var (document, table) = MakeRowFlowDocument(10);
        var caption = document.Paragraphs[^1] with { Pagination = new(KeepWithNext: true) };
        await using var word = WordSdk.FromDocument(document with { Paragraphs = document.Paragraphs.SetItem(9, caption) });
        WordSdk.SetTableRowKeepWithNext(word, table.Id, 0, 0, true);
        var pdf = await Render(WordSdk.GetDocument(word));
        Assert.Equal(2, (await Hit(pdf, "Context10")).PageNumber);
        Assert.Equal(2, (await Hit(pdf, "AlphaStart")).PageNumber);
        Assert.Equal(2, (await Hit(pdf, "BetaStart")).PageNumber);
    }

    [Fact]
    public async Task AnExplicitBreakInsideAMergedGroupTakesPriorityOverTheWholeBand()
    {
        var (document, table) = MakeRowFlowDocument(4);
        var second = table.Rows[1] with { Cells = table.Rows[1].Cells.SetItem(1, TextTableCell.Create()) };
        table = table with
        {
            Rows = table.Rows.SetItem(0, table.Rows[0] with { Header = true }).SetItem(1, second),
            VerticalMerges = [new(new(0, 1), new(1, 1))]
        };
        await using var word = WordSdk.FromDocument(document with { Tables = [table] });
        WordSdk.SetTableRowPageBreakBefore(word, table.Id, 1, 1, true);
        var pdf = await Render(WordSdk.GetDocument(word));
        Assert.Equal(1, (await Hit(pdf, "AlphaStart")).PageNumber);
        Assert.Equal(2, (await Hit(pdf, "BetaStart")).PageNumber);
        Assert.Equal(1, (await Hit(pdf, "AlphaValue")).Count);
        Assert.Equal(1, (await Hit(pdf, "GammaStart")).Count);
    }

    [Fact]
    public async Task RowSplitDefaultsCascadeFromTableStylesAndRoundTripInNativeFormats()
    {
        var (document, table) = MakeRowFlowDocument(10);
        var defaultStyle = new TextTableStyle("CarryRows", "Carry rows", Properties: new() { KeepRowTogether = true });
        var derived = new TextTableStyle("Ledger", "Ledger", "CarryRows")
        {
            Overrides = [new(TextTableStyleRegion.LastRow, new() { KeepRowTogether = false })]
        };
        table = table with { Design = new(derived.Id, TextTableLook.LastRow) };
        await using var word = WordSdk.FromDocument(document with { Tables = [table], TableStyles = new([defaultStyle, derived]) });
        Assert.Equal(2, (await Hit(await Render(WordSdk.GetDocument(word)), "AlphaStart")).PageNumber);
        WordSdk.SetTableRowKeepTogether(word, table.Id, 0, 0, false);
        Assert.Equal(1, (await Hit(await Render(WordSdk.GetDocument(word)), "AlphaStart")).PageNumber);
        Assert.True(word.Undo());

        foreach (var format in new[] { Format.Docx, Format.Works })
        {
            using var saved = new MemoryStream();
            await word.SaveCopyAsync(saved, format);
            saved.Position = 0;
            if (format == Format.Docx)
            {
                using var package = WordprocessingDocument.Open(new MemoryStream(saved.ToArray()), false);
                var errors = new OpenXmlValidator().Validate(package).Select(error => error.Description).ToArray();
                Assert.True(errors.Length == 0, string.Join('\n', errors));
            }
            await using var reopened = await WordSdk.OpenAsync(saved, new("styled-row" + DocumentStore.Extension(format)));
            var loaded = WordSdk.GetDocument(reopened);
            var reopenedTable = Assert.Single(loaded.Tables);
            Assert.Null(reopenedTable.Rows[0].KeepTogether);
            var grid = new TextTableGrid(reopenedTable);
            var appearance = new TextTableStyleResolver(loaded.TableStyles).ForTable(reopenedTable);
            Assert.True(appearance.KeepsRowTogether(grid.Row(0).First()));
            Assert.False(appearance.KeepsRowTogether(grid.Row(2).First()));
            Assert.Equal(2, (await Hit(await Render(loaded), "AlphaStart")).PageNumber);
        }
    }

    [Fact]
    public async Task PaddingAndAlignmentUseTheWholeMergedCellAcrossConnectedRowBands()
    {
        var left = Cell("north");
        var middle = Cell("middle") with { VerticalAlignment = TextTableVerticalAlignment.Center, Margins = new(Left: 16, Top: 5) };
        var right = Cell("south") with { VerticalAlignment = TextTableVerticalAlignment.Bottom };
        var (document, table) = MakeTable([65, 65, 65, 65],
            [Row(left, middle, right, Cell("label A", "label B")), Row(TextTableCell.Create(), TextTableCell.Create(), TextTableCell.Create(), Cell("label C", "label D"))], "Positions");
        table = table with
        {
            CellMargins = new(Top: 3, Bottom: 8),
            VerticalMerges = [new(new(0, 0), new(1, 0)), new(new(0, 1), new(1, 1)), new(new(0, 2), new(1, 2))]
        };
        document = document with { Tables = [table], Page = document.Page with { Width = 320 } };
        var pdf = await Render(document);
        await using var word = WordSdk.FromDocument(document);
        WordSdk.SetTableCellVerticalAlignment(word, table.Id, new(new(0, 0), new(1, 2)), TextTableVerticalAlignment.Top);
        var topAligned = await Render(WordSdk.GetDocument(word));
        Assert.Equal(1, pdf.PageCount);
        var top = Bounds(await Hit(pdf, "north"));
        var center = Bounds(await Hit(pdf, "middle"));
        var bottom = Bounds(await Hit(pdf, "south"));
        double centerShift = (center.Y - Bounds(await Hit(topAligned, "middle")).Y) * 200;
        double bottomShift = (bottom.Y - Bounds(await Hit(topAligned, "south")).Y) * 200;
        Assert.InRange(centerShift, 16, 30);
        Assert.InRange(bottomShift - 2 * centerShift, 1.9, 2.1);
        Assert.InRange((center.X - top.X) * 320, 75, 78);

        static LogicalBounds Bounds(PdfSearchHit hit) => Assert.Single(Assert.Single(hit.Occurrences).Bounds);
    }

    [Fact]
    public async Task RepeatedHeaderPaintsOnEachPageWithOneSearchableOccurrence()
    {
        var doc = RepeatingHeaderDocument();
        var pdf = await Render(doc);
        if (NativeWordPdfTests.CanUseManagedTableFonts()) Assert.Equal(DocumentOutput.NativeWordManagedPdfVersion, pdf.RendererVersion);
        Assert.True(pdf.PageCount >= 3);
        var fallback = await Render(doc with { PageDecorations = new() });
        Assert.Null(fallback.RendererVersion);
        Assert.Equal(pdf.PageCount, fallback.PageCount);
        foreach (var result in new[] { pdf, fallback })
        {
            Assert.Equal(1, (await Hit(result, "Territory")).Count);
            Assert.Equal(1, (await Hit(result, "Territory")).PageNumber);
            Assert.Equal(1, (await Hit(result, "Quarterly results")).Count);
            for (int page = 2; page <= result.PageCount; page++)
                Assert.DoesNotContain("Territory", await DocumentOutput.ReadPdfTextAsync([.. result.Bytes], page));
        }
        for (int page = 2; page <= pdf.PageCount; page++)
        {
            using var png = new MemoryStream();
            await DocumentOutput.RenderPagePngAsync(new(0, doc), png, new PngPageOptions(PageNumber: page, Dpi: 72));
            var raster = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray()));
            Assert.Equal(new byte[] { 244, 224, 173, 255 }, raster.Pixels.AsSpan((27 * raster.Width + 30) * 4, 4).ToArray());
            Assert.Contains(Enumerable.Range(30, 22), y => Enumerable.Range(29, 70).Any(x => raster.Pixels[(y * raster.Width + x) * 4] < 85));
        }
        for (int index = 1; index <= 12; index++) Assert.Equal(1, (await Hit(pdf, $"Record {index:000}")).Count);
    }

    [Fact]
    public async Task RepeatedHeaderExportsWithOneSemanticOccurrenceAfterLocalPdfUaValidation()
    {
        string? jar = Environment.GetEnvironmentVariable("JALIUM_WORKS_VERAPDF_JAR");
        if (string.IsNullOrWhiteSpace(jar)) return;
        var directory = Directory.CreateTempSubdirectory("works-table-pages-");
        try
        {
            string file = Path.Combine(directory.FullName, "report.pdf");
            var result = await DocumentOutput.ExportTaggedPdfAsync(new(0, RepeatingHeaderDocument()), "Quarterly report", file, "en-US",
                new(jar, Environment.GetEnvironmentVariable("JALIUM_WORKS_JAVA")));
            Assert.True(result.Validation.IsCompliant, string.Join("\n", result.Validation.Failures));
            var bytes = ImmutableArray.Create(await File.ReadAllBytesAsync(file));
            var hit = Assert.Single(await DocumentOutput.FindPdfAsync(bytes, "Territory"));
            Assert.Equal(1, hit.Count);
            Assert.Equal(1, hit.PageNumber);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepeatedHeaderIncludesTheRowsConnectedByOverlappingVerticalMerges(bool nested)
    {
        var first = Row(Cell("LeftKey", "RefNote") with { Fill = "#F3CCA5" },
            Cell("HeadKey") with { Fill = "#B5D8EB" }, Cell("Location")) with { Header = true };
        var connected = Row(TextTableCell.Create(), Cell("BatchKey"), Cell("InitialSlot"));
        var lastConnected = Row(Cell("WarehouseKey"), TextTableCell.Create(), Cell("CarrySlot") with { Fill = "#E8CAE9" });
        string[] bodyLabels = Enumerable.Range(1, 17).Select(index => $"Batch{index:000}").ToArray();
        var (doc, table) = MakeTable([65, 72, 85], [first, connected, lastConnected,
            .. bodyLabels.Select(label => Row(Cell("Stock"), Cell(label), Cell("Open")))], "Context", "Scope", "Owner", "Revision");
        table = table with { VerticalMerges = [new(new(1, 1), new(2, 1)), new(new(0, 0), new(1, 0))] };
        doc = doc with { Tables = [table] };
        if (nested)
        {
            var holder = Cell("Details");
            var outer = new TextTable(Guid.NewGuid(), table.AfterParagraphId, [242],
                [Row(holder) with { KeepTogether = false }]);
            table = table with { AfterParagraphId = holder.Paragraphs[0].Id, ParentCellId = holder.Id };
            doc = doc with { Tables = [outer, table] };
        }
        using var docx = new MemoryStream();
        await using var word = WordSdk.FromDocument(doc);
        await word.SaveCopyAsync(docx, Format.Docx);
        docx.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(docx, new("merged-header.docx"));
        var imported = WordSdk.GetTable(reopened, table.Id);
        Assert.Equal(1, imported.RepeatingHeaderRowCount);
        Assert.True(imported.VerticalMerges.ToHashSet().SetEquals(table.VerticalMerges));
        doc = WordSdk.GetDocument(reopened);

        var pdf = await Render(doc);
        var heading = await Hit(pdf, "HeadKey");
        Assert.Equal(2, heading.PageNumber);
        Assert.Equal(1, heading.Count);
        foreach (string label in new[] { "LeftKey", "RefNote", "BatchKey", "CarrySlot" })
        {
            var original = await Hit(pdf, label);
            Assert.Equal(heading.PageNumber, original.PageNumber);
            Assert.Equal(1, original.Count);
        }
        foreach (string label in bodyLabels) Assert.Equal(1, (await Hit(pdf, label)).Count);

        int continuation = heading.PageNumber + 1;
        using var png = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(new(0, doc), png, new PngPageOptions(PageNumber: continuation, Dpi: 72));
        var raster = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray()));
        Assert.True(HasFill(raster, [181, 216, 235, 255]));
        Assert.True(HasFill(raster, [232, 202, 233, 255]));
        string text = await DocumentOutput.ReadPdfTextAsync([.. pdf.Bytes], continuation);
        Assert.DoesNotContain("HeadKey", text);
        Assert.DoesNotContain("CarrySlot", text);

        if (!nested && PdfValidationOptions.FromEnvironment() is { } validator)
        {
            var directory = Directory.CreateTempSubdirectory("works-merged-header-");
            try
            {
                var structure = Assert.Single(PdfWordTagPlan.Create(doc).Document.Children, node => node.Role == "/Table");
                Assert.Equal(2, structure.Children[0].Children[0].RowSpan);
                Assert.All(structure.Children[2].Children, cell => Assert.Equal("/TD", cell.Role));
                string path = Path.Combine(directory.FullName, "report.pdf");
                var result = await DocumentOutput.ExportTaggedPdfAsync(new(0, doc), "Merged table header", path, "en-US", validator);
                Assert.True(result.Validation.IsCompliant, string.Join('\n', result.Validation.Failures));
                var tagged = ImmutableArray.Create(await File.ReadAllBytesAsync(path));
                Assert.Equal(1, Assert.Single(await DocumentOutput.FindPdfAsync(tagged, "CarrySlot")).Count);
            }
            finally { directory.Delete(recursive: true); }
        }
    }

    [Fact]
    public async Task AHeaderWithAFullPageSpanningMergeLetsTheBodyContinue()
    {
        string[] mergedLabels = Enumerable.Range(1, 31).Select(index => $"Merged{index:000}").ToArray();
        string[] bodyLabels = Enumerable.Range(1, 23).Select(index => $"Batch{index:000}").ToArray();
        var heading = Row(Cell(mergedLabels), Cell("HeadingKey") with { Fill = "#B5D8EB" }) with { Header = true };
        var (doc, table) = MakeTable([85, 105], [heading,
            .. bodyLabels.Select(label => Row(TextTableCell.Create(), Cell(label)))], "Stock register");
        doc = doc with { Tables = [table with { VerticalMerges = [new(new(0, 0), new(20, 0))] }] };
        var pdf = await Render(doc);
        Assert.True(pdf.PageCount >= 4);
        int firstPage = (await Hit(pdf, "HeadingKey")).PageNumber;
        int previous = firstPage;
        foreach (string label in mergedLabels)
        {
            var match = await Hit(pdf, label);
            Assert.Equal(1, match.Count);
            Assert.InRange(match.PageNumber, previous, pdf.PageCount);
            Assert.All(Assert.Single(match.Occurrences).Bounds, box =>
            {
                Assert.True(box.Y * doc.Page.Height >= doc.Page.Top - .1);
                Assert.True((box.Y + box.Height) * doc.Page.Height <= doc.Page.Height - doc.Page.Bottom + .1);
            });
            previous = match.PageNumber;
        }
        foreach (string label in bodyLabels) Assert.Equal(1, (await Hit(pdf, label)).Count);

        using var png = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(new(0, doc), png, new PngPageOptions(PageNumber: firstPage + 1, Dpi: 72));
        var raster = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray()));
        Assert.False(HasFill(raster, [181, 216, 235, 255]));
    }

    private static bool HasFill(DecodedRaster raster, ReadOnlySpan<byte> color)
    {
        for (int offset = 0; offset < raster.Pixels.Length; offset += 4)
            if (raster.Pixels.AsSpan(offset, 4).SequenceEqual(color)) return true;
        return false;
    }

    private static TextDocument RepeatingHeaderDocument()
    {
        var left = Cell("Territory") with { Fill = "#F4E0AD" };
        var title = Cell("Quarterly results") with { ColumnSpan = 2, Fill = "#DCECE2" };
        var first = Row(left, title) with { Header = true };
        var second = Row(TextTableCell.Create(), Cell("Forecast"), Cell("Actual")) with { Header = true };
        var body = Enumerable.Range(1, 12).Select(index => Row(Cell($"Record {index:000}"), Cell("12"), Cell("18")));
        var (doc, table) = MakeTable([82, 82, 82], [first, second, .. body], "Report");
        return doc with { Tables = [table with { VerticalMerges = [new(new(0, 0), new(1, 0))] }] };
    }

    private static (TextDocument Document, TextTable Table) MakeTable(ImmutableArray<double> widths,
        ImmutableArray<TextTableRow> rows, params string[] before)
    {
        var body = before.Select(Paragraph).ToImmutableArray();
        var table = new TextTable(Guid.NewGuid(), body[^1].Id, widths, rows);
        return (new TextDocument(Guid.NewGuid(), body, new(310, 200, 24, 24, 24, 24)) { Tables = [table] }, table);
    }

    private static (TextDocument Document, TextTable Table) MakeRowFlowDocument(int contextLines)
    {
        var format = new TextParagraphLayout(SpaceBefore: 0, SpaceAfter: 0, LineSpacing: new(TextLineSpacingRule.Exact, 14));
        TextParagraph Line(string text) => Paragraph(text) with { Layout = format };
        TextTableRow FlowRow(string name) => Row(
            new(Guid.NewGuid(), [Line(name + "Start"), Line(name + "End")]),
            new(Guid.NewGuid(), [Line(name + "Value")]));
        var context = Enumerable.Range(1, contextLines).Select(index => Line($"Context{index:00}")).ToImmutableArray();
        var table = new TextTable(Guid.NewGuid(), context[^1].Id, [97, 95], [FlowRow("Alpha"), FlowRow("Beta"), FlowRow("Gamma")])
        {
            CellMargins = new(Top: 0, Bottom: 0)
        };
        return (new(Guid.NewGuid(), context, new(240, 220, 24, 24, 24, 24)) { Tables = [table] }, table);
    }

    private static TextParagraph Paragraph(string text) => new(Guid.NewGuid(),
        [new(text, new(OperatingSystem.IsWindows() ? "Arial" : "DejaVu Sans", 10.5))]);
    private static TextTableCell Cell(params string[] text) => new(Guid.NewGuid(), text.Select(Paragraph).ToImmutableArray());
    private static TextTableRow Row(params TextTableCell[] cells) => new(Guid.NewGuid(), [.. cells]);
    private static Task<PdfArtifact> Render(TextDocument document) => DocumentOutput.RenderPdfAsync(new(0, document), "Table pagination");
    private static async Task<PdfSearchHit> Hit(PdfArtifact pdf, string query) => Assert.Single(await DocumentOutput.FindPdfAsync([.. pdf.Bytes], query));

}
