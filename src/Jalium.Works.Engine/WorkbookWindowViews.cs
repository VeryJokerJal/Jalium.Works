using System.Collections.Immutable;

namespace Jalium.Works.Engine;

/// <summary>Window bounds in twentieths of a point.</summary>
public readonly record struct WorkbookWindowBounds(int Left, int Top, uint Width, uint Height);

/// <summary>The worksheet origin, zoom and selection saved in one workbook window.</summary>
public sealed record WorksheetViewportState(int ZoomPercent, CellAddress Origin, CellAddress ActiveCell,
    ImmutableArray<CellRange> SelectedAreas)
{
    internal bool IsValid => ZoomPercent is >= 10 and <= 400 && Origin.IsValid && ActiveCell.IsValid &&
        !SelectedAreas.IsDefault && SelectedAreas.Length <= DocumentValidation.MaximumCells &&
        SelectedAreas.All(area => area.Start.IsValid && area.End.IsValid) &&
        (SelectedAreas.IsEmpty || SelectedAreas.Any(area => area.Contains(ActiveCell)));

    internal static bool Equal(WorksheetViewportState? left, WorksheetViewportState? right) =>
        ReferenceEquals(left, right) || left is not null && right is not null && left.ZoomPercent == right.ZoomPercent &&
        left.Origin == right.Origin && left.ActiveCell == right.ActiveCell && left.SelectedAreas.SequenceEqual(right.SelectedAreas);
}

/// <summary>Pane layout and viewport for one worksheet in a workbook window.</summary>
public sealed record WorksheetWindowState(FrozenWorksheetPane FrozenPane = default, WorksheetSplitView? SplitView = null,
    WorksheetViewportState? Viewport = null)
{
    internal static readonly WorksheetWindowState Default = new();

    internal static WorksheetWindowState FromSheet(Worksheet sheet) => new(sheet.FrozenPane, sheet.SplitView, sheet.Viewport);

    internal bool IsValid => FrozenPane.IsValid && !(FrozenPane.IsActive && SplitView is not null) &&
        SplitView is not { IsValid: false } && Viewport is not { IsValid: false };
}

public enum WorkbookWindowVisibility { Visible, Hidden, VeryHidden }

/// <summary>A saved window onto the workbook. Cell data and edit history belong to the workbook session.</summary>
public sealed record WorkbookWindowView(Guid Id, WorksheetTabSelection Tabs,
    ImmutableDictionary<Guid, WorksheetWindowState> Worksheets)
{
    public WorkbookWindowBounds? Bounds { get; init; }
    public WorkbookWindowVisibility Visibility { get; init; }
}

internal static class WorkbookWindowViews
{
    internal const int MaximumWindows = 24;

    internal static WorkbookWindowView Normalize(WorkbookDocument book, WorkbookWindowView view, int fallbackIndex = 0)
    {
        var tabs = WorksheetTabs.Normalize(book, view.Tabs, fallbackIndex);
        var sheets = view.Worksheets.RemoveRange(view.Worksheets.Keys.Where(id => book.Sheets.All(sheet => sheet.Id != id)));
        return WorksheetTabs.Equal(tabs, view.Tabs) && sheets == view.Worksheets ? view : view with { Tabs = tabs, Worksheets = sheets };
    }

    internal static void Validate(WorkbookDocument book)
    {
        if (book.PrimaryWindowBounds is { Width: 0 } or { Height: 0 } || !Enum.IsDefined(book.PrimaryWindowVisibility) ||
            book.AdditionalWindows.IsDefault || book.AdditionalWindows.Length >= MaximumWindows ||
            book.AdditionalWindows.Any(view => view is null || view.Id == Guid.Empty || view.Id == book.PrimaryWindowId ||
                view.Tabs is null || view.Worksheets is null || view.Bounds is { Width: 0 } or { Height: 0 } ||
                !Enum.IsDefined(view.Visibility) || view.Worksheets.Count > WorksheetManagement.MaximumSheets ||
                view.Worksheets.Any(pair => pair.Key == Guid.Empty || pair.Value is not { IsValid: true } ||
                    book.Sheets.Any(sheet => sheet.Id == pair.Key && sheet.IsChartSheet &&
                        (pair.Value.FrozenPane.IsActive || pair.Value.SplitView is not null)))) ||
            book.AdditionalWindows.Select(view => view.Id).Distinct().Count() != book.AdditionalWindows.Length)
            throw new InvalidDataException("工作簿的窗口或视图数据无效。");
    }
}
