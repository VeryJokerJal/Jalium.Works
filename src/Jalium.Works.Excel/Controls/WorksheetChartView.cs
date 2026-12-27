using Jalium.UI;
using Jalium.UI.Automation.Peers;
using Jalium.UI.Controls;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

/// <summary>A templateable view of an evaluated worksheet chart.</summary>
public sealed class WorksheetChartView : Control
{
    public static readonly DependencyProperty ProjectionProperty = DependencyProperty.Register(nameof(Projection),
        typeof(WorksheetChartProjection), typeof(WorksheetChartView), new FrameworkPropertyMetadata(null));
    public static readonly DependencyProperty AdvancedChartProperty = DependencyProperty.Register(nameof(AdvancedChart),
        typeof(WorksheetAdvancedChart), typeof(WorksheetChartView), new FrameworkPropertyMetadata(null));
    public static readonly DependencyProperty IsSelectedProperty = DependencyProperty.Register(nameof(IsSelected),
        typeof(bool), typeof(WorksheetChartView), new FrameworkPropertyMetadata(false));
    public static readonly DependencyProperty LayoutScaleProperty = DependencyProperty.Register(nameof(LayoutScale),
        typeof(double), typeof(WorksheetChartView), new FrameworkPropertyMetadata(1d));

    static WorksheetChartView() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WorksheetChartView),
        new FrameworkPropertyMetadata(typeof(WorksheetChartView)));

    public WorksheetChartProjection? Projection
    {
        get => (WorksheetChartProjection?)GetValue(ProjectionProperty);
        set => SetValue(ProjectionProperty, value);
    }
    public WorksheetAdvancedChart? AdvancedChart
    {
        get => (WorksheetAdvancedChart?)GetValue(AdvancedChartProperty);
        set => SetValue(AdvancedChartProperty, value);
    }
    public bool IsSelected { get => (bool)GetValue(IsSelectedProperty)!; set => SetValue(IsSelectedProperty, value); }
    public double LayoutScale { get => (double)GetValue(LayoutScaleProperty)!; set => SetValue(LayoutScaleProperty, value); }

    protected override AutomationPeer OnCreateAutomationPeer() => new ChartVisualAutomationPeer(this);

    private sealed class ChartVisualAutomationPeer(WorksheetChartView owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetClassNameCore() => nameof(WorksheetChartView);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
    }
}

public sealed class WorksheetChartSurface : FrameworkElement
{
    private RasterImageStore? _previews;
    public WorksheetChartSurface() => Unloaded += (_, _) => _previews?.Clear();

    public static readonly DependencyProperty IsSelectedProperty = DependencyProperty.Register(nameof(IsSelected),
        typeof(bool), typeof(WorksheetChartSurface),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
    public bool IsSelected { get => (bool)GetValue(IsSelectedProperty)!; set => SetValue(IsSelectedProperty, value); }

    public static readonly DependencyProperty EmbeddedObjectProperty = DependencyProperty.Register(nameof(EmbeddedObject),
        typeof(WorksheetEmbeddedView), typeof(WorksheetChartSurface),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public WorksheetEmbeddedView? EmbeddedObject
    {
        get => (WorksheetEmbeddedView?)GetValue(EmbeddedObjectProperty);
        set => SetValue(EmbeddedObjectProperty, value);
    }

    public static readonly DependencyProperty AdvancedChartProperty = DependencyProperty.Register(nameof(AdvancedChart),
        typeof(WorksheetAdvancedChart), typeof(WorksheetChartSurface),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public WorksheetAdvancedChart? AdvancedChart
    {
        get => (WorksheetAdvancedChart?)GetValue(AdvancedChartProperty);
        set => SetValue(AdvancedChartProperty, value);
    }

    public static readonly DependencyProperty ProjectionProperty = DependencyProperty.Register(nameof(Projection),
        typeof(WorksheetChartProjection), typeof(WorksheetChartSurface),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty LayoutScaleProperty = DependencyProperty.Register(nameof(LayoutScale),
        typeof(double), typeof(WorksheetChartSurface), new FrameworkPropertyMetadata(1d, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty InkProperty = Paint(nameof(Ink), "#183629");
    public static readonly DependencyProperty MutedProperty = Paint(nameof(Muted), "#50675B");
    public static readonly DependencyProperty RuleProperty = Paint(nameof(Rule), "#D8E2DB");
    public static readonly DependencyProperty SeriesOneProperty = Paint(nameof(SeriesOne), "#246C51");
    public static readonly DependencyProperty SeriesTwoProperty = Paint(nameof(SeriesTwo), "#5A70A6");
    public static readonly DependencyProperty SeriesThreeProperty = Paint(nameof(SeriesThree), "#AC6642");
    public static readonly DependencyProperty SeriesFourProperty = Paint(nameof(SeriesFour), "#7B5C92");
    public static readonly DependencyProperty SeriesFiveProperty = Paint(nameof(SeriesFive), "#4B7B82");
    public static readonly DependencyProperty SeriesSixProperty = Paint(nameof(SeriesSix), "#9D743A");

    public WorksheetChartProjection? Projection { get => (WorksheetChartProjection?)GetValue(ProjectionProperty); set => SetValue(ProjectionProperty, value); }
    public double LayoutScale { get => (double)GetValue(LayoutScaleProperty)!; set => SetValue(LayoutScaleProperty, value); }
    public Brush Ink { get => (Brush)GetValue(InkProperty)!; set => SetValue(InkProperty, value); }
    public Brush Muted { get => (Brush)GetValue(MutedProperty)!; set => SetValue(MutedProperty, value); }
    public Brush Rule { get => (Brush)GetValue(RuleProperty)!; set => SetValue(RuleProperty, value); }
    public Brush SeriesOne { get => (Brush)GetValue(SeriesOneProperty)!; set => SetValue(SeriesOneProperty, value); }
    public Brush SeriesTwo { get => (Brush)GetValue(SeriesTwoProperty)!; set => SetValue(SeriesTwoProperty, value); }
    public Brush SeriesThree { get => (Brush)GetValue(SeriesThreeProperty)!; set => SetValue(SeriesThreeProperty, value); }
    public Brush SeriesFour { get => (Brush)GetValue(SeriesFourProperty)!; set => SetValue(SeriesFourProperty, value); }
    public Brush SeriesFive { get => (Brush)GetValue(SeriesFiveProperty)!; set => SetValue(SeriesFiveProperty, value); }
    public Brush SeriesSix { get => (Brush)GetValue(SeriesSixProperty)!; set => SetValue(SeriesSixProperty, value); }

    private static DependencyProperty Paint(string name, string initial) => DependencyProperty.Register(name, typeof(Brush),
        typeof(WorksheetChartSurface), new FrameworkPropertyMetadata(UiState.Brush(initial), FrameworkPropertyMetadataOptions.AffectsRender));

    protected override void OnRender(DrawingContext context)
    {
        if (Projection is null && AdvancedChart is null && EmbeddedObject is null) return;
        double scale = double.IsFinite(LayoutScale) && LayoutScale > 0 ? LayoutScale : 1;
        context.PushTransform(new ScaleTransform(scale, scale));
        try
        {
            var drawing = new JaliumChartDrawing(context, PaintFor);
            if (EmbeddedObject is { } embedded)
                WorksheetChartGeometry.DrawEmbedded(drawing, embedded, ActualWidth / scale, ActualHeight / scale, Image);
            else if (AdvancedChart is { } advanced)
                WorksheetChartGeometry.DrawAdvanced(drawing, advanced, ActualWidth / scale, ActualHeight / scale, Image);
            else if (Projection is { } projection)
                WorksheetChartGeometry.Draw(drawing, projection, ActualWidth / scale, ActualHeight / scale);
        }
        finally { context.Pop(); }
        if (IsSelected && ActualWidth > 4 && ActualHeight > 4)
            context.DrawRoundedRectangle(null, new Pen(SeriesOne, 1.8), new Rect(1, 1, ActualWidth - 2, ActualHeight - 2), 5, 5);

        bool Image(RasterAsset asset, ChartRect placement)
        {
            if ((_previews ??= new()).Get(asset) is not { } bitmap) return false;
            context.DrawImage(bitmap, new Rect(placement.X, placement.Y, placement.Width, placement.Height));
            return true;
        }
    }

    private Brush PaintFor(WorksheetChartPaint paint) => paint switch
    {
        WorksheetChartPaint.Ink => Ink, WorksheetChartPaint.Muted => Muted, WorksheetChartPaint.Rule => Rule,
        WorksheetChartPaint.SeriesOne => SeriesOne, WorksheetChartPaint.SeriesTwo => SeriesTwo,
        WorksheetChartPaint.SeriesThree => SeriesThree, WorksheetChartPaint.SeriesFour => SeriesFour,
        WorksheetChartPaint.SeriesFive => SeriesFive, _ => SeriesSix
    };
}
