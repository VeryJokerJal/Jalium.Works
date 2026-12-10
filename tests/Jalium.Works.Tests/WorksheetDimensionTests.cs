using System.Collections.Immutable;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetDimensionTests
{
    [Fact]
    public async Task AutoFitUsesSparseDisplayedValuesAndKeepsSizesThroughNativeAndWorksRoundTrips()
    {
        var sheet = new Worksheet(Guid.NewGuid(), "Sizes", ImmutableDictionary<CellAddress, Cell>.Empty
            .Add(new(0, 0), new("OK"))
            .Add(new(CellAddress.RowCount - 1, 0), new("Archived consolidated figures which use the widest value in the column"))
            .Add(new(1, 1), new("=SEQUENCE(1,2,1,100000000001)"))
            .Add(new(3, 3), new("Keep a wrapped heading inside the current width", Style: new CellStyle { WrapText = true }))
            .Add(new(4, 4), new("A merged caption must not determine either individual column width")))
        {
            ManuallyHiddenRows = [CellAddress.RowCount - 1],
            ColumnWidths = ImmutableDictionary<int, double>.Empty.Add(0, 12).Add(2, 8).Add(3, 12).Add(4, 16).Add(6, 23),
            Merges = [new(Guid.NewGuid(), new(new(4, 4), new(4, 5)))]
        };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var all = WorksheetSelection.Single(new(default, new(CellAddress.RowCount - 1, CellAddress.ColumnCount - 1)));
        Assert.True(ExcelSdk.AutoFitColumns(session, sheet.Id, all).Changed);
        var sized = ExcelSdk.GetDocument(session).Sheets[0];
        Assert.True(sized.ColumnWidths[0] > 30);
        Assert.True(ExcelSdk.GetEffectiveColumnWidth(session, sheet.Id, 2) > 65);
        Assert.Equal(84, ExcelSdk.GetEffectiveColumnWidth(session, sheet.Id, 3));
        Assert.Equal(16, sized.ColumnWidths[4]);
        Assert.False(sized.ColumnWidths.ContainsKey(5));
        Assert.Equal(23, sized.ColumnWidths[6]);
        Assert.Equal(sheet.ManuallyHiddenRows, sized.ManuallyHiddenRows);
        Assert.Equal(sheet.Cells, sized.Cells);

        Assert.True(session.Undo());
        Assert.Equal(12, ExcelSdk.GetDocument(session).Sheets[0].ColumnWidths[0]);
        Assert.True(session.Redo());
        Assert.False(ExcelSdk.AutoFitColumns(session, sheet.Id, all).Changed);

        foreach (var format in new[] { EngineFormat.Xlsx, EngineFormat.Works })
        {
            using var bytes = new MemoryStream();
            await session.SaveCopyAsync(bytes, format);
            if (format == EngineFormat.Xlsx)
            {
                using var package = SpreadsheetDocument.Open(new MemoryStream(bytes.ToArray()), false);
                Assert.Empty(new OpenXmlValidator().Validate(package).Select(issue => issue.Description));
            }
            bytes.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("sized" + DocumentStore.Extension(format)));
            var saved = ExcelSdk.GetDocument(reopened).Sheets[0];
            Assert.Equal(sized.ColumnWidths.OrderBy(item => item.Key), saved.ColumnWidths.OrderBy(item => item.Key));
        }
    }

    [Fact]
    public async Task BatchResizeAndAutoFitRowsRespectMergesAndUndoAsOneEdit()
    {
        var wrap = new CellStyle { WrapText = true, FontFamily = "Arial" };
        var longText = new Cell("Quarterly operations reconcile line items and report delivery changes after the cross-team review.", Style: wrap);
        var left = new CellAddress(1, 0);
        var stacked = new CellAddress(4, 3);
        var sheet = new Worksheet(Guid.NewGuid(), "Row sizes", ImmutableDictionary<CellAddress, Cell>.Empty
            .Add(left, longText).Add(stacked, longText))
        {
            Merges = [new(Guid.NewGuid(), new(left, new(1, 1))), new(Guid.NewGuid(), new(stacked, new(5, 3)))],
            ColumnWidths = ImmutableDictionary<int, double>.Empty.Add(0, 10).Add(1, 10).Add(3, 10)
        };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var selected = WorksheetSelection.Create([new(left, new(2, 0)), new(new(2, 1), new(2, 2)), new(stacked, stacked)]);
        Assert.True(ExcelSdk.SetRowHeight(session, sheet.Id, selected, 12).Changed);
        Assert.Equal(new[] { 1, 2, 4 }, ExcelSdk.GetDocument(session).Sheets[0].RowHeights.Keys.Order());
        Assert.Equal(12, ExcelSdk.GetEffectiveRowHeight(session, sheet.Id, 1));
        Assert.True(ExcelSdk.AutoFitRows(session, sheet.Id, selected).Changed);
        Assert.True(ExcelSdk.GetEffectiveRowHeight(session, sheet.Id, 1) > 35);
        Assert.Equal(WorksheetGridLayout.DefaultRowHeightPoints, ExcelSdk.GetEffectiveRowHeight(session, sheet.Id, 4));
        Assert.True(ExcelSdk.GetEffectiveRowHeight(session, sheet.Id, 5) > WorksheetGridLayout.DefaultRowHeightPoints);
        Assert.True(session.Undo());
        Assert.Equal(12, ExcelSdk.GetEffectiveRowHeight(session, sheet.Id, 4));
        Assert.True(session.Undo());
        Assert.Empty(ExcelSdk.GetDocument(session).Sheets[0].RowHeights);
    }

    [Fact]
    public async Task ResizeRespectsProtectionAndRejectsInvalidBatchesAtomically()
    {
        var restricted = new Worksheet(Guid.NewGuid(), "Locked", ImmutableDictionary<CellAddress, Cell>.Empty)
        { Protection = new() };
        var allowed = new Worksheet(Guid.NewGuid(), "Allowed", ImmutableDictionary<CellAddress, Cell>.Empty)
        { Protection = new(AllowFormatting: true) };
        var workbook = new WorkbookDocument(Guid.NewGuid(), [restricted, allowed]);
        await using var session = ExcelSdk.FromDocument(workbook);
        var selection = WorksheetSelection.Single(new(default, new(1, 2)));
        var blocked = Assert.Throws<WorksSdkException>(() => ExcelSdk.SetColumnWidth(session, restricted.Id, selection, 24));
        Assert.IsType<SpreadsheetProtectionException>(blocked.InnerException);
        var hiddenBlocked = Assert.Throws<WorksSdkException>(() => ExcelSdk.SetAxisVisibility(session, restricted.Id, WorksheetAxis.Row, selection, true));
        Assert.IsType<SpreadsheetProtectionException>(hiddenBlocked.InnerException);
        var bad = new SetWorksheetAxisSizes(allowed.Id, WorksheetAxis.Column,
            ImmutableDictionary<int, double?>.Empty.Add(0, 24).Add(1, -7));
        var invalid = Assert.Throws<WorksSdkException>(() => session.ApplyCommands(new(workbook.Id, 0, Guid.NewGuid(), "test", [bad])));
        Assert.IsType<ArgumentException>(invalid.InnerException);
        Assert.Equal(0, session.GetSnapshot().Revision);
        Assert.Empty(ExcelSdk.GetDocument(session).Sheets[1].ColumnWidths);
        Assert.True(ExcelSdk.SetColumnWidth(session, allowed.Id, selection, 24).Changed);
        Assert.Equal(3, ExcelSdk.GetDocument(session).Sheets[1].ColumnWidths.Count);
        Assert.True(session.Undo());
        Assert.Empty(ExcelSdk.GetDocument(session).Sheets[1].ColumnWidths);
    }
}
