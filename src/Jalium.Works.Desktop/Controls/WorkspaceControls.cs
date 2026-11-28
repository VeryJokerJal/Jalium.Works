using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Desktop;

[TemplatePart(Name = "PART_OpenTabs", Type = typeof(WorkItemsControl))]
public class WorkspaceControl : Control
{
    private UIElement? _dragSurface;
    private TextBox? _search;
    private WorkItemsControl? _tabItems;
    static WorkspaceControl() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WorkspaceControl), new FrameworkPropertyMetadata(typeof(WorkspaceControl)));

    public event EventHandler? DragRequested;
    public event EventHandler? MaximizeRequested;

    public override void OnApplyTemplate()
    {
        if (_dragSurface is not null)
            _dragSurface.MouseLeftButtonDown -= Drag;
        base.OnApplyTemplate();
        _dragSurface = GetTemplateChild("PART_DragSurface") as UIElement;
        _search = GetTemplateChild("PART_Search") as TextBox;
        _tabItems = GetTemplateChild("PART_OpenTabs") as WorkItemsControl;
        if (_dragSurface is not null)
            _dragSurface.MouseLeftButtonDown += Drag;
    }

    public void FocusSearch()
    {
        _search?.Focus();
        _search?.SelectAll();
    }

    internal void RevealTab(DocumentTab tab) => Dispatcher.BeginInvoke(() =>
    {
        if (tab.IsCurrent && _tabItems?.ItemContainerGenerator.ContainerFromItem(tab) is FrameworkElement item)
            item.BringIntoView();
    });

    private void Drag(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled)
            return;
        if (e.ClickCount == 2)
            MaximizeRequested?.Invoke(this, EventArgs.Empty);
        else
            DragRequested?.Invoke(this, EventArgs.Empty);
        e.Handled = true;
    }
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
