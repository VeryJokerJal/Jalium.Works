using System.Globalization;
using Jalium.UI;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public sealed partial class SlideArtwork
{
    internal const double RulerDepth = 24;
    public static readonly DependencyProperty GridBrushProperty = VisualProperty(nameof(GridBrush), typeof(Brush), UiState.Brush("#D1DBD4"));
    public static readonly DependencyProperty GuideBrushProperty = VisualProperty(nameof(GuideBrush), typeof(Brush), UiState.Brush("#315F9D"));
    public static readonly DependencyProperty RulerBackgroundProperty = VisualProperty(nameof(RulerBackground), typeof(Brush), UiState.Brush("#EEF2EC"));
    public static readonly DependencyProperty RulerForegroundProperty = VisualProperty(nameof(RulerForeground), typeof(Brush), UiState.Brush("#50635A"));
    public Brush GridBrush { get => (Brush)GetValue(GridBrushProperty)!; set => SetValue(GridBrushProperty, value); }
    public Brush GuideBrush { get => (Brush)GetValue(GuideBrushProperty)!; set => SetValue(GuideBrushProperty, value); }
    public Brush RulerBackground { get => (Brush)GetValue(RulerBackgroundProperty)!; set => SetValue(RulerBackgroundProperty, value); }
    public Brush RulerForeground { get => (Brush)GetValue(RulerForegroundProperty)!; set => SetValue(RulerForegroundProperty, value); }
    internal Guid? GuideInEditor { get; set; }

    private void DrawGrid(DrawingContext context, Rect area, double scale)
    {
        if (EditingView is not { } view) return;
        var pen = new Pen(GridBrush, .65);
        var visible = Rect.Intersect(area, new(0, 0, ActualWidth, ActualHeight));
        if (visible.IsEmpty) return;
        DrawAxis(area.Left, visible.Left, visible.Right, view.GridWidth, vertical: true);
        DrawAxis(area.Top, visible.Top, visible.Bottom, view.GridHeight, vertical: false);

        void DrawAxis(double origin, double start, double end, double interval, bool vertical)
        {
            double step = interval * scale;
            step *= Math.Max(1, Math.Ceiling(9 / step));
            double first = origin + Math.Ceiling((start - origin) / step) * step;
            for (double coordinate = first; coordinate <= end; coordinate += step)
            {
                if (vertical) context.DrawLine(pen, new(coordinate, visible.Top), new(coordinate, visible.Bottom));
                else context.DrawLine(pen, new(visible.Left, coordinate), new(visible.Right, coordinate));
            }
        }
    }

    private void DrawGuides(DrawingContext context, Rect area, double scale, SlideViewSettings view, SlideTranslation? preview)
    {
        var visible = Rect.Intersect(area, new(0, 0, ActualWidth, ActualHeight));
        if (visible.IsEmpty) return;
        var persistent = new Pen(GuideBrush, 1);
        var active = new Pen(SelectionBrush, 1.5);
        if (view.ShowGuides)
            foreach (var guide in view.Guides)
                if (guide.Id != GuideInEditor)
                    Paint(guide.Position, guide.Orientation == SlideGuideOrientation.Vertical, persistent, dashes: true);
        if (preview?.VerticalGuide is { } x) Paint(x, true, active, dashes: false);
        if (preview?.HorizontalGuide is { } y) Paint(y, false, active, dashes: false);

        void Paint(double position, bool vertical, Pen ink, bool dashes)
        {
            double location = (vertical ? area.Left : area.Top) + position * scale;
            double near = vertical ? visible.Left : visible.Top, far = vertical ? visible.Right : visible.Bottom;
            if (location < near || location > far) return;
            double start = vertical ? visible.Top : visible.Left, end = vertical ? visible.Bottom : visible.Right;
            if (!dashes) Line(start, end);
            else for (double at = start; at < end; at += 8) Line(at, Math.Min(end, at + 4));

            void Line(double from, double to) => context.DrawLine(ink,
                vertical ? new(location, from) : new(from, location), vertical ? new(location, to) : new(to, location));
        }
    }

    private void DrawRulers(DrawingContext context, Rect area, double scale)
    {
        if (ActualWidth <= RulerDepth || ActualHeight <= RulerDepth) return;
        var edge = new Pen(GridBrush, 1);
        var tick = new Pen(RulerForeground, .75);
        var guideTick = new Pen(GuideBrush, 2);
        var font = new Typeface("Segoe UI");
        DocumentDrawing.DrawRectangle(context, RulerBackground, edge, new(0, 0, ActualWidth, RulerDepth));
        DocumentDrawing.DrawRectangle(context, RulerBackground, edge, new(0, RulerDepth, RulerDepth, ActualHeight - RulerDepth));
        context.DrawLine(edge, new(RulerDepth, 0), new(RulerDepth, RulerDepth));
        context.DrawText(Label("pt"), new Point(5, 5));
        double major = 12 * Math.Pow(2, Math.Clamp(Math.Ceiling(Math.Log2(56 / (12 * scale))), 0, 10));
        double minor = major / 4;
        Axis(area.X, SceneWidth, ActualWidth, horizontal: true);
        Axis(area.Y, SceneHeight, ActualHeight, horizontal: false);

        void Axis(double origin, double documentLength, double viewport, bool horizontal)
        {
            var bounds = horizontal ? new Rect(RulerDepth, 0, viewport - RulerDepth, RulerDepth)
                : new Rect(0, RulerDepth, RulerDepth, viewport - RulerDepth);
            context.PushClip(new RectangleGeometry(bounds));
            int first = (int)Math.Max(0, Math.Ceiling((RulerDepth - origin) / (minor * scale)));
            int last = (int)Math.Min(Math.Floor(documentLength / minor), Math.Floor((viewport - origin) / (minor * scale)));
            for (int index = first; index <= last; index++)
            {
                double at = origin + index * minor * scale;
                bool labelled = index % 4 == 0;
                double length = labelled ? 8 : 4;
                if (horizontal) context.DrawLine(tick, new(at, RulerDepth - length), new(at, RulerDepth));
                else context.DrawLine(tick, new(RulerDepth - length, at), new(RulerDepth, at));
                if (!labelled) continue;
                var text = Label((index * minor).ToString("0", CultureInfo.CurrentCulture));
                context.DrawText(text, horizontal ? new(at + 3, 2) : new(Math.Max(0, RulerDepth - text.Width - 3), at + 2));
            }
            if (EditingView is { ShowGuides: true } settings)
                foreach (var guide in settings.Guides)
                {
                    if (guide.Id == GuideInEditor || horizontal != (guide.Orientation == SlideGuideOrientation.Vertical) ||
                        guide.Position < 0 || guide.Position > documentLength) continue;
                    double at = origin + guide.Position * scale;
                    if (horizontal) context.DrawLine(guideTick, new(at, RulerDepth - 7), new(at, RulerDepth));
                    else context.DrawLine(guideTick, new(RulerDepth - 7, at), new(RulerDepth, at));
                }
            context.Pop();
        }

        FormattedText Label(string value) => new(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, font, 9.5, RulerForeground, 1);
    }
}
