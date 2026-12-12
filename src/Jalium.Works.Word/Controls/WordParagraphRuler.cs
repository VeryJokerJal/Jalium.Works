using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Input;

namespace Jalium.Works.Word;

public enum WordParagraphRulerHandle { Left, FirstLine, Right }

public sealed record WordParagraphRulerChange(WordParagraphRulerHandle Handle, double Value);

/// <summary>Projects paragraph indentation onto a replaceable ruler template.</summary>
[TemplatePart(Name = "PART_Track", Type = typeof(Canvas))]
[TemplatePart(Name = "PART_Left", Type = typeof(Thumb))]
[TemplatePart(Name = "PART_FirstLine", Type = typeof(Thumb))]
[TemplatePart(Name = "PART_Right", Type = typeof(Thumb))]
public sealed partial class WordParagraphRuler : Control
{
    private Canvas? _track;
    private Thumb? _left, _first, _right;
    private double _original, _offset;

    static WordParagraphRuler() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WordParagraphRuler),
        new FrameworkPropertyMetadata(typeof(WordParagraphRuler)));

    public static readonly DependencyProperty BodyWidthProperty = Measure(nameof(BodyWidth), 452);
    public static readonly DependencyProperty LeftIndentProperty = Measure(nameof(LeftIndent));
    public static readonly DependencyProperty FirstLineIndentProperty = Measure(nameof(FirstLineIndent));
    public static readonly DependencyProperty RightIndentProperty = Measure(nameof(RightIndent));
    public static readonly DependencyProperty RightToLeftProperty = DependencyProperty.Register(nameof(RightToLeft),
        typeof(bool), typeof(WordParagraphRuler), new PropertyMetadata(false, (sender, _) => ((WordParagraphRuler)sender).PositionHandles()));

    public bool RightToLeft { get => (bool)GetValue(RightToLeftProperty)!; set => SetValue(RightToLeftProperty, value); }
    public double BodyWidth { get => (double)GetValue(BodyWidthProperty)!; set => SetValue(BodyWidthProperty, value); }
    public double LeftIndent { get => (double)GetValue(LeftIndentProperty)!; set => SetValue(LeftIndentProperty, value); }
    public double FirstLineIndent { get => (double)GetValue(FirstLineIndentProperty)!; set => SetValue(FirstLineIndentProperty, value); }
    public double RightIndent { get => (double)GetValue(RightIndentProperty)!; set => SetValue(RightIndentProperty, value); }

    public event EventHandler<WordParagraphRulerChange>? IndentDragged;
    public event EventHandler<WordParagraphRulerHandle>? IndentDragStarted;
    public event EventHandler<WordParagraphRulerHandle>? IndentDragCanceled;

    private static DependencyProperty Measure(string name, double value = 0) =>
        DependencyProperty.Register(name, typeof(double), typeof(WordParagraphRuler),
            new PropertyMetadata(value, (sender, _) => ((WordParagraphRuler)sender).PositionHandles()));

    public override void OnApplyTemplate()
    {
        DetachTabTrack();
        if (_track is not null) _track.SizeChanged -= TrackResized;
        Unwire(_left);
        Unwire(_first);
        Unwire(_right);
        base.OnApplyTemplate();
        _track = GetTemplateChild("PART_Track") as Canvas;
        _left = GetTemplateChild("PART_Left") as Thumb;
        _first = GetTemplateChild("PART_FirstLine") as Thumb;
        _right = GetTemplateChild("PART_Right") as Thumb;
        if (_track is not null) _track.SizeChanged += TrackResized;
        Wire(_left);
        Wire(_first);
        Wire(_right);
        AttachTabTrack();
        PositionHandles();
    }

    private void Wire(Thumb? thumb)
    {
        if (thumb is null) return;
        thumb.DragStarted += StartDrag;
        thumb.DragDelta += Drag;
        thumb.DragCompleted += CompleteDrag;
        thumb.PreviewKeyDown += HandleKeyboard;
    }

    private void Unwire(Thumb? thumb)
    {
        if (thumb is null) return;
        thumb.DragStarted -= StartDrag;
        thumb.DragDelta -= Drag;
        thumb.DragCompleted -= CompleteDrag;
        thumb.PreviewKeyDown -= HandleKeyboard;
    }

    private void TrackResized(object sender, SizeChangedEventArgs e) => PositionHandles();

    private double Scale => Math.Max(1, _track?.ActualWidth ?? 1) / Math.Max(1, Finite(BodyWidth));
    private double Mirror(double points) => RightToLeft ? BodyWidth - points : points;
    private double LogicalDelta(double delta) => RightToLeft ? -delta : delta;

    private void PositionHandles()
    {
        Place(_left, LeftIndent);
        Place(_first, LeftIndent + FirstLineIndent);
        Place(_right, BodyWidth - RightIndent);
        PositionTabHandles();

        void Place(Thumb? thumb, double points)
        {
            if (thumb is null || _track is null) return;
            double hitWidth = double.IsFinite(thumb.Width) ? thumb.Width : 16;
            Canvas.SetLeft(thumb, Math.Clamp(Finite(Mirror(points)) * Scale, 0, Math.Max(0, _track.ActualWidth)) - hitWidth / 2);
        }
    }

    private WordParagraphRulerHandle Handle(object sender) => ReferenceEquals(sender, _first) ? WordParagraphRulerHandle.FirstLine :
        ReferenceEquals(sender, _right) ? WordParagraphRulerHandle.Right : WordParagraphRulerHandle.Left;

    private double Value(WordParagraphRulerHandle handle) => handle switch
    {
        WordParagraphRulerHandle.FirstLine => FirstLineIndent, WordParagraphRulerHandle.Right => RightIndent, _ => LeftIndent
    };

    private void StartDrag(object sender, DragStartedEventArgs e)
    {
        var handle = Handle(sender);
        _original = Value(handle);
        _offset = 0;
        IndentDragStarted?.Invoke(this, handle);
    }

    private void Drag(object sender, DragDeltaEventArgs e)
    {
        var handle = Handle(sender);
        _offset += LogicalDelta(e.HorizontalChange) / Scale;
        Change(handle, _original + (handle == WordParagraphRulerHandle.Right ? -_offset : _offset));
    }

    private void CompleteDrag(object sender, DragCompletedEventArgs e)
    {
        if (!e.Canceled) return;
        var handle = Handle(sender);
        if (_offset != 0) Change(handle, _original);
        IndentDragCanceled?.Invoke(this, handle);
    }

    private void HandleKeyboard(object sender, KeyEventArgs e)
    {
        if (sender is Thumb { IsDragging: true } thumb && e.Key == Key.Escape)
        {
            thumb.CancelDrag();
            e.Handled = true;
        }
        else if (e.Key is Key.Left or Key.Right)
        {
            var handle = Handle(sender);
            double amount = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 6 : 1;
            if ((e.Key == Key.Left) != (handle == WordParagraphRulerHandle.Right)) amount = -amount;
            Change(handle, Value(handle) + LogicalDelta(amount));
            e.Handled = true;
        }
    }

    private void Change(WordParagraphRulerHandle handle, double value)
    {
        double rounded = Math.Clamp(Math.Round(Finite(value) * 20) / 20, -1584, 1584);
        if (rounded == Value(handle)) return;
        switch (handle)
        {
            case WordParagraphRulerHandle.Left: LeftIndent = rounded; break;
            case WordParagraphRulerHandle.FirstLine: FirstLineIndent = rounded; break;
            case WordParagraphRulerHandle.Right: RightIndent = rounded; break;
        }
        IndentDragged?.Invoke(this, new(handle, rounded));
    }

    private static double Finite(double value) => double.IsFinite(value) ? value : 0;
}
