using Jalium.UI;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk.UI;

/// <summary>The chart drawing surface used inside editor and review templates.</summary>
public class WorksChartSurface : FrameworkElement
{
    public static readonly DependencyProperty ChartProperty = DependencyProperty.Register(nameof(Chart), typeof(SlideChart),
        typeof(WorksChartSurface), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty InkProperty = Paint(nameof(Ink), "#1D2C25");
    public static readonly DependencyProperty MutedProperty = Paint(nameof(Muted), "#527064");
    public static readonly DependencyProperty RuleProperty = Paint(nameof(Rule), "#DCE7DF");

    public SlideChart? Chart { get => GetValue(ChartProperty) as SlideChart; set => SetValue(ChartProperty, value); }
    public Brush Ink { get => (Brush)GetValue(InkProperty)!; set => SetValue(InkProperty, value); }
    public Brush Muted { get => (Brush)GetValue(MutedProperty)!; set => SetValue(MutedProperty, value); }
    public Brush Rule { get => (Brush)GetValue(RuleProperty)!; set => SetValue(RuleProperty, value); }

    private static DependencyProperty Paint(string name, string value) => DependencyProperty.Register(name, typeof(Brush),
        typeof(WorksChartSurface), new FrameworkPropertyMetadata(UiState.Brush(value), FrameworkPropertyMetadataOptions.AffectsRender));

    protected override void OnRender(DrawingContext drawing)
    {
        if (Chart is not { } chart || ActualWidth <= 48 || ActualHeight <= 48) return;
        chart.Draw(new JaliumChartDrawing(drawing, color => color switch
        {
            WorksheetChartPaint.Ink => Ink, WorksheetChartPaint.Muted => Muted, WorksheetChartPaint.Rule => Rule,
            _ => UiState.Brush(SlideChart.DefaultColor((int)color - (int)WorksheetChartPaint.SeriesOne))
        }), ActualWidth, ActualHeight);
    }
}
