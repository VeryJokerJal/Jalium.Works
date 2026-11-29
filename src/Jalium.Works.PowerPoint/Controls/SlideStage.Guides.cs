using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.UI.Shapes;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

[TemplatePart(Name = "PART_GuideOverlay", Type = typeof(Canvas))]
[TemplatePart(Name = "PART_GuideLine", Type = typeof(Line))]
[TemplatePart(Name = "PART_GuideMarker", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_GuideReadout", Type = typeof(ContentControl))]
public partial class SlideStage
{
    private static readonly DependencyPropertyKey IsGuideWarningKey = DependencyProperty.RegisterReadOnly(
        nameof(IsGuideWarning), typeof(bool), typeof(SlideStage), new PropertyMetadata(false));
    public static readonly DependencyProperty IsGuideWarningProperty = IsGuideWarningKey.DependencyProperty;

    public bool IsGuideWarning => (bool)GetValue(IsGuideWarningProperty)!;

    private Canvas? _guideLayer;
    private Line? _guideLine;
    private FrameworkElement? _guideMarker;
    private ContentControl? _guideReadout;
    private Guid? _activeGuideId;
    private GuideDrag? _guideDrag;

    internal event Action<Slide, SlideViewSettings, SlideViewSettings>? GuidesCompleted;
    private bool CanEditGuides => !_readOnly && GuidesCompleted is not null && _guideLayer is not null && _guideLine is not null;

    private void BindGuideParts()
    {
        _guideLayer = GetTemplateChild("PART_GuideOverlay") as Canvas;
        _guideLine = GetTemplateChild("PART_GuideLine") as Line;
        _guideMarker = GetTemplateChild("PART_GuideMarker") as FrameworkElement;
        _guideReadout = GetTemplateChild("PART_GuideReadout") as ContentControl;
    }

    internal void SelectGuide(Guid? id)
    {
        if (_activeGuideId == id) return;
        _activeGuideId = id;
        DrawScene();
    }

    private SlideGuide? ActiveGuide() => CanEditGuides && _view.ShowGuides && _activeGuideId is { } id
        ? SlideGuideLayout.Find(_view, id) : null;

    private GuideTarget? GuideTargetAt(Point point, ModifierKeys modifiers)
    {
        if (!CanEditGuides || _artwork is not { } artwork || artwork.Frame() is not { Scale: > 0 } frame) return null;
        var viewport = GuideViewport(artwork, frame.Bounds);
        if (viewport.IsEmpty) return null;
        bool top = OnRuler(artwork, point, horizontal: true), left = OnRuler(artwork, point, horizontal: false);
        bool body = viewport.Contains(point) && (modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == 0;
        SlideGuide? closest = null;
        double nearest = 4.5;
        if (_view.ShowGuides && (body || top || left))
            foreach (var guide in _view.Guides)
            {
                bool vertical = guide.Orientation == SlideGuideOrientation.Vertical;
                if (!(body || (vertical ? top : left))) continue;
                double coordinate = (vertical ? frame.Bounds.Left : frame.Bounds.Top) + guide.Position * frame.Scale;
                if (!OnAxis(viewport, coordinate, vertical)) continue;
                double distance = Math.Abs((vertical ? point.X : point.Y) - coordinate);
                if (distance > nearest || (distance == nearest && closest is not null && guide.Id != _activeGuideId)) continue;
                closest = guide;
                nearest = distance;
            }
        if (closest is not null) return new(closest.Orientation, closest);
        if (_view.Guides.Length >= SlideViewSettings.MaximumGuides) return null;
        if (top && OnAxis(viewport, point.X, vertical: true)) return new(SlideGuideOrientation.Horizontal, null);
        if (left && OnAxis(viewport, point.Y, vertical: false)) return new(SlideGuideOrientation.Vertical, null);
        return null;
    }

    private bool StartGuide(Point pointer, MouseButtonEventArgs e)
    {
        if (GuideTargetAt(pointer, e.KeyboardModifiers) is null) return false;
        if (e.ClickCount != 1 || CommitCanvasInput?.Invoke() == false || _slide is not { } slide || _artwork is not { } artwork ||
            GuideTargetAt(pointer, e.KeyboardModifiers) is not { } target) return true;
        Focus();
        if (!CaptureMouse()) return true;

        var candidate = target.Original ?? new SlideGuide(Guid.NewGuid(), target.Orientation, 0);
        var frame = artwork.Frame();
        var at = frame.DocumentPoint(pointer);
        double offset = target.Original is { } original ? Axis(at, target.Orientation) - original.Position : 0;
        _guideDrag = new(slide, _view, candidate, target.Original, pointer, offset, GuideLayout(slide, candidate, frame.Scale));
        _activeGuideId = target.Original?.Id;
        DrawScene();
        return true;
    }

    private void UpdateGuide(Point pointer, ModifierKeys modifiers)
    {
        if (_guideDrag is not { } drag || _artwork is not { } artwork || artwork.Frame() is not { Scale: > 0 } frame) return;
        drag.Pointer = pointer;
        drag.Proposal = null;
        drag.Removing = false;
        bool vertical = drag.Candidate.Orientation == SlideGuideOrientation.Vertical;
        if (Math.Abs(Axis(pointer, drag.Candidate.Orientation) - Axis(drag.Start, drag.Candidate.Orientation)) >= 3)
        {
            var viewport = GuideViewport(artwork, frame.Bounds);
            drag.Removing = drag.Original is not null && OnRuler(artwork, pointer, horizontal: !vertical);
            if (!drag.Removing && (viewport.Contains(pointer) || drag.Original is not null &&
                OnRuler(artwork, pointer, horizontal: vertical) && OnAxis(viewport, Axis(pointer, drag.Candidate.Orientation), vertical)))
            {
                var at = frame.DocumentPoint(pointer);
                drag.Proposal = drag.Layout.Resolve(Axis(at, drag.Candidate.Orientation) - drag.Offset, (modifiers & ModifierKeys.Alt) != 0);
            }
        }
        RefreshGuideOverlay();
    }

    private void CompleteGuide(GuideDrag drag)
    {
        SlideViewSettings next = drag.View;
        if (drag.Removing) next = SlideGuideLayout.RemoveGuide(drag.View, drag.Candidate.Id);
        else if (drag.Proposal is { Occupied: false } placement)
        {
            next = SlideGuideLayout.SetGuide(drag.View, drag.Candidate with { Position = placement.Value });
            _activeGuideId = drag.Candidate.Id;
        }
        CancelDrag();
        if (!ReferenceEquals(drag.View, next)) GuidesCompleted?.Invoke(drag.Slide, drag.View, next);
    }

    private bool HandleGuideKey(KeyEventArgs e)
    {
        if (_guideDrag is { } drag)
        {
            if (e.Key == Key.Escape) CancelDrag();
            else UpdateGuide(drag.Pointer, e.KeyboardModifiers);
            return true;
        }
        if (ActiveGuide() is not { } guide || _slide is not { } slide || _artwork is not { } artwork) return false;
        if (e.Key == Key.Escape) { SelectGuide(null); return true; }
        if (e.Key == Key.Delete)
        {
            GuidesCompleted?.Invoke(slide, _view, SlideGuideLayout.RemoveGuide(_view, guide.Id));
            return true;
        }
        bool vertical = guide.Orientation == SlideGuideOrientation.Vertical;
        int direction = e.Key switch
        {
            Key.Left when vertical => -1, Key.Right when vertical => 1,
            Key.Up when !vertical => -1, Key.Down when !vertical => 1, _ => 0
        };
        if (direction == 0) return e.Key is Key.Left or Key.Right or Key.Up or Key.Down;
        var placement = GuideLayout(slide, guide, artwork.Frame().Scale).Nudge(guide.Position, direction,
            (e.KeyboardModifiers & ModifierKeys.Shift) != 0, (e.KeyboardModifiers & ModifierKeys.Alt) != 0);
        if (!placement.Occupied && placement.Value != guide.Position)
            GuidesCompleted?.Invoke(slide, _view, SlideGuideLayout.SetGuide(_view, guide with { Position = placement.Value }));
        return true;
    }

    private SlideGuideLayout GuideLayout(Slide slide, SlideGuide guide, double scale) => new(slide, _view, guide.Orientation,
        guide.Orientation == SlideGuideOrientation.Vertical ? _width : _height, guide.Id, SnapTolerance(scale));

    private void RefreshGuideOverlay()
    {
        if (_guideLayer is not { } layer || _guideLine is not { } line || _artwork is not { } artwork) return;
        var frame = artwork.Frame();
        var viewport = GuideViewport(artwork, frame.Bounds);
        var drag = _guideDrag;
        var guide = drag?.Proposal is { } proposal ? drag.Candidate with { Position = proposal.Value } : drag?.Original ?? ActiveGuide();
        bool show = !IsMorphPreviewRunning && guide is not null && frame.Scale > 0 && !viewport.IsEmpty;
        bool vertical = guide?.Orientation == SlideGuideOrientation.Vertical;
        double point = (vertical ? frame.Bounds.Left : frame.Bounds.Top) + (guide?.Position ?? 0) * frame.Scale;
        show = show && OnAxis(viewport, point, vertical);
        SetValue(IsGuideWarningKey, drag?.Removing == true || drag?.Proposal is { Occupied: true });
        line.Visibility = UiState.Visible(show);
        if (_guideMarker is { } marker) marker.Visibility = UiState.Visible(show && _view.ShowRulers);
        Guid? hidden = show ? drag is null ? guide?.Id : drag.Original?.Id : null;
        if (artwork.GuideInEditor != hidden)
        {
            artwork.GuideInEditor = hidden;
            artwork.InvalidateVisual();
        }
        if (show)
        {
            var a = ToLayer(vertical ? new Point(point, viewport.Top) : new Point(viewport.Left, point));
            var b = ToLayer(vertical ? new Point(point, viewport.Bottom) : new Point(viewport.Right, point));
            line.X1 = a.X; line.Y1 = a.Y; line.X2 = b.X; line.Y2 = b.Y;
            if (_guideMarker is { } mark)
            {
                var anchor = ToLayer(vertical ? new Point(point, SlideArtwork.RulerDepth - 4) : new Point(SlideArtwork.RulerDepth - 4, point));
                Canvas.SetLeft(mark, anchor.X - (double.IsFinite(mark.Width) ? mark.Width : mark.ActualWidth) / 2);
                Canvas.SetTop(mark, anchor.Y - (double.IsFinite(mark.Height) ? mark.Height : mark.ActualHeight) / 2);
            }
        }
        if (_guideReadout is not { } readout) return;
        bool showReadout = show && drag is not null && (drag.Removing || drag.Proposal is not null);
        readout.Visibility = UiState.Visible(showReadout);
        if (!showReadout || drag is null) return;
        readout.Content = drag.Removing ? "松手移除参考线" : drag.Proposal is { Occupied: true } ? "此位置已有参考线"
            : GuideLabel(guide!);
        var cursor = ToLayer(drag.Pointer);
        double inset = _view.ShowRulers ? SlideArtwork.RulerDepth + 4 : 4;
        double maxWidth = double.IsFinite(readout.MaxWidth) ? readout.MaxWidth : Math.Max(124, readout.ActualWidth);
        Canvas.SetLeft(readout, Math.Clamp(cursor.X + 13, inset, Math.Max(inset, layer.ActualWidth - maxWidth - 4)));
        Canvas.SetTop(readout, Math.Clamp(cursor.Y + 14, inset, Math.Max(inset, layer.ActualHeight - 30)));

        Point ToLayer(Point source) => artwork.TranslatePoint(source, layer);
    }

    private Rect GuideViewport(SlideArtwork artwork, Rect slide)
    {
        double depth = _view.ShowRulers ? SlideArtwork.RulerDepth : 0;
        return Rect.Intersect(slide, new Rect(depth, depth, Math.Max(0, artwork.ActualWidth - depth), Math.Max(0, artwork.ActualHeight - depth)));
    }

    private bool OnRuler(SlideArtwork artwork, Point point, bool horizontal)
    {
        if (!_view.ShowRulers) return false;
        double depth = SlideArtwork.RulerDepth;
        return horizontal ? point.Y >= 0 && point.Y < depth && point.X >= depth && point.X <= artwork.ActualWidth
            : point.X >= 0 && point.X < depth && point.Y >= depth && point.Y <= artwork.ActualHeight;
    }

    private static bool OnAxis(Rect viewport, double point, bool vertical) => !viewport.IsEmpty &&
        (vertical ? point >= viewport.Left && point <= viewport.Right : point >= viewport.Top && point <= viewport.Bottom);

    private static double Axis(Point point, SlideGuideOrientation orientation) => orientation == SlideGuideOrientation.Vertical ? point.X : point.Y;

    private static string GuideLabel(SlideGuide guide) => string.Create(CultureInfo.CurrentCulture,
        $"{(guide.Orientation == SlideGuideOrientation.Vertical ? "竖直" : "水平")} · {guide.Position:0.###} pt");

    private readonly record struct GuideTarget(SlideGuideOrientation Orientation, SlideGuide? Original);

    private sealed class GuideDrag(Slide slide, SlideViewSettings view, SlideGuide candidate, SlideGuide? original, Point start,
        double offset, SlideGuideLayout layout)
    {
        internal Slide Slide { get; } = slide;
        internal SlideViewSettings View { get; } = view;
        internal SlideGuide Candidate { get; } = candidate;
        internal SlideGuide? Original { get; } = original;
        internal Point Start { get; } = start;
        internal Point Pointer { get; set; } = start;
        internal double Offset { get; } = offset;
        internal SlideGuideLayout Layout { get; } = layout;
        internal SlideGuidePosition? Proposal { get; set; }
        internal bool Removing { get; set; }
    }
}
