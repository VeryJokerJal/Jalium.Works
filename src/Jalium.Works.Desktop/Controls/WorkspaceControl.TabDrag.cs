using System.Diagnostics;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.UI.Threading;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Desktop;

[TemplatePart(Name = "PART_TabScroll", Type = typeof(ScrollViewer))]
[TemplatePart(Name = "PART_TabRail", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_TabDropMarker", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_TabDragPreview", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_TabDetachHint", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_EmptyTabDropArea", Type = typeof(FrameworkElement))]
public partial class WorkspaceControl
{
    private const double DragThreshold = 7;
    private const double TabRailDragMargin = 8;
    private const double TabRailSideMargin = 24;
    private const double ScrollEdge = 32;
    private const double MaximumTabScrollSpeed = 1200;
    private readonly DispatcherTimer _tabScrollTimer = new() { Interval = TimeSpan.FromMilliseconds(32) };
    private ScrollViewer? _tabScroll;
    private FrameworkElement? _tabRail;
    private FrameworkElement? _tabDropMarker;
    private FrameworkElement? _tabDragPreview;
    private FrameworkElement? _tabDetachHint;
    private FrameworkElement? _emptyTabDropArea;
    private TabDrag? _tabDrag;

    public WorkspaceControl()
    {
        _tabScrollTimer.Tick += ScrollDuringTabDrag;
        Unloaded += (_, _) => CancelTabDrag();
    }

    private void BindTabDragParts()
    {
        _tabScroll = GetTemplateChild("PART_TabScroll") as ScrollViewer;
        _tabRail = GetTemplateChild("PART_TabRail") as FrameworkElement;
        _tabDropMarker = GetTemplateChild("PART_TabDropMarker") as FrameworkElement;
        _tabDragPreview = GetTemplateChild("PART_TabDragPreview") as FrameworkElement;
        _tabDetachHint = GetTemplateChild("PART_TabDetachHint") as FrameworkElement;
        _emptyTabDropArea = GetTemplateChild("PART_EmptyTabDropArea") as FrameworkElement;
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonDown(e);
        if (e.Handled || _tabScroll is null || _tabItems is null || DataContext is not WorkspaceModel model)
            return;

        var position = e.GetPosition(this);
        var viewport = TabViewport();
        if (!viewport.Contains(position) ||
            TabHeaderFromSource(e.OriginalSource) is not { DataContext: DocumentTab tab } header || !model.CanMoveTab(tab))
            return;

        var grab = e.GetPosition(header);
        _tabDrag = new TabDrag(model, tab, header, position, grab);
    }

    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        base.OnPreviewMouseMove(e);
        if (_tabDrag is not { } drag) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            CancelTabDrag();
            return;
        }

        var position = e.GetPosition(this);
        if (!drag.Started)
        {
            if (!drag.HasMoved(position)) return;
            if (!drag.Model.CanMoveTab(drag.Tab) || !CaptureMouse())
            {
                CancelTabDrag();
                return;
            }
            drag.Started = true;
            drag.Tab.IsDragging = true;
            drag.Model.DismissTabMenu();
        }
        UpdateTabDrag(drag, position);
        e.Handled = true;
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonUp(e);
        if (_tabDrag is not { } drag) return;
        var position = e.GetPosition(this);
        if (!drag.Started && !drag.HasMoved(position))
        {
            _tabDrag = null;
            return;
        }

        // The release can arrive at a new position before a corresponding move event.
        var target = FindTabDropTarget(drag, position);
        CancelTabDrag();
        e.Handled = true;
        if (target is not { } drop)
        {
            var source = drag.Model.Window;
            var windowPosition = e.GetPosition(source);
            var viewportOrigin = _tabScroll!.TranslatePoint(default, source);
            var headerOrigin = drag.Header.TranslatePoint(default, source);
            // The detached tab starts at the leading edge of its new strip.
            var grabOffset = new Point(viewportOrigin.X + drag.Grab.X, headerOrigin.Y + drag.Grab.Y);
            _ = drag.Model.Run(() => drag.Model.DetachTabAsync(drag.Tab, windowPosition, grabOffset));
        }
        else if (drop.CanDrop(drag.Tab))
        {
            // An edge-scroll tick can leave the tab containers waiting for their next arrange pass.
            drop.Workspace._tabItems!.UpdateLayout();
            int index = drop.Workspace.FindTabSlot(drop, drag.Tab).Index;
            _ = drag.Model.Run(() => ReferenceEquals(drop.Workspace, this)
                ? drag.Model.ReorderTabAsync(drag.Tab, index)
                : drag.Model.MoveTabToWindowAsync(drag.Tab, drop.Model, index));
        }
    }

    protected override void OnLostMouseCapture()
    {
        base.OnLostMouseCapture();
        CancelTabDrag();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled || e.KeyboardModifiers != (ModifierKeys.Alt | ModifierKeys.Shift) ||
            e.Key is not (Key.Left or Key.Right) || DataContext is not WorkspaceModel model ||
            TabHeaderFromSource(e.OriginalSource) is not { DataContext: DocumentTab tab })
            return;
        int destination = model.Tabs.IndexOf(tab) + (e.Key == Key.Left ? -1 : 1);
        _ = model.Run(() => model.ReorderTabAsync(tab, destination));
        e.Handled = true;
    }

    internal bool CancelTabDrag()
    {
        if (_tabDrag is not { } drag) return false;
        _tabDrag = null;
        _tabScrollTimer.Stop();
        drag.HitTest.Dispose();
        if (!drag.Started)
        {
            drag.Header.ReleaseMouseCapture();
            return true;
        }
        drag.Tab.IsDragging = false;
        drag.PreviewWorkspace?.HideTabDragPreview();
        if (IsMouseCaptured) ReleaseMouseCapture();
        return true;
    }

    private void HideTabDragPreview()
    {
        if (_tabDragPreview is { } preview)
        {
            preview.Visibility = Visibility.Collapsed;
            preview.DataContext = null;
        }
        if (_tabDropMarker is { } marker) marker.Visibility = Visibility.Collapsed;
        if (_tabDetachHint is { } hint) hint.Visibility = Visibility.Collapsed;
        if (_emptyTabDropArea is { } empty) empty.Opacity = 0;
    }

    private WorkButton? TabHeaderFromSource(object? source)
    {
        for (var visual = source as Visual; visual is not null && !ReferenceEquals(visual, this);
            visual = VisualTreeHelper.GetParent(visual) as Visual)
        {
            if (visual is WorkButton { DataContext: DocumentTab tab } button)
                return ReferenceEquals(button.Command, tab.SelectCommand) ? button : null;
        }
        return null;
    }

    private Rect TabViewport() => BoundsInWorkspace(_tabScroll!);

    private Rect TabRailBounds(Rect viewport) =>
        _tabRail is { IsVisible: true } rail ? BoundsInWorkspace(rail) : viewport;

    private Rect BoundsInWorkspace(FrameworkElement element)
    {
        var topLeft = element.TranslatePoint(new Point(), this);
        return new Rect(topLeft.X, topLeft.Y, element.ActualWidth, element.ActualHeight);
    }

    private TabDropTarget? FindTabDropTarget(TabDrag drag, Point position)
    {
        var source = drag.Model.Window;
        var window = drag.HitTest.FindWindow(source, TranslatePoint(position, source), out var windowPosition);
        if (ReferenceEquals(window, source) || window is null && (position.X < 0 || position.X >= ActualWidth))
            return TabTargetAt(position, isSourceRail: true);
        if (window is null) return null;

        var workspace = window.WorkspaceView;
        return workspace.TabTargetAt(window.TranslatePoint(windowPosition, workspace));
    }

    private TabDropTarget? TabTargetAt(Point position, bool isSourceRail = false)
    {
        if (DataContext is not WorkspaceModel model || _tabScroll is null || _tabItems is null) return null;
        if (model.Tabs.Count == 0)
        {
            if (_emptyTabDropArea is not { } empty) return null;
            var area = BoundsInWorkspace(empty);
            return area.Contains(position) ? new TabDropTarget(this, model, position, area) : null;
        }
        var viewport = TabViewport();
        var rail = TabRailBounds(viewport);
        if (isSourceRail)
        {
            // Keep small horizontal overshoots in the strip when no other workspace is under the pointer.
            double top = Math.Max(0, rail.Top - TabRailDragMargin);
            double bottom = Math.Min(ActualHeight, rail.Bottom + TabRailDragMargin);
            rail = new Rect(-TabRailSideMargin, top, ActualWidth + 2 * TabRailSideMargin, Math.Max(0, bottom - top));
        }
        return rail.Contains(position) ? new TabDropTarget(this, model, position, viewport) : null;
    }

    private void UpdateTabDrag(TabDrag drag, Point position)
    {
        // MouseEnter can queue a tooltip before PreviewMouseMove reaches the drag handler.
        for (var hovered = Mouse.DirectlyOver as Visual; hovered is not null && !ReferenceEquals(hovered, this);
            hovered = VisualTreeHelper.GetParent(hovered) as Visual)
        {
            if (hovered is FrameworkElement { ToolTip: not null } owner)
                ToolTipService.HideToolTip(owner);
        }

        drag.Position = position;
        drag.Target = FindTabDropTarget(drag, position);
        var workspace = drag.Target?.Workspace ?? this;
        if (drag.PreviewWorkspace != workspace) drag.PreviewWorkspace?.HideTabDragPreview();
        drag.PreviewWorkspace = workspace;
        workspace.ShowTabDragPreview(drag, drag.Target?.Position ?? position, drag.Target?.Viewport ?? TabViewport());
        if (TabScrollVelocity(drag) == 0)
        {
            _tabScrollTimer.Stop();
        }
        else if (!_tabScrollTimer.IsEnabled)
        {
            drag.ScrollTimestamp = Stopwatch.GetTimestamp();
            _tabScrollTimer.Start();
        }
    }

    private void ShowTabDragPreview(TabDrag drag, Point position, Rect viewport)
    {
        bool detach = drag.Target is null;
        bool canInsert = drag.Target is { } target && target.CanDrop(drag.Tab);
        if (_tabDetachHint is { } hint) hint.Visibility = WorkspaceModel.Visible(detach);
        if (_emptyTabDropArea is { } empty)
            empty.Opacity = canInsert && drag.Target?.Model.Tabs.Count == 0 ? 1 : 0;
        if (_tabDragPreview is { } preview)
        {
            if (!ReferenceEquals(preview.DataContext, drag.Tab)) preview.DataContext = drag.Tab;
            preview.Visibility = WorkspaceModel.Visible(detach || canInsert);
            // The detach hint changes the size before the canvas's next layout pass.
            preview.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double left = Math.Clamp(position.X - Math.Clamp(drag.Grab.X, 0, preview.DesiredSize.Width), 4,
                Math.Max(4, ActualWidth - preview.DesiredSize.Width - 4));
            double previewHeight = preview.DesiredSize.Height;
            double bottom = Math.Max(4, ActualHeight - previewHeight - 4);
            double top = detach ? position.Y + 12 : viewport.Bottom + 7;
            if (detach && top > bottom) top = position.Y - previewHeight - 12;
            Canvas.SetLeft(preview, left);
            Canvas.SetTop(preview, Math.Clamp(top, 4, bottom));
        }

        if (_tabDropMarker is not { } marker) return;
        if (!canInsert || drag.Target is not { } drop)
        {
            marker.Visibility = Visibility.Collapsed;
            return;
        }
        (int index, double edge) = FindTabSlot(drop, drag.Tab);
        marker.Visibility = WorkspaceModel.Visible(index != drop.Model.Tabs.IndexOf(drag.Tab));
        double width = double.IsNaN(marker.Width) ? marker.ActualWidth : marker.Width;
        double height = double.IsNaN(marker.Height) ? marker.ActualHeight : marker.Height;
        double rowHeight = drop.Model.Tabs.Count == 0 ? viewport.Height : Math.Min(viewport.Height, _tabItems!.ActualHeight);
        Canvas.SetLeft(marker, Math.Clamp(edge - width / 2, viewport.Left, Math.Max(viewport.Left, viewport.Right - width)));
        Canvas.SetTop(marker, viewport.Top + Math.Max(0, (rowHeight - height) / 2));
    }

    private (int Index, double Marker) FindTabSlot(TabDropTarget target, DocumentTab tab)
    {
        int index = 0;
        double slot = target.Viewport.Left;
        foreach (var item in target.Model.Tabs)
        {
            if (ReferenceEquals(item, tab)) continue;
            if (_tabItems!.ItemContainerGenerator.ContainerFromItem(item) is FrameworkElement container)
            {
                double left = container.TranslatePoint(new Point(), this).X;
                if (target.Position.X < left + container.ActualWidth * .5) return (index, left);
                slot = left + container.ActualWidth;
            }
            index++;
        }
        return (index, slot);
    }

    private static double TabScrollVelocity(TabDrag drag)
    {
        if (drag.Target is not { } target || !target.CanDrop(drag.Tab) ||
            target.Workspace._tabScroll is not { IsVisible: true } scroll) return 0;
        double fromLeft = target.Position.X - target.Viewport.Left;
        double fromRight = target.Viewport.Right - target.Position.X;
        bool towardLeft = fromLeft <= fromRight;
        if (towardLeft ? scroll.HorizontalOffset <= 0 : scroll.HorizontalOffset >= scroll.ScrollableWidth)
            return 0;

        double proximity = 1 - Math.Clamp(Math.Min(fromLeft, fromRight) / ScrollEdge, 0, 1);
        return (towardLeft ? -MaximumTabScrollSpeed : MaximumTabScrollSpeed) * proximity;
    }

    private void ScrollDuringTabDrag(object? sender, EventArgs e)
    {
        if (_tabDrag is not { Started: true, Target: { } target } drag ||
            target.Workspace._tabScroll is not { } scroll) return;
        long now = Stopwatch.GetTimestamp();
        double seconds = Math.Min(Stopwatch.GetElapsedTime(drag.ScrollTimestamp, now).TotalSeconds, 0.08);
        drag.ScrollTimestamp = now;

        double velocity = TabScrollVelocity(drag);
        if (velocity != 0)
        {
            double offset = scroll.HorizontalOffset + velocity * seconds;
            scroll.ScrollToHorizontalOffset(Math.Clamp(offset, 0, scroll.ScrollableWidth));
        }
        UpdateTabDrag(drag, drag.Position);
    }

    private sealed class TabDrag(WorkspaceModel model, DocumentTab tab, WorkButton header, Point origin, Point grab)
    {
        internal WorkspaceModel Model { get; } = model;
        internal WorksWindow.TabDropHitTest HitTest { get; } = new(model.Windows);
        internal DocumentTab Tab { get; } = tab;
        internal WorkButton Header { get; } = header;
        internal Point Grab { get; } = grab;
        internal WorkspaceControl? PreviewWorkspace { get; set; }
        internal TabDropTarget? Target { get; set; }
        internal Point Position { get; set; }
        internal long ScrollTimestamp { get; set; }
        internal bool Started { get; set; }

        internal bool HasMoved(Point position)
        {
            var movement = position - origin;
            return movement.X * movement.X + movement.Y * movement.Y >= DragThreshold * DragThreshold;
        }
    }

    private readonly record struct TabDropTarget(WorkspaceControl Workspace, WorkspaceModel Model, Point Position, Rect Viewport)
    {
        internal bool CanDrop(DocumentTab tab) => Workspace.IsEnabled && (ReferenceEquals(Model, tab.Workspace) || Model.CanReceiveTab);
    }
}
