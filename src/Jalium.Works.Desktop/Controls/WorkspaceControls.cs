using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Desktop;

[TemplatePart(Name = "PART_OpenTabs", Type = typeof(WorkItemsControl))]
[TemplatePart(Name = "PART_CommandPalette", Type = typeof(CommandPalette))]
public partial class WorkspaceControl : Control
{
    private WorkItemsControl? _tabItems;
    private bool _tabResizePending;
    internal CommandPalette? Palette => GetTemplateChild("PART_CommandPalette") as CommandPalette;
    static WorkspaceControl() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WorkspaceControl), new FrameworkPropertyMetadata(typeof(WorkspaceControl)));

    public override void OnApplyTemplate()
    {
        CancelTabDrag();
        HideTabDragPreview();
        if (_tabScroll is not null) _tabScroll.ScrollChanged -= OnTabViewportChanged;
        base.OnApplyTemplate();
        _tabItems = GetTemplateChild("PART_OpenTabs") as WorkItemsControl;
        BindTabDragParts();
        if (_tabScroll is not null) _tabScroll.ScrollChanged += OnTabViewportChanged;
    }

    private void OnTabViewportChanged(object sender, ScrollChangedEventArgs e)
    {
        // An offset change belongs to the user or drag auto-scroll. Only a narrower viewport needs correction.
        if (e.ViewportWidthChange >= 0 || _tabResizePending || _tabDrag is not null || _incomingTabPanel is not null) return;
        _tabResizePending = true;
        Dispatcher.BeginInvoke(() =>
        {
            _tabResizePending = false;
            if (_tabDrag is not null || _incomingTabPanel is not null ||
                _tabScroll is not { IsVisible: true, ViewportWidth: > 0, ScrollableWidth: > 0 } scroll ||
                DataContext is not WorkspaceModel { ActiveTab: { } active } ||
                TabContainer(active) is not { ActualWidth: > 0 } item) return;

            double left = item.TranslatePoint(default, scroll).X;
            double excess = left + item.ActualWidth - scroll.ViewportWidth;
            double shift = left < 0 ? left : Math.Max(0, excess);
            if (Math.Abs(shift) > 0.25)
                scroll.ScrollToHorizontalOffset(Math.Clamp(scroll.HorizontalOffset + shift, 0, scroll.ScrollableWidth));
        });
    }

    internal void RevealTab(DocumentTab tab, bool restoreFocus = false) => Dispatcher.BeginInvoke(() =>
    {
        if (_tabItems is not { } items)
            return;

        // A collection move can leave containers at their old positions until the next layout.
        items.UpdateLayout();
        if (items.ItemContainerGenerator.ContainerFromItem(tab) is not FrameworkElement item)
            return;

        item.BringIntoView();
        if (restoreFocus && item is ContentPresenter { ContentTemplate: { } template } &&
            template.FindName("TabHeader", item) is WorkButton header)
            header.Focus();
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

public sealed class OfficeSaveFormatPicker : Control
{
    public static readonly DependencyProperty FormatsProperty = DependencyProperty.Register(nameof(Formats),
        typeof(IEnumerable<string>), typeof(OfficeSaveFormatPicker), new PropertyMetadata(null));
    public static readonly DependencyProperty SelectedIndexProperty = DependencyProperty.Register(nameof(SelectedIndex),
        typeof(int), typeof(OfficeSaveFormatPicker), new PropertyMetadata(0));

    static OfficeSaveFormatPicker() => DefaultStyleKeyProperty.OverrideMetadata(typeof(OfficeSaveFormatPicker),
        new FrameworkPropertyMetadata(typeof(OfficeSaveFormatPicker)));

    public IEnumerable<string>? Formats { get => (IEnumerable<string>?)GetValue(FormatsProperty); set => SetValue(FormatsProperty, value); }
    public int SelectedIndex { get => (int)GetValue(SelectedIndexProperty)!; set => SetValue(SelectedIndexProperty, value); }
}

[TemplatePart(Name = "PART_RefreshDisplay", Type = typeof(WorkButton))]
public class PreferencesControl : Control
{
    static PreferencesControl() => DefaultStyleKeyProperty.OverrideMetadata(typeof(PreferencesControl), new FrameworkPropertyMetadata(typeof(PreferencesControl)));

    internal void FocusDisplay()
    {
        ApplyTemplate();
        (GetTemplateChild("PART_RefreshDisplay") as WorkButton)?.Focus();
    }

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
