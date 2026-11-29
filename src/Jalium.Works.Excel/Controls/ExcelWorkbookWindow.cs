using System.Windows.Input;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public sealed record WorkbookScrollDelta(int Rows, int Columns);

public partial class ExcelEditor
{
    private Guid? _workbookWindowId;
    private bool _restoringWorkbookZoom, _scrollingWorkbookWindow;
    private ICommand? _newWorkbookWindowCommand, _linkWorkbookScrollCommand;
    private bool _workbookScrollLinked;

    /// <summary>Identifies the saved view represented by this editor. A null value selects the primary view.</summary>
    public Guid? WorkbookWindowId
    {
        get => _workbookWindowId;
        set
        {
            if (_workbookWindowId == value) return;
            if (Session is { } session)
            {
                if (value is { } id && session.GetWorkbookWindows().All(window => window.Id != id))
                    throw new ArgumentException("找不到工作簿窗口。", nameof(value));
                if (!TryCommitPendingInput())
                    throw new InvalidOperationException("请先完成当前工作表的输入。");
                _workbookWindowId = value;
                SessionChanged();
                Refresh(session.Snapshot);
            }
            else _workbookWindowId = value;
        }
    }

    public event EventHandler<WorkbookScrollDelta>? WorkbookViewportScrolled;

    /// <summary>Scrolls the active worksheet by visible rows and columns without changing its selection.</summary>
    public void ScrollWorkbookViewport(int rows, int columns)
    {
        if (ActiveSheet is null || _grid is not { } grid) return;
        _scrollingWorkbookWindow = true;
        try { grid.ScrollViewportBy(Math.Clamp(rows, -CellAddress.RowCount, CellAddress.RowCount),
            Math.Clamp(columns, -CellAddress.ColumnCount, CellAddress.ColumnCount)); }
        finally { _scrollingWorkbookWindow = false; }
    }

    /// <summary>Supplies a host's window actions to the default editor template.</summary>
    public void SetWorkbookWindowCommands(ICommand? openWindow, ICommand? linkScroll, bool scrollLinked = false)
    {
        if (ReferenceEquals(_newWorkbookWindowCommand, openWindow) && ReferenceEquals(_linkWorkbookScrollCommand, linkScroll) &&
            _workbookScrollLinked == scrollLinked) return;
        _newWorkbookWindowCommand = openWindow;
        _linkWorkbookScrollCommand = linkScroll;
        _workbookScrollLinked = scrollLinked;
        _tools.RefreshWindowCommands();
    }

    private Guid? ScopedWorkbookWindowId => Session is { } session ? ExcelSdk.ResolveWindow(session, WorkbookWindowId) : null;

    private WorksheetWindowState WorksheetView(Worksheet sheet) =>
        Session?.GetWorksheetWindowState(sheet.Id, ScopedWorkbookWindowId) ?? WorksheetWindowState.FromSheet(sheet);

    private void RestoreWorkbookZoom(Worksheet sheet)
    {
        var viewport = WorksheetView(sheet).Viewport;
        int zoom = viewport?.ZoomPercent ?? (ScopedWorkbookWindowId is null ? sheet.ChartSheetView?.ZoomPercent : null) ?? 100;
        _restoringWorkbookZoom = true;
        try { Zoom = zoom / 100.0; }
        finally { _restoringWorkbookZoom = false; }
    }

    private void RecordWorkbookViewport(bool zoomChanged = false)
    {
        if (_updatingPanes || _restoringWorkbookZoom || Session is not { } session || ActiveTab is not { } sheet) return;
        var window = ScopedWorkbookWindowId;
        var previous = session.GetWorksheetWindowState(sheet.Id, window).Viewport;
        int zoom = zoomChanged || previous is null ? (int)Math.Round(Zoom * 100) : previous.ZoomPercent;
        if (sheet.IsChartSheet)
        {
            if (zoomChanged) session.UpdateWorksheetViewport(sheet.Id, new(zoom, default, default, []), window);
        }
        else if (_grid is { Sheet: not null } grid)
        {
            session.UpdateWorksheetViewport(sheet.Id, new(zoom, grid.ViewportOrigin, grid.Anchor, grid.SelectionSet.Areas), window);
            if (CaptureSplitViewport() is { } split) session.UpdateWorksheetSplitViewport(sheet.Id, split, window);
        }
    }

    private bool ApplyWindowSplit(Guid sheet, WorksheetSplitView? split)
    {
        if (Session is not { } session || ScopedWorkbookWindowId is not { } id)
            return Execute(new SetWorksheetSplitView(sheet, split));
        var view = session.GetWorksheetWindowState(sheet, id);
        session.SetAdditionalWorksheetWindowState(id, sheet, view with
        {
            SplitView = split,
            FrozenPane = split is null ? view.FrozenPane : default
        });
        return true;
    }

    private sealed partial class SheetTools
    {
        public ICommand? NewWorkbookWindowCommand => _owner._newWorkbookWindowCommand;
        public ICommand? LinkWorkbookScrollCommand => _owner._linkWorkbookScrollCommand;
        public Visibility WorkbookWindowTools => UiState.Visible(NewWorkbookWindowCommand is not null);
        public bool WorkbookScrollLinked => _owner._workbookScrollLinked;

        internal void RefreshWindowCommands()
        {
            Notify(nameof(NewWorkbookWindowCommand));
            Notify(nameof(LinkWorkbookScrollCommand));
            Notify(nameof(WorkbookWindowTools));
            Notify(nameof(WorkbookScrollLinked));
        }
    }
}
