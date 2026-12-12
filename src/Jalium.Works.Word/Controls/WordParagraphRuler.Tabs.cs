using System.Globalization;
using Jalium.UI;
using Jalium.UI.Automation;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Input;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

/// <summary>A visible stop and whether it comes from the paragraph's style or numbering level.</summary>
public sealed record WordParagraphRulerTab(TextTabStop Stop, bool IsInherited);

/// <summary>A proposed change between two positions in points from the column edge.</summary>
public sealed record WordParagraphRulerTabMove(double Position, double Destination);

[TemplatePart(Name = "PART_TabTrack", Type = typeof(Canvas))]
public sealed partial class WordParagraphRuler
{
    public static readonly DependencyProperty TabStopsProperty = DependencyProperty.Register(nameof(TabStops),
        typeof(IReadOnlyList<WordParagraphRulerTab>), typeof(WordParagraphRuler),
        new PropertyMetadata(Array.Empty<WordParagraphRulerTab>(), (sender, _) => ((WordParagraphRuler)sender).RebuildTabHandles()));

    public static readonly DependencyProperty SelectedTabPositionProperty = DependencyProperty.Register(nameof(SelectedTabPosition),
        typeof(double?), typeof(WordParagraphRuler),
        new PropertyMetadata(null, (sender, _) => ((WordParagraphRuler)sender).UpdateTabSelection()));

    private Canvas? _tabTrack;
    private readonly List<WordParagraphRulerTabThumb> _tabHandles = [];
    private WordParagraphRulerTabThumb? _tabDrag;
    private double _tabDragOffset, _tabDragPosition;

    public IReadOnlyList<WordParagraphRulerTab> TabStops
    {
        get => (IReadOnlyList<WordParagraphRulerTab>?)GetValue(TabStopsProperty) ?? [];
        set => SetValue(TabStopsProperty, value);
    }

    public double? SelectedTabPosition
    {
        get => (double?)GetValue(SelectedTabPositionProperty);
        set => SetValue(SelectedTabPositionProperty, value);
    }

    public event EventHandler<double>? TabAddRequested;
    public event EventHandler<double>? TabSelectRequested;
    public event EventHandler<double>? TabRemoveRequested;
    public event EventHandler<WordParagraphRulerTabMove>? TabMoveRequested;

    private void AttachTabTrack()
    {
        _tabTrack = GetTemplateChild("PART_TabTrack") as Canvas;
        if (_tabTrack is not { } track) return;
        track.MouseLeftButtonDown += TabTrackPressed;
        track.SizeChanged += TabTrackResized;
        RebuildTabHandles();
    }

    private void DetachTabTrack()
    {
        if (_tabTrack is not { } track) return;
        track.MouseLeftButtonDown -= TabTrackPressed;
        track.SizeChanged -= TabTrackResized;
        ClearTabHandles(track);
        _tabTrack = null;
    }

    private void ClearTabHandles(Canvas track)
    {
        _tabDrag = null;
        foreach (var thumb in _tabHandles)
        {
            thumb.DragStarted -= StartTabDrag;
            thumb.DragDelta -= ContinueTabDrag;
            thumb.DragCompleted -= FinishTabDrag;
            thumb.GotKeyboardFocus -= TabFocused;
            thumb.PreviewKeyDown -= TabKey;
            thumb.CancelDrag();
            track.Children.Remove(thumb);
        }
        _tabHandles.Clear();
    }

    private void RebuildTabHandles()
    {
        if (_tabTrack is not { } track) return;
        ClearTabHandles(track);
        foreach (var tab in TabStops)
        {
            if (tab.Stop.Alignment == TextTabAlignment.Clear || !double.IsFinite(tab.Stop.Position)) continue;
            var thumb = new WordParagraphRulerTabThumb();
            thumb.SetStop(tab);
            thumb.DragStarted += StartTabDrag;
            thumb.DragDelta += ContinueTabDrag;
            thumb.DragCompleted += FinishTabDrag;
            thumb.GotKeyboardFocus += TabFocused;
            thumb.PreviewKeyDown += TabKey;
            _tabHandles.Add(thumb);
            track.Children.Add(thumb);
        }
        PositionTabHandles();
        UpdateTabSelection();
    }

    private void UpdateTabSelection()
    {
        foreach (var thumb in _tabHandles)
            thumb.IsCurrent = thumb.Stop.Position == SelectedTabPosition;
    }

    private void TabTrackResized(object sender, SizeChangedEventArgs e) => PositionTabHandles();

    private double TabScale => Math.Max(1, _tabTrack?.ActualWidth ?? 1) / Math.Max(1, Finite(BodyWidth));

    private void PositionTabHandles()
    {
        foreach (var thumb in _tabHandles)
        {
            double points = ReferenceEquals(thumb, _tabDrag) ? _tabDragPosition : thumb.Stop.Position;
            PositionTabHandle(thumb, points);
        }
    }

    private void PositionTabHandle(WordParagraphRulerTabThumb thumb, double points)
    {
        thumb.Visibility = points >= 0 && points <= BodyWidth ? Visibility.Visible : Visibility.Collapsed;
        double width = double.IsFinite(thumb.Width) ? thumb.Width : 18;
        Canvas.SetLeft(thumb, Mirror(points) * TabScale - width / 2);
    }

    private void TabTrackPressed(object sender, MouseButtonEventArgs e)
    {
        if (!IsEnabled || e.Handled || _tabTrack is not { ActualWidth: > 0 } track ||
            !ReferenceEquals(e.OriginalSource, track)) return;
        double position = RoundTabPosition(Mirror(e.GetPosition(track).X / TabScale));
        TabAddRequested?.Invoke(this, position);
        FocusTabAt(position);
        e.Handled = true;
    }

    private void TabFocused(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is WordParagraphRulerTabThumb thumb)
            TabSelectRequested?.Invoke(this, thumb.Stop.Position);
    }

    private void StartTabDrag(object sender, DragStartedEventArgs e)
    {
        if (sender is not WordParagraphRulerTabThumb thumb) return;
        _tabDrag = thumb;
        _tabDragPosition = thumb.Stop.Position;
        _tabDragOffset = 0;
        TabSelectRequested?.Invoke(this, thumb.Stop.Position);
    }

    private void ContinueTabDrag(object sender, DragDeltaEventArgs e)
    {
        if (_tabDrag is not { } thumb || !ReferenceEquals(sender, thumb)) return;
        _tabDragOffset += LogicalDelta(e.HorizontalChange) / TabScale;
        _tabDragPosition = RoundTabPosition(thumb.Stop.Position + _tabDragOffset);
        PositionTabHandle(thumb, _tabDragPosition);
    }

    private void FinishTabDrag(object sender, DragCompletedEventArgs e)
    {
        if (_tabDrag is not { } thumb || !ReferenceEquals(sender, thumb)) return;
        double destination = _tabDragPosition;
        _tabDrag = null;
        PositionTabHandle(thumb, thumb.Stop.Position);
        if (!e.Canceled)
            MoveTab(thumb, destination);
    }

    private void TabKey(object sender, KeyEventArgs e)
    {
        if (sender is not WordParagraphRulerTabThumb thumb) return;
        if (e.Key == Key.Escape && thumb.IsDragging)
            thumb.CancelDrag();
        else if (e.Key == Key.Delete && !thumb.IsDragging)
        {
            double position = thumb.Stop.Position;
            TabRemoveRequested?.Invoke(this, position);
            if (!_tabHandles.Contains(thumb))
            {
                var next = _tabHandles.Where(handle => handle.Visibility == Visibility.Visible)
                    .MinBy(handle => Math.Abs(handle.Stop.Position - position));
                if (next is not null) next.Focus();
                else Focus();
            }
        }
        else if (e.Key is Key.Left or Key.Right && !thumb.IsDragging)
        {
            double step = e.KeyboardModifiers.HasFlag(ModifierKeys.Shift) ? 6 : 1;
            MoveTab(thumb, RoundTabPosition(thumb.Stop.Position + LogicalDelta(e.Key == Key.Left ? -step : step)));
        }
        else
            return;
        e.Handled = true;
    }

    private void MoveTab(WordParagraphRulerTabThumb thumb, double destination)
    {
        double original = thumb.Stop.Position;
        if (destination == original) return;
        bool restoreFocus = thumb.IsKeyboardFocused;
        TabMoveRequested?.Invoke(this, new(original, destination));
        if (restoreFocus && !_tabHandles.Contains(thumb))
            FocusTabAt(SelectedTabPosition ?? destination);
    }

    private void FocusTabAt(double position) =>
        _tabHandles.FirstOrDefault(thumb => thumb.Stop.Position == position)?.Focus();

    private double RoundTabPosition(double position)
    {
        double max = Math.Floor(Math.Clamp(Finite(BodyWidth), 0, 1584) * 20) / 20;
        return Math.Clamp(Math.Round(Finite(position) * 20, MidpointRounding.AwayFromZero) / 20, 0, max);
    }
}

/// <summary>A focusable tab-stop handle whose appearance is supplied by the ruler's theme.</summary>
public sealed class WordParagraphRulerTabThumb : Thumb
{
    public static readonly DependencyProperty TabAlignmentProperty = DependencyProperty.Register(nameof(TabAlignment),
        typeof(TextTabAlignment), typeof(WordParagraphRulerTabThumb), new PropertyMetadata(TextTabAlignment.Left));

    public static readonly DependencyProperty IsInheritedProperty = DependencyProperty.Register(nameof(IsInherited),
        typeof(bool), typeof(WordParagraphRulerTabThumb), new PropertyMetadata(false));

    public static readonly DependencyProperty IsCurrentProperty = DependencyProperty.Register(nameof(IsCurrent),
        typeof(bool), typeof(WordParagraphRulerTabThumb), new PropertyMetadata(false));

    static WordParagraphRulerTabThumb() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WordParagraphRulerTabThumb),
        new FrameworkPropertyMetadata(typeof(WordParagraphRulerTabThumb)));

    public TextTabStop Stop { get; private set; } = new(0);
    public TextTabAlignment TabAlignment => (TextTabAlignment)GetValue(TabAlignmentProperty)!;
    public bool IsInherited => (bool)GetValue(IsInheritedProperty)!;

    public bool IsCurrent
    {
        get => (bool)GetValue(IsCurrentProperty)!;
        internal set => SetValue(IsCurrentProperty, value);
    }

    internal void SetStop(WordParagraphRulerTab tab)
    {
        Stop = tab.Stop;
        SetValue(TabAlignmentProperty, Stop.Alignment);
        SetValue(IsInheritedProperty, tab.IsInherited);
        string alignment = Stop.Alignment switch
        {
            TextTabAlignment.Center => "居中", TextTabAlignment.Right => "右对齐", TextTabAlignment.Decimal => "小数点",
            TextTabAlignment.Bar => "竖线", TextTabAlignment.Number => "编号后", _ => "左对齐"
        };
        string position = Stop.Position.ToString("0.##", CultureInfo.CurrentCulture);
        string name = $"{alignment}制表位 · {position} 磅" + (tab.IsInherited ? " · 样式继承" : "");
        ToolTip = name;
        AutomationProperties.SetName(this, name);
    }
}
