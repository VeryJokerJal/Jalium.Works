using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordTableSizingTests
{
    [Fact]
    public async Task ContentSizingGrowsAndShrinksWithoutReplacingTheGridOrItsOwners()
    {
        var (document, table) = Example();
        await using var word = WordSdk.FromDocument(document);
        var merged = new CellRange(new(2, 0), new(2, 2));
        WordSdk.MergeTableCells(word, table.Id, merged);
        var before = WordSdk.GetTable(word, table.Id);
        Assert.True(WordSdk.SetTableLayout(word, table.Id, TextTableLayout.AutoFit).Changed);
        Assert.False(WordSdk.SetTableLayout(word, table.Id, TextTableLayout.AutoFit).Changed);
        var first = await WordSdk.GetTableColumnWidthsAsync(word, table.Id);
        Assert.True(first[1] > first[0] * 2);
        Assert.True(first.Sum() < 260);

        WordSdk.SetTableCellText(word, table.Id, new(0, 1), "International delivery coordinator for an extended assignment");
        var grown = await WordSdk.GetTableColumnWidthsAsync(word, table.Id);
        Assert.True(grown[1] > first[1] + 100);
        WordSdk.SetTableCellText(word, table.Id, new(0, 1), "ETA");
        var shrunk = await WordSdk.GetTableColumnWidthsAsync(word, table.Id);
        Assert.True(shrunk[1] < first[1] - 15);

        var unchangedStructure = WordSdk.GetTable(word, table.Id);
        Assert.Equal(before.ColumnWidths, unchangedStructure.ColumnWidths);
        Assert.Equal(before.Rows.SelectMany(row => row.Cells).Select(cell => cell.Id),
            unchangedStructure.Rows.SelectMany(row => row.Cells).Select(cell => cell.Id));
        Assert.Equal(3, Assert.Single(unchangedStructure.Rows[2].Cells).ColumnSpan);
        Assert.Equal("Review", Assert.Single(Assert.Single(unchangedStructure.Rows[2].Cells).Paragraphs).Text);

        WordSdk.SetTableColumnWidth(word, table.Id, 1, 101);
        var fixedTable = WordSdk.GetTable(word, table.Id);
        Assert.Equal(TextTableLayout.Fixed, fixedTable.Layout);
        Assert.Equal(101, fixedTable.ColumnWidths[1]);
        Assert.Equal(shrunk[0], fixedTable.ColumnWidths[0], 4);
        Assert.Equal(shrunk[2], fixedTable.ColumnWidths[2], 4);
        Assert.True(word.Undo());
        Assert.Equal(TextTableLayout.AutoFit, WordSdk.GetTable(word, table.Id).Layout);
        Assert.Equal(shrunk.ToArray(), (await WordSdk.GetTableColumnWidthsAsync(word, table.Id)).ToArray());
    }

    [Fact]
    public async Task FullWidthUsesTheAnchoredSectionAndMatchesPdfAndPngGeometry()
    {
        var (document, table) = Example();
        var page = document.Page with { Width = 500, Height = 300 };
        var columns = new TextColumnLayout(2) { CustomColumns = [new(223, 24), new(205)] };
        document = document with { Page = page, SectionBreaks = [new(table.AfterParagraphId!.Value) { Columns = columns }] };
        await using var word = WordSdk.FromDocument(document);
        WordSdk.SetTableLayout(word, table.Id, TextTableLayout.AutoFit, new(TextTableWidthUnit.Percent, 100));
        var widths = await WordSdk.GetTableColumnWidthsAsync(word, table.Id);
        Assert.Equal(205, widths.Sum(), 4);
        Assert.Equal(210, (await WordSdk.GetTableColumnWidthsAsync(word, table.Id, availableWidth: 210)).Sum(), 4);

        var snapshot = word.GetSnapshot();
        var artifact = await DocumentOutput.RenderPdfAsync(snapshot, "Table column fit");
        var hits = await DocumentOutput.FindPdfAsync([.. artifact.Bytes], "Quantity");
        if (hits.IsEmpty)
            Assert.Fail($"Widths: {string.Join(", ", widths)}. Pages: {artifact.PageCount}. " +
                await DocumentOutput.ReadPdfTextAsync([.. artifact.Bytes], artifact.PageCount));
        var hit = Assert.Single(hits);
        Assert.Equal(2, hit.PageNumber);
        double start = Assert.Single(Assert.Single(hit.Occurrences).Bounds).X * page.Width;
        Assert.InRange(start, page.Left + widths[0] + widths[1] + 4, page.Left + widths[0] + widths[1] + 8);

        using var png = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(snapshot, png, new PngPageOptions(PageNumber: 2, Dpi: 72));
        var raster = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray()));
        Assert.Equal(new byte[] { 228, 242, 235, 255 }, Pixel((int)(page.Left + 199), (int)page.Top + 9));
        Assert.Equal(new byte[] { 255, 255, 255, 255 }, Pixel((int)(page.Left + 211), (int)page.Top + 9));

        byte[] Pixel(int x, int y) => raster.Pixels.AsSpan((y * raster.Width + x) * 4, 4).ToArray();
    }

    [Fact]
    public async Task ATableNarrowerThanItsUnbreakableTextFlowsEveryCharacter()
    {
        var (document, table) = Example();
        const int characters = 192;
        var row = new TextTableRow(Guid.NewGuid(), [Cell(new string('N', characters)), Cell("Ready")]);
        table = table with { ColumnWidths = [80, 80], Rows = [row], Layout = TextTableLayout.AutoFit };
        await using var word = WordSdk.FromDocument(document with { Page = new(148, 216, 24, 24, 24, 24), Tables = [table] });
        var widths = await WordSdk.GetTableColumnWidthsAsync(word, table.Id);
        Assert.Equal(100, widths.Sum(), 4);
        var pdf = await DocumentOutput.RenderPdfAsync(word.GetSnapshot(), "Narrow table");
        Assert.True(pdf.PageCount > 1);
        int count = 0;
        for (int page = 1; page <= pdf.PageCount; page++)
            count += (await DocumentOutput.ReadPdfTextAsync([.. pdf.Bytes], page)).Count(character => character == 'N');
        Assert.Equal(characters, count);
    }

    [Fact]
    public async Task AutosizingAndPreferredWidthsRoundTripAsNativeDocxAndJworkProperties()
    {
        var (document, table) = Example();
        table = table with { Rows = table.Rows.SetItem(1, table.Rows[1] with
        {
            Cells = table.Rows[1].Cells.SetItem(1, table.Rows[1].Cells[1] with { PreferredWidth = new(TextTableWidthUnit.Points, 92.5) })
        }), Layout = TextTableLayout.AutoFit, PreferredWidth = new(TextTableWidthUnit.Percent, 62.5) };
        await using var word = WordSdk.FromDocument(document with { Tables = [table] });
        foreach (var (format, filename) in new[] { (Format.Docx, "width.docx"), (Format.Works, "width.jwork") })
        {
            using var output = new MemoryStream();
            await word.SaveCopyAsync(output, format);
            output.Position = 0;
            if (format == Format.Docx)
            {
                using (var native = WordprocessingDocument.Open(output, false))
                {
                    var errors = new OpenXmlValidator().Validate(native).Select(error => $"{error.Path?.XPath} {error.Description}").ToArray();
                    Assert.True(errors.Length == 0, string.Join('\n', errors));
                }
                output.Position = 0;
                using var zip = new ZipArchive(output, ZipArchiveMode.Read, leaveOpen: true);
                using var part = zip.GetEntry("word/document.xml")!.Open();
                var xml = XDocument.Load(part);
                var w = xml.Root!.Name.Namespace;
                Assert.Equal("autofit", (string?)xml.Descendants(w + "tblLayout").Single().Attribute(w + "type"));
                var size = xml.Descendants(w + "tblW").Single();
                Assert.Equal("pct", (string?)size.Attribute(w + "type"));
                Assert.Equal("3125", (string?)size.Attribute(w + "w"));
                Assert.Contains(xml.Descendants(w + "tcW"), item => (string?)item.Attribute(w + "w") == "1850");
            }
            output.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(output, new(filename));
            var result = WordSdk.GetTable(reopened, table.Id);
            Assert.Equal(table.ColumnWidths.ToArray(), result.ColumnWidths.ToArray());
            Assert.Equal(table.Layout, result.Layout);
            Assert.Equal(table.PreferredWidth, result.PreferredWidth);
            Assert.Equal(table.Rows[1].Cells[1].PreferredWidth, result.Rows[1].Cells[1].PreferredWidth);
            Assert.DoesNotContain(reopened.Compatibility, item => item.Code == "DOC-TABLE-LAYOUT");
        }
    }

    [Fact]
    public async Task InlinePicturesAndInheritedMarginsContributeTheirDisplayedWidth()
    {
        var (document, table) = Example();
        var asset = RasterAsset.Read(PngPageWriter.EncodeRgba(1, 1, [32, 139, 87, 255]));
        var image = new TextPicture(Guid.NewGuid(), asset.Id, 88, 20, AlternateText: "Status swatch");
        var row = new TextTableRow(Guid.NewGuid(),
            [new(Guid.NewGuid(), [new(Guid.NewGuid(), [TextRun.FromPicture(image)])]) { Margins = new(Right: 13) }, Cell("Complete")])
        { CellMargins = new(Left: 12) };
        table = table with { ColumnWidths = [70, 70], Rows = [row], Layout = TextTableLayout.AutoFit, CellMargins = new(Left: 3, Right: 5) };
        document = document with { Tables = [table], Assets = document.Assets.Add(asset.Id, asset) };
        await using var word = WordSdk.FromDocument(document);
        var widths = await WordSdk.GetTableColumnWidthsAsync(word, table.Id);
        Assert.InRange(widths[0], 113, 114);
        using var png = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(word.GetSnapshot(), png, new PngPageOptions(Dpi: 72));
        var raster = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray()));
        int y = Enumerable.Range(35, 80).First(rowIndex => Green(50, rowIndex));
        Assert.False(Green(35, y));
        Assert.True(Green(122, y));
        Assert.False(Green(125, y));

        bool Green(int x, int rowIndex) => raster.Pixels.AsSpan((rowIndex * raster.Width + x) * 4, 4)
            .SequenceEqual(new byte[] { 32, 139, 87, 255 });
    }

    [Fact]
    public async Task ExternalWidthsCanPopulateAnUnspecifiedGridAndDriveFixedAndAutomaticSizing()
    {
        using var source = ExternalWidthTable();
        await using var word = await WordSdk.OpenAsync(source, new("external-widths.docx"));
        var table = Assert.Single(WordSdk.GetDocument(word).Tables);
        Assert.Equal(TextTableLayout.AutoFit, table.Layout);
        Assert.Equal(new TextTablePreferredWidth(TextTableWidthUnit.Percent, 75), table.PreferredWidth);
        Assert.Equal(new[] { 72d, 96d }, table.ColumnWidths.ToArray());
        Assert.Equal(new TextTablePreferredWidth(TextTableWidthUnit.Points, 72), table.Rows[0].Cells[0].PreferredWidth);
        Assert.Equal(new TextTablePreferredWidth(TextTableWidthUnit.Points, 96), table.Rows[0].Cells[1].PreferredWidth);
        var automatic = await WordSdk.GetTableColumnWidthsAsync(word, table.Id, availableWidth: 400);
        Assert.Equal(300, automatic.Sum(), 4);
        Assert.True(automatic[1] > automatic[0]);
        WordSdk.SetTableLayout(word, table.Id, TextTableLayout.Fixed);
        var fixedTable = WordSdk.GetTable(word, table.Id);
        Assert.Equal(TextTableLayout.Fixed, fixedTable.Layout);
        Assert.Null(fixedTable.PreferredWidth);
        Assert.All(fixedTable.Rows.SelectMany(row => row.Cells), cell => Assert.Null(cell.PreferredWidth));
        Assert.DoesNotContain(word.Compatibility, notice => notice.Code == "DOC-TABLE-LAYOUT");
    }

    private static (TextDocument Document, TextTable Table) Example()
    {
        var anchor = Paragraph("Fulfillment");
        var table = new TextTable(Guid.NewGuid(), anchor.Id, [90, 90, 90],
        [
            new(Guid.NewGuid(), [Cell("ID"), Cell("Delivery coordinator"), Cell("Quantity", "#E4F2EB")], Header: true),
            new(Guid.NewGuid(), [Cell("A1"), Cell("Alex"), Cell("4")]),
            new(Guid.NewGuid(), [Cell("Review"), TextTableCell.Create(), TextTableCell.Create()])
        ]);
        return (new TextDocument(Guid.NewGuid(), [anchor], new(445, 310, 24, 24, 24, 24)) { Tables = [table] }, table);
    }

    private static TextTableCell Cell(string text, string? fill = null) => new(Guid.NewGuid(), [Paragraph(text)], Fill: fill);
    private static TextParagraph Paragraph(string text) => new(Guid.NewGuid(),
        [new(text, new(OperatingSystem.IsWindows() ? "Arial" : "DejaVu Sans", 11))]);

    private static MemoryStream ExternalWidthTable()
    {
        var result = new MemoryStream();
        using (var zip = new ZipArchive(result, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write("[Content_Types].xml", """
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                  <Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>
                </Types>
                """);
            Write("_rels/.rels", """
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/>
                </Relationships>
                """);
            Write("word/document.xml", """
                <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
                  <w:body><w:p><w:r><w:t>External widths</w:t></w:r></w:p>
                    <w:tbl><w:tblPr><w:tblW w:type="pct" w:w="75%"/></w:tblPr>
                      <w:tblGrid><w:gridCol/><w:gridCol/></w:tblGrid>
                      <w:tr>
                        <w:tc><w:tcPr><w:tcW w:type="dxa" w:w="1in"/></w:tcPr><w:p><w:r><w:t>ID</w:t></w:r></w:p></w:tc>
                        <w:tc><w:tcPr><w:tcW w:type="dxa" w:w="1920"/></w:tcPr><w:p><w:r><w:t>Current stage</w:t></w:r></w:p></w:tc>
                      </w:tr>
                    </w:tbl><w:sectPr/>
                  </w:body>
                </w:document>
                """);

            void Write(string name, string value)
            {
                using var stream = new StreamWriter(zip.CreateEntry(name).Open());
                stream.Write(value);
            }
        }
        result.Position = 0;
        return result;
    }
}
