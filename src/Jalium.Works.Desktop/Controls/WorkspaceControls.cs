using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Desktop;

[TemplatePart(Name = "PART_OpenTabs", Type = typeof(WorkItemsControl))]
public partial class WorkspaceControl : Control
{
    private WorkItemsControl? _tabItems;
    static WorkspaceControl() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WorkspaceControl), new FrameworkPropertyMetadata(typeof(WorkspaceControl)));

    public override void OnApplyTemplate()
    {
        CancelTabDrag();
        base.OnApplyTemplate();
        _tabItems = GetTemplateChild("PART_OpenTabs") as WorkItemsControl;
        BindTabDragParts();
    }

    internal void RevealTab(DocumentTab tab) => Dispatcher.BeginInvoke(() =>
    {
        if (_tabItems?.ItemContainerGenerator.ContainerFromItem(tab) is FrameworkElement item)
            item.BringIntoView();
    });
}

public class LibraryControl : Control
{
    static LibraryControl() => DefaultStyleKeyProperty.OverrideMetadata(typeof(LibraryControl), new FrameworkPropertyMetadata(typeof(LibraryControl)));
}

public class TemplateGallery : Control
{
    static TemplateGallery() => DefaultStyleKeyProperty.OverrideMetadata(typeof(TemplateGallery), new FrameworkPropertyMetadata(typeof(TemplateGallery)));
}

public class PreferencesControl : Control
{
    static PreferencesControl() => DefaultStyleKeyProperty.OverrideMetadata(typeof(PreferencesControl), new FrameworkPropertyMetadata(typeof(PreferencesControl)));

    internal void FocusAppearance()
    {
        ApplyTemplate();
        var light = GetTemplateChild("PART_Light") as RadioButton;
        var dark = GetTemplateChild("PART_Dark") as RadioButton;
        var contrast = GetTemplateChild("PART_HighContrast") as RadioButton;
        (dark is { IsChecked: true } ? dark : contrast is { IsChecked: true } ? contrast : light)?.Focus();
    }
}

public class PromptContent : Control
{
    static PromptContent() => DefaultStyleKeyProperty.OverrideMetadata(typeof(PromptContent), new FrameworkPropertyMetadata(typeof(PromptContent)));
}
