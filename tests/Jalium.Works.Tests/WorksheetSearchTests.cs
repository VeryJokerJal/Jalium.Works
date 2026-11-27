using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;

namespace Jalium.Works.Tests;

public sealed class WorksheetSearchTests
{
    [Fact]
    public async Task FindUsesAStableRevisionAndWrapsAcrossVisiblePopulatedRows()
    {
        var sheet = Worksheet.Create("Search");
        var first = new CellAddress(1, 0);
        var last = new CellAddress(CellAddress.RowCount - 1, 1);
        sheet = sheet with
        {
            Cells = sheet.Cells
                .Add(first, new("=\"Quar\"&\"ter\""))
                .Add(new CellAddress(2, 0), new("Quarter hidden manually"))
                .Add(new CellAddress(3, 0), new("Quarter filtered"))
                .Add(new CellAddress(1, 1), new("Visible"))
                .Add(new CellAddress(3, 1), new("Hold"))
                .Add(last, new("Quarter later")),
            ManuallyHiddenRows = [2],
            AutoFilter = new WorksheetFilter(new CellRange(default, new CellAddress(3, 1)),
                [new WorksheetFilterColumn(1, new WorksheetValueFilter(["Visible"], IncludeBlank: true))])
        };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var progress = new List<WorksheetSearchProgress>();
        var next = await ExcelSdk.FindNextAsync(session, sheet.Id, "quarter", first, progress: new InlineProgress(progress.Add));
        Assert.Equal(new WorksheetSearchResult(0, sheet.Id, last, 2), next);
        Assert.Equal([new(0, 6), new(6, 6)], progress);

        var changes = ImmutableDictionary<CellAddress, Cell?>.Empty.Add(first, new Cell("Changed"));
        var edit = session.ApplyCommands(new(session.DocumentId, 0, Guid.NewGuid(), "test", [new SetCells(sheet.Id, changes)]));
        var wrapped = await ExcelSdk.FindNextAsync(session, sheet.Id, "quarter", last, revision: 0);
        Assert.Equal(new WorksheetSearchResult(0, sheet.Id, first, 2), wrapped);
        var current = await ExcelSdk.FindNextAsync(session, sheet.Id, "quarter", last);
        Assert.Equal(new WorksheetSearchResult(edit.Revision, sheet.Id, last, 1), current);
    }

    [Fact]
    public async Task FindCanBeCanceledAfterReportingActualScanProgress()
    {
        var values = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        var entry = new Cell("Entry");
        for (int index = 0; index < 16_400; index++) values.Add(new CellAddress(index * 63, 0), entry);
        var sheet = Worksheet.Create("Sparse") with { Cells = values.ToImmutable() };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        using var cancellation = new CancellationTokenSource();
        var progress = new List<WorksheetSearchProgress>();
        var sink = new InlineProgress(value =>
        {
            progress.Add(value);
            if (value.ScannedCells > 0) cancellation.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExcelSdk.FindNextAsync(session, sheet.Id,
            "missing", default, progress: sink, cancellationToken: cancellation.Token));
        Assert.Equal([new(0, 16_400), new(8_192, 16_400)], progress);
        Assert.Equal(0, session.GetSnapshot().Revision);
    }

    private sealed class InlineProgress(Action<WorksheetSearchProgress> report) : IProgress<WorksheetSearchProgress>
    {
        public void Report(WorksheetSearchProgress value) => report(value);
    }
}
