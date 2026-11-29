using System.Collections.Immutable;
using System.IO.Compression;
using System.Numerics;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetCellDecorationTests
{
    private static readonly WorksheetCellColor Accent = new(WorksheetColorSource.Theme, Index: 4, Tint: .25);
    private static readonly WorksheetCellColor Green = new(WorksheetColorSource.Rgb, "#24594D");

    [Fact]
    public async Task NativeAndWorksFormatsKeepLineStylesPatternsAndThemeReferences()
    {
        var borders = Enum.GetValues<WorksheetBorderLine>();
        var patterns = Enum.GetValues<WorksheetFillPattern>().Where(pattern => pattern != WorksheetFillPattern.None).ToArray();
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        for (int index = 0; index < patterns.Length; index++)
        {
            var fill = new WorksheetPatternFill(patterns[index], Accent, new(WorksheetColorSource.Indexed, Index: 0));
            var edge = new WorksheetCellBorder(borders[index % borders.Length], Accent);
            cells.Add(new(index, 0), new("Style", Style: new() { PatternFill = fill, Borders = new(Right: edge, Diagonal: edge, DiagonalUp: true) }));
            cells.Add(new(index, 1), new("Repeated style", Style: cells[new(index, 0)].Style));
        }
        var sheet = Worksheet.Create("Styles") with { Cells = cells.ToImmutable() };
        var palette = new WorkbookCellPalette(WorkbookCellPalette.Default.ThemeColors.SetItem(4, "#3C6B98"), ["#E7F3F0"]);
        await using var source = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]) { CellPalette = palette });
        foreach (var format in new[] { EngineFormat.Works, EngineFormat.Xlsx })
        {
            using var bytes = new MemoryStream();
            await source.SaveCopyAsync(bytes, format);
            if (format == EngineFormat.Xlsx)
            {
                using var native = SpreadsheetDocument.Open(new MemoryStream(bytes.ToArray()), false);
                Assert.Empty(new OpenXmlValidator().Validate(native).Select(issue => issue.Description));
                using var archive = new ZipArchive(bytes, ZipArchiveMode.Read, leaveOpen: true);
                using var stylePart = archive.GetEntry("xl/styles.xml")!.Open();
                var root = XDocument.Load(stylePart).Root!;
                Assert.Single(root.Element(root.Name.Namespace + "fonts")!.Elements());
                Assert.Equal(borders.Length + 1, root.Element(root.Name.Namespace + "borders")!.Elements().Count());
                Assert.Equal(patterns.Length + 1, root.Element(root.Name.Namespace + "cellXfs")!.Elements().Count());
            }
            bytes.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("Styles" + DocumentStore.Extension(format)));
            Assert.DoesNotContain(reopened.Compatibility, notice => notice.Code == "XLS-FORMATTING");
            var book = ExcelSdk.GetDocument(reopened);
            Assert.Equal(palette.ThemeColors.ToArray(), book.CellPalette!.ThemeColors.ToArray());
            Assert.Equal(palette.IndexedColors.ToArray(), book.CellPalette.IndexedColors.ToArray());
            foreach (var (address, original) in sheet.Cells)
            {
                var style = book.Sheets[0].Cells[address].Style!;
                Assert.Equal(original.Style!.PatternFill, style.PatternFill);
                Assert.Equal(original.Style.Borders, style.Borders);
            }
        }
    }

    [Fact]
    public async Task SelectionChangesBothOwnersOfAnEdgeAndCanBeClearedUnderAllowedProtection()
    {
        var sheet = Worksheet.Create("Range") with
        {
            Protection = new(AllowFormatting: true),
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(new(1, 1), new("0.50", Style: new(Bold: true)))
        };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var range = new CellRange(new(1, 1), new(2, 2));
        var border = new WorksheetCellBorder(WorksheetBorderLine.Double, Green);
        var fill = new WorksheetPatternFill(WorksheetFillPattern.LightDown, Green, Accent);
        var edit = new ExcelCellDecoration(ExcelBorderPlacement.Outline | ExcelBorderPlacement.Inside, border, true, fill);
        Assert.True(ExcelSdk.SetCellDecoration(session, sheet.Id, range, edit).Changed);
        Assert.Equal(border, Style(0, 1)!.Borders!.Bottom);
        Assert.Equal(border, Style(1, 1)!.Borders!.Right);
        Assert.Equal(border, Style(1, 2)!.Borders!.Left);
        Assert.Equal(border, Style(2, 1)!.Borders!.Top);
        Assert.Equal(fill, Style(2, 2)!.PatternFill);
        Assert.True(Style(1, 1)!.Bold);
        Assert.True(session.Undo());
        Assert.Null(Style(0, 1));
        Assert.True(session.Redo());
        Assert.True(ExcelSdk.SetCellDecoration(session, sheet.Id, range, new(ExcelBorderPlacement.All, ChangeFill: true)).Changed);
        Assert.Null(Style(0, 1));
        Assert.Null(Style(2, 2));
        Assert.True(Style(1, 1)!.Bold);
        Assert.Null(Style(1, 1)!.Borders);
        Assert.Equal("0.50", ExcelSdk.GetDocument(session).Sheets[0].Cells[new(1, 1)].Input);
        CellStyle? Style(int row, int column) => ExcelSdk.GetDocument(session).Sheets[0].Cells.GetValueOrDefault(new(row, column))?.Style;
    }

    [Theory]
    [InlineData(.45f)]
    [InlineData(2.5f)]
    public void AdjacentEdgesDrawOneWinnerAndDoubleTracksRemainSeparate(float scale)
    {
        var doubleLine = new WorksheetCellBorder(WorksheetBorderLine.Double, Accent);
        var thin = new WorksheetCellBorder(WorksheetBorderLine.Thin, Green);
        var sheet = Worksheet.Create("Edges") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(new(0, 0), new("", Style: new() { Borders = new(Right: doubleLine) }))
                .Add(new(0, 1), new("", Style: new() { Borders = new(Left: thin) }))
        };
        var strokes = new List<(Vector2 Start, Vector2 End, string Color, float Width)>();
        WorksheetCellDecorationDrawing.Edges(sheet, [0], [0, 1], (_, column) => FixedPageRect.Create(column * 100, 0, 100, 30),
            WorkbookCellPalette.Default, scale, .7f, (start, end, color, width) => strokes.Add((start, end, color, width)));
        Assert.Equal(2, strokes.Count);
        Assert.All(strokes, line =>
        {
            Assert.Equal(WorkbookCellPalette.Default.Resolve(Accent), line.Color);
            Assert.Equal(line.Start.X, line.End.X);
        });
        Assert.True(strokes[0].Start.X > 100 && strokes[1].Start.X < 100 || strokes[1].Start.X > 100 && strokes[0].Start.X < 100);
        Assert.True(Math.Abs(strokes[0].Start.X - strokes[1].Start.X) > Math.Max(strokes[0].Width, strokes[1].Width));
    }

    [Fact]
    public async Task FixedPageUsesBothFillColorsAndTwoSeparatedBorderTracks()
    {
        var pattern = new WorksheetPatternFill(WorksheetFillPattern.LightVertical,
            new(WorksheetColorSource.Rgb, "#437F71"), new(WorksheetColorSource.Rgb, "#E8F5F1"));
        var border = new WorksheetCellBorder(WorksheetBorderLine.Double, new(WorksheetColorSource.Rgb, "#C72842"));
        var style = new CellStyle { PatternFill = pattern, Borders = new(Bottom: border) };
        var settings = new WorksheetPrintSettings { PrintArea = new(new(0, 0), new(0, 0)) };
        var sheet = Worksheet.Create("Output") with
        {
            PrintSettings = settings,
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(new(0, 0), new("Pattern", Style: style))
        };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        using var png = new MemoryStream();
        await session.RenderPagePngAsync(png, new PngPageOptions(Dpi: 192));
        var raster = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray()));
        double scale = 192d / 72;
        int left = (int)Math.Ceiling(settings.Margins.Left * 192), top = (int)Math.Ceiling(settings.Margins.Top * 192);
        int boundary = top + (int)Math.Round(WorksheetGridLayout.DefaultRowHeightPoints * scale);
        var colors = Enumerable.Range(left + 5, 38).Select(x => Pixel(x, top + 5)).ToArray();
        Assert.Contains(colors, color => color == (67, 127, 113));
        Assert.Contains(colors, color => color == (232, 245, 241));
        var lines = Enumerable.Range(boundary - 8, 17).Select(y => Pixel(left + 45, y))
            .Select(color => color.R >= 155 && color.G < 110 && color.B < 130).ToArray();
        Assert.Equal(2, Enumerable.Range(0, lines.Length).Count(index => lines[index] && (index == 0 || !lines[index - 1])));

        (int R, int G, int B) Pixel(int x, int y)
        {
            int offset = (y * raster.Width + x) * 4;
            return (raster.Pixels[offset], raster.Pixels[offset + 1], raster.Pixels[offset + 2]);
        }
    }
}
