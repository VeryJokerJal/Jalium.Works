using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;

namespace Jalium.Works.Desktop;

internal sealed partial class WorkspaceModel
{
    internal bool CloseCommitted => _closing;

    internal void RefreshWindowTitle() =>
        _window.Title = ActiveTab is not null || InProductWorkspace ? $"{CurrentWindowTitle} · Jalium Works" : "Jalium Works";

    internal void RecalculateOpenWorkbooks(ExcelEditor editor)
    {
        if (_group.WorkbookRecalculation is { IsCompleted: false }) return;
        var open = _group.Tabs.Where(tab => tab.Kind == DocumentKind.Workbook && !tab.Session.IsReadOnly)
            .Select(tab => tab.Document).Distinct().ToArray();
        if (open.Any(book => !book.TryCommitInput())) return;
        _group.WorkbookRecalculation = editor.RecalculateOpenWorkbooksAsync(open.Select(book => book.Session).ToArray());
    }

    internal async Task NewWorkbookWindowAsync(DocumentTab tab)
    {
        if (!CanMoveTab(tab) || tab.Kind != DocumentKind.Workbook || !tab.Document.TryCommitInput()) return;
        tab.Document.CaptureWorkbookBounds();
        var view = tab.Session.CreateWorkbookWindow(tab.ScopedWorkbookWindowId);
        try { ShowWorkbookWindow(tab.Document, view, activate: true); }
        catch
        {
            tab.Session.CloseWorkbookWindow(view.Id);
            tab.RequeryWorkbookWindows();
            throw;
        }
        await PersistAsync();
    }

    private void RestoreWorkbookWindows(WorkspaceDocument document, ImmutableArray<WorkbookWindowView> windows, WorkbookWindowView? primary)
    {
        if (Tabs.Count == 1 && primary?.Bounds is { } bounds && windows.Count(view => view.Visibility == WorkbookWindowVisibility.Visible) > 1)
            _window.PlaceWorkbookWindow(_window, bounds, offset: 0);
        foreach (var view in windows)
        {
            if (view == primary || view.Visibility != WorkbookWindowVisibility.Visible) continue;
            try { ShowWorkbookWindow(document, view, activate: false); }
            catch (Exception error) { Inform($"无法恢复工作簿窗口。{error.Message}"); }
        }
    }

    private void ShowWorkbookWindow(WorkspaceDocument document, WorkbookWindowView view, bool activate)
    {
        var window = new WorksWindow(_group);
        var target = window.Model;
        DocumentTab? tab = null;
        try
        {
            window.PlaceWorkbookWindow(_window, view.Bounds, document.Views.Count());
            tab = new DocumentTab(target, document, view.Id);
            target.Tabs.Add(tab);
            target.SelectTab(tab);
            window.Show();
            if (activate)
            {
                window.Activate();
                tab.Editor.Activate();
            }
        }
        catch
        {
            if (tab is not null)
            {
                target.RemoveTab(tab);
                tab.Dispose();
            }
            window.CloseApproved();
            throw;
        }
    }

    private static void CloseWorkbookView(DocumentTab tab)
    {
        if (tab.Kind == DocumentKind.Workbook && tab.Document.Views.Any(view => view != tab))
            tab.Session.CloseWorkbookWindow(tab.ScopedWorkbookWindowId);
    }
}
