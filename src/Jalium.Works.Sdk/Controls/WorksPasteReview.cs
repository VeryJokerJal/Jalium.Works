using Jalium.UI;
using Jalium.UI.Controls;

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

    static WorksPasteReview() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WorksPasteReview),
        new FrameworkPropertyMetadata(typeof(WorksPasteReview)));

    public string Summary { get => (string)GetValue(SummaryProperty)!; set => SetValue(SummaryProperty, value); }
    public string Details { get => (string)GetValue(DetailsProperty)!; set => SetValue(DetailsProperty, value); }
    public Visibility DetailsVisibility { get => (Visibility)GetValue(DetailsVisibilityProperty)!; set => SetValue(DetailsVisibilityProperty, value); }
}
