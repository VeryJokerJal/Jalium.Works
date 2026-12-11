using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal sealed record WorkbookWindowChanges(ImmutableDictionary<Guid, WorksheetViewportState> PrimaryViewports,
    ImmutableArray<WorkbookWindowView> Additional, WorkbookWindowBounds? PrimaryBounds, bool IncludePrimary = true)
{
    internal static WorkbookWindowChanges FromDocument(WorkbookDocument book) =>
        new(ImmutableDictionary<Guid, WorksheetViewportState>.Empty, book.AdditionalWindows, book.PrimaryWindowBounds);
}

public sealed partial class DocumentSession
{
    private WorkbookWindowChanges? _workbookWindowChanges;
    internal event EventHandler<Guid>? WorkbookWindowChanged;

    internal ImmutableArray<WorkbookWindowView> GetWorkbookWindows()
    {
        lock (_gate)
        {
            var book = WorksheetManagement.Workbook(_snapshot.Document);
            var changes = WindowChanges(book);
            return changes.IncludePrimary ? changes.Additional.Insert(0, PrimaryWorkbookWindow(book, changes)) : changes.Additional;
        }
    }

    internal WorkbookWindowView CreateWorkbookWindow(Guid? sourceId)
    {
        lock (_gate)
        {
            EnsureActive();
            var book = WorksheetManagement.Workbook(_snapshot.Document);
            var changes = WindowChanges(book);
            if (changes.Additional.Length + (changes.IncludePrimary ? 1 : 0) >= WorkbookWindowViews.MaximumWindows)
                throw new InvalidOperationException("此工作簿的窗口数量已达到上限。");
            var source = sourceId is { } id ? FindWorkbookWindow(id) : changes.IncludePrimary
                ? PrimaryWorkbookWindow(book, changes) : changes.Additional.First(view => view.Visibility == WorkbookWindowVisibility.Visible);
            var created = source with { Id = Guid.NewGuid(), Bounds = null, Visibility = WorkbookWindowVisibility.Visible };
            _workbookWindowChanges = changes with { Additional = changes.Additional.Add(created) };
            return created;
        }
    }

    internal void CloseWorkbookWindow(Guid? windowId)
    {
        lock (_gate)
        {
            EnsureActive();
            var book = WorksheetManagement.Workbook(_snapshot.Document);
            var changes = WindowChanges(book);
            if (windowId is { } id)
            {
                var window = FindWorkbookWindow(id);
                if ((changes.IncludePrimary && book.PrimaryWindowVisibility == WorkbookWindowVisibility.Visible) ||
                    changes.Additional.Any(view => view.Id != id && view.Visibility == WorkbookWindowVisibility.Visible) ||
                    window.Visibility != WorkbookWindowVisibility.Visible && (changes.IncludePrimary || changes.Additional.Length > 1))
                    _workbookWindowChanges = changes with { Additional = changes.Additional.Remove(window) };
            }
            else if (changes.IncludePrimary && changes.Additional.Any(view => view.Visibility == WorkbookWindowVisibility.Visible))
                _workbookWindowChanges = changes with { IncludePrimary = false };
        }
    }

    internal WorksheetWindowState GetWorksheetWindowState(Guid sheetId, Guid? windowId)
    {
        lock (_gate)
        {
            var book = WorksheetManagement.Workbook(_snapshot.Document);
            var sheet = book.Sheets[WorksheetManagement.Index(book, sheetId)];
            return windowId is { } id ? FindWorkbookWindow(id).Worksheets.GetValueOrDefault(sheetId) ?? WorksheetWindowState.Default
                : PrimaryWorksheetWindow(sheet, WindowChanges(book));
        }
    }

    internal void SetAdditionalWorksheetWindowState(Guid windowId, Guid sheetId, WorksheetWindowState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        lock (_gate)
        {
            EnsureActive();
            var book = WorksheetManagement.Workbook(_snapshot.Document);
            var sheet = book.Sheets[WorksheetManagement.Index(book, sheetId)];
            if (!state.IsValid || sheet.IsChartSheet && (state.FrozenPane.IsActive || state.SplitView is not null))
                throw new ArgumentException("工作表窗格或视图状态无效。", nameof(state));
            var window = FindWorkbookWindow(windowId);
            var prior = window.Worksheets.GetValueOrDefault(sheetId);
            if (prior is not null && prior.FrozenPane == state.FrozenPane && WorksheetSplitView.Equal(prior.SplitView, state.SplitView) &&
                WorksheetViewportState.Equal(prior.Viewport, state.Viewport)) return;
            ChangeWorkbookWindow(book, window with { Worksheets = window.Worksheets.SetItem(sheetId, state) });
        }
        WorkbookWindowChanged?.Invoke(this, windowId);
    }

    internal void UpdateWorksheetViewport(Guid sheetId, WorksheetViewportState viewport, Guid? windowId, bool notify = false)
    {
        ArgumentNullException.ThrowIfNull(viewport);
        if (!viewport.IsValid) throw new ArgumentException("工作表选区或滚动位置无效。", nameof(viewport));
        Guid changedId;
        lock (_gate)
        {
            EnsureActive();
            var book = WorksheetManagement.Workbook(_snapshot.Document);
            var sheet = book.Sheets[WorksheetManagement.Index(book, sheetId)];
            if (windowId is { } id)
            {
                var window = FindWorkbookWindow(id);
                var state = window.Worksheets.GetValueOrDefault(sheetId) ?? WorksheetWindowState.Default;
                if (WorksheetViewportState.Equal(viewport, state.Viewport)) return;
                ChangeWorkbookWindow(book, window with { Worksheets = window.Worksheets.SetItem(sheetId, state with { Viewport = viewport }) });
                changedId = id;
            }
            else
            {
                var changes = WindowChanges(book);
                var primary = changes.PrimaryViewports;
                if (WorksheetViewportState.Equal(viewport, primary.GetValueOrDefault(sheetId) ?? sheet.Viewport)) return;
                _workbookWindowChanges = changes with
                {
                    PrimaryViewports = WorksheetViewportState.Equal(viewport, sheet.Viewport) ? primary.Remove(sheetId) : primary.SetItem(sheetId, viewport)
                };
                changedId = book.PrimaryWindowId;
            }
        }
        if (notify) WorkbookWindowChanged?.Invoke(this, changedId);
    }

    internal void SetWorkbookWindowBounds(Guid? windowId, WorkbookWindowBounds bounds)
    {
        if (bounds is { Width: 0 } or { Height: 0 }) throw new ArgumentOutOfRangeException(nameof(bounds));
        lock (_gate)
        {
            EnsureActive();
            var book = WorksheetManagement.Workbook(_snapshot.Document);
            if (windowId is { } id)
            {
                var window = FindWorkbookWindow(id);
                if (window.Bounds != bounds) ChangeWorkbookWindow(book, window with { Bounds = bounds });
            }
            else
            {
                var changes = WindowChanges(book);
                if (changes.PrimaryBounds != bounds) _workbookWindowChanges = changes with { PrimaryBounds = bounds };
            }
        }
    }

    private WorkbookWindowChanges WindowChanges(WorkbookDocument book) => _workbookWindowChanges ?? WorkbookWindowChanges.FromDocument(book);

    private WorkbookWindowView FindWorkbookWindow(Guid id)
    {
        var book = WorksheetManagement.Workbook(_snapshot.Document);
        return WindowChanges(book).Additional.FirstOrDefault(view => view.Id == id) ??
            throw new ArgumentException("找不到工作簿窗口。", nameof(id));
    }

    private void ChangeWorkbookWindow(WorkbookDocument book, WorkbookWindowView view)
    {
        var changes = WindowChanges(book);
        int index = changes.Additional.IndexOf(FindWorkbookWindow(view.Id));
        _workbookWindowChanges = changes with { Additional = changes.Additional.SetItem(index, view) };
    }

    private WorkbookWindowView PrimaryWorkbookWindow(WorkbookDocument book, WorkbookWindowChanges changes) =>
        new(book.PrimaryWindowId, _worksheetTabs!, book.Sheets.Select(sheet => (sheet.Id, State: PrimaryWorksheetWindow(sheet, changes)))
            .Where(entry => entry.State != WorksheetWindowState.Default).ToImmutableDictionary(entry => entry.Id, entry => entry.State))
        { Bounds = changes.PrimaryBounds, Visibility = book.PrimaryWindowVisibility };

    private WorksheetWindowState PrimaryWorksheetWindow(Worksheet sheet, WorkbookWindowChanges changes) =>
        new(sheet.FrozenPane, _splitViewOverrides.GetValueOrDefault(sheet.Id) ?? sheet.SplitView,
            changes.PrimaryViewports.GetValueOrDefault(sheet.Id) ?? sheet.Viewport);

    private void NormalizeWorkbookWindows(WorkbookDocument previous, WorkbookDocument book)
    {
        var changes = WindowChanges(book);
        if (changes.Additional.IsEmpty) return;
        var updated = changes.Additional;
        for (int index = 0; index < updated.Length; index++)
        {
            var current = updated[index];
            int fallback = DocumentValidation.FindIndex(previous.Sheets, sheet => sheet.Id == current.Tabs.ActiveSheetId);
            var normalized = WorkbookWindowViews.Normalize(book, current, fallback);
            if (!ReferenceEquals(current, normalized)) updated = updated.SetItem(index, normalized);
        }
        if (updated != changes.Additional)
            _workbookWindowChanges = changes with { Additional = updated };
    }
}
