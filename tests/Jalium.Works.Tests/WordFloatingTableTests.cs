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

public sealed class WordFloatingTableTests
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly PageSetup Page = new(320, 220, 24, 24, 24, 24);

    [Fact]
    public async Task ImportsIndependentNativePlacementAndWritesItBackInBothEditableFormats()
    {
        var before = Paragraph("Before");
        var anchor = Paragraph("Anchor");
        var table = Table(before.Id, Row("Editable cell"));
        using var external = new MemoryStream();
        await DocumentStore.WriteCopyAsync(DocumentSession.FromDocument(new TextDocument(Guid.NewGuid(), [before, anchor], Page)
        {
            Tables = [table],
            DefaultTabWidth = 36
        }), external, Format.Docx);
        using (var zip = new ZipArchive(external, ZipArchiveMode.Update, leaveOpen: true))
        {
            EditXml(zip, "word/document.xml", xml =>
            {
                var properties = Assert.Single(xml.Descendants(W + "tblPr"));
                properties.AddFirst(new XElement(W + "tblpPr",
                    new XAttribute(W + "horzAnchor", "margin"), new XAttribute(W + "vertAnchor", "text"),
                    new XAttribute(W + "tblpXSpec", "right"), new XAttribute(W + "tblpY", "-60"),
                    new XAttribute(W + "leftFromText", "150"), new XAttribute(W + "topFromText", "40"),
                    new XAttribute(W + "rightFromText", "240"), new XAttribute(W + "bottomFromText", "80")),
                    new XElement(W + "tblOverlap", new XAttribute(W + "val", "never")));
            });
            EditXml(zip, "word/settings.xml", xml =>
            {
                var compat = xml.Root!.Element(W + "compat");
                if (compat is null)
                {
                    compat = new(W + "compat");
                    xml.Root.Add(compat);
                }
                compat.Add(new XElement(W + "doNotBreakWrappedTables"));
            });
        }
        external.Position = 0;
        await using var word = await WordSdk.OpenAsync(external, new WorksOpenOptions("external.docx"));
        Assert.Empty(word.Compatibility);
        var expected = new TextTableFloatingPosition(anchor.Id, TextTablePositionReference.Margin, TextTablePositionReference.Text,
            Y: -3, HorizontalAlignment: TextTablePositionAlignment.End, DistanceLeft: 7.5, DistanceTop: 2,
            DistanceRight: 12, DistanceBottom: 4, AllowOverlap: false);
        Assert.Equal(expected, WordSdk.GetTableFloatingPosition(word, table.Id));
        Assert.Equal(before.Id, WordSdk.GetTable(word, table.Id).AfterParagraphId);
        Assert.True(WordSdk.GetDocument(word).KeepFloatingTablesOnPage);
        Assert.Contains(word.PreviewSave(Format.Odt).Notices, notice => notice.Code == "EXPORT-FLOATING-TABLE-POSITION");
        Assert.Contains(word.PreviewSave(Format.Rtf).Notices, notice => notice.Code == "EXPORT-FLOATING-TABLE-POSITION");

        Assert.True(WordSdk.SetTableFloatingPosition(word, table.Id, expected with { Y = 11.5 }).Changed);
        foreach (var format in new[] { Format.Docx, Format.Works })
        {
            using var output = new MemoryStream();
            await word.SaveCopyAsync(output, format);
            if (format == Format.Docx)
            {
                using var package = WordprocessingDocument.Open(new MemoryStream(output.ToArray()), false);
                Assert.Empty(new OpenXmlValidator().Validate(package));
                using var zip = new ZipArchive(new MemoryStream(output.ToArray()));
                using var stream = zip.GetEntry("word/document.xml")!.Open();
                var blocks = XDocument.Load(stream).Root!.Element(W + "body")!.Elements().ToArray();
                Assert.Equal(new[] { "p", "tbl", "p", "sectPr" }, blocks.Select(block => block.Name.LocalName));
                var placement = Assert.Single(blocks[1].Descendants(W + "tblpPr"));
                Assert.Equal("right", (string?)placement.Attribute(W + "tblpXSpec"));
                Assert.Equal("230", (string?)placement.Attribute(W + "tblpY"));
                Assert.Equal("never", (string?)Assert.Single(blocks[1].Descendants(W + "tblOverlap")).Attribute(W + "val"));
            }
            output.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(output, new WorksOpenOptions("floating" + DocumentStore.Extension(format)));
            Assert.Equal(expected with { Y = 11.5 }, WordSdk.GetTableFloatingPosition(reopened, table.Id));
            Assert.Equal("Editable cell", WordSdk.GetTable(reopened, table.Id).Rows[0].Cells[0].Paragraphs[0].Text);
            Assert.True(WordSdk.GetDocument(reopened).KeepFloatingTablesOnPage);
        }
    }

    [Fact]
    public async Task FloatFollowsTheNextParagraphWhenItMovesAndCanReturnToInline()
    {
        var first = Paragraph("First");
        var anchor = Paragraph("Anchor");
        var later = Paragraph("Later");
        var table = Table(first.Id, Row("Value"));
        await using var word = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [first, anchor, later], Page) { Tables = [table] });
        var position = new TextTableFloatingPosition(Vertical: TextTablePositionReference.Text, X: 124);
        Assert.True(WordSdk.SetTableFloatingPosition(word, table.Id, position).Changed);
        Assert.False(WordSdk.SetTableFloatingPosition(word, table.Id, position).Changed);
        Assert.Equal(anchor.Id, WordSdk.GetTableFloatingPosition(word, table.Id)?.AnchorParagraphId);
        Assert.Throws<WorksSdkException>(() => WordSdk.SetTableFloatingPosition(word, table.Id,
            position with { AnchorParagraphId = Guid.NewGuid() }));

        var snapshot = word.GetSnapshot();
        word.ApplyCommands(new(snapshot.Document.Id, snapshot.Revision, Guid.NewGuid(), "move-anchor",
            [new ReplaceParagraphs([first, later, anchor])]));
        Assert.Equal(later.Id, WordSdk.GetTable(word, table.Id).AfterParagraphId);
        Assert.Equal(anchor.Id, WordSdk.GetTableFloatingPosition(word, table.Id)?.AnchorParagraphId);
        Assert.True(WordSdk.SetTableFloatingPosition(word, table.Id, null).Changed);
        Assert.Null(WordSdk.GetTableFloatingPosition(word, table.Id));
        Assert.True(word.Undo());
        Assert.Equal(anchor.Id, WordSdk.GetTableFloatingPosition(word, table.Id)?.AnchorParagraphId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TextWrapsBesideTheFloatOnTheActualAnchorPage(bool breakBefore)
    {
        var before = Paragraph("Previous text");
        var anchor = Paragraph(string.Join(" ", Enumerable.Repeat("Narrative beside the table", 10))) with
        {
            Pagination = new(PageBreakBefore: breakBefore)
        };
        var cell = Row("Table value", "#F4E0AD");
        var table = Table(before.Id, cell) with
        {
            FloatingPosition = new(Vertical: TextTablePositionReference.Text, X: 140, DistanceLeft: 10, DistanceBottom: 3)
        };
        var doc = new TextDocument(Guid.NewGuid(), [before, anchor], Page) { Tables = [table] };
        await using var word = WordSdk.FromDocument(doc);
        int expectedPage = breakBefore ? 2 : 1;
        var page = await WordSdk.GetPageTextLayoutAsync(word, expectedPage);
        var cellText = table.Rows[0].Cells[0].Paragraphs[0];
        var value = Assert.Single(page.GetSelectionBounds(new(cellText.Id, 0), new(cellText.Id, cellText.Text.Length)));
        var lines = page.GetSelectionBounds(new(anchor.Id, 0), new(anchor.Id, anchor.Text.Length));
        Assert.True(lines.Length >= 3);
        Assert.InRange(value.X, 164, 178);
        Assert.InRange(value.Y - lines[0].Y, 0, 8);
        Assert.True(lines[0].Right < 155);
        Assert.Contains(lines, line => line.Right > 170);

        var exported = await Render(doc);
        var found = Assert.Single(await DocumentOutput.FindPdfAsync([.. exported.Bytes], "Table value"));
        Assert.Equal(expectedPage, found.PageNumber);
        if (breakBefore) Assert.DoesNotContain("Table value", await DocumentOutput.ReadPdfTextAsync([.. exported.Bytes], 1));
        using var png = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(new(0, doc), png, new PngPageOptions(PageNumber: expectedPage, Dpi: 72));
        var raster = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray()));
        Assert.Equal(new byte[] { 244, 224, 173, 255 }, Pixel(raster, 248, (int)value.Y + 1));
    }

    [Fact]
    public async Task ContinuesTheRowsAcrossPagesWithOneSearchableHeader()
    {
        var before = Paragraph("Introduction");
        var anchor = Paragraph("Body sentence stays on page one");
        var header = Row("Quarter", "#F4E0AD") with { Header = true };
        var table = Table(before.Id, [header, .. Enumerable.Range(1, 29).Select(index => Row($"Value {index:000}"))]) with
        {
            FloatingPosition = new(Vertical: TextTablePositionReference.Text, X: 146, DistanceLeft: 8)
        };
        var doc = new TextDocument(Guid.NewGuid(), [before, anchor], Page) { Tables = [table] };
        var pdf = await Render(doc);
        Assert.True(pdf.PageCount >= 3);
        Assert.Equal(1, Assert.Single(await DocumentOutput.FindPdfAsync([.. pdf.Bytes], "Quarter")).Count);
        Assert.Equal(1, Assert.Single(await DocumentOutput.FindPdfAsync([.. pdf.Bytes], "Body sentence stays on page one")).PageNumber);
        for (int index = 1; index <= 29; index++)
            Assert.Equal(1, Assert.Single(await DocumentOutput.FindPdfAsync([.. pdf.Bytes], $"Value {index:000}")).Count);
        Assert.Equal(pdf.PageCount, Assert.Single(await DocumentOutput.FindPdfAsync([.. pdf.Bytes], "Value 029")).PageNumber);

        using var png = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(new(0, doc), png, new PngPageOptions(PageNumber: 2, Dpi: 72));
        var raster = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray()));
        Assert.Equal(new byte[] { 244, 224, 173, 255 }, Pixel(raster, 250, 27));
    }

    [Fact]
    public async Task ProhibitingOverlapStacksTablesEvenWhenTheAnchorAndOffsetMatch()
    {
        var anchor = Paragraph("Side text");
        var style = new TextTableFloatingPosition(Vertical: TextTablePositionReference.Text, X: 146, AllowOverlap: false);
        var upper = Table(null, Row("Upper"));
        var lower = Table(null, Row("Lower"));
        var doc = new TextDocument(Guid.NewGuid(), [anchor], Page)
        {
            Tables = [upper with { FloatingPosition = style }, lower with { FloatingPosition = style }]
        };
        await using var word = WordSdk.FromDocument(doc);
        var page = await WordSdk.GetPageTextLayoutAsync(word, 1);
        var (upperBox, lowerBox) = (Box(upper), Box(lower));
        Assert.Equal(upperBox.X, lowerBox.X, 2);
        Assert.True(lowerBox.Y >= upperBox.Bottom);

        LayoutRect Box(TextTable item)
        {
            var paragraph = item.Rows[0].Cells[0].Paragraphs[0];
            return Assert.Single(page.GetSelectionBounds(new(paragraph.Id, 0), new(paragraph.Id, paragraph.Text.Length)));
        }
    }

    [Fact]
    public async Task InlineTableClearsTheFloatingBandAndRemainsOnTheSamePage()
    {
        var before = Paragraph("Introduction");
        var anchor = Paragraph("Beside the floating table");
        var floating = Table(before.Id, Row("Float first"), Row("Float last")) with
        {
            FloatingPosition = new(Vertical: TextTablePositionReference.Text, X: 124, DistanceBottom: 8)
        };
        var inline = new TextTable(Guid.NewGuid(), anchor.Id, [205], [Row("Following table")]);
        var doc = new TextDocument(Guid.NewGuid(), [before, anchor], Page) { Tables = [floating, inline] };
        await using var word = WordSdk.FromDocument(doc);
        var page = await WordSdk.GetPageTextLayoutAsync(word, 1);
        var floatEnd = CellBounds(floating.Rows[^1]);
        var inlineStart = CellBounds(inline.Rows[0]);
        Assert.True(inlineStart.Y >= floatEnd.Bottom + 8);

        LayoutRect CellBounds(TextTableRow row)
        {
            var paragraph = row.Cells[0].Paragraphs[0];
            return Assert.Single(page.GetSelectionBounds(new(paragraph.Id, 0), new(paragraph.Id, paragraph.Text.Length)));
        }
    }

    [Fact]
    public async Task KeepWrappedTablesOnPageMovesShortTablesIntoAvailableSpace()
    {
        var anchor = Paragraph("Narrative near the table");
        var table = Table(null, [.. Enumerable.Range(1, 5).Select(index => Row($"Entry {index}"))]) with
        {
            FloatingPosition = new(Vertical: TextTablePositionReference.Page, X: 146, Y: 153, DistanceLeft: 8)
        };
        var doc = new TextDocument(Guid.NewGuid(), [anchor], Page) { Tables = [table] };
        var split = await Render(doc);
        Assert.Equal(2, split.PageCount);
        var kept = await Render(doc with { KeepFloatingTablesOnPage = true });
        Assert.Equal(1, kept.PageCount);
        Assert.Equal(1, Assert.Single(await DocumentOutput.FindPdfAsync([.. kept.Bytes], "Entry 5")).PageNumber);
    }

    [Fact]
    public async Task NotesInsideFloatingRowsAreReservedOnTheirReferencePage()
    {
        var anchor = Paragraph("Anchor with a short body");
        var row = Row("Source term");
        var paragraph = row.Cells[0].Paragraphs[0];
        var table = Table(null, [row, .. Enumerable.Range(1, 12).Select(index => Row($"Following {index:00}"))]) with
        {
            FloatingPosition = new(Vertical: TextTablePositionReference.Text, X: 144, DistanceLeft: 8)
        };
        var note = new TextNote(Guid.NewGuid(), TextNoteKind.Footnote, paragraph.Id, paragraph.Text.Length, "Floating row note");
        var doc = new TextDocument(Guid.NewGuid(), [anchor], Page) { Tables = [table], Notes = [note] };
        await using var word = WordSdk.FromDocument(doc);
        var location = Assert.IsType<WordNoteLocation>(await WordSdk.LocateNoteAsync(word, note.Id));
        Assert.Equal(1, location.ReferencePage);
        Assert.Equal(1, location.NotePage);
        var output = await Render(doc);
        Assert.Contains("Floating row note", await DocumentOutput.ReadPdfTextAsync([.. output.Bytes], 1));
    }

    private static TextParagraph Paragraph(string text) => new(Guid.NewGuid(),
        [new(text, new(OperatingSystem.IsWindows() ? "Arial" : "DejaVu Sans", 10.5))])
    {
        Layout = new(SpaceBefore: 0, SpaceAfter: 0, LineSpacing: new(TextLineSpacingRule.Exact, 15))
    };

    private static TextTableRow Row(string text, string? fill = null) =>
        new(Guid.NewGuid(), [new TextTableCell(Guid.NewGuid(), [Paragraph(text)]) { Fill = fill }]);

    private static TextTable Table(Guid? after, params ImmutableArray<TextTableRow> rows) =>
        new(Guid.NewGuid(), after, [94], rows);

    private static Task<PdfArtifact> Render(TextDocument document) =>
        DocumentOutput.RenderPdfAsync(new(0, document), "Floating table");

    private static byte[] Pixel(DecodedRaster raster, int x, int y) =>
        raster.Pixels.AsSpan((y * raster.Width + x) * 4, 4).ToArray();

    private static void EditXml(ZipArchive zip, string name, Action<XDocument> edit)
    {
        var entry = zip.GetEntry(name)!;
        XDocument document;
        using (var input = entry.Open()) document = XDocument.Load(input);
        edit(document);
        entry.Delete();
        using var output = zip.CreateEntry(name).Open();
        document.Save(output);
    }
}
