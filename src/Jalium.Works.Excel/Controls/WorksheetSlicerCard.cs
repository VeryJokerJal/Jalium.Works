using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Excel;

/// <summary>A templateable surface for a worksheet slicer or timeline.</summary>
public sealed class WorksheetSlicerCard : Control
{
    static WorksheetSlicerCard() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WorksheetSlicerCard),
        new FrameworkPropertyMetadata(typeof(WorksheetSlicerCard)));
}
