using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Excel;

/// <summary>The templated surface of a single pane in a worksheet.</summary>
[TemplatePart(Name = "PART_Grid", Type = typeof(CellGrid))]
[TemplatePart(Name = "PART_Objects", Type = typeof(Canvas))]
[TemplatePart(Name = "PART_Notes", Type = typeof(WorksheetNoteMarkers))]
[TemplatePart(Name = "PART_PageGuides", Type = typeof(Canvas))]
public sealed class WorksheetViewport : Control
{
    public static readonly DependencyProperty IsCurrentPaneProperty = DependencyProperty.Register(nameof(IsCurrentPane),
        typeof(bool), typeof(WorksheetViewport), new PropertyMetadata(false));

    static WorksheetViewport() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WorksheetViewport),
        new FrameworkPropertyMetadata(typeof(WorksheetViewport)));

    public bool IsCurrentPane
    {
        get => GetValue(IsCurrentPaneProperty) is true;
        set => SetValue(IsCurrentPaneProperty, value);
    }

    internal CellGrid? Grid { get; private set; }
    internal Canvas? Objects { get; private set; }
    internal WorksheetNoteMarkers? Notes { get; private set; }
    internal Canvas? PageGuides { get; private set; }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        Grid = GetTemplateChild("PART_Grid") as CellGrid;
        Objects = GetTemplateChild("PART_Objects") as Canvas;
        Notes = GetTemplateChild("PART_Notes") as WorksheetNoteMarkers;
        PageGuides = GetTemplateChild("PART_PageGuides") as Canvas;
    }
}
