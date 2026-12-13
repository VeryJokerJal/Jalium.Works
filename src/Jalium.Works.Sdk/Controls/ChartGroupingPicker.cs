using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk.UI;

/// <summary>Lookless grouping selector shared by worksheet, document and presentation charts.</summary>
public sealed class ChartGroupingPicker : Control
{
    static ChartGroupingPicker() => DefaultStyleKeyProperty.OverrideMetadata(typeof(ChartGroupingPicker),
        new FrameworkPropertyMetadata(typeof(ChartGroupingPicker)));

    public static readonly DependencyProperty GroupingProperty = DependencyProperty.Register(nameof(Grouping),
        typeof(WorksheetChartGrouping), typeof(ChartGroupingPicker), new PropertyMetadata(WorksheetChartGrouping.Standard,
            static (sender, _) => ((ChartGroupingPicker)sender).RefreshSelection()));

    public WorksheetChartGrouping Grouping
    {
        get => (WorksheetChartGrouping)GetValue(GroupingProperty)!;
        set => SetValue(GroupingProperty, value);
    }

    private readonly WorkButton?[] _choices = new WorkButton?[3];

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        Attach(WorksheetChartGrouping.Standard, "PART_Standard");
        Attach(WorksheetChartGrouping.Stacked, "PART_Stacked");
        Attach(WorksheetChartGrouping.PercentStacked, "PART_PercentStacked");
        RefreshSelection();
    }

    private void Attach(WorksheetChartGrouping value, string name)
    {
        int index = (int)value;
        if (_choices[index] is { } old) old.Command = null;
        _choices[index] = GetTemplateChild(name) as WorkButton;
        if (_choices[index] is { } button)
            button.Command = new WorksCommand(() =>
            {
                if (IsEnabled && value != Grouping) SetCurrentValue(GroupingProperty, value);
            });
    }

    private void RefreshSelection()
    {
        for (int i = 0; i < _choices.Length; ++i)
            if (_choices[i] is { } button) button.IsCurrent = (int)Grouping == i;
    }
}
