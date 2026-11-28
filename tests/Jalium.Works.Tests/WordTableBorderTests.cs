using System.Collections.Immutable;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;
using static Jalium.Works.Engine.TextTableBorderEdges;

namespace Jalium.Works.Tests;

public sealed class WordTableBorderTests
{
    [Fact]
    public async Task ConditionalTableBordersAndOverridesShareEdgesThroughNativeAndWorksRoundTrips()
    {
        var (document, table) = MakeTable();
        await using var word = WordSdk.FromDocument(document);
        var outside = new TextTableBorder(Size: 16, Color: "#39635C");
        var inside = new TextTableBorder(Color: "#B8D1CF");
        var header = new TextTableBorder(TextTableBorderStyle.Double, 24, "#234968");
        var column = new TextTableBorder(TextTableBorderStyle.Dashed, 12, "#756684");
        var row = new TextTableBorder(Size: 8, Color: "#8B413F");
        var basis = new TextTableStyle("OrdersBase", "Orders base",
            Properties: new(TableBorders: new(outside, outside, outside, outside, inside, inside)));
        WordSdk.SetTableStyle(word, basis);
        WordSdk.SetTableStyle(word, new("Orders", "Orders", basis.Id)
        {
            Overrides =
            [
                new(TextTableStyleRegion.FirstRow, new(CellBorders: new(Bottom: header))),
                new(TextTableStyleRegion.FirstColumn, new(CellBorders: new(InsideHorizontal: column)))
            ]
        });
        WordSdk.ApplyTableStyle(word, table.Id, "Orders");
        WordSdk.SetTableLook(word, table.Id, TextTableLook.FirstRow | TextTableLook.FirstColumn);
        WordSdk.SetTableRowBorders(word, table.Id, 2, 2, new(Left: row));
        Assert.Equal(outside, Border(word, table, 0, 1, Top));
        Assert.Equal(header, Border(word, table, 0, 1, Bottom));
        Assert.Equal(header, Border(word, table, 1, 1, Top));
        Assert.Equal(column, Border(word, table, 1, 0, Bottom));
        Assert.Equal(inside, Border(word, table, 1, 1, Bottom));
        Assert.Equal(row, Border(word, table, 2, 0, Left));

        var amber = new TextTableBorder(Size: 20, Color: "#B47829");
        var red = new TextTableBorder(Size: 8, Color: "#C85062");
        var leftCell = new CellAddress(1, 1);
        WordSdk.SetTableCellBorders(word, table.Id, new(leftCell, leftCell), Right, red);
        WordSdk.SetTableCellBorders(word, table.Id, new(new(1, 2), new(1, 2)), Left, amber);
        Assert.Equal(amber, Border(word, table, 1, 1, Right));
        Assert.Equal(amber, Border(word, table, 1, 2, Left));
        WordSdk.SetTableCellBorders(word, table.Id, new(leftCell, leftCell), Right, TextTableBorder.Nil);
        Assert.Null(Border(word, table, 1, 1, Right));
        Assert.Null(Border(word, table, 1, 2, Left));
        Assert.True(word.Undo());
        Assert.Equal(amber, Border(word, table, 1, 2, Left));
        Assert.True(word.Redo());
        WordSdk.SetTableCellBorders(word, table.Id, new(leftCell, leftCell), Right, TextTableBorder.None);
        Assert.Equal(amber, Border(word, table, 1, 1, Right));
        var diagonal = new TextTableBorder(TextTableBorderStyle.DotDash, 16, "#8F4653");
        WordSdk.SetTableCellBorders(word, table.Id, new(new(2, 2), new(2, 2)), DiagonalDown, diagonal);

        foreach (var (format, name) in new[] { (Format.Docx, "borders.docx"), (Format.Works, "borders.jwork") })
        {
            using var bytes = new MemoryStream();
            await word.SaveCopyAsync(bytes, format);
            bytes.Position = 0;
            if (format == Format.Docx)
            {
                using var native = WordprocessingDocument.Open(bytes, false);
                var issues = new OpenXmlValidator().Validate(native).Select(error => error.Description).ToArray();
                Assert.True(issues.Length == 0, string.Join('\n', issues));
            }
            bytes.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(bytes, new(name));
            Assert.DoesNotContain(reopened.Compatibility, notice => notice.Code is "DOC-TABLE-LAYOUT" or "DOC-TABLE-STYLE");
            Assert.Equal(header, Border(reopened, table, 0, 1, Bottom));
            Assert.Equal(column, Border(reopened, table, 1, 0, Bottom));
            Assert.Equal(row, Border(reopened, table, 2, 0, Left));
            Assert.Equal(amber, Border(reopened, table, 1, 1, Right));
            Assert.Equal(diagonal, Border(reopened, table, 2, 2, DiagonalDown));
            var snapshot = reopened.GetSnapshot();
            using var png = new MemoryStream();
            await DocumentOutput.RenderPagePngAsync(snapshot, png, new PngPageOptions(Dpi: 144));
            var raster = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray()));
            Assert.Collection(HorizontalBands(raster, header, minimumPixels: 100),
                first => Assert.InRange(first, 5, 6), second => Assert.InRange(second, 5, 6));
            Assert.True(Pixels(raster, row) > 20);
            Assert.True(Pixels(raster, diagonal) > 20);
            var pdf = await DocumentOutput.RenderPdfAsync(snapshot, "Orders");
            Assert.Equal(1, Assert.Single(await DocumentOutput.FindPdfAsync([.. pdf.Bytes], "Item22")).Count);
        }
    }

    [Fact]
    public async Task MergedSelectionUsesPhysicalEdgesAndBorderlessDocxStaysBorderless()
    {
        var (document, table) = MakeTable();
        table = table with { Design = new(UseDefaultGrid: false) };
        document = document with { Tables = [table] };
        await using var word = WordSdk.FromDocument(document);
        WordSdk.MergeTableCells(word, table.Id, new(new(0, 0), new(0, 1)));
        WordSdk.MergeTableCells(word, table.Id, new(new(1, 0), new(2, 0)));
        Assert.Empty(WordSdk.InspectTableCellBorders(word, table.Id, new(0, 0)));
        using var borderless = new MemoryStream();
        await word.SaveCopyAsync(borderless, Format.Docx);
        borderless.Position = 0;
        await using var imported = await WordSdk.OpenAsync(borderless, new("borderless.docx"));
        Assert.Empty(WordSdk.InspectTableCellBorders(imported, table.Id, new(1, 2)));

        var teal = new TextTableBorder(Size: 16, Color: "#22716C");
        var rust = new TextTableBorder(TextTableBorderStyle.Double, 28, "#B04234");
        WordSdk.SetTableCellBorders(imported, table.Id, new(new(2, 0), new(2, 0)), Outline, teal);
        WordSdk.SetTableCellBorders(imported, table.Id, new(new(1, 1), new(1, 1)), Top | Left, rust);
        var horizontal = WordSdk.InspectTableCellBorders(imported, table.Id, new(0, 1));
        Assert.Collection(horizontal.Where(segment => segment.Edge == Bottom),
            first => Assert.Equal(new(Bottom, 0, 1, teal), first),
            second => Assert.Equal(new(Bottom, 1, 2, rust), second));
        var vertical = WordSdk.InspectTableCellBorders(imported, table.Id, new(2, 0));
        Assert.Collection(vertical.Where(segment => segment.Edge == Right),
            first => Assert.Equal(new(Right, 1, 2, rust), first),
            second => Assert.Equal(new(Right, 2, 3, teal), second));
        WordSdk.SetTableCellBorders(imported, table.Id, new(new(1, 0), new(1, 0)), Outline, null);
        var model = WordSdk.GetTable(imported, table.Id);
        Assert.Null(model.Rows[1].Cells[0].Borders);
        Assert.Null(model.Rows[2].Cells[0].Borders);
        Assert.Null(Border(imported, table, 2, 0, Bottom));
        WordSdk.SetTableCellBorders(imported, table.Id, new(new(2, 0), new(2, 0)), Bottom, teal);
        WordSdk.SplitTableCell(imported, table.Id, new(2, 0));
        Assert.Null(Border(imported, table, 1, 0, Bottom));
        Assert.Equal(teal, Border(imported, table, 2, 0, Bottom));
        WordSdk.MergeTableCells(imported, table.Id, new(new(1, 0), new(2, 0)));
        Assert.Equal(teal, Border(imported, table, 1, 0, Bottom));
    }

    [Fact]
    public async Task RepeatedHeadersKeepBothStrokesOfTheirSharedBorder()
    {
        var anchor = TextParagraph.Create("Shipments");
        var header = new TextTableBorder(TextTableBorderStyle.Double, 24, "#24665C");
        var rows = Enumerable.Range(0, 12).Select(index => new TextTableRow(Guid.NewGuid(),
            [new(Guid.NewGuid(), [TextParagraph.Create($"Receipt{index:00}")]), TextTableCell.Create()], Header: index == 0)).ToImmutableArray();
        var table = new TextTable(Guid.NewGuid(), anchor.Id, [105, 105], rows);
        var document = new TextDocument(Guid.NewGuid(), [anchor], new(270, 136, 18, 18, 18, 18)) { Tables = [table] };
        await using var word = WordSdk.FromDocument(document);
        WordSdk.SetTableCellBorders(word, table.Id, new(new(0, 0), new(0, 1)), Bottom, header);
        var snapshot = word.GetSnapshot();
        var pdf = await DocumentOutput.RenderPdfAsync(snapshot, "Shipments");
        Assert.True(pdf.PageCount >= 3);
        Assert.Equal(1, Assert.Single(await DocumentOutput.FindPdfAsync([.. pdf.Bytes], "Receipt00")).Count);
        using var png = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(snapshot, png, new PngPageOptions(PageNumber: 2, Dpi: 144));
        var raster = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray()));
        Assert.Collection(HorizontalBands(raster, header, 150),
            top => Assert.InRange(top, 5, 6), bottom => Assert.InRange(bottom, 5, 6));
    }

    private static TextTableBorder? Border(WorksSession session, TextTable table, int row, int column, TextTableBorderEdges edge) =>
        WordSdk.InspectTableCellBorders(session, table.Id, new(row, column)).SingleOrDefault(segment => segment.Edge == edge).Border;

    private static (TextDocument Document, TextTable Table) MakeTable()
    {
        var anchor = TextParagraph.Create("Order ledger");
        var rows = Enumerable.Range(0, 3).Select(row => new TextTableRow(Guid.NewGuid(),
            [.. Enumerable.Range(0, 3).Select(column => new TextTableCell(Guid.NewGuid(), [TextParagraph.Create($"Item{row}{column}")]))]))
            .ToImmutableArray();
        var table = new TextTable(Guid.NewGuid(), anchor.Id, [80, 100, 90], rows);
        return (new TextDocument(Guid.NewGuid(), [anchor], new(340, 290, 24, 24, 24, 24)) { Tables = [table] }, table);
    }

    private static int Pixels(DecodedRaster image, TextTableBorder border)
    {
        uint rgb = Convert.ToUInt32(border.Color![1..], 16);
        int count = 0;
        for (int index = 0; index < image.Pixels.Length; index += 4)
            if (Matches(image.Pixels, index, rgb)) count++;
        return count;
    }

    private static IEnumerable<int> HorizontalBands(DecodedRaster image, TextTableBorder border, int minimumPixels)
    {
        uint rgb = Convert.ToUInt32(border.Color![1..], 16);
        int width = 0;
        for (int row = 0; row < image.Height; row++)
        {
            int count = 0;
            for (int column = 0; column < image.Width; column++)
                if (Matches(image.Pixels, (row * image.Width + column) * 4, rgb)) count++;
            if (count >= minimumPixels) width++;
            else if (width > 0)
            {
                yield return width;
                width = 0;
            }
        }
        if (width > 0) yield return width;
    }

    private static bool Matches(byte[] pixels, int index, uint rgb) =>
        pixels[index] == (byte)(rgb >> 16) && pixels[index + 1] == (byte)(rgb >> 8) &&
        pixels[index + 2] == (byte)rgb && pixels[index + 3] == 255;
}
