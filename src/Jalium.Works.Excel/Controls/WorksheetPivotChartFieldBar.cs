using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Excel;

/// <summary>Templateable strip for the fields of a linked worksheet PivotChart.</summary>
public sealed class WorksheetPivotChartFieldBar : Control
{
    static WorksheetPivotChartFieldBar() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WorksheetPivotChartFieldBar),
        new FrameworkPropertyMetadata(typeof(WorksheetPivotChartFieldBar)));
}
