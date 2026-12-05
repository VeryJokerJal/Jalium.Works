using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Interop;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Excel;

public sealed record CellFontSample(string Text, CellStyle Style)
{
    public WorksheetRichText? RichText { get; init; }
    public WorkbookFontTheme? Theme { get; init; }
    public WorkbookCellPalette? Palette { get; init; }
}

public sealed class CellFontPreview : Control
{
    static CellFontPreview() => DefaultStyleKeyProperty.OverrideMetadata(typeof(CellFontPreview),
        new FrameworkPropertyMetadata(typeof(CellFontPreview)));

    public static readonly DependencyProperty SampleProperty = DependencyProperty.Register(nameof(Sample), typeof(CellFontSample),
        typeof(CellFontPreview), new PropertyMetadata(null));

    public CellFontSample? Sample { get => (CellFontSample?)GetValue(SampleProperty); set => SetValue(SampleProperty, value); }
}

public sealed class CellFontPreviewSurface : FrameworkElement
{
    public static readonly DependencyProperty SampleProperty = DependencyProperty.Register(nameof(Sample), typeof(CellFontSample),
        typeof(CellFontPreviewSurface), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty InkProperty = DependencyProperty.Register(nameof(Ink), typeof(Brush),
        typeof(CellFontPreviewSurface), new FrameworkPropertyMetadata(UiState.Brush("#22352D"), FrameworkPropertyMetadataOptions.AffectsRender));

    public CellFontSample? Sample { get => (CellFontSample?)GetValue(SampleProperty); set => SetValue(SampleProperty, value); }
    public Brush Ink { get => (Brush)GetValue(InkProperty)!; set => SetValue(InkProperty, value); }

    protected override void OnRender(DrawingContext context)
    {
        if (Sample is not { } sample || ActualWidth <= 4 || ActualHeight <= 4) return;
        const double scale = 1 / WorksheetGridLayout.PointsPerPixel;
        float width = (float)(ActualWidth / scale), height = (float)(ActualHeight / scale);
        var style = sample.Style with
        {
            HorizontalAlignment = CellHorizontalAlignment.Center, VerticalAlignment = CellVerticalAlignment.Center,
            Indent = 0, WrapText = sample.RichText is not null, ShrinkToFit = sample.RichText is null, TextRotation = 0,
            PointSize = Math.Min(36, sample.Style.PointSize ?? 16)
        };
        WorksheetRichTextInput? rich = sample.RichText is { } runs ? new(runs, sample.Theme, sample.Palette) : null;
        var plan = DocumentOutput.ArrangeWorksheetCell(new(sample.Text), FormulaValueKind.Text, style, width, height, rich);
        var brush = style.Color is { } color ? UiState.Brush(color) : Ink;
        context.PushClip(new RectangleGeometry(new Rect(0, 0, ActualWidth, ActualHeight)));
        foreach (var run in plan.Runs)
        {
            var format = run.Format ?? style;
            var face = CellSurface.CellTypeface(format.Bold, format.Italic, format.FontFamily);
            var ink = format.Color is { } rgb ? UiState.Brush(rgb) : brush;
            var text = new FormattedText(run.Text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face,
                (run.Points ?? plan.Points) * scale, ink, 1);
            TextMeasurement.MeasureText(text);
            var point = Position(run.Baseline.X, run.Baseline.Y);
            point = new Point(point.X, point.Y - text.Baseline);
            double actual = text.WidthIncludingTrailingWhitespace;
            if (actual > 0 && run.Width > 0) context.PushTransform(new ScaleTransform(run.Width * scale / actual, 1, point.X, point.Y));
            context.DrawText(text, point);
            if (actual > 0 && run.Width > 0) context.Pop();
        }
        foreach (var rule in WorksheetCellTextLayout.DecorationRules(plan, style, width))
            context.DrawLine(new Pen(rule.Color is { } rgb ? UiState.Brush(rgb) : brush, Math.Max(.7, rule.Width * scale)),
                Position(rule.Start.X, rule.Start.Y), Position(rule.End.X, rule.End.Y));
        context.Pop();

        Point Position(float x, float y) => new((plan.Origin.X + x) * scale, (plan.Origin.Y + y) * scale);
    }
}
