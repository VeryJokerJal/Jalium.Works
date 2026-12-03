using System.Diagnostics;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.UI.Threading;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Desktop;

[TemplatePart(Name = "PART_TabScroll", Type = typeof(ScrollViewer))]
[TemplatePart(Name = "PART_TabDropMarker", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_TabDragPreview", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_TabDetachHint", Type = typeof(FrameworkElement))]
public partial class WorkspaceControl
{
    private const double DragThreshold = 7;
    private const double TabBandTolerance = 10;
    private const double ScrollEdge = 32;
    private const double MaximumTabScrollSpeed = 1200;
    private readonly DispatcherTimer _tabScrollTimer = new() { Interval = TimeSpan.FromMilliseconds(32) };
    private ScrollViewer? _tabScroll;
    private FrameworkElement? _tabDropMarker;
    private FrameworkElement? _tabDragPreview;
    private FrameworkElement? _tabDetachHint;
    private TabDrag? _tabDrag;

    public WorkspaceControl()
    {
        _tabScrollTimer.Tick += ScrollDuringTabDrag;
        Unloaded += (_, _) => CancelTabDrag();
    }

    private void BindTabDragParts()
    {
        _tabScroll = GetTemplateChild("PART_TabScroll") as ScrollViewer;
        _tabDropMarker = GetTemplateChild("PART_TabDropMarker") as FrameworkElement;
        _tabDragPreview = GetTemplateChild("PART_TabDragPreview") as FrameworkElement;
        _tabDetachHint = GetTemplateChild("PART_TabDetachHint") as FrameworkElement;
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonDown(e);
        if (e.Handled || _tabScroll is null || _tabItems is null || DataContext is not WorkspaceModel model)
            return;

        var position = e.GetPosition(this);
        if (!TabViewport().Contains(position) ||
            TabHeaderFromSource(e.OriginalSource) is not { DataContext: DocumentTab tab } header || !model.CanMoveTab(tab))
            return;

        var tabOrigin = _tabItems.ItemContainerGenerator.ContainerFromItem(tab) is FrameworkElement container
            ? container.TranslatePoint(new Point(), this) : position;
        _tabDrag = new TabDrag(model, tab, header, position, position.X - tabOrigin.X);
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
            if (_tabDragPreview is { } preview)
            {
                preview.DataContext = drag.Tab;
                preview.Visibility = Visibility.Visible;
            }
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
        var viewport = TabViewport();
        bool detach = IsDetachedDrop(position, viewport);
        var windowPosition = detach ? e.GetPosition(drag.Model.Window) : (Point?)null;
        int destination = detach ? -1 : FindTabSlot(drag, viewport, position.X).Index;
        CancelTabDrag();
        e.Handled = true;
        _ = drag.Model.Run(() => detach
            ? drag.Model.DetachTabAsync(drag.Tab, windowPosition)
            : drag.Model.ReorderTabAsync(drag.Tab, destination));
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
        if (!drag.Started)
        {
            drag.Header.ReleaseMouseCapture();
            return true;
        }
        drag.Tab.IsDragging = false;
        if (_tabDragPreview is { } preview)
        {
            preview.Visibility = Visibility.Collapsed;
            preview.DataContext = null;
        }
        if (_tabDropMarker is { } marker) marker.Visibility = Visibility.Collapsed;
        if (_tabDetachHint is { } hint) hint.Visibility = Visibility.Collapsed;
        if (IsMouseCaptured) ReleaseMouseCapture();
        return true;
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

    private Rect TabViewport()
    {
        var scroll = _tabScroll!;
        var topLeft = scroll.TranslatePoint(new Point(), this);
        return new Rect(topLeft.X, topLeft.Y, scroll.ActualWidth, scroll.ActualHeight);
    }

    private bool IsDetachedDrop(Point position, Rect viewport) =>
        position.X < 0 || position.X >= ActualWidth ||
        position.Y < viewport.Top - TabBandTolerance || position.Y > viewport.Bottom + TabBandTolerance;

    private void UpdateTabDrag(TabDrag drag, Point position)
    {
        // MouseEnter can queue a tooltip before PreviewMouseMove reaches the drag handler.
        for (var hovered = Mouse.DirectlyOver as Visual; hovered is not null && !ReferenceEquals(hovered, this);
            hovered = VisualTreeHelper.GetParent(hovered) as Visual)
        {
            if (hovered is FrameworkElement { ToolTip: not null } owner)
                ToolTipService.HideToolTip(owner);
        }

        var viewport = TabViewport();
        drag.Position = position;
        drag.Detach = IsDetachedDrop(position, viewport);

        if (_tabDetachHint is { } hint) hint.Visibility = WorkspaceModel.Visible(drag.Detach);
        if (_tabDragPreview is { } preview)
        {
            double left = Math.Clamp(position.X - Math.Clamp(drag.GrabX, 16, 103), 4, Math.Max(4, ActualWidth - Math.Max(preview.ActualWidth, 144) - 4));
            double height = Math.Max(preview.ActualHeight, 36);
            double bottom = Math.Max(4, ActualHeight - height - 4);
            double top = drag.Detach ? position.Y + 12 : viewport.Bottom + 7;
            if (drag.Detach && top > bottom) top = position.Y - height - 12;
            Canvas.SetLeft(preview, left);
            Canvas.SetTop(preview, Math.Clamp(top, 4, bottom));
        }

        (int index, double edge) = drag.Detach ? (-1, viewport.Left) : FindTabSlot(drag, viewport, position.X);
        if (_tabDropMarker is { } marker)
        {
            marker.Visibility = WorkspaceModel.Visible(index >= 0 && index != drag.Model.Tabs.IndexOf(drag.Tab));
            double width = double.IsNaN(marker.Width) ? marker.ActualWidth : marker.Width;
            double height = double.IsNaN(marker.Height) ? marker.ActualHeight : marker.Height;
            double rowHeight = Math.Min(viewport.Height, _tabItems!.ActualHeight);
            Canvas.SetLeft(marker, Math.Clamp(edge - width / 2, viewport.Left, Math.Max(viewport.Left, viewport.Right - width)));
            Canvas.SetTop(marker, viewport.Top + Math.Max(0, (rowHeight - height) / 2));
        }
        if (TabScrollVelocity(drag, viewport) == 0)
        {
            _tabScrollTimer.Stop();
        }
        else if (!_tabScrollTimer.IsEnabled)
        {
            drag.ScrollTimestamp = Stopwatch.GetTimestamp();
            _tabScrollTimer.Start();
        }
    }

    private (int Index, double Marker) FindTabSlot(TabDrag drag, Rect viewport, double x)
    {
        int index = 0;
        double slot = viewport.Left;
        foreach (var item in drag.Model.Tabs)
        {
            if (ReferenceEquals(item, drag.Tab)) continue;
            if (_tabItems!.ItemContainerGenerator.ContainerFromItem(item) is FrameworkElement container)
            {
                double left = container.TranslatePoint(new Point(), this).X;
                if (x < left + container.ActualWidth * .5) return (index, left);
                slot = left + container.ActualWidth;
            }
            index++;
        }
        return (index, slot);
    }

    private double TabScrollVelocity(TabDrag drag, Rect viewport)
    {
        if (drag.Detach || _tabScroll is not { } scroll) return 0;
        double fromLeft = drag.Position.X - viewport.Left;
        double fromRight = viewport.Right - drag.Position.X;
        bool towardLeft = fromLeft <= fromRight;
        if (towardLeft ? scroll.HorizontalOffset <= 0 : scroll.HorizontalOffset >= scroll.ScrollableWidth)
            return 0;

        double proximity = 1 - Math.Clamp(Math.Min(fromLeft, fromRight) / ScrollEdge, 0, 1);
        return (towardLeft ? -MaximumTabScrollSpeed : MaximumTabScrollSpeed) * proximity;
    }

    private void ScrollDuringTabDrag(object? sender, EventArgs e)
    {
        if (_tabDrag is not { Started: true } drag || _tabScroll is not { } scroll) return;
        long now = Stopwatch.GetTimestamp();
        double seconds = Math.Min(Stopwatch.GetElapsedTime(drag.ScrollTimestamp, now).TotalSeconds, 0.08);
        drag.ScrollTimestamp = now;

        double velocity = TabScrollVelocity(drag, TabViewport());
        if (velocity != 0)
        {
            double offset = scroll.HorizontalOffset + velocity * seconds;
            scroll.ScrollToHorizontalOffset(Math.Clamp(offset, 0, scroll.ScrollableWidth));
        }
        UpdateTabDrag(drag, drag.Position);
    }

    private sealed class TabDrag(WorkspaceModel model, DocumentTab tab, WorkButton header, Point origin, double grabX)
    {
        internal WorkspaceModel Model { get; } = model;
        internal DocumentTab Tab { get; } = tab;
        internal WorkButton Header { get; } = header;
        internal double GrabX { get; } = grabX;
        internal Point Position { get; set; }
        internal long ScrollTimestamp { get; set; }
        internal bool Started { get; set; }
        internal bool Detach { get; set; }

        internal bool HasMoved(Point position)
        {
            var movement = position - origin;
            return movement.X * movement.X + movement.Y * movement.Y >= DragThreshold * DragThreshold;
        }
    }
}
