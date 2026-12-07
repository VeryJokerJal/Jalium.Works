using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Excel;

/// <summary>Hosts workbook query refresh actions and their results.</summary>
public sealed class WorkbookQueryRefreshPane : Control
{
    static WorkbookQueryRefreshPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WorkbookQueryRefreshPane),
        new FrameworkPropertyMetadata(typeof(WorkbookQueryRefreshPane)));
}
