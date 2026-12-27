using Jalium.UI;
using Jalium.UI.Automation.Peers;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

/// <summary>Lookless, passive worksheet object preview. Its template receives presentation data only.</summary>
public sealed class WorksheetEmbeddedObjectView : Control
{
    public static readonly DependencyProperty PreviewProperty = DependencyProperty.Register(nameof(Preview),
        typeof(WorksheetEmbeddedView), typeof(WorksheetEmbeddedObjectView), new FrameworkPropertyMetadata(null));
    public static readonly DependencyProperty LayoutScaleProperty = DependencyProperty.Register(nameof(LayoutScale),
        typeof(double), typeof(WorksheetEmbeddedObjectView), new FrameworkPropertyMetadata(1d));
    public static readonly DependencyProperty IsSelectedProperty = DependencyProperty.Register(nameof(IsSelected),
        typeof(bool), typeof(WorksheetEmbeddedObjectView), new FrameworkPropertyMetadata(false));

    static WorksheetEmbeddedObjectView() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WorksheetEmbeddedObjectView),
        new FrameworkPropertyMetadata(typeof(WorksheetEmbeddedObjectView)));

    public WorksheetEmbeddedView? Preview
    {
        get => (WorksheetEmbeddedView?)GetValue(PreviewProperty);
        set => SetValue(PreviewProperty, value);
    }

    public double LayoutScale { get => (double)GetValue(LayoutScaleProperty)!; set => SetValue(LayoutScaleProperty, value); }
    public bool IsSelected { get => (bool)GetValue(IsSelectedProperty)!; set => SetValue(IsSelectedProperty, value); }

    protected override AutomationPeer OnCreateAutomationPeer() => new PreviewPeer(this);

    private sealed class PreviewPeer(WorksheetEmbeddedObjectView owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetClassNameCore() => nameof(WorksheetEmbeddedObjectView);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
    }
}
