using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetMergeTests
{
    [Fact]
    public async Task MergeConflictsAndWritesAcrossMergedCellsAreAtomic()
    {
        var sheet = Worksheet.Create("经营预算");
        var first = new CellAddress(0, 0);
        var second = new CellAddress(0, 1);
        var merge = new WorksheetMerge(Guid.NewGuid(), new(first, second));
        await using var session = WorksSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        Apply(new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(first, new("封面")).Add(second, new("保留"))));
        var before = session.GetSnapshot();
        var conflict = Assert.Throws<WorksSdkException>(() => Apply(new SetWorksheetMerge(sheet.Id, merge)));
        Assert.Equal("MERGED_CELL_CONFLICT", conflict.Diagnostic.Code);
        Assert.Equal("A1:B1", conflict.Diagnostic.Location);
        Assert.Same(before, session.GetSnapshot());
        Apply(new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(second, null)), new SetWorksheetMerge(sheet.Id, merge, Center: true));
        var merged = session.GetSnapshot();
        Assert.Throws<WorksSdkException>(() => Apply(new SetCells(sheet.Id,
            ImmutableDictionary<CellAddress, Cell?>.Empty.Add(first, new("修改")).Add(second, new("越界")))));
        Assert.Throws<WorksSdkException>(() => Apply(new SortRows(sheet.Id, new(first, new(1, 1)), [new(0)])));
        Assert.Same(merged, session.GetSnapshot());
        Apply(new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(second, new("", Style: new CellStyle(Bold: true)))),
            new DeleteWorksheetMerge(sheet.Id, merge.Id));
        var after = Assert.IsType<WorkbookDocument>(session.GetSnapshot().Document).Sheets[0];
        Assert.Empty(after.Merges);
        Assert.Equal("封面", after.Cells[first].Input);
        Assert.Equal(CellHorizontalAlignment.Center, after.Cells[first].Style!.HorizontalAlignment);
        Assert.True(after.Cells[second].Style!.Bold);

        void Apply(params DocumentEdit[] edits)
            => session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "test", [.. edits]));
    }

    [Fact]
    public void SelectionAndStructureKeepMergedGeometryConsistent()
    {
        var left = new WorksheetMerge(Guid.NewGuid(), new(new(0, 0), new(1, 1)));
        var right = new WorksheetMerge(Guid.NewGuid(), new(new(1, 3), new(2, 4)));
        var sheet = Worksheet.Create("布局") with
        {
            Merges = [left, right],
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(left.Anchor, new Cell("合并内容"))
        };
        Assert.Equal("A1:E3", sheet.ExpandMergedSelection(new(new(0, 1), new(0, 3))).ToString());
        var session = DocumentSession.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        session.Execute(new InsertWorksheetAxis(sheet.Id, WorksheetAxis.Row, 1, 1));
        Assert.Equal("A1:B3", Current().Merges[0].Range.ToString());
        Assert.Equal("D3:E4", Current().Merges[1].Range.ToString());
        session.Execute(new DeleteWorksheetAxis(sheet.Id, WorksheetAxis.Row, 0, 1));
        Assert.Equal("A1:B2", Current().Merges[0].Range.ToString());
        Assert.Equal(left.Id, Current().Merges[0].Id);
        Assert.False(Current().Cells.ContainsKey(left.Anchor));
        Assert.True(session.Undo());
        Assert.Equal("合并内容", Current().Cells[left.Anchor].Input);

        Worksheet Current() => ((WorkbookDocument)session.Snapshot.Document).Sheets[0];
    }

    [Fact]
    public async Task MergeIdentityAndAlignmentRoundTripWithOneRenderedAnchor()
    {
        var merge = new WorksheetMerge(Guid.NewGuid(), new(new(1, 1), new(2, 3)));
        var style = new CellStyle(Fill: "#E1EFE3") { HorizontalAlignment = CellHorizontalAlignment.Center };
        var across = new CellStyle { HorizontalAlignment = CellHorizontalAlignment.CenterAcross };
        var label = new CellAddress(4, 1);
        var last = new CellAddress(4, 3);
        var sheet = Worksheet.Create("月报") with
        {
            Merges = [merge],
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(merge.Anchor, new Cell("Monthly overview", Style: style))
                .Add(label, new Cell("Unmerged report", Style: across))
                .Add(new(4, 2), new Cell("", Style: across))
                .Add(last, new Cell("", Style: across))
        };
        await using var session = WorksSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        foreach (var format in new[] { EngineFormat.Xlsx, EngineFormat.Works })
        {
            using var stream = new MemoryStream();
            var saved = await session.SaveCopyAsync(stream, format);
            stream.Position = 0;
            await using var reopened = await WorksSdk.OpenAsync(stream, new WorksOpenOptions("merged" + DocumentStore.Extension(format)));
            var current = Assert.IsType<WorkbookDocument>(reopened.GetSnapshot().Document).Sheets[0];
            Assert.Equal(merge, Assert.Single(current.Merges));
            Assert.Equal(style, current.Cells[merge.Anchor].Style);
            Assert.Equal(new CellRange(label, last), current.CenteredAcrossRange(label));
            Assert.Null(current.MergeAt(last));
            Assert.False(saved.Preview.RequiresConfirmation);
        }
        using var pdf = new MemoryStream();
        await session.ExportAsync(pdf, "Merge proof");
        var bytes = ImmutableArray.CreateRange(pdf.ToArray());
        Assert.Equal(1, Assert.Single(await DocumentOutput.FindPdfAsync(bytes, "Monthly overview")).Count);
        Assert.Equal(1, Assert.Single(await DocumentOutput.FindPdfAsync(bytes, "Unmerged report")).Count);
        using var csv = new MemoryStream();
        Assert.Contains((await session.SaveCopyAsync(csv, EngineFormat.Csv, allowLoss: true)).Preview.Notices,
            notice => notice.Code == "EXPORT-REGIONS");
    }
}
