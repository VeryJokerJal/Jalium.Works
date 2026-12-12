using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.UI.Threading;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Project;

public sealed partial class ProjectWorkspace
{
    private ScrollViewer? boardScroll;
    private Window? dragWindow;
    private FrameworkElement? boardPreview, boardMarker;
    private readonly DispatcherTimer scrollTimer = new() { Interval = TimeSpan.FromMilliseconds(32) };
    private CardDrag? drag;

    private sealed class CardDrag(CardView item, long revision, Point origin)
    {
        internal CardView Item { get; } = item;
        internal long Revision { get; } = revision;
        internal Point Origin { get; } = origin;
        internal Point Pointer { get; set; } = origin;
        internal bool Started { get; set; }
    }
    private readonly record struct CardDrop(Guid? Bucket, Guid? Before, double X, double Y, double Width);

    private void ConnectBoard()
    {
        boardScroll = GetTemplateChild("PART_BoardScroll") as ScrollViewer;
        boardPreview = GetTemplateChild("PART_BoardPreview") as FrameworkElement;
        boardMarker = GetTemplateChild("PART_BoardMarker") as FrameworkElement;
        if (boardScroll is null) return;
        boardScroll.SizeChanged += ResizeBoard;
        view.ResizeBoard(boardScroll.ActualWidth);
    }

    private void DisconnectBoard()
    {
        CancelMove();
        if (boardScroll is not null) boardScroll.SizeChanged -= ResizeBoard;
        boardScroll = null;
        boardPreview = boardMarker = null;
    }

    private void ResizeBoard(object sender, SizeChangedEventArgs args) => view.ResizeBoard(boardScroll?.ActualWidth ?? 0);
    private void OnBoardUnloaded(object? sender, RoutedEventArgs args) => CancelMove();

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonDown(e);
        if (e.Handled || boardScroll is null || !view.BoardCanMove || Session is null) return;
        for (var v = e.OriginalSource as Visual; v is not null && v != this; v = VisualTreeHelper.GetParent(v) as Visual)
        {
            if (v is not WorkButton { DataContext: CardView item }) continue;
            drag = new(item, Session.Current.Plan.Revision, e.GetPosition(boardScroll));
            return;
        }
    }

    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        base.OnPreviewMouseMove(e);
        if (drag is not { } d || boardScroll is null) return;
        if (e.LeftButton != MouseButtonState.Pressed || !view.BoardCanMove ||
            d.Revision != Session?.Current.Plan.Revision) { CancelMove(); return; }
        d.Pointer = e.GetPosition(boardScroll);
        if (!d.Started)
        {
            if (Math.Max(Math.Abs(d.Pointer.X - d.Origin.X), Math.Abs(d.Pointer.Y - d.Origin.Y)) < 5) return;
            if (!CaptureMouse()) { CancelMove(); return; }
            if (drag != d) { ReleaseMouseCapture(); return; }
            d.Started = true;
            // Mouse capture does not redirect keyboard events when focus belongs to the host or its chrome.
            dragWindow = Window.GetWindow(this);
            dragWindow?.AddHandler(PreviewKeyDownEvent, (KeyEventHandler)CancelWithEscape, handledEventsToo: true);
            scrollTimer.Start();
            if (boardPreview is { } preview)
            {
                preview.DataContext = d.Item;
                preview.Visibility = Visibility.Visible;
            }
        }
        ShowDrop(d);
        e.Handled = true;
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonUp(e);
        if (drag is not { } d) return;
        if (!d.Started || boardScroll is null) { drag = null; return; }
        var target = HitDrop(e.GetPosition(boardScroll), d.Item.Id);
        CancelMove();
        e.Handled = true;
        if (target is { } hit) view.Move(d.Item.Id, hit.Bucket, hit.Before, d.Revision);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        CancelWithEscape(this, e);
    }

    private void CancelWithEscape(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || drag is not { Started: true }) return;
        CancelMove();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture()
    {
        base.OnLostMouseCapture();
        CancelMove();
    }

    private void CancelMove()
    {
        bool release = drag is { Started: true };
        drag = null;
        dragWindow?.RemoveHandler(PreviewKeyDownEvent, (KeyEventHandler)CancelWithEscape);
        dragWindow = null;
        scrollTimer.Stop();
        if (boardPreview is not null) { boardPreview.Visibility = Visibility.Collapsed; boardPreview.DataContext = null; }
        if (boardMarker is not null) boardMarker.Visibility = Visibility.Collapsed;
        if (release && IsMouseCaptured) ReleaseMouseCapture();
    }

    // Query realized template bounds, including horizontal and vertical scroll offsets.
    private static IEnumerable<FrameworkElement> Elements<T>(DependencyObject root) where T : FrameworkElement
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            if (VisualTreeHelper.GetChild(root, i) is not DependencyObject child) continue;
            if (child is T { IsVisible: true } element) yield return element;
            foreach (var match in Elements<T>(child)) yield return match;
        }
    }

    private CardDrop? HitDrop(Point pointer, Guid source)
    {
        if (boardScroll is not { } rail || pointer.X < 0 || pointer.X >= rail.ActualWidth ||
            pointer.Y < 0 || pointer.Y >= rail.ActualHeight) return null;
        foreach (var element in Elements<Border>(rail))
        {
            if (element.Name != "PART_BoardLane" || element.DataContext is not LaneView lane) continue;
            var origin = element.TranslatePoint(default, rail);
            if (pointer.X < origin.X || pointer.X > origin.X + element.ActualWidth) continue;
            double top = origin.Y + 48;
            foreach (var button in Elements<WorkButton>(element))
            {
                if (button.DataContext is not CardView card || card.Id == source) continue;
                var point = button.TranslatePoint(default, rail);
                if (pointer.Y < point.Y + button.ActualHeight * 0.5)
                    return new(lane.Id, card.Id, origin.X + 9, point.Y - 5, element.ActualWidth - 18);
                top = point.Y + button.ActualHeight + 3;
            }
            return new(lane.Id, null, origin.X + 9, top, element.ActualWidth - 18);
        }
        return null;
    }

    private void ShowDrop(CardDrag d)
    {
        if (boardScroll is not { } rail) return;
        var hit = HitDrop(d.Pointer, d.Item.Id);
        if (boardPreview is { } preview)
        {
            Canvas.SetLeft(preview, Math.Clamp(d.Pointer.X + 10, 0, Math.Max(0, rail.ActualWidth - preview.Width)));
            Canvas.SetTop(preview, Math.Clamp(d.Pointer.Y + 12, 0, Math.Max(0, rail.ActualHeight - preview.Height)));
        }
        if (boardMarker is not { } marker) return;
        marker.Visibility = hit.HasValue ? Visibility.Visible : Visibility.Collapsed;
        if (hit is not { } drop) return;
        Canvas.SetLeft(marker, drop.X);
        Canvas.SetTop(marker, Math.Clamp(drop.Y, 0, Math.Max(0, rail.ActualHeight - 3)));
        marker.Width = Math.Max(1, drop.Width);
    }

    private void AutoScroll(object? sender, EventArgs args)
    {
        if (boardScroll is not { } rail || drag is not { Started: true } d) return;
        if (!view.BoardCanMove || !rail.IsVisible) { CancelMove(); return; }
        static double Speed(double p, double size) => p < 0 || p > size ? 0 :
            p < 30 ? (p - 30) * 0.55 : p > size - 30 ? (p - size + 30) * 0.55 : 0;
        double x = Math.Clamp(rail.HorizontalOffset + Speed(d.Pointer.X, rail.ActualWidth), 0, rail.ScrollableWidth);
        double y = Math.Clamp(rail.VerticalOffset + Speed(d.Pointer.Y, rail.ActualHeight), 0, rail.ScrollableHeight);
        if (x == rail.HorizontalOffset && y == rail.VerticalOffset) return;
        rail.ScrollToHorizontalOffset(x);
        rail.ScrollToVerticalOffset(y);
        UpdateLayout();
        ShowDrop(d);
    }
}
