using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordTableMergeTests
{
    [Fact]
    public async Task StructureEditsRetainTheMergedOwnerAndItsOrderedContent()
    {
        var (document, table) = Grid(3, 3);
        Guid owner = table.Rows[0].Cells[0].Id;
        var expectedParagraphs = new[] { table.Rows[0].Cells[0], table.Rows[0].Cells[1], table.Rows[1].Cells[0], table.Rows[1].Cells[1] }
            .Select(cell => cell.Paragraphs[0]).ToArray();
        await using var word = WordSdk.FromDocument(document);
        var selection = new CellRange(new(0, 0), new(1, 1));
        Assert.True(WordSdk.MergeTableCells(word, table.Id, selection).Changed);
        var merged = WordSdk.GetTable(word, table.Id);
        Assert.Equal(selection, Assert.Single(merged.VerticalMerges));
        Assert.Equal(owner, merged.Rows[0].Cells[0].Id);
        Assert.Equal(expectedParagraphs.Select(p => p.Id), merged.Rows[0].Cells[0].Paragraphs.Select(p => p.Id));
        Assert.Equal("R1C1\nR1C2\nR2C1\nR2C2", string.Join('\n', merged.Rows[0].Cells[0].Paragraphs.Select(p => p.Text)));
        Assert.Throws<InvalidOperationException>(() => WordSdk.MergeTableCells(word, table.Id, new(new(0, 1), new(0, 2))));
        Assert.Equal(1, word.GetSnapshot().Revision);
        Assert.Equal("REVISION_CONFLICT", Assert.Throws<WorksSdkException>(() =>
            WordSdk.SetTableColumnWidth(word, table.Id, 2, 140, revision: 0)).Diagnostic.Code);

        WordSdk.InsertTableRow(word, table.Id, 1);
        WordSdk.InsertTableColumn(word, table.Id, 1, 72);
        Assert.Equal(new CellRange(new(0, 0), new(2, 2)), Assert.Single(WordSdk.GetTable(word, table.Id).VerticalMerges));
        WordSdk.DeleteTableRow(word, table.Id, 0);
        WordSdk.DeleteTableColumn(word, table.Id, 0);
        WordSdk.SetTableColumnWidth(word, table.Id, 0, 123.5);
        var adjusted = WordSdk.GetTable(word, table.Id);
        Assert.Equal(selection, Assert.Single(adjusted.VerticalMerges));
        Assert.Equal(owner, adjusted.Rows[0].Cells[0].Id);
        Assert.Equal(123.5, adjusted.ColumnWidths[0]);
        Assert.Equal(expectedParagraphs.Select(p => p.Id), adjusted.Rows[0].Cells[0].Paragraphs.Select(p => p.Id));

        WordSdk.SetTableCellText(word, table.Id, new(1, 1), "编辑后的内容\nR1C2\nR2C1\nR2C2");
        Assert.Equal("编辑后的内容", WordSdk.GetTable(word, table.Id).Rows[0].Cells[0].Paragraphs[0].Text);
        WordSdk.SplitTableCell(word, table.Id, new(1, 1));
        var split = WordSdk.GetTable(word, table.Id);
        Assert.Empty(split.VerticalMerges);
        Assert.Equal(owner, split.Rows[0].Cells[0].Id);
        Assert.Equal(4, split.Rows[0].Cells[0].Paragraphs.Length);
        Assert.All(split.Rows, row => Assert.All(row.Cells, cell => Assert.Equal(1, cell.ColumnSpan)));
        Assert.True(word.Undo());
        Assert.Equal(selection, Assert.Single(WordSdk.GetTable(word, table.Id).VerticalMerges));
    }

    [Fact]
    public async Task MergeKeepsAFootnoteAnchoredToAnOtherwiseEmptyCell()
    {
        var (document, table) = Grid(2, 2);
        var blank = TextTableCell.Create();
        table = table with { Rows = table.Rows.SetItem(1, table.Rows[1] with { Cells = table.Rows[1].Cells.SetItem(0, blank) }) };
        var note = new TextNote(Guid.NewGuid(), TextNoteKind.Footnote, blank.Paragraphs[0].Id, 0, "Empty cell reference");
        await using var word = WordSdk.FromDocument(document with { Tables = [table], Notes = [note] });
        WordSdk.MergeTableCells(word, table.Id, new(new(0, 0), new(1, 0)));
        var result = WordSdk.GetDocument(word);
        Assert.Equal(note, Assert.Single(result.Notes));
        Assert.Equal(note.ParagraphId, result.Tables[0].Rows[0].Cells[0].Paragraphs[1].Id);
    }

    [Fact]
    public async Task ExternalDocxContinuationCellsRoundTripThroughAnEditedDocxAndJwork()
    {
        using var external = ExternalTable();
        await using var word = await WordSdk.OpenAsync(external, new("external.docx"));
        var table = Assert.Single(WordSdk.GetDocument(word).Tables);
        Assert.Equal(new CellRange(new(0, 0), new(2, 1)), Assert.Single(table.VerticalMerges));
        Assert.Equal(new[] { "北区", "0012", "0024", "0036" }, Texts(table));
        Assert.DoesNotContain(word.Compatibility, item => item.Code is "DOC-TABLE-LAYOUT" or "DOC-TABLE-VERTICAL-MERGE");
        WordSdk.SetTableColumnWidth(word, table.Id, 1, 96);

        using var docx = new MemoryStream();
        await word.SaveCopyAsync(docx, Format.Docx);
        docx.Position = 0;
        using (var native = WordprocessingDocument.Open(docx, false))
            Assert.Empty(new OpenXmlValidator().Validate(native).Select(error => error.Description));
        docx.Position = 0;
        using (var zip = new ZipArchive(docx, ZipArchiveMode.Read, leaveOpen: true))
        {
            using var main = zip.GetEntry("word/document.xml")!.Open();
            var xml = XDocument.Load(main);
            var w = xml.Root!.Name.Namespace;
            var vertical = xml.Descendants(w + "vMerge").ToArray();
            Assert.Equal(new string?[] { "restart", null, null }, vertical.Select(item => (string?)item.Attribute(w + "val")));
            Assert.All(vertical, item => Assert.Equal("2", (string?)item.Parent!.Element(w + "gridSpan")!.Attribute(w + "val")));
        }
        docx.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(docx, new("merged.docx"));
        var nativeTable = WordSdk.GetTable(reopened, table.Id);
        Assert.Equal(table.VerticalMerges.ToArray(), nativeTable.VerticalMerges.ToArray());
        Assert.Equal(table.Rows.Select(row => row.Id), nativeTable.Rows.Select(row => row.Id));
        Assert.Equal(Texts(table), Texts(nativeTable));

        using var jwork = new MemoryStream();
        await reopened.SaveCopyAsync(jwork, Format.Works);
        jwork.Position = 0;
        await using var restored = await WordSdk.OpenAsync(jwork, new("merged.jwork"));
        Assert.Equal(table.VerticalMerges.ToArray(), WordSdk.GetTable(restored, table.Id).VerticalMerges.ToArray());
    }

    [Fact]
    public async Task ExternalRowAndCellFormattingStillReportsCompatibilityLoss()
    {
        using var external = ExternalTable(unsupportedLayout: true);
        await using var word = await WordSdk.OpenAsync(external, new("row-layout.docx"));
        Assert.Single(Assert.Single(WordSdk.GetDocument(word).Tables).VerticalMerges);
        Assert.Contains(word.Compatibility, item => item.Code == "DOC-TABLE-LAYOUT");
    }

    [Fact]
    public async Task MisalignedContinuationKeepsItsTextAndReportsTheConversion()
    {
        using var external = ExternalTable(misaligned: true);
        await using var word = await WordSdk.OpenAsync(external, new("misaligned.docx"));
        var table = Assert.Single(WordSdk.GetDocument(word).Tables);
        Assert.Empty(table.VerticalMerges);
        Assert.Contains("保留源文本", Texts(table));
        Assert.Contains(word.Compatibility, item => item.Code == "DOC-TABLE-VERTICAL-MERGE");
    }

    [Fact]
    public async Task WordTableClipboardKeepsBothMergeDimensionsAndAnOriginalPictureInExcel()
    {
        var (document, table) = Grid(3, 3);
        var asset = WorksClipboard.ReadBgra32([80, 140, 65, 222], 1, 1, 4).Asset;
        var first = table.Rows[0].Cells[0];
        var paragraph = first.Paragraphs[0] with { Runs = first.Paragraphs[0].Runs.Add(TextRun.FromPicture(new(Guid.NewGuid(), asset.Id, 48, 36, AlternateText: "设备"))) };
        table = table with { Rows = table.Rows.SetItem(0, table.Rows[0] with { Cells = table.Rows[0].Cells.SetItem(0, first with { Paragraphs = [paragraph] }) }) };
        await using var word = WordSdk.FromDocument(document with { Tables = [table], Assets = document.Assets.Add(asset.Id, asset) });
        var range = new CellRange(new(0, 0), new(1, 1));
        WordSdk.MergeTableCells(word, table.Id, range);
        var transfer = WorksClipboard.DecodeTable(WorksClipboard.EncodeTable(WordSdk.CopyTable(word, table.Id)));
        Assert.Equal(range, Assert.Single(transfer.VerticalMerges));
        string html = WorksClipboard.TableHtml(transfer);
        Assert.Contains("rowspan=\"2\"", html);
        var parsed = WorksClipboard.ReadHtml(html);
        Assert.Equal(range, Assert.Single(Assert.IsType<WorksRichTable>(Assert.Single(parsed.Blocks)).Table.VerticalMerges));
        Assert.Equal(asset.Id, Assert.Single(parsed.Assets).Key);
        Assert.Contains("R1C3", WorksClipboard.TableText(transfer));

        await using var excel = ExcelSdk.Create();
        Guid sheetId = ExcelSdk.GetDocument(excel).Sheets[0].Id;
        var review = ExcelSdk.PreviewPasteTable(excel, sheetId, new(3, 2), transfer);
        ExcelSdk.PasteTable(excel, review, WorksPasteFormatting.KeepSource, acceptChanges: true);
        var result = ExcelSdk.GetDocument(excel).Sheets[0];
        Assert.Equal(new CellRange(new(3, 2), new(4, 3)), Assert.Single(result.Merges).Range);
        Assert.Equal("R1C1\nR1C2\nR2C1\nR2C2", result.Cells[new(3, 2)].Input);
        Assert.Equal(asset.Id, Assert.Single(result.Drawings).Picture!.Id);
    }

    [Fact]
    public async Task FixedPagesKeepLongMergedTextAndOneSemanticCellAcrossPageBreaks()
    {
        var (document, table) = Grid(3, 2);
        string[] tokens = Enumerable.Range(1, 30).Select(i => $"entry{i:D2}").ToArray();
        var first = table.Rows[0].Cells[0] with { Paragraphs = tokens.Select(token => TextParagraph.Create(token)).ToImmutableArray() };
        var rows = table.Rows.SetItem(0, table.Rows[0] with { Header = true, Cells = table.Rows[0].Cells.SetItem(0, first) });
        for (int row = 1; row < rows.Length; row++)
            rows = rows.SetItem(row, rows[row] with { Cells = rows[row].Cells.SetItem(0, TextTableCell.Create()) });
        table = table with { Rows = rows, VerticalMerges = [new(new(0, 0), new(2, 0))] };
        document = document with { Tables = [table], Page = new(250, 200, 24, 24, 24, 24) };
        var session = DocumentSession.FromDocument(document);
        var artifact = await DocumentOutput.RenderPdfAsync(session.Snapshot, "Merged text");
        Assert.True(artifact.PageCount >= 3);
        var bytes = ImmutableArray.CreateRange(artifact.Bytes);
        var appearances = new List<int>();
        foreach (string word in tokens)
        {
            var hit = Assert.Single(await DocumentOutput.FindPdfAsync(bytes, word));
            Assert.Equal(1, hit.Count);
            appearances.Add(hit.PageNumber);
        }
        Assert.Equal(appearances.Order(), appearances);
        Assert.True(appearances[0] < appearances[^1]);

        var plan = PdfWordTagPlan.Create(document);
        var tableTag = Assert.Single(plan.Document.Children, node => node.Role == "/Table");
        Assert.Equal(3, tableTag.Children.Count);
        Assert.Equal(3, tableTag.Children[0].Children[0].RowSpan);
        Assert.Single(tableTag.Children[1].Children);
        Assert.Single(tableTag.Children[2].Children);
    }

    [Fact]
    public async Task PngKeepsTheNeighboringRowDividerOutsideTheMergedCell()
    {
        var (document, table) = Grid(2, 2);
        var rows = table.Rows.Select((row, index) => row with
        {
            Cells = [index == 0 ? row.Cells[0] with { Fill = "#B4DCCE" } : TextTableCell.Create(),
                row.Cells[1] with { Fill = "#FFFFFF" }]
        }).ToImmutableArray();
        table = table with { Rows = rows, VerticalMerges = [new(new(0, 0), new(1, 0))] };
        document = document with { Page = new(250, 220, 24, 24, 24, 24), Tables = [table] };
        using var png = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(new(0, document), png, new PngPageOptions(Dpi: 72));
        var raster = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray()));
        int[] rightBands = Enumerable.Range(24, 125)
            .Where(y => Pixel(184, y)[0] < 254 && Pixel(184, y - 1)[0] >= 254).ToArray();
        Assert.Equal(3, rightBands.Length);
        Assert.Equal(new byte[] { 180, 220, 206, 255 }, Pixel(82, rightBands[1]));

        byte[] Pixel(int x, int y) => raster.Pixels.AsSpan((y * raster.Width + x) * 4, 4).ToArray();
    }

    private static (TextDocument Document, TextTable Table) Grid(int rows, int columns)
    {
        var body = TextParagraph.Create("Table example");
        var table = new TextTable(Guid.NewGuid(), body.Id, Enumerable.Repeat(90d, columns).ToImmutableArray(),
            Enumerable.Range(0, rows).Select(row => new TextTableRow(Guid.NewGuid(),
                Enumerable.Range(0, columns).Select(column => new TextTableCell(Guid.NewGuid(),
                    [TextParagraph.Create($"R{row + 1}C{column + 1}")])).ToImmutableArray())).ToImmutableArray());
        return (new TextDocument(Guid.NewGuid(), [body], new()) { Tables = [table] }, table);
    }

    private static string[] Texts(TextTable table) =>
        table.Rows.SelectMany(row => row.Cells).SelectMany(cell => cell.Paragraphs).Select(p => p.Text).Where(text => text.Length > 0).ToArray();

    private static MemoryStream ExternalTable(bool misaligned = false, bool unsupportedLayout = false)
    {
        var result = new MemoryStream();
        using (var archive = new ZipArchive(result, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add("[Content_Types].xml", """
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                  <Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>
                </Types>
                """);
            Add("_rels/.rels", """
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/>
                </Relationships>
                """);
            string continued = misaligned
                ? """<w:tc><w:tcPr><w:vMerge/></w:tcPr><w:p><w:r><w:t>保留源文本</w:t></w:r></w:p></w:tc><w:tc><w:p/></w:tc>"""
                : """<w:tc><w:tcPr><w:gridSpan w:val="2"/><w:vMerge/></w:tcPr><w:p/></w:tc>""";
            string rowProperties = unsupportedLayout ? """<w:trPr><w:trHeight w:val="400" w:hRule="exact"/></w:trPr>""" : "";
            string cellProperties = unsupportedLayout ? "<w:noWrap/>" : "";
            Add("word/document.xml", $"""
                <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
                  <w:body><w:p><w:r><w:t>样本</w:t></w:r></w:p>
                    <w:tbl><w:tblPr><w:tblW w:w="5400" w:type="dxa"/></w:tblPr>
                      <w:tblGrid><w:gridCol w:w="1800"/><w:gridCol w:w="1800"/><w:gridCol w:w="1800"/></w:tblGrid>
                      <w:tr>{rowProperties}
                        <w:tc><w:tcPr><w:gridSpan w:val="2"/><w:vMerge w:val="restart"/>{cellProperties}</w:tcPr><w:p><w:r><w:t>北区</w:t></w:r></w:p></w:tc>
                        <w:tc><w:p><w:r><w:t>0012</w:t></w:r></w:p></w:tc>
                      </w:tr>
                      <w:tr>{continued}<w:tc><w:p><w:r><w:t>0024</w:t></w:r></w:p></w:tc></w:tr>
                      <w:tr><w:tc><w:tcPr><w:gridSpan w:val="2"/><w:vMerge w:val="continue"/></w:tcPr><w:p/></w:tc>
                        <w:tc><w:p><w:r><w:t>0036</w:t></w:r></w:p></w:tc>
                      </w:tr>
                    </w:tbl><w:sectPr/>
                  </w:body>
                </w:document>
                """);

            void Add(string name, string content)
            {
                using var entry = new StreamWriter(archive.CreateEntry(name).Open(), new UTF8Encoding(false));
                entry.Write(content);
            }
        }
        result.Position = 0;
        return result;
    }
}
