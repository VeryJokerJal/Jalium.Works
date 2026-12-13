using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk.UI;

/// <summary>The themed content for a paste confirmation.</summary>
public sealed class WorksPasteReview : Control
{
    public static readonly DependencyProperty SummaryProperty = DependencyProperty.Register(nameof(Summary), typeof(string),
        typeof(WorksPasteReview), new PropertyMetadata(""));
    public static readonly DependencyProperty DetailsProperty = DependencyProperty.Register(nameof(Details), typeof(string),
        typeof(WorksPasteReview), new PropertyMetadata(""));
    public static readonly DependencyProperty DetailsVisibilityProperty = DependencyProperty.Register(nameof(DetailsVisibility), typeof(Visibility),
        typeof(WorksPasteReview), new PropertyMetadata(Visibility.Collapsed));
    public static readonly DependencyProperty ChartPreviewVisibilityProperty = DependencyProperty.Register(nameof(ChartPreviewVisibility), typeof(Visibility),
        typeof(WorksPasteReview), new PropertyMetadata(Visibility.Collapsed));
    public static readonly DependencyProperty ChartPreviewProperty = DependencyProperty.Register(nameof(ChartPreview), typeof(SlideChart),
        typeof(WorksPasteReview), new PropertyMetadata(null, (review, change) =>
            review.SetValue(ChartPreviewVisibilityProperty, UiState.Visible(change.NewValue is SlideChart))));
    public static readonly DependencyProperty ShapePreviewVisibilityProperty = DependencyProperty.Register(nameof(ShapePreviewVisibility), typeof(Visibility),
        typeof(WorksPasteReview), new PropertyMetadata(Visibility.Collapsed));
    public static readonly DependencyProperty ShapePreviewProperty = DependencyProperty.Register(nameof(ShapePreview), typeof(TextFigureNode),
        typeof(WorksPasteReview), new PropertyMetadata(null, (review, change) =>
            review.SetValue(ShapePreviewVisibilityProperty, UiState.Visible(change.NewValue is TextFigureNode))));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor | DynamicallyAccessedMemberTypes.PublicProperties,
        typeof(WorksChartSurface))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor | DynamicallyAccessedMemberTypes.PublicProperties,
        typeof(WorksShapeSurface))]
    static WorksPasteReview() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WorksPasteReview),
        new FrameworkPropertyMetadata(typeof(WorksPasteReview)));

    public string Summary { get => (string)GetValue(SummaryProperty)!; set => SetValue(SummaryProperty, value); }
    public string Details { get => (string)GetValue(DetailsProperty)!; set => SetValue(DetailsProperty, value); }
    public Visibility DetailsVisibility { get => (Visibility)GetValue(DetailsVisibilityProperty)!; set => SetValue(DetailsVisibilityProperty, value); }
    public SlideChart? ChartPreview { get => GetValue(ChartPreviewProperty) as SlideChart; set => SetValue(ChartPreviewProperty, value); }
    public Visibility ChartPreviewVisibility => (Visibility)GetValue(ChartPreviewVisibilityProperty)!;
    public TextFigureNode? ShapePreview { get => GetValue(ShapePreviewProperty) as TextFigureNode; set => SetValue(ShapePreviewProperty, value); }
    public Visibility ShapePreviewVisibility => (Visibility)GetValue(ShapePreviewVisibilityProperty)!;
}
