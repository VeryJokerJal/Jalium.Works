using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Tests;

public sealed class WorkbookReconciliationTests
{
    [Fact]
    public void FormulaAndRecordFollowInsertedColumnAndSortedRows()
    {
        var (basis, sheet) = Create();
        var draft = Edit(basis, CellEdit(sheet, 2, 2, new("=B3+$B$2")));
        var head = Edit(basis, new InsertWorksheetAxis(sheet, WorksheetAxis.Column, 1, 1),
            new SortRows(sheet, new(new(1, 0), new(3, 3)), [new(2)]));
        var merged = WorkbookCellReconciliation.Merge(basis, draft, head);
        var cells = merged.Sheets[0].Cells;
        Assert.Equal("Apple", cells[new(1, 0)].Input);
        Assert.Equal("=C2+$C$2", cells[new(1, 3)].Input);
        Assert.Equal("Pear", cells[new(2, 0)].Input);
        Assert.Equal("=C3*2", cells[new(2, 3)].Input);
        Assert.True(WorkbookCoordinateHistory.TryBetween(basis, merged, out var steps));
        Assert.True(WorkbookCellReconciliation.TryMove(steps, sheet, new(2, 2), out var address));
        Assert.Equal(new CellAddress(1, 3), address);
    }

    [Fact]
    public void ADeletedRecordDoesNotTransferTheEditToTheNextRow()
    {
        var (basis, sheet) = Create();
        var draft = Edit(basis, CellEdit(sheet, 2, 1, new("14")));
        var head = Edit(basis, CellEdit(sheet, 3, 1, new("3")), new DeleteWorksheetAxis(sheet, WorksheetAxis.Row, 2, 1));
        Assert.Equal("3", head.Sheets[0].Cells[new(2, 1)].Input);
        Assert.Throws<EditConflictException>(() => WorkbookCellReconciliation.Merge(basis, draft, head));
        Assert.Equal("Peach", head.Sheets[0].Cells[new(2, 0)].Input);
    }

    [Fact]
    public void ACellMayReceiveAValueAndStyleIndependently()
    {
        var (basis, sheet) = Create();
        var draft = Edit(basis, CellEdit(sheet, 2, 1, new("55")));
        var head = Edit(basis, CellEdit(sheet, 2, 1, new("3", Style: new(Bold: true))));
        var merged = WorkbookCellReconciliation.Merge(basis, draft, head);
        Assert.Equal(new Cell("55", Style: new(Bold: true)), merged.Sheets[0].Cells[new(2, 1)]);
        var competing = Edit(basis, CellEdit(sheet, 2, 1, new("6")));
        Assert.Throws<EditConflictException>(() => WorkbookCellReconciliation.Merge(basis, draft, competing));
    }

    [Fact]
    public void UntrackedAndLocallyRestructuredWorkbooksRequireReview()
    {
        var (basis, sheet) = Create();
        var draft = Edit(basis, CellEdit(sheet, 2, 1, new("55")));
        var legacy = basis with { Coordinates = null };
        Assert.Throws<EditConflictException>(() => WorkbookCellReconciliation.Merge(basis, draft, legacy));
        var structure = Edit(basis, new InsertWorksheetAxis(sheet, WorksheetAxis.Row, 0, 1));
        Assert.Throws<EditConflictException>(() => WorkbookCellReconciliation.Merge(basis, structure, draft));
    }

    [Fact]
    public async Task EditingCopyRetainsTheSerializedCoordinateHistory()
    {
        var (basis, sheet) = Create();
        var changed = Edit(basis, new InsertWorksheetAxis(sheet, WorksheetAxis.Column, 1, 1),
            new SortRows(sheet, new(new(1, 0), new(3, 3)), [new(2)]));
        using var content = new MemoryStream();
        await DocumentStore.WriteCopyAsync(DocumentSession.FromDocument(changed), content, Jalium.Works.Engine.DocumentFormat.Works);
        content.Position = 0;
        var opened = await DocumentStore.OpenAsync(content, "coordinates.jwork");
        var loaded = (WorkbookDocument)opened.Snapshot.Document;
        Assert.True(WorkbookCoordinateHistory.TryBetween(basis, loaded, out var steps));
        Assert.Equal(2, steps.Length);
        Assert.True(WorkbookCellReconciliation.TryMove(steps, sheet, new(2, 1), out var address));
        Assert.Equal(new CellAddress(1, 2), address);
    }

    private static WorkbookDocument Edit(WorkbookDocument source, params DocumentEdit[] commands)
    {
        var session = DocumentSession.FromDocument(source);
        session.Execute(EditCommand.Create(session.Snapshot, new EditBatch([.. commands])));
        return (WorkbookDocument)session.Snapshot.Document;
    }

    private static SetCells CellEdit(Guid sheet, int row, int column, Cell value) =>
        new(sheet, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(row, column), value));

    private static (WorkbookDocument Workbook, Guid Sheet) Create()
    {
        var sheet = Worksheet.Create("Sales") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(new(0, 0), new("Product")).Add(new(0, 1), new("Quantity")).Add(new(0, 2), new("Total"))
                .Add(new(1, 0), new("Pear")).Add(new(1, 1), new("8")).Add(new(1, 2), new("=B2*2"))
                .Add(new(2, 0), new("Apple")).Add(new(2, 1), new("3")).Add(new(2, 2), new("=B3*2"))
                .Add(new(3, 0), new("Peach")).Add(new(3, 1), new("20")).Add(new(3, 2), new("=B4*2"))
        };
        return (WorkbookCoordinateHistory.Initialize(new(Guid.NewGuid(), [sheet]), new string('A', 64)), sheet.Id);
    }
}
