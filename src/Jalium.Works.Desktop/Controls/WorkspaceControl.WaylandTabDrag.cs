using System.Diagnostics;
using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Desktop;

public partial class WorkspaceControl
{
    private const string WaylandTabMime = "application/x-jalium-works-tab";
    private static WaylandTabDrag? s_waylandTabDrag;

    private bool IsNativeTabDragSource => ReferenceEquals(s_waylandTabDrag?.Source, this);

    internal static void BindWaylandTabDrop(WorksWindow window)
    {
        window.AddHandler(DragDrop.PreviewDragEnterEvent, new DragEventHandler(PreviewWaylandTabDrag));
        window.AddHandler(DragDrop.PreviewDragOverEvent, new DragEventHandler(PreviewWaylandTabDrag));
        window.AddHandler(DragDrop.PreviewDragLeaveEvent, new DragEventHandler(LeaveWaylandTabDrag));
        window.AddHandler(DragDrop.PreviewDropEvent, new DragEventHandler(DropWaylandTab));
        window.AddHandler(DragDrop.PreviewQueryContinueDragEvent, new QueryContinueDragEventHandler(ContinueWaylandTabDrag));
    }

    private bool TryHandOffWaylandTabDrag(TabDrag drag, Point position)
    {
        var window = drag.Model.Window;
        if (!window.UsesWayland || s_waylandTabDrag is not null || ContainsClientPoint(window, TranslatePoint(position, window)) ||
            !drag.Model.Windows.Any(model => !ReferenceEquals(model, drag.Model) && model.Window.IsVisible))
            return false;

        var face = new ContentPresenter
        {
            ContentTemplate = TryFindResource("Works.TabDragFace") as DataTemplate,
            Width = Math.Max(1, drag.Header.ActualWidth),
            Height = Math.Max(1, drag.Header.ActualHeight)
        };
        face.Content = face.ContentTemplate is null ? drag.Tab.ViewTitle : drag.Tab;
        face.Measure(new(face.Width, face.Height));
        face.Arrange(new(0, 0, face.Width, face.Height));

        var native = new WaylandTabDrag(this, drag);
        var data = new DataObject();
        data.SetData(WaylandTabMime, native.Token, autoConvert: false);
        s_waylandTabDrag = native;
        DragDropEffects effect = DragDropEffects.None;
        try
        {
            // Keep the Wayland implicit pointer grab while releasing the application's capture.
            _tabScrollTimer.Stop();
            if (IsMouseCaptured) ReleaseMouseCapture();
            native.UpdatePreview(null, null);
            if (!native.Cancelled)
                effect = DragDrop.DoDragDrop(this, data, DragDropEffects.Move, face, drag.Grab);
        }
        finally
        {
            s_waylandTabDrag = null;
            native.QueueRender(drag.PreviewWorkspace);
            native.QueueRender(this);
            CancelTabDrag();
        }

        if (effect == DragDropEffects.Move && !native.Cancelled && native.Drop is { } drop &&
            drag.Model.CanMoveTab(drag.Tab) && IsEnabled)
        {
            if (drop.DetachPosition is { } detach)
                _ = drag.Model.Run(() => drag.Model.DetachTabAsync(drag.Tab, detach));
            else if (ReferenceEquals(drop.Model, drag.Model))
                _ = drag.Model.Run(() => drag.Model.ReorderTabAsync(drag.Tab, drop.Index));
            else if (native.CanVisit(drop.Model.Window.WorkspaceView))
                _ = drag.Model.Run(() => drag.Model.MoveTabToWindowAsync(drag.Tab, drop.Model, drop.Index));
        }
        native.Render(force: true);
        return true;
    }

    private bool CancelNativeTabDrag()
    {
        if (s_waylandTabDrag is not { } native || !(ReferenceEquals(native.Source, this) ||
            ReferenceEquals(native.Visitor, this) || ReferenceEquals(native.Drop?.Model.Window.WorkspaceView, this)))
            return false;

        native.Cancelled = true;
        return true;
    }

    private static bool ContainsClientPoint(WorksWindow window, Point point) =>
        point.X >= 0 && point.Y >= 0 && point.X < window.ActualWidth && point.Y < window.ActualHeight;

    private static void PreviewWaylandTabDrag(object sender, DragEventArgs e)
    {
        if (sender is not WorksWindow window || s_waylandTabDrag is not { } native ||
            !e.Data.GetDataPresent(WaylandTabMime, autoConvert: false)) return;
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (native.Cancelled || native.Drop is not null) return;

        var workspace = window.WorkspaceView;
        native.Visitor = workspace;
        var target = native.TargetAt(workspace, e.GetPosition(workspace));
        bool detach = target is null && native.CanDetachAt(window, e.GetPosition(window));
        native.UpdatePreview(target, detach ? e.GetPosition(workspace) : null);
        if (native.Drag.TargetAcceptsDrop || detach) e.Effects = DragDropEffects.Move;
    }

    private static void LeaveWaylandTabDrag(object sender, DragEventArgs e)
    {
        if (sender is not WorksWindow window || s_waylandTabDrag is not { } native ||
            !e.Data.GetDataPresent(WaylandTabMime, autoConvert: false)) return;
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (!ReferenceEquals(native.Visitor, window.WorkspaceView) || native.Drop is not null) return;
        native.Visitor = null;
        native.UpdatePreview(null, null);
    }

    private static void DropWaylandTab(object sender, DragEventArgs e)
    {
        if (sender is not WorksWindow window || s_waylandTabDrag is not { } native ||
            !e.Data.GetDataPresent(WaylandTabMime, autoConvert: false)) return;

        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (native.Cancelled || native.Drop is not null ||
            e.Data.GetData(WaylandTabMime, autoConvert: false) is not byte[] token ||
            !token.AsSpan().SequenceEqual(native.Token)) return;

        var workspace = window.WorkspaceView;
        var position = e.GetPosition(workspace);
        if (native.TargetAt(workspace, position) is { } target)
        {
            if (!target.CanDrop(native.Drag.Tab)) return;
            workspace._tabItems!.UpdateLayout();
            int index = workspace.FindTabSlot(target, native.Drag).Index;
            if (index < 0 || !native.CanVisit(workspace) || !target.CanDrop(native.Drag.Tab)) return;
            native.Drop = new(target.Model, index, null);
        }
        else
        {
            var windowPosition = e.GetPosition(window);
            if (!native.CanDetachAt(window, windowPosition)) return;
            native.Drop = new(native.Drag.Model, -1, windowPosition);
        }
        e.Effects = DragDropEffects.Move;
    }

    private static void ContinueWaylandTabDrag(object sender, QueryContinueDragEventArgs e)
    {
        if (sender is not WorksWindow window || s_waylandTabDrag is not { } native ||
            !ReferenceEquals(window.WorkspaceView, native.Source)) return;
        if (e.EscapePressed || native.Cancelled || !native.Drag.Model.CanMoveTab(native.Drag.Tab))
        {
            native.Cancelled = true;
            e.Action = DragAction.Cancel;
            e.Handled = true;
            return;
        }
        if (native.Drop is null && native.Drag.Target is { } target)
        {
            // Wayland renegotiates acceptance on the next drag-over event.
            if (!native.CanVisit(target.Workspace) || !target.CanPreview(native.Drag.Tab) ||
                native.Drag.TargetAcceptsDrop != target.CanDrop(native.Drag.Tab))
                native.UpdatePreview(null, null);
            else if (native.Drag.TargetAcceptsDrop && ScrollTabRail(native.Drag))
                native.UpdatePreview(target, null);
        }
        native.Render();
    }

    private sealed class WaylandTabDrag(WorkspaceControl source, TabDrag drag)
    {
        private readonly HashSet<WorksWindow> _renderWindows = [];
        private long _lastRender = Stopwatch.GetTimestamp();

        internal readonly byte[] Token = Guid.NewGuid().ToByteArray();
        internal WorkspaceControl Source { get; } = source;
        internal TabDrag Drag { get; } = drag;
        internal WorkspaceControl? Visitor { get; set; }
        internal WaylandTabDrop? Drop { get; set; }
        internal bool Cancelled { get; set; }

        internal bool CanVisit(WorkspaceControl workspace) =>
            Drag.Model.CanMoveTab(Drag.Tab) && workspace.IsEnabled && workspace.IsVisible &&
            workspace.DataContext is WorkspaceModel model && Drag.Model.Windows.Contains(model);

        internal TabDropTarget? TargetAt(WorkspaceControl workspace, Point position) =>
            CanVisit(workspace) && workspace.TabTargetAt(position, isSourceRail: ReferenceEquals(workspace, Source)) is { } target &&
            target.CanPreview(Drag.Tab) ? target : null;

        internal bool CanDetachAt(WorksWindow window, Point position) =>
            ReferenceEquals(window.WorkspaceView, Source) && CanVisit(Source) && ContainsClientPoint(window, position);

        internal void UpdatePreview(TabDropTarget? target, Point? detachPosition)
        {
            if (target is { } next && !ReferenceEquals(Drag.Target?.Workspace, next.Workspace))
                Drag.ScrollTimestamp = Stopwatch.GetTimestamp();
            QueueRender(Drag.PreviewWorkspace);
            Source.UpdateTabDragPreview(Drag, target, detachPosition, useNativePreview: true);
            QueueRender(Drag.PreviewWorkspace);
            QueueRender(Source);
        }

        internal void QueueRender(WorkspaceControl? workspace)
        {
            if (workspace?.DataContext is WorkspaceModel model) _renderWindows.Add(model.Window);
        }

        internal void Render(bool force = false)
        {
            if (_renderWindows.Count == 0 || !force && Stopwatch.GetElapsedTime(_lastRender).TotalMilliseconds < 32) return;
            _lastRender = Stopwatch.GetTimestamp();
            var windows = _renderWindows.ToArray();
            _renderWindows.Clear();
            foreach (var window in windows)
                if (window.Handle != 0 && window.IsVisible && !window.IsClosingWorkspace)
                    window.ForceRenderFrame();
        }
    }

    private sealed record WaylandTabDrop(WorkspaceModel Model, int Index, Point? DetachPosition);
}
