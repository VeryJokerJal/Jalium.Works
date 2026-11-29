using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

/// <summary>An editor's active worksheet, worksheet grouping and positions in the current workbook window.</summary>
public sealed record ExcelViewState(Guid WorksheetId, string WorksheetName, WorksheetViewportState? Viewport,
    WorksheetSplitView? SplitView, ImmutableArray<string> SelectedWorksheets);

public partial class ExcelEditor
{
    /// <summary>Captures the selected worksheet and its viewport without editing the workbook.</summary>
    public ExcelViewState? CaptureViewState()
    {
        if (Session is null || _workbook is not { } book || ActiveTab is not { } active) return null;
        var view = WorksheetView(active);
        var selected = book.Sheets.Where(sheet => _tabSelection?.SelectedSheetIds.Contains(sheet.Id) == true)
            .Select(sheet => sheet.Name).ToImmutableArray();
        return new(active.Id, active.Name, view.Viewport, view.SplitView, selected);
    }

    /// <summary>Restores the selected worksheet by identity or name and applies its view to this editor window.</summary>
    public bool RestoreViewState(ExcelViewState view)
    {
        ArgumentNullException.ThrowIfNull(view);
        if (Session is not { } session || _workbook is not { } book) return false;
        var active = book.Sheets.FirstOrDefault(sheet => sheet.IsVisible && sheet.Id == view.WorksheetId) ??
            book.Sheets.FirstOrDefault(sheet => sheet.IsVisible && string.Equals(sheet.Name, view.WorksheetName, StringComparison.OrdinalIgnoreCase));
        if (active is null || !TryCommitPendingInput()) return false;

        var window = ScopedWorkbookWindowId;
        var current = WorksheetView(active);
        if (view.Viewport is { IsValid: true } viewport)
            session.UpdateWorksheetViewport(active.Id, viewport, window);
        if (view.SplitView is { IsValid: true } split && current.SplitView is { } layout &&
            split.ColumnSplitTwips == layout.ColumnSplitTwips && split.RowSplitTwips == layout.RowSplitTwips)
            session.UpdateWorksheetSplitViewport(active.Id, split, window);

        var names = view.SelectedWorksheets.IsDefault ? [] : view.SelectedWorksheets;
        ImmutableArray<Guid> selected = [.. book.Sheets.Where(sheet => sheet.IsVisible &&
            (sheet.Id == active.Id || names.Contains(sheet.Name, StringComparer.OrdinalIgnoreCase))).Select(sheet => sheet.Id)];
        _views.Remove(active.Id);
        bool changing = _selectedSheet != active.Id;
        SelectWorksheetTabs(active.Id, selected, fromSearch: true);
        if (!changing) BindGrid(resetView: true);
        return _selectedSheet == active.Id;
    }
}
