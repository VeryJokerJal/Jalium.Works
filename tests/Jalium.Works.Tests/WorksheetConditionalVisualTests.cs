using System.Collections.Immutable;
using System.Globalization;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using SkiaSharp;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetConditionalVisualTests
{
    [Fact]
    public async Task HighlightsUsePercentilesSignedBarsAndExactIconCutoffs()
    {
        var sheet = Sheet();
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var calculated = await session.CalculateAsync(sheet.Id, new(default, new(6, 2)));
        var cells = calculated.Cells.ToDictionary(cell => cell.Address);
        Assert.Equal("#FF2020", cells[new(0, 0)].DisplayStyle?.Fill);
        Assert.Equal("#FFFFFF", cells[new(1, 0)].DisplayStyle?.Fill);
        Assert.Equal("#90BFAC", cells[new(2, 0)].DisplayStyle?.Fill);
        Assert.Equal("#207F59", cells[new(3, 0)].DisplayStyle?.Fill);
        Assert.Equal(0.2, cells[new(0, 1)].DataBar!.Axis!.Value, precision: 9);
        Assert.Equal(0, cells[new(0, 1)].DataBar!.Start, precision: 9);
        Assert.Equal(0.6, cells[new(2, 1)].DataBar!.End, precision: 9);
        Assert.Equal("#C44746", cells[new(0, 1)].DataBar!.Color);
        Assert.False(cells[new(0, 1)].DataBar!.ShowValue);
        Assert.Equal(2, cells[new(1, 2)].Icon!.Level);
        Assert.Equal(1, cells[new(2, 2)].Icon!.Level);
        Assert.Equal(0, cells[new(3, 2)].Icon!.Level);
        foreach (int row in new[] { 4, 5, 6 })
        {
            Assert.Null(cells[new(row, 0)].DisplayStyle);
            Assert.Null(cells[new(row, 1)].DataBar);
            Assert.Null(cells[new(row, 2)].Icon);
        }

        session.ApplyCommands(new(session.DocumentId, 0, Guid.NewGuid(), "test",
            [new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(3, 1), Number(300)))]));
        var edited = await session.CalculateAsync(sheet.Id, new(new(2, 1), new(2, 1)));
        Assert.Equal(50.0 / 350, edited.Cells[0].DataBar!.Axis!.Value, precision: 9);
    }

    [Fact]
    public async Task RulesRemainNativeInXlsxAndPreserveStableIdsInBothFormats()
    {
        var sheet = Sheet();
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        foreach (var format in new[] { EngineFormat.Xlsx, EngineFormat.Works })
        {
            using var output = new MemoryStream();
            await session.SaveCopyAsync(output, format);
            if (format == EngineFormat.Xlsx)
            {
                using var copy = new MemoryStream(output.ToArray());
                using var file = SpreadsheetDocument.Open(copy, false);
                Assert.Empty(new OpenXmlValidator().Validate(file));
            }
            output.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(output, new WorksOpenOptions("scores" + DocumentStore.Extension(format)));
            Assert.Empty(reopened.Compatibility);
            var roundTrip = ExcelSdk.GetDocument(reopened).Sheets[0].ConditionalFormats;
            Assert.Equal(sheet.ConditionalFormats.Select(rule => rule.Id), roundTrip.Select(rule => rule.Id));
            Assert.Equal(Assert.IsType<ColorScaleCondition>(sheet.ConditionalFormats[0].Condition).Stops,
                Assert.IsType<ColorScaleCondition>(roundTrip[0].Condition).Stops.ToArray());
            Assert.Equal(sheet.ConditionalFormats[1].Condition, roundTrip[1].Condition);
            var icons = Assert.IsType<IconSetCondition>(roundTrip[2].Condition);
            Assert.True(icons.Reverse);
            Assert.Equal(WorksheetIconSet.Arrows, icons.Set);
            Assert.False(icons.Thresholds[1].Inclusive);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BothPrintLayoutsPaintTheSameConditionalColors(bool configured)
    {
        var sheet = Sheet();
        if (configured) sheet = sheet with { PrintSettings = new WorksheetPrintSettings() };
        var state = new DocumentSnapshot(0, new WorkbookDocument(Guid.NewGuid(), [sheet]));
        using var png = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(state, png, new PngPageOptions(Dpi: 72));
        using var pixels = SKBitmap.Decode(png.ToArray());
        Assert.Contains(new SKColor(0xC4, 0x47, 0x46), pixels.Pixels);
        Assert.Contains(new SKColor(0x60, 0xA7, 0xC4), pixels.Pixels);
        Assert.Contains(new SKColor(0xFF, 0x20, 0x20), pixels.Pixels);
        Assert.DoesNotContain(new SKColor(0x20, 0x7F, 0x59), pixels.Pixels);
    }

    private static Worksheet Sheet()
    {
        WorksheetConditionalThreshold minimum = new(WorksheetThresholdKind.Minimum), maximum = new(WorksheetThresholdKind.Maximum);
        var data = new Cell[] { Number(-50), Number(0), Number(100), Number(200), new("文字", CellValueKind.Text),
            new("#N/A", CellValueKind.Error) };
        var cells = Enumerable.Range(0, 3).SelectMany(column => data.Select((value, row) =>
            KeyValuePair.Create(new CellAddress(row, column), value))).ToImmutableDictionary();
        return Worksheet.Create("Scores") with
        {
            Cells = cells,
            ManuallyHiddenRows = [3],
            ConditionalFormats =
            [
                ForColumn(0, new ColorScaleCondition([new(minimum, "#FF2020"),
                    new(new(WorksheetThresholdKind.Percentile, 100d / 3), "#FFFFFF"), new(maximum, "#207F59")])),
                ForColumn(1, new DataBarCondition(minimum, maximum, "#60A7C4", 0, 100, ShowValue: false)),
                ForColumn(2, new IconSetCondition(WorksheetIconSet.Arrows,
                    [new(WorksheetThresholdKind.Number, -50), new(WorksheetThresholdKind.Number, 0, Inclusive: false),
                     new(WorksheetThresholdKind.Number, 150)], Reverse: true))
            ]
        };
    }

    private static WorksheetConditionalFormat ForColumn(int column, WorksheetCondition condition)
        => new(Guid.NewGuid(), [new(new(0, column), new(6, column))], condition, new());

    private static Cell Number(int value) => new(value.ToString(CultureInfo.InvariantCulture), CellValueKind.Number);
}
