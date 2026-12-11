using System.Collections.Specialized;
using System.Diagnostics;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.UI.Threading;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Desktop;

[TemplatePart(Name = "PART_TabScroll", Type = typeof(ScrollViewer))]
[TemplatePart(Name = "PART_TabRail", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_TabDropMarker", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_TabCapacityHint", Type = typeof(ContentPresenter))]
[TemplatePart(Name = "PART_TabDragPreview", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_TabDragFace", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_TabDetachHint", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_TabDetachPopup", Type = typeof(Popup))]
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
    private ContentPresenter? _tabCapacityHint;
    private FrameworkElement? _tabDragPreview;
    private FrameworkElement? _tabDragFace;
    private FrameworkElement? _tabDetachHint;
    private Popup? _tabDetachPopup;
    private FrameworkElement? _emptyTabDropArea;
    private DocumentTabPanel? _incomingTabPanel;
    private DocumentTab? _incomingLeadingTab;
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
        _tabCapacityHint = GetTemplateChild("PART_TabCapacityHint") as ContentPresenter;
        _tabDragPreview = GetTemplateChild("PART_TabDragPreview") as FrameworkElement;
        _tabDragFace = GetTemplateChild("PART_TabDragFace") as FrameworkElement;
        _tabDetachHint = GetTemplateChild("PART_TabDetachHint") as FrameworkElement;
        _tabDetachPopup = GetTemplateChild("PART_TabDetachPopup") as Popup;
        if (_tabDetachPopup is { } popup) popup.PlacementTarget = this;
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
        if (_tabDrag is not { } drag || IsNativeTabDragSource) return;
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
            // Native capture can synchronously cancel a pending drag.
            if (!ReferenceEquals(_tabDrag, drag))
            {
                ReleaseMouseCapture();
                return;
            }
            var container = TabContainer(drag.Tab);
            drag.Start(PanelOf(container), container?.DesiredSize.Width ?? drag.Header.ActualWidth);
            drag.Model.Tabs.CollectionChanged += CancelDragOnTabsChanged;
            drag.Model.DismissTabMenu();
        }
        e.Handled = true;
        if (!TryHandOffWaylandTabDrag(drag, position))
            UpdateTabDrag(drag, position);
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonUp(e);
        if (_tabDrag is not { } drag || IsNativeTabDragSource) return;
        if (!drag.Started)
        {
            // Let the tab button finish an ordinary click.
            _tabDrag = null;
            return;
        }
        var position = e.GetPosition(this);

        // Resolve a started drag at the actual release point.
        HideFloatingTabPreview();
        var target = FindTabDropTarget(drag, position);
        int index = -1;
        if (target is { } receiver && receiver.CanDrop(drag.Tab))
        {
            // Clear the projection after resolving the slot so removing its width cannot scroll the rail first.
            receiver.Workspace._tabItems!.UpdateLayout();
            index = receiver.Workspace.FindTabSlot(receiver, drag).Index;
        }
        if (!ReferenceEquals(_tabDrag, drag)) return;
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
        if (!IsNativeTabDragSource) CancelTabDrag();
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

    internal void CancelLocalTabDragOnDeactivation()
    {
        if (_tabDrag is not null && !IsNativeTabDragSource) CancelTabDrag();
    }

    internal bool CancelTabDrag()
    {
        if (CancelNativeTabDrag()) return true;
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
        HideFloatingTabPreview();
        if (_tabDragPreview is { } preview)
        {
            preview.Visibility = Visibility.Collapsed;
            preview.DataContext = null;
            preview.Clip = null;
        }
        if (_tabDropMarker is { } marker) marker.Visibility = Visibility.Collapsed;
        SetTabCapacityHint(null);
        if (_tabDetachHint is { } hint) hint.Visibility = Visibility.Collapsed;
        if (_emptyTabDropArea is { } empty) empty.Opacity = 0;
    }

    private void SetTabCapacityHint(string? message)
    {
        if (_tabCapacityHint is not { } hint || Equals(hint.Content, message)) return;
        hint.Content = message;
        hint.Visibility = WorkspaceModel.Visible(message is not null);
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
        var window = drag.HitTest.FindWindow(source, TranslatePoint(position, source), out var windowPosition, out bool allowSourceRail);
        if (allowSourceRail) return TabTargetAt(position, isSourceRail: true);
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
        if (!_tabScroll.IsVisible) return null;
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
        // The native point lookup can see the popup at its previous position.
        if (_tabDetachPopup is { IsOpen: true }) ShowFloatingTabPreview(drag, position);
        UpdateTabDragPreview(drag, FindTabDropTarget(drag, position), position, useNativePreview: false);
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

    private void UpdateTabDragPreview(TabDrag drag, TabDropTarget? target, Point? position, bool useNativePreview)
    {
        drag.Target = target;
        var workspace = target?.Workspace ?? this;
        drag.TargetAcceptsDrop = target?.CanDrop(drag.Tab) == true;
        var slot = drag.TargetAcceptsDrop && target is { } drop
            ? workspace.FindTabSlot(drop, drag)
            : (Index: -1, Left: 0d);
        int destination = drag.SourceIndex;
        if (drag.Target is null || slot.Index >= 0 && !ReferenceEquals(workspace, this))
            destination = -1;
        else if (slot.Index >= 0)
            destination = slot.Index;
        bool showMovingTab = drag.Target is null || slot.Index >= 0;
        drag.ProjectReorder(destination, previewIsLeading: drag.Target is null || slot.Index == 0 || !showMovingTab && drag.SourceIndex == 0);
        drag.Tab.IsDragging = showMovingTab;

        var previewPosition = target?.Position ?? position;
        var previewWorkspace = previewPosition.HasValue ? workspace : null;
        if (drag.PreviewWorkspace != previewWorkspace) drag.PreviewWorkspace?.HideTabDragPreview();
        drag.PreviewWorkspace = previewWorkspace;
        if (previewPosition is { } point)
            workspace.ShowTabDragPreview(drag, point, target?.Viewport ?? TabViewport(), slot, useNativePreview);
    }

    private void ShowTabDragPreview(TabDrag drag, Point position, Rect viewport, (int Index, double Left) slot,
        bool useNativePreview)
    {
        bool detach = drag.Target is null;
        bool canInsert = slot.Index >= 0;
        bool emptyRail = drag.Target?.Model.Tabs.Count == 0;
        var firstTargetTab = canInsert && drag.Target is { } target && !ReferenceEquals(target.Model, drag.Model)
            ? target.Model.Tabs.FirstOrDefault()
            : null;
        var incomingPanel = firstTargetTab is not null ? PanelOf(TabContainer(firstTargetTab)) : null;
        SetIncomingTabGap(incomingPanel, slot.Index, drag.SlotWidth, firstTargetTab);

        bool floating = detach && !useNativePreview && ShowFloatingTabPreview(drag, position);
        if (!floating) HideFloatingTabPreview();
        bool inlineDetach = detach && !floating;
        double rowHeight = emptyRail ? viewport.Height : Math.Min(viewport.Height, _tabItems!.ActualHeight);
        if (_tabDetachHint is { } hint) hint.Visibility = WorkspaceModel.Visible(inlineDetach);
        SetTabCapacityHint(drag.Target?.CapacityHint(drag.Tab));
        if (_tabDragFace is { } face) face.Visibility = WorkspaceModel.Visible(!useNativePreview);
        if (_emptyTabDropArea is { } empty)
            empty.Opacity = canInsert && emptyRail ? 1 : 0;
        if (_tabDragPreview is { } preview)
        {
            bool visible = inlineDetach || canInsert && !useNativePreview;
            preview.Visibility = WorkspaceModel.Visible(visible);
            if (visible)
            {
                if (!ReferenceEquals(preview.DataContext, drag.Tab)) preview.DataContext = drag.Tab;
                PlaceTabDragPreview(preview, drag, position, viewport, rowHeight, inlineDetach);
            }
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
        Canvas.SetLeft(marker, Math.Clamp(slot.Left - width / 2, viewport.Left, Math.Max(viewport.Left, viewport.Right - width)));
        Canvas.SetTop(marker, viewport.Top + Math.Max(0, (rowHeight - height) / 2));
    }

    private bool ShowFloatingTabPreview(TabDrag drag, Point position)
    {
        // A no-activate popup can draw outside the source while the workspace owns capture.
        if (!drag.HitTest.SupportsFloatingPreview ||
            _tabDetachPopup is not { Child: ContentPresenter content } popup) return false;

        if (!ReferenceEquals(content.Content, drag.Tab)) content.Content = drag.Tab;
        var window = drag.Model.Window;
        var pointer = TranslatePoint(position, window);
        content.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var origin = window.DetachedTabPreviewOrigin(pointer, drag.Grab.X, content.DesiredSize);
        popup.PlacementRectangle = new Rect(origin.X, origin.Y, 0, 0);
        popup.IsOpen = true;
        return true;
    }

    private void HideFloatingTabPreview()
    {
        if (_tabDetachPopup is not { IsOpen: true } popup) return;
        popup.IsOpen = false;
        if (popup.Child is ContentPresenter content) content.Content = null;
    }

    private void PlaceTabDragPreview(FrameworkElement preview, TabDrag drag, Point position, Rect viewport,
        double rowHeight, bool detach)
    {
        // Keep the grab point under the pointer while the gap and marker indicate the insertion slot.
        preview.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = preview.DesiredSize;
        double left = position.X - drag.Grab.X;
        double top = viewport.Top + Math.Max(0, (rowHeight - size.Height) / 2);
        if (detach)
        {
            left = Math.Clamp(left, 4, Math.Max(4, ActualWidth - size.Width - 4));
            double bottom = Math.Max(4, ActualHeight - size.Height - 4);
            top = position.Y + 12;
            if (top > bottom) top = position.Y - size.Height - 12;
            top = Math.Clamp(top, 4, bottom);
            preview.Clip = null;
        }
        else
        {
            // Clip the moving tab at the rail edges as the insertion slot scrolls.
            double visibleLeft = Math.Max(viewport.Left, left);
            double visibleRight = Math.Min(viewport.Right, left + size.Width);
            preview.Clip = left < viewport.Left || left + size.Width > viewport.Right
                ? new RectangleGeometry(new Rect(visibleLeft - left, 0, Math.Max(0, visibleRight - visibleLeft), size.Height))
                : null;
        }
        Canvas.SetLeft(preview, left);
        Canvas.SetTop(preview, top);
    }

    private void SetIncomingTabGap(DocumentTabPanel? panel, int index, double width, DocumentTab? firstTab = null)
    {
        var leadingTab = panel is not null && index == 0 ? firstTab : null;
        if (!ReferenceEquals(_incomingLeadingTab, leadingTab))
        {
            if (_incomingLeadingTab is { } previous)
                previous.IsLeading = ReferenceEquals(previous.Workspace.Tabs.FirstOrDefault(), previous);
            _incomingLeadingTab = leadingTab;
        }
        if (leadingTab is not null) leadingTab.IsLeading = false;

        if (!ReferenceEquals(_incomingTabPanel, panel))
        {
            _incomingTabPanel?.PreviewOrder(-1, -1);
            _incomingTabPanel = panel;
        }
        panel?.PreviewOrder(-1, index, width);
    }

    private (int Index, double Left) FindTabSlot(TabDropTarget target, TabDrag drag)
    {
        // Resolve the slot from the same leading edge used to draw the tab.
        double dragLeft = target.Position.X - drag.Grab.X;
        int index = 0;
        double slot = target.Viewport.Left;
        double sourceWidth = 0;
        foreach (var item in target.Model.Tabs)
        {
            var container = TabContainer(item);
            if (ReferenceEquals(item, drag.Tab))
            {
                sourceWidth = container?.DesiredSize.Width ?? 0;
                continue;
            }

            if (container is not null)
            {
                double left = PanelOf(container) is { } panel
                    ? panel.OriginalLeft(container, this)
                    : container.TranslatePoint(default, this).X;
                // Use geometry before preview offsets, with the source width removed.
                left -= sourceWidth;
                double width = container.DesiredSize.Width;
                if (dragLeft < left + width / 2) return (index, left);
                slot = left + width;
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
        if (_tabDrag is not { Started: true } drag || IsNativeTabDragSource) return;
        ScrollTabRail(drag);
        UpdateTabDrag(drag, drag.Position);
    }

    private static bool ScrollTabRail(TabDrag drag)
    {
        if (drag.Target?.Workspace._tabScroll is not { } scroll) return false;
        long now = Stopwatch.GetTimestamp();
        double seconds = Math.Min(Stopwatch.GetElapsedTime(drag.ScrollTimestamp, now).TotalSeconds, 0.08);
        drag.ScrollTimestamp = now;

        double velocity = TabScrollVelocity(drag);
        if (velocity == 0) return false;
        double offset = scroll.HorizontalOffset + velocity * seconds;
        scroll.ScrollToHorizontalOffset(Math.Clamp(offset, 0, scroll.ScrollableWidth));
        return true;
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
        internal bool TargetAcceptsDrop { get; set; }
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

        internal void ProjectReorder(int destination, bool previewIsLeading)
        {
            Panel?.PreviewOrder(SourceIndex, destination);
            int leading = 0;
            if (destination == 0) leading = SourceIndex;
            else if (SourceIndex == 0) leading = 1;
            SetLeadingTab(leading, previewIsLeading);
        }

        internal void ResetProjection()
        {
            Panel?.PreviewOrder(-1, -1);
            SetLeadingTab(0, ReferenceEquals(Model.Tabs.FirstOrDefault(), Tab));
        }

        private void SetLeadingTab(int leading, bool previewIsLeading)
        {
            for (int index = 0; index < Model.Tabs.Count; index++)
            {
                var item = Model.Tabs[index];
                item.IsLeading = ReferenceEquals(item, Tab) ? previewIsLeading : index == leading;
            }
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

        internal string? CapacityHint(DocumentTab tab) => Workspace.IsEnabled && !ReferenceEquals(Model, tab.Workspace)
            ? Model.TabCapacityHint
            : null;

        internal bool CanPreview(DocumentTab tab) => CanDrop(tab) || CapacityHint(tab) is not null;
    }
}
