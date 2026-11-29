using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum WorksheetPane { TopLeft, TopRight, BottomLeft, BottomRight }

/// <summary>A pane's active cell and selected areas in worksheet coordinates.</summary>
public sealed record WorksheetPaneSelection(WorksheetPane Pane, CellAddress ActiveCell, ImmutableArray<CellRange> Areas);

/// <summary>
/// A worksheet split measured in twips. The upper-left and lower-right origins supply the two
/// independent row positions and the two independent column positions used by the visible panes.
/// </summary>
public sealed record WorksheetSplitView(double ColumnSplitTwips, double RowSplitTwips)
{
    private static readonly ImmutableArray<WorksheetPane> FourPanes =
        [WorksheetPane.TopLeft, WorksheetPane.TopRight, WorksheetPane.BottomLeft, WorksheetPane.BottomRight];
    private static readonly ImmutableArray<WorksheetPane> RowPanes = [WorksheetPane.TopLeft, WorksheetPane.BottomLeft];
    private static readonly ImmutableArray<WorksheetPane> ColumnPanes = [WorksheetPane.TopLeft, WorksheetPane.TopRight];

    public CellAddress UpperLeft { get; init; }
    public CellAddress LowerRight { get; init; }
    public WorksheetPane ActivePane { get; init; }
    public ImmutableArray<WorksheetPaneSelection> Selections { get; init; } = [];

    [JsonIgnore]
    public ImmutableArray<WorksheetPane> Panes => RowSplitTwips > 0
        ? ColumnSplitTwips > 0 ? FourPanes : RowPanes
        : ColumnSplitTwips > 0 ? ColumnPanes : [];

    public CellAddress Origin(WorksheetPane pane)
    {
        if (!Panes.Contains(pane)) throw new ArgumentOutOfRangeException(nameof(pane));
        return new(UsesLowerRows(pane) ? LowerRight.Row : UpperLeft.Row,
            UsesRightColumns(pane) ? LowerRight.Column : UpperLeft.Column);
    }

    internal static bool UsesLowerRows(WorksheetPane pane) => pane is WorksheetPane.BottomLeft or WorksheetPane.BottomRight;
    internal static bool UsesRightColumns(WorksheetPane pane) => pane is WorksheetPane.TopRight or WorksheetPane.BottomRight;

    internal bool IsValid => double.IsFinite(ColumnSplitTwips) && double.IsFinite(RowSplitTwips) &&
        ColumnSplitTwips >= 0 && RowSplitTwips >= 0 && Panes.Contains(ActivePane) && UpperLeft.IsValid && LowerRight.IsValid &&
        !Selections.IsDefault && Selections.Length <= Panes.Length &&
        Selections.All(selection => selection is not null && Panes.Contains(selection.Pane) && selection.ActiveCell.IsValid &&
            !selection.Areas.IsDefaultOrEmpty && selection.Areas.Length <= DocumentValidation.MaximumCells &&
            selection.Areas.All(area => area.Start.IsValid && area.End.IsValid) &&
            selection.Areas.Any(area => area.Contains(selection.ActiveCell))) &&
        Selections.Select(selection => selection.Pane).Distinct().Count() == Selections.Length;

    internal static bool Equal(WorksheetSplitView? first, WorksheetSplitView? second)
    {
        if (ReferenceEquals(first, second)) return true;
        if (first is null || second is null || first.ColumnSplitTwips != second.ColumnSplitTwips ||
            first.RowSplitTwips != second.RowSplitTwips || first.UpperLeft != second.UpperLeft ||
            first.LowerRight != second.LowerRight || first.ActivePane != second.ActivePane ||
            first.Selections.Length != second.Selections.Length) return false;

        return first.Selections.All(selection => second.Selections.Any(other => selection.Pane == other.Pane &&
            selection.ActiveCell == other.ActiveCell && selection.Areas.SequenceEqual(other.Areas)));
    }
}

/// <summary>Sets or removes a worksheet split as one undoable edit.</summary>
public sealed record SetWorksheetSplitView(Guid SheetId, WorksheetSplitView? View) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var book = WorksheetManagement.Workbook(document);
        int index = WorksheetManagement.Index(book, SheetId);
        var sheet = book.Sheets[index];
        if (sheet.IsChartSheet) throw new InvalidOperationException("图表工作表没有可拆分的网格。");
        if (View is { IsValid: false }) throw new ArgumentException("拆分位置或窗格选区无效。", nameof(View));
        if (WorksheetSplitView.Equal(sheet.SplitView, View)) return book;
        // A worksheet view has one native pane record, shared by freezing and splitting.
        var replacement = sheet with { SplitView = View, FrozenPane = View is null ? sheet.FrozenPane : default };
        return book with { Sheets = book.Sheets.SetItem(index, replacement) };
    }
}
