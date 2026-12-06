using System.Collections.Specialized;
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
    private const double TabRailVerticalTolerance = 18;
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
    private DocumentTabPanel? _incomingTabPanel;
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
        if (e.Handled || _tabDrag is not null || _tabScroll is null || _tabItems is null || DataContext is not WorkspaceModel model)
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
        if (e.LeftButton != MouseButtonState.Pressed || !drag.Model.CanMoveTab(drag.Tab))
        {
            CancelTabDrag();
            return;
        }

        var position = e.GetPosition(this);
        if (!drag.Started)
        {
            if (!drag.HasMoved(position)) return;
            if (!CaptureMouse())
            {
                CancelTabDrag();
                return;
            }
            var container = TabContainer(drag.Tab);
            drag.Start(PanelOf(container), container?.DesiredSize.Width ?? drag.Header.ActualWidth);
            drag.Model.Tabs.CollectionChanged += CancelDragOnTabsChanged;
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
        int index = -1;
        if (target is { } receiver && receiver.CanDrop(drag.Tab))
        {
            // Clear the projection after resolving the slot so removing its width cannot scroll the rail first.
            receiver.Workspace._tabItems!.UpdateLayout();
            index = receiver.Workspace.FindTabSlot(receiver, drag.Tab).Index;
        }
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
        else if (index >= 0)
        {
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
        drag.Model.Tabs.CollectionChanged -= CancelDragOnTabsChanged;
        drag.ResetProjection();
        drag.Tab.IsDragging = false;
        drag.PreviewWorkspace?.HideTabDragPreview();
        if (IsMouseCaptured) ReleaseMouseCapture();
        return true;
    }

    private void CancelDragOnTabsChanged(object? sender, NotifyCollectionChangedEventArgs e) => CancelTabDrag();

    private void HideTabDragPreview()
    {
        SetIncomingTabGap(null, -1, 0);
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

    private FrameworkElement? TabContainer(DocumentTab tab) =>
        _tabItems?.ItemContainerGenerator.ContainerFromItem(tab) as FrameworkElement;

    private static DocumentTabPanel? PanelOf(FrameworkElement? container) =>
        container is not null ? VisualTreeHelper.GetParent(container) as DocumentTabPanel : null;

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
            // Let horizontal drags stray above or below the source rail before switching to tear-off.
            rail = new Rect(-TabRailSideMargin, rail.Top - TabRailVerticalTolerance,
                ActualWidth + 2 * TabRailSideMargin, rail.Height + 2 * TabRailVerticalTolerance);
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
        var slot = drag.Target is { } target && target.CanDrop(drag.Tab)
            ? workspace.FindTabSlot(target, drag.Tab)
            : (Index: -1, Marker: 0d);
        int destination = ReferenceEquals(drag.Target?.Workspace, this) && slot.Index >= 0
            ? slot.Index : drag.SourceIndex;
        drag.ProjectReorder(destination);
        if (destination > drag.SourceIndex && drag.Panel is not null)
            slot.Marker -= drag.SlotWidth;

        if (drag.PreviewWorkspace != workspace) drag.PreviewWorkspace?.HideTabDragPreview();
        drag.PreviewWorkspace = workspace;
        workspace.ShowTabDragPreview(drag, drag.Target?.Position ?? position, drag.Target?.Viewport ?? TabViewport(), slot);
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

    private void ShowTabDragPreview(TabDrag drag, Point position, Rect viewport, (int Index, double Marker) slot)
    {
        bool detach = drag.Target is null;
        bool canInsert = slot.Index >= 0;
        bool emptyRail = drag.Target?.Model.Tabs.Count == 0;
        var incomingPanel = canInsert && drag.Target is { } target && !ReferenceEquals(target.Model, drag.Model) && !emptyRail
            ? PanelOf(TabContainer(target.Model.Tabs[0]))
            : null;
        SetIncomingTabGap(incomingPanel, slot.Index, drag.SlotWidth);

        double rowHeight = emptyRail ? viewport.Height : Math.Min(viewport.Height, _tabItems!.ActualHeight);
        if (_tabDetachHint is { } hint) hint.Visibility = WorkspaceModel.Visible(detach);
        if (_emptyTabDropArea is { } empty)
            empty.Opacity = canInsert && emptyRail ? 1 : 0;
        if (_tabDragPreview is { } preview)
        {
            if (!ReferenceEquals(preview.DataContext, drag.Tab)) preview.DataContext = drag.Tab;
            preview.Visibility = WorkspaceModel.Visible(detach || canInsert);
            // The detach hint changes the size before the canvas's next layout pass.
            preview.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double minLeft = detach ? 4 : viewport.Left;
            double maxRight = detach ? ActualWidth - 4 : viewport.Right;
            double left = incomingPanel is not null ? slot.Marker : position.X - Math.Clamp(drag.Grab.X, 0, preview.DesiredSize.Width);
            left = Math.Clamp(left, minLeft, Math.Max(minLeft, maxRight - preview.DesiredSize.Width));
            double previewHeight = preview.DesiredSize.Height;
            double bottom = Math.Max(4, ActualHeight - previewHeight - 4);
            double top = detach ? position.Y + 12 : viewport.Top + Math.Max(0, (rowHeight - previewHeight) / 2);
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
        marker.Visibility = WorkspaceModel.Visible(slot.Index != drop.Model.Tabs.IndexOf(drag.Tab));
        double width = double.IsNaN(marker.Width) ? marker.ActualWidth : marker.Width;
        double height = double.IsNaN(marker.Height) ? marker.ActualHeight : marker.Height;
        Canvas.SetLeft(marker, Math.Clamp(slot.Marker - width / 2, viewport.Left, Math.Max(viewport.Left, viewport.Right - width)));
        Canvas.SetTop(marker, viewport.Top + Math.Max(0, (rowHeight - height) / 2));
    }

    private void SetIncomingTabGap(DocumentTabPanel? panel, int index, double width)
    {
        if (!ReferenceEquals(_incomingTabPanel, panel))
        {
            _incomingTabPanel?.PreviewOrder(-1, -1);
            _incomingTabPanel = panel;
        }
        panel?.PreviewOrder(-1, index, width);
    }

    private (int Index, double Marker) FindTabSlot(TabDropTarget target, DocumentTab tab)
    {
        int index = 0;
        double slot = target.Viewport.Left;
        foreach (var item in target.Model.Tabs)
        {
            if (ReferenceEquals(item, tab)) continue;
            if (TabContainer(item) is { } container)
            {
                double left = PanelOf(container) is { } panel
                    ? panel.OriginalLeft(container, this)
                    : container.TranslatePoint(default, this).X;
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
        internal DocumentTabPanel? Panel { get; private set; }
        internal int SourceIndex { get; private set; }
        internal double SlotWidth { get; private set; }
        internal bool Started { get; private set; }

        internal void Start(DocumentTabPanel? panel, double slotWidth)
        {
            Panel = panel;
            SourceIndex = Model.Tabs.IndexOf(Tab);
            SlotWidth = slotWidth;
            Started = true;
            Tab.IsDragging = true;
        }

        internal void ProjectReorder(int destination)
        {
            if (Panel is null) return;
            Panel.PreviewOrder(SourceIndex, destination);
            int leading = 0;
            if (destination == 0) leading = SourceIndex;
            else if (SourceIndex == 0) leading = 1;
            SetLeadingTab(leading);
        }

        internal void ResetProjection()
        {
            Panel?.PreviewOrder(-1, -1);
            SetLeadingTab(0);
        }

        private void SetLeadingTab(int leading)
        {
            for (int index = 0; index < Model.Tabs.Count; index++) Model.Tabs[index].IsLeading = index == leading;
        }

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
