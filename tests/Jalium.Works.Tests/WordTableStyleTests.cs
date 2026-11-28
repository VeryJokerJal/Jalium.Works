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

public sealed class WordTableStyleTests
{
    [Fact]
    public async Task NamedTableStylesFollowTheirBaseAndKeepDirectFormattingThroughExport()
    {
        var (document, table) = MakeTable();
        await using var word = WordSdk.FromDocument(document);
        var basis = new TextTableStyle("InventoryBase", "Inventory base", Properties: new(TableFill: "#F9FAF7"),
            RowBandSize: 2)
        {
            Overrides =
            [
                new(TextTableStyleRegion.WholeTable, new(Text: new(Color: "#203B32"))),
                Region(TextTableStyleRegion.FirstRow, "#295245", new(Color: "#FFFFFF", Bold: true)),
                Region(TextTableStyleRegion.LastRow, "#D9EEE1"),
                Region(TextTableStyleRegion.FirstColumn, "#CFE9E1"),
                Region(TextTableStyleRegion.OddRows, "#EEF5F0"),
                Region(TextTableStyleRegion.EvenRows, "#F4EFE2"),
                Region(TextTableStyleRegion.OddColumns, "#EAF0FA"),
                Region(TextTableStyleRegion.TopLeft, "#233E55")
            ]
        };
        var local = new TextTableStyle("Inventory", "Inventory", basis.Id)
        {
            Overrides = [Region(TextTableStyleRegion.OddRows, "#F1F7F2")]
        };
        WordSdk.SetTableStyle(word, basis);
        WordSdk.SetTableStyle(word, local);
        WordSdk.ApplyTableStyle(word, table.Id, local.Id);
        var look = TextTableLook.FirstRow | TextTableLook.LastRow | TextTableLook.FirstColumn |
                   TextTableLook.BandedRows | TextTableLook.BandedColumns;
        WordSdk.SetTableLook(word, table.Id, look);
        WordSdk.SetTableCellShading(word, table.Id, new(new(1, 1), new(1, 1)), "#E8D8F2");
        WordSdk.SetTableCellShading(word, table.Id, new(new(2, 0), new(2, 0)), "auto");
        Assert.Equal("#233E55", Fill(word, table, 0, 0));
        Assert.Equal("#295245", Fill(word, table, 0, 1));
        Assert.Equal("#E8D8F2", Fill(word, table, 1, 1));
        Assert.Equal("auto", Fill(word, table, 2, 0));
        Assert.Equal("#EAF0FA", Fill(word, table, 3, 1));
        Assert.Equal("#D9EEE1", Fill(word, table, 5, 1));
        Assert.True(WordSdk.GetEffectiveRunFormat(word, table.Rows[0].Cells[1].Paragraphs[0].Id, 0).Bold);
        Assert.Equal("#FFFFFF", WordSdk.GetEffectiveRunFormat(word, table.Rows[0].Cells[1].Paragraphs[0].Id, 0).Color);
        Assert.Equal("#D04042", WordSdk.GetEffectiveRunFormat(word, table.Rows[0].Cells[0].Paragraphs[0].Id, 0).Color);

        WordSdk.SetTableLook(word, table.Id, look & ~TextTableLook.BandedColumns);
        Assert.Equal("#F1F7F2", Fill(word, table, 2, 1));
        Assert.Equal("#F4EFE2", Fill(word, table, 3, 1));
        WordSdk.SetTableStyle(word, basis with { Overrides = basis.Overrides.SetItem(1,
            Region(TextTableStyleRegion.FirstRow, "#345B79", new(Color: "#FFFFFF", Bold: true))) });
        Assert.Equal("#345B79", Fill(word, table, 0, 1));
        Assert.Equal("#E8D8F2", Fill(word, table, 1, 1));
        Assert.True(word.Undo());
        Assert.Equal("#295245", Fill(word, table, 0, 1));
        Assert.True(word.Redo());
        Assert.Equal("#345B79", Fill(word, table, 0, 1));
        Assert.Equal("#F1F7F2", WordSdk.CopyTable(word, table.Id).Rows[2].Cells[1].Style?.Fill);

        foreach (var (format, name) in new[] { (Format.Docx, "styled.docx"), (Format.Works, "styled.jwork") })
        {
            using var saved = new MemoryStream();
            await word.SaveCopyAsync(saved, format);
            if (format == Format.Docx)
            {
                saved.Position = 0;
                using var native = WordprocessingDocument.Open(saved, false);
                var issues = new OpenXmlValidator().Validate(native).Select(error => error.Description).ToArray();
                Assert.True(issues.Length == 0, string.Join('\n', issues));
            }
            saved.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(saved, new(name));
            Assert.Equal(local.Id, WordSdk.GetTable(reopened, table.Id).Design?.StyleId);
            Assert.Equal(basis.Id, WordSdk.GetTableStyles(reopened)?.Styles.Single(style => style.Id == local.Id).BasedOn);
            Assert.Equal("#345B79", Fill(reopened, table, 0, 1));
            Assert.Equal("#F1F7F2", Fill(reopened, table, 2, 1));
            Assert.Equal("auto", Fill(reopened, table, 2, 0));
            Assert.Equal("#203B32", WordSdk.GetEffectiveRunFormat(reopened, table.Rows[1].Cells[1].Paragraphs[0].Id, 0).Color);
            Assert.DoesNotContain(reopened.Compatibility, item => item.Code == "DOC-TABLE-STYLE");
            var snapshot = reopened.GetSnapshot();
            var pdf = await DocumentOutput.RenderPdfAsync(snapshot, "Inventory styling");
            Assert.Equal(1, Assert.Single(await DocumentOutput.FindPdfAsync([.. pdf.Bytes], "Item51")).Count);
            using var png = new MemoryStream();
            await DocumentOutput.RenderPagePngAsync(snapshot, png, new PngPageOptions(Dpi: 72));
            var raster = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray()));
            Assert.True(HasColor(raster, [52, 91, 121, 255]));
            Assert.True(HasColor(raster, [232, 216, 242, 255]));
        }
    }

    [Theory]
    [InlineData(null, "#FFFFFF")]
    [InlineData("0", "#FFFFFF")]
    [InlineData("1", "#EEF3F9")]
    public async Task ImportedTableLookPrefersNativeFlagsAndKeepsWordBandSizes(string? rowBandSize, string expectedFill)
    {
        var (document, table) = MakeTable();
        await using var author = WordSdk.FromDocument(document);
        WordSdk.ApplyTableStylePreset(author, table.Id, WordTableStylePreset.Harbor);
        Assert.Equal("#2D506D", Fill(author, table, 0, 1));
        Assert.True(author.Undo());
        Assert.Null(WordSdk.GetTableStyles(author));
        Assert.True(author.Redo());
        WordSdk.SetTableBandSizes(author, table.Id, 0, null);
        Assert.Equal("#FFFFFF", Fill(author, table, 1, 1));
        Assert.True(author.Undo());
        using var file = new MemoryStream();
        await author.SaveCopyAsync(file, Format.Docx);
        using (var archive = new ZipArchive(file, ZipArchiveMode.Update, leaveOpen: true))
        {
            UpdatePart(archive, "word/document.xml", (xml, w) =>
            {
                var look = Assert.Single(xml.Descendants(w + "tblLook"));
                Assert.Equal("0420", (string?)look.Attribute(w + "val"));
                look.ReplaceAttributes(new XAttribute(w + "val", "03A0"), new XAttribute(w + "firstRow", "on"),
                    new XAttribute(w + "lastRow", "on"), new XAttribute(w + "noVBand", "on"));
            });
            UpdatePart(archive, "word/styles.xml", (xml, w) =>
            {
                var size = Assert.Single(xml.Descendants(w + "tblStyleRowBandSize"));
                Assert.Equal("1", (string?)size.Attribute(w + "val"));
                if (rowBandSize is null) size.Remove();
                else size.SetAttributeValue(w + "val", rowBandSize);
            });
        }
        file.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(file, new("external-table-style.docx"));
        var model = WordSdk.GetTable(reopened, table.Id);
        Assert.Equal(TextTableLook.FirstRow | TextTableLook.LastRow | TextTableLook.BandedRows, model.Design?.Look);
        Assert.Equal("#2D506D", Fill(reopened, table, 0, 1));
        Assert.Equal(expectedFill, Fill(reopened, table, 1, 1));
        Assert.Equal("#E1ECF5", Fill(reopened, table, 5, 1));
        if (rowBandSize == "1")
        {
            WordSdk.ApplyTableStylePreset(reopened, table.Id, WordTableStylePreset.Harbor);
            Assert.Single(WordSdk.GetTableStyles(reopened)!.Styles);
        }
    }

    private static void UpdatePart(ZipArchive archive, string part, Action<XDocument, XNamespace> update)
    {
        var entry = archive.GetEntry(part)!;
        XDocument xml;
        using (var input = entry.Open()) xml = XDocument.Load(input);
        update(xml, xml.Root!.Name.Namespace);
        entry.Delete();
        using var output = archive.CreateEntry(part).Open();
        xml.Save(output);
    }

    private static TextTableStyleOverride Region(TextTableStyleRegion region, string fill, TextStyleProperties? text = null) =>
        new(region, new(CellFill: fill, Text: text));

    private static string? Fill(Jalium.Works.Sdk.WorksSession word, TextTable table, int row, int column) =>
        WordSdk.InspectTableCellStyle(word, table.Id, new(row, column)).Fill;

    private static bool HasColor(DecodedRaster raster, ReadOnlySpan<byte> color)
    {
        for (int index = 0; index < raster.Pixels.Length; index += 4)
            if (raster.Pixels.AsSpan(index, 4).SequenceEqual(color)) return true;
        return false;
    }

    private static (TextDocument Document, TextTable Table) MakeTable()
    {
        var anchor = TextParagraph.Create("Inventory");
        var rows = Enumerable.Range(0, 6).Select(row => new TextTableRow(Guid.NewGuid(),
            [.. Enumerable.Range(0, 3).Select(column => new TextTableCell(Guid.NewGuid(),
            [
                new TextParagraph(Guid.NewGuid(),
                [new TextRun($"Item{row}{column}", row == 0 && column == 0 ? new TextFormat(Color: "#D04042") : new TextFormat())])
            ]))])).ToImmutableArray();
        var table = new TextTable(Guid.NewGuid(), anchor.Id, [71, 83, 92], rows);
        return (new TextDocument(Guid.NewGuid(), [anchor], new(340, 250, 24, 24, 24, 24)) { Tables = [table] }, table);
    }
}
