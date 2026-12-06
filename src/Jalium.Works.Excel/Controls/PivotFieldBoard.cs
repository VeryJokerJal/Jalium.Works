using System.Collections.Immutable;
using System.Windows.Input;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.UI.Threading;

namespace Jalium.Works.Excel;

/// <summary>The text displayed by the field layout template.</summary>
public sealed record PivotFieldTile(string Title, string? Detail = null)
{
    public bool HasDetail => !string.IsNullOrEmpty(Detail);
    public string AccessibleName => HasDetail ? $"{Title} · {Detail}" : Title;
}

public sealed record PivotFieldBoardItems(ImmutableArray<PivotFieldTile> Source, ImmutableArray<PivotFieldTile> Rows,
    ImmutableArray<PivotFieldTile> Columns, ImmutableArray<PivotFieldTile> Values, ImmutableArray<PivotFieldTile> Filters)
{
    public static PivotFieldBoardItems Empty { get; } = new([], [], [], [], []);

    internal ImmutableArray<PivotFieldTile> ForArea(PivotFieldArea area) => area switch
    {
        PivotFieldArea.Row => Rows,
        PivotFieldArea.Column => Columns,
        PivotFieldArea.Value => Values,
        PivotFieldArea.Filter => Filters,
        _ => Source
    };
}

/// <summary>A lookless editor for placing and reordering the fields of a pivot layout.</summary>
[TemplatePart(Name = "PART_Rows", Type = typeof(ListBox))]
[TemplatePart(Name = "PART_Columns", Type = typeof(ListBox))]
[TemplatePart(Name = "PART_Values", Type = typeof(ListBox))]
[TemplatePart(Name = "PART_Filters", Type = typeof(ListBox))]
[TemplatePart(Name = "PART_Source", Type = typeof(ListBox))]
[TemplatePart(Name = "PART_RowZone", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_ColumnZone", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_ValueZone", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_FilterZone", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_SourceZone", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_DropMarker", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_DragPreview", Type = typeof(FrameworkElement))]
public sealed class PivotFieldBoard : Control
{
    private static readonly DependencyPropertyKey CanDropHerePropertyKey = DependencyProperty.RegisterReadOnly(nameof(CanDropHere),
        typeof(bool), typeof(PivotFieldBoard), new PropertyMetadata(false));
    public static readonly DependencyProperty CanDropHereProperty = CanDropHerePropertyKey.DependencyProperty;

    public static readonly DependencyProperty ItemsProperty = DependencyProperty.Register(nameof(Items), typeof(PivotFieldBoardItems),
        typeof(PivotFieldBoard), new PropertyMetadata(PivotFieldBoardItems.Empty,
            (owner, _) => ((PivotFieldBoard)owner).RefreshItems()));
    public static readonly DependencyProperty SelectionProperty = DependencyProperty.Register(nameof(Selection), typeof(PivotFieldLocation?),
        typeof(PivotFieldBoard), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            (owner, _) => ((PivotFieldBoard)owner).RefreshSelection()));
    public static readonly DependencyProperty DropCommandProperty = DependencyProperty.Register(nameof(DropCommand), typeof(ICommand),
        typeof(PivotFieldBoard), new PropertyMetadata(null, (owner, _) => ((PivotFieldBoard)owner).CancelDrag()));

    private static readonly string[] ListNames = ["PART_Rows", "PART_Columns", "PART_Values", "PART_Filters", "PART_Source"];
    private static readonly string[] ZoneNames = ["PART_RowZone", "PART_ColumnZone", "PART_ValueZone", "PART_FilterZone", "PART_SourceZone"];
    private readonly ListBox?[] _lists = new ListBox?[ListNames.Length];
    private readonly FrameworkElement?[] _zones = new FrameworkElement?[ListNames.Length];
    private readonly DispatcherTimer _scroll = new() { Interval = TimeSpan.FromMilliseconds(32) };
    private FrameworkElement? _marker, _preview;
    private Drag? _drag;
    private bool _syncing;
    private const double DragThreshold = 6;

    static PivotFieldBoard() => DefaultStyleKeyProperty.OverrideMetadata(typeof(PivotFieldBoard),
        new FrameworkPropertyMetadata(typeof(PivotFieldBoard)));

    public PivotFieldBoard()
    {
        _scroll.Tick += ScrollDuringDrag;
        Unloaded += (_, _) => CancelDrag();
    }

    public PivotFieldBoardItems Items
    {
        get => GetValue(ItemsProperty) as PivotFieldBoardItems ?? PivotFieldBoardItems.Empty;
        set => SetValue(ItemsProperty, value);
    }

    public PivotFieldLocation? Selection
    {
        get => GetValue(SelectionProperty) is PivotFieldLocation selected ? selected : null;
        set => SetValue(SelectionProperty, value);
    }

    public bool CanDropHere => GetValue(CanDropHereProperty) is true;

    public ICommand? DropCommand
    {
        get => GetValue(DropCommandProperty) as ICommand;
        set => SetValue(DropCommandProperty, value);
    }

    public override void OnApplyTemplate()
    {
        CancelDrag();
        foreach (var list in _lists)
            if (list is not null) list.SelectionChanged -= ListSelectionChanged;
        base.OnApplyTemplate();
        for (int index = 0; index < _lists.Length; index++)
        {
            _lists[index] = GetTemplateChild(ListNames[index]) as ListBox;
            _zones[index] = GetTemplateChild(ZoneNames[index]) as FrameworkElement ?? _lists[index];
            if (_lists[index] is { } list) list.SelectionChanged += ListSelectionChanged;
        }
        _marker = GetTemplateChild("PART_DropMarker") as FrameworkElement;
        _preview = GetTemplateChild("PART_DragPreview") as FrameworkElement;
        RefreshItems();
    }

    private void RefreshItems()
    {
        CancelDrag();
        _syncing = true;
        try
        {
            for (int index = 0; index < _lists.Length; index++)
            {
                if (_lists[index] is not { } list) continue;
                var items = Items.ForArea((PivotFieldArea)index);
                if (list.ItemsSource is ImmutableArray<PivotFieldTile> previous && previous.AsSpan().SequenceEqual(items.AsSpan()))
                    continue;
                list.ItemsSource = items;
            }
        }
        finally { _syncing = false; }
        RefreshSelection();
    }

    private void RefreshSelection()
    {
        if (_syncing) return;
        _syncing = true;
        try
        {
            for (int index = 0; index < _lists.Length; index++)
                if (_lists[index] is { } list)
                {
                    int selected = Selection is { } location && (int)location.Area == index && location.Index >= 0 &&
                        location.Index < list.Items.Count ? location.Index : -1;
                    if (list.SelectedIndex == selected) continue;
                    list.SelectedIndex = selected;
                    if (selected >= 0 && IsLoaded) list.ScrollIntoView(list.Items[selected]);
                }
        }
        finally { _syncing = false; }
    }

    private void ListSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || sender is not ListBox { SelectedIndex: >= 0 } list) return;
        int index = Array.IndexOf(_lists, list);
        if (index >= 0) SetCurrentValue(SelectionProperty, new PivotFieldLocation((PivotFieldArea)index, list.SelectedIndex));
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonDown(e);
        if (e.Handled || DropCommand is null || _drag is not null) return;
        var point = e.GetPosition(this);
        for (var visual = e.OriginalSource as Visual; visual is not null && !ReferenceEquals(this, visual);
            visual = VisualTreeHelper.GetParent(visual) as Visual)
        {
            if (visual is not ListBoxItem item) continue;
            for (int index = 0; index < _lists.Length; index++)
            {
                if (_lists[index] is not { } list) continue;
                int slot = list.ItemContainerGenerator.IndexFromContainer(item);
                var entries = Items.ForArea((PivotFieldArea)index);
                if ((uint)slot >= (uint)entries.Length || !VisibleBounds(item).Contains(point)) continue;
                UIElement anchor = (UIElement?)Window.GetWindow(this) ?? this;
                _drag = new(new((PivotFieldArea)index, slot), entries[slot], anchor, e.GetPosition(anchor));
                return;
            }
        }
    }

    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        base.OnPreviewMouseMove(e);
        if (_drag is not { } drag) return;
        if (e.LeftButton != MouseButtonState.Pressed) { CancelDrag(); return; }
        drag.Pointer = e.GetPosition(drag.Anchor);
        if (!drag.Started)
        {
            if (Math.Max(Math.Abs(drag.Pointer.X - drag.Origin.X), Math.Abs(drag.Pointer.Y - drag.Origin.Y)) < DragThreshold) return;
            if (!CaptureMouse()) { CancelDrag(); return; }
            drag.Started = true;
            _scroll.Start();
        }
        ShowDrop(drag);
        e.Handled = true;
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonUp(e);
        if (_drag is not { } drag) return;
        var target = drag.Started ? HitDrop(e.GetPosition(this), drag.Source) : null;
        CancelDrag();
        if (!drag.Started) return;
        e.Handled = true;
        if (target is { } hit && DropCommand is { } command && command.CanExecute(hit.Move)) command.Execute(hit.Move);
        FocusSelection();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Key != Key.Escape || _drag is not { Started: true }) return;
        CancelDrag();
        FocusSelection();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture()
    {
        base.OnLostMouseCapture();
        CancelDrag();
    }

    private void FocusSelection()
    {
        if (Selection is not { } location || (uint)location.Area >= (uint)_lists.Length ||
            _lists[(int)location.Area] is not { } list) return;
        if (list.ItemContainerGenerator.ContainerFromIndex(location.Index) is UIElement item) item.Focus();
        else list.Focus();
    }

    private void CancelDrag()
    {
        _drag = null;
        _scroll.Stop();
        SetValue(CanDropHerePropertyKey, false);
        if (_marker is not null) _marker.Visibility = Visibility.Collapsed;
        if (_preview is not null) { _preview.Visibility = Visibility.Collapsed; _preview.DataContext = null; }
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    private void ShowDrop(Drag drag)
    {
        var pointer = drag.Anchor.TranslatePoint(drag.Pointer, this);
        var hit = HitDrop(pointer, drag.Source);
        bool valid = hit is not null && DropCommand?.CanExecute(hit.Move) == true;
        SetValue(CanDropHerePropertyKey, valid);
        if (_preview is { } preview)
        {
            if (!ReferenceEquals(preview.DataContext, drag.Tile))
            {
                preview.DataContext = drag.Tile;
                preview.Visibility = Visibility.Visible;
                preview.Measure(new Size(ActualWidth, ActualHeight));
            }
            var size = preview.DesiredSize;
            Canvas.SetLeft(preview, Math.Clamp(pointer.X + 12, 0, Math.Max(0, ActualWidth - size.Width)));
            Canvas.SetTop(preview, Math.Clamp(pointer.Y + 15, 0, Math.Max(0, ActualHeight - size.Height)));
        }
        if (_marker is not { } marker) return;
        marker.Visibility = valid ? Visibility.Visible : Visibility.Collapsed;
        if (!valid || hit is null) return;
        Canvas.SetTop(marker, Math.Clamp(hit.Y, hit.Bounds.Top, Math.Max(hit.Bounds.Top, hit.Bounds.Bottom - 2)));
        Canvas.SetLeft(marker, hit.Bounds.Left + 5);
        marker.Width = Math.Max(1, hit.Bounds.Width - 10);
    }

    private DropHit? HitDrop(Point point, PivotFieldLocation source)
    {
        for (int index = 0; index < _lists.Length; index++)
        {
            if (_lists[index] is not { } list || _zones[index] is not { } zone || !VisibleBounds(zone).Contains(point)) continue;
            var area = (PivotFieldArea)index;
            var bounds = VisibleBounds(list);
            if (bounds.IsEmpty) return null;
            if (area == PivotFieldArea.Source)
                return source.Area == area ? null : new(new(source, new(area, 0)), bounds, bounds.Bottom - 2);
            int slot = list.Items.Count;
            double marker = bounds.Top + 3;
            for (int item = 0; item < list.Items.Count; item++)
            {
                if (list.ItemContainerGenerator.ContainerFromIndex(item) is not FrameworkElement element ||
                    VisibleBounds(element) is not { IsEmpty: false } tile) continue;
                if (point.Y < tile.Top + tile.Height / 2)
                    return new(new(source, new(area, item)), bounds, tile.Top);
                slot = item + 1;
                marker = tile.Bottom;
            }
            return new(new(source, new(area, slot)), bounds, Math.Min(bounds.Bottom - 2, marker));
        }
        return null;
    }

    private Rect VisibleBounds(FrameworkElement element)
    {
        if (!element.IsVisible || element.RenderSize.Width <= 0 || element.RenderSize.Height <= 0) return Rect.Empty;
        var result = new Rect(element.TranslatePoint(default, this), element.RenderSize);
        for (var parent = VisualTreeHelper.GetParent(element) as Visual; parent is not null && !result.IsEmpty;
            parent = VisualTreeHelper.GetParent(parent) as Visual)
        {
            if (parent is not FrameworkElement frame || !frame.ClipToBounds && frame is not ScrollContentPresenter) continue;
            var clip = new Rect(frame.TranslatePoint(default, this), frame.RenderSize);
            double left = Math.Max(result.Left, clip.Left), top = Math.Max(result.Top, clip.Top);
            double right = Math.Min(result.Right, clip.Right), bottom = Math.Min(result.Bottom, clip.Bottom);
            result = left < right && top < bottom ? new Rect(left, top, right - left, bottom - top) : Rect.Empty;
        }
        return result;
    }

    private void ScrollDuringDrag(object? sender, EventArgs e)
    {
        if (_drag is not { Started: true } drag) return;
        var pointer = drag.Anchor.TranslatePoint(drag.Pointer, this);
        bool scrolled = false;
        for (int index = 0; index < _lists.Length; index++)
        {
            if (_lists[index] is not { } list || !VisibleBounds(list).Contains(pointer) ||
                FindScroll(list) is not { } inner) continue;
            scrolled = Scroll(inner, pointer);
            break;
        }
        if (!scrolled)
            for (var parent = VisualTreeHelper.GetParent(this) as Visual; parent is not null;
                parent = VisualTreeHelper.GetParent(parent) as Visual)
            {
                if (parent is not ScrollViewer outer) continue;
                scrolled = Scroll(outer, pointer);
                break;
            }
        if (scrolled)
        {
            UpdateLayout();
            ShowDrop(drag);
        }
    }

    private bool Scroll(ScrollViewer viewer, Point pointer)
    {
        var bounds = VisibleBounds(viewer);
        if (!bounds.Contains(pointer)) return false;
        double edge = Math.Min(bounds.Height / 3, 22);
        double delta = pointer.Y < bounds.Top + edge ? pointer.Y - bounds.Top - edge :
            pointer.Y > bounds.Bottom - edge ? pointer.Y - bounds.Bottom + edge : 0;
        double offset = Math.Clamp(viewer.VerticalOffset + delta * .42, 0, viewer.ScrollableHeight);
        if (offset == viewer.VerticalOffset) return false;
        viewer.ScrollToVerticalOffset(offset);
        return true;
    }

    private static ScrollViewer? FindScroll(Visual element)
    {
        if (element is ScrollViewer viewer) return viewer;
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(element); index++)
            if (VisualTreeHelper.GetChild(element, index) is Visual child && FindScroll(child) is { } found) return found;
        return null;
    }

    private sealed class Drag(PivotFieldLocation source, PivotFieldTile tile, UIElement anchor, Point origin)
    {
        internal PivotFieldLocation Source { get; } = source;
        internal PivotFieldTile Tile { get; } = tile;
        internal UIElement Anchor { get; } = anchor;
        internal Point Origin { get; } = origin;
        internal Point Pointer { get; set; } = origin;
        internal bool Started { get; set; }
    }

    private sealed record DropHit(PivotFieldMove Move, Rect Bounds, double Y);
}
