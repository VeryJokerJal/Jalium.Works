using System.Collections.Immutable;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;
using PdfDocument = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class WorksheetMergedRowHeightTests
{
    [Fact]
    public async Task WrappedVerticalMergeKeepsVisibleHeightInTheSdkPrintAndNativeFiles()
    {
        var anchor = new CellAddress(0, 0);
        var merge = new CellRange(anchor, new(3, 0));
        var afterMerge = new CellAddress(4, 0);
        var control = new CellAddress(5, 0);
        var print = new WorksheetPrintSettings
        {
            Paper = WorksheetPaperSize.Letter,
            Margins = new(.5, .5, .5, .5),
            PrintArea = new(anchor, afterMerge)
        };
        var wrapped = new Cell(
            "OPEN\n项目 Quarter\nhttps://example.test/reports/executive/quarter/budget/region/quarterly-summary\nCLOSE",
            Style: new CellStyle
            {
                WrapText = true, VerticalAlignment = CellVerticalAlignment.Top, FontFamily = "Jalium Missing Fixture Family"
            });
        var sheet = new Worksheet(Guid.NewGuid(), "Merged row heights", ImmutableDictionary<CellAddress, Cell>.Empty
            .Add(anchor, wrapped)
            .Add(afterMerge, new("FOLLOWING", Style: new CellStyle { VerticalAlignment = CellVerticalAlignment.Top }))
            .Add(control, wrapped))
        {
            Merges = [new(Guid.NewGuid(), merge)],
            ColumnWidths = ImmutableDictionary<int, double>.Empty.Add(0, 13),
            RowHeights = ImmutableDictionary<int, double>.Empty.Add(1, 24),
            ManuallyHiddenRows = [2],
            PrintSettings = print
        };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));

        var original = Measure(session, sheet.Id, merge);
        Assert.Equal(WorksheetGridLayout.DefaultRowHeightPoints, original[0]);
        Assert.Equal(24, original[1]);
        Assert.Equal(0, original[2]);
        Assert.True(original[3] > WorksheetGridLayout.DefaultRowHeightPoints);
        double visibleHeight = original.Sum();
        Assert.Equal(ExcelSdk.GetEffectiveRowHeight(session, sheet.Id, control.Row), visibleHeight, 5);
        Assert.Equal(original, Measure(session, sheet.Id, merge));

        Assert.True(ExcelSdk.SetColumnWidth(session, sheet.Id, WorksheetSelection.Single(merge), 100).Changed);
        Assert.True(Measure(session, sheet.Id, merge).Sum() < visibleHeight);
        Assert.True(session.Undo());
        Assert.Equal(original, Measure(session, sheet.Id, merge));

        var pdf = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Merged row heights");
        Assert.Equal(1, pdf.PageCount);
        using (var rendered = PdfDocument.Open(pdf.Bytes))
        {
            var page = rendered.GetPage(1);
            var words = page.GetWords().ToArray();
            var lastLine = Assert.Single(words, word => word.Text == "CLOSE");
            var following = Assert.Single(words, word => word.Text == "FOLLOWING");
            double rowBoundary = page.Height - print.Margins.Top * 72 - visibleHeight;
            Assert.True(lastLine.BoundingBox.Bottom > rowBoundary);
            Assert.True(following.BoundingBox.Top <= rowBoundary + .1);
        }

        foreach (var format in new[] { EngineFormat.Xlsx, EngineFormat.Works })
        {
            using var bytes = new MemoryStream();
            await session.SaveCopyAsync(bytes, format);
            if (format == EngineFormat.Xlsx)
            {
                using var native = SpreadsheetDocument.Open(new MemoryStream(bytes.ToArray()), false);
                Assert.Empty(new OpenXmlValidator().Validate(native).Select(issue => issue.Description));
            }
            bytes.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(bytes, new("merged" + DocumentStore.Extension(format)));
            var restored = Assert.Single(ExcelSdk.GetDocument(reopened).Sheets);
            Assert.Equal(merge, Assert.Single(restored.Merges).Range);
            Assert.Equal(KeyValuePair.Create(1, 24d), Assert.Single(restored.RowHeights));
            Assert.Equal([2], restored.ManuallyHiddenRows.ToArray());
            Assert.Equal(original, Measure(reopened, restored.Id, merge));
        }
    }

    [Theory]
    [InlineData(32, false)]
    [InlineData(64, true)]
    public async Task TallMergedTextContinuesGrowingEarlierAutomaticRowsAfterTheLastRowReachesItsHeightLimit(int lines, bool exceedsCapacity)
    {
        var anchor = new CellAddress(0, 0);
        var merge = new CellRange(anchor, new(2, 0));
        var neighboringAnchor = new CellAddress(1, 1);
        var neighboringMerge = new CellRange(neighboringAnchor, new(3, 1));
        var text = string.Join('\n', Enumerable.Range(1, lines).Select(index => $"S{index:D2}"));
        var sheet = new Worksheet(Guid.NewGuid(), "Height limits", ImmutableDictionary<CellAddress, Cell>.Empty
            .Add(anchor, new(text, Style: new CellStyle { WrapText = true, PointSize = 15, FontFamily = "Arial" }))
            .Add(neighboringAnchor, new("Vertical quarterly report", Style: new CellStyle { TextRotation = 90 })))
        {
            Merges = [new(Guid.NewGuid(), merge), new(Guid.NewGuid(), neighboringMerge)],
            RowHeights = ImmutableDictionary<int, double>.Empty.Add(1, 30)
        };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));

        var heights = Measure(session, sheet.Id, merge);
        double glyphHeight = ExcelSdk.GetCellFontReport(session, sheet.Id, anchor).RequiredHeightPoints;
        Assert.True(glyphHeight > 409 + 30 + WorksheetGridLayout.DefaultRowHeightPoints);
        Assert.InRange(heights[0], WorksheetGridLayout.DefaultRowHeightPoints + .01, 409);
        Assert.Equal(30, heights[1]);
        Assert.Equal(409, heights[2], 5);
        const double capacity = 409 + 30 + 409;
        Assert.Equal(exceedsCapacity, glyphHeight > capacity);
        double visibleHeight = Math.Min(glyphHeight, capacity);
        Assert.InRange(heights.Sum(), visibleHeight - .001, visibleHeight + WorksheetGridLayout.PointsPerPixel + .001);
        double neighborGlyphHeight = ExcelSdk.GetCellFontReport(session, sheet.Id, neighboringAnchor).RequiredHeightPoints;
        Assert.True(neighborGlyphHeight > 30 + 2 * WorksheetGridLayout.DefaultRowHeightPoints);
        Assert.True(Measure(session, sheet.Id, neighboringMerge).Sum() >= neighborGlyphHeight);
        Assert.Equal(WorksheetGridLayout.DefaultRowHeightPoints, ExcelSdk.GetEffectiveRowHeight(session, sheet.Id, 3));
    }

    private static double[] Measure(WorksSession session, Guid sheetId, CellRange span) =>
        Enumerable.Range(span.Top, span.Bottom - span.Top + 1)
            .Select(row => ExcelSdk.GetEffectiveRowHeight(session, sheetId, row)).ToArray();
}
