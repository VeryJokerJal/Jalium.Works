using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Desktop;

[TemplatePart(Name = "PART_OpenTabs", Type = typeof(WorkItemsControl))]
[TemplatePart(Name = "PART_TabViewport", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_EarlierTabs", Type = typeof(WorkButton))]
[TemplatePart(Name = "PART_LaterTabs", Type = typeof(WorkButton))]
[TemplatePart(Name = "PART_CommandPalette", Type = typeof(CommandPalette))]
public partial class WorkspaceControl : Control
{
    private const double TabEdgeTolerance = 0.5;
    private WorkItemsControl? _tabItems;
    private FrameworkElement? _tabViewport;
    private WorkButton? _earlierTabs, _laterTabs;
    private bool _tabResizePending;
    internal CommandPalette? Palette => GetTemplateChild("PART_CommandPalette") as CommandPalette;
    static WorkspaceControl() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WorkspaceControl), new FrameworkPropertyMetadata(typeof(WorkspaceControl)));

    public override void OnApplyTemplate()
    {
        CancelTabDrag();
        HideTabDragPreview();
        if (_tabScroll is not null) _tabScroll.ScrollChanged -= OnTabViewportChanged;
        if (_earlierTabs is not null) _earlierTabs.Click -= ScrollOneTab;
        if (_laterTabs is not null) _laterTabs.Click -= ScrollOneTab;
        base.OnApplyTemplate();
        _tabItems = GetTemplateChild("PART_OpenTabs") as WorkItemsControl;
        _tabViewport = GetTemplateChild("PART_TabViewport") as FrameworkElement;
        _earlierTabs = GetTemplateChild("PART_EarlierTabs") as WorkButton;
        _laterTabs = GetTemplateChild("PART_LaterTabs") as WorkButton;
        BindTabDragParts();
        if (_earlierTabs is not null) _earlierTabs.Click += ScrollOneTab;
        if (_laterTabs is not null) _laterTabs.Click += ScrollOneTab;
        if (_tabScroll is not null) _tabScroll.ScrollChanged += OnTabViewportChanged;
        Dispatcher.BeginInvoke(UpdateTabNavigation);
    }

    private void UpdateTabNavigation()
    {
        if (_tabScroll is not { ViewportWidth: > 0 } scroll || _tabViewport is not { ActualWidth: > 0 } host ||
            _earlierTabs is null || _laterTabs is null) return;

        // Compare against the full strip so the buttons don't keep themselves visible after a resize.
        // A gap for an incoming tab must not change the drop target under the pointer.
        if (_tabDrag is null && _incomingTabPanel is null)
        {
            var visibility = scroll.ExtentWidth > host.ActualWidth + TabEdgeTolerance
                ? Visibility.Visible : Visibility.Collapsed;
            _earlierTabs.Visibility = _laterTabs.Visibility = visibility;
        }
        _earlierTabs.IsEnabled = scroll.HorizontalOffset > TabEdgeTolerance;
        _laterTabs.IsEnabled = scroll.HorizontalOffset < scroll.ScrollableWidth - TabEdgeTolerance;
    }

    private void ScrollOneTab(object sender, RoutedEventArgs e)
    {
        if (_tabScroll is not { ViewportWidth: > 0 } scroll || DataContext is not WorkspaceModel model ||
            _tabDrag is not null || _incomingTabPanel is not null) return;

        // Move just far enough to reveal the nearest clipped title, whatever its measured width.
        bool forward = ReferenceEquals(sender, _laterTabs);
        double distance = scroll.ViewportWidth;
        foreach (var tab in model.Tabs)
        {
            if (TabContainer(tab) is not { ActualWidth: > 0 } item) continue;
            double left = item.TranslatePoint(default, scroll).X;
            double clipped = forward ? left + item.ActualWidth - scroll.ViewportWidth : -left;
            if (clipped > TabEdgeTolerance) distance = Math.Min(distance, clipped);
        }
        double offset = scroll.HorizontalOffset + (forward ? distance : -distance);
        scroll.ScrollToHorizontalOffset(Math.Clamp(offset, 0, scroll.ScrollableWidth));
        e.Handled = true;
    }

    private void OnTabViewportChanged(object sender, ScrollChangedEventArgs e)
    {
        UpdateTabNavigation();
        // Offset changes belong to the user or a drag. Never snap back while browsing other documents.
        if (e.ViewportWidthChange < 0) QueueActiveTabFit(preservePosition: false);
    }

    // Capture the old bounds before a rename or a window-number suffix changes a measured title.
    // A preceding tab can move the active tab even when its own title stays the same.
    internal void PrepareForTitleChange() => QueueActiveTabFit(preservePosition: true);

    private void QueueActiveTabFit(bool preservePosition)
    {
        if (_tabResizePending || _tabDrag is not null || _incomingTabPanel is not null ||
            _tabScroll is not { IsVisible: true, ViewportWidth: > 0 } scroll ||
            DataContext is not WorkspaceModel { ActiveTab: { } active } model) return;
        if (preservePosition)
        {
            if (TabContainer(active) is not { ActualWidth: > 0 } before) return;
            double x = before.TranslatePoint(default, scroll).X;
            if (x < -TabEdgeTolerance || x + before.ActualWidth > scroll.ViewportWidth + TabEdgeTolerance) return;
        }

        double originalOffset = scroll.HorizontalOffset;
        _tabResizePending = true;
        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                if (scroll != _tabScroll || !scroll.IsVisible || _tabDrag is not null || _incomingTabPanel is not null ||
                    model != DataContext || active != model.ActiveTab) return;
                if (preservePosition)
                {
                    scroll.UpdateLayout();
                    // The user might have scrolled while the name change was queued.
                    if (Math.Abs(scroll.HorizontalOffset - Math.Min(originalOffset, scroll.ScrollableWidth)) > TabEdgeTolerance) return;
                }
                if (scroll.ScrollableWidth <= 0 || scroll.ViewportWidth <= 0 ||
                    TabContainer(active) is not { ActualWidth: > 0 } item) return;

                double left = item.TranslatePoint(default, scroll).X;
                double excess = left + item.ActualWidth - scroll.ViewportWidth;
                double shift = left < 0 ? left : Math.Max(0, excess);
                if (Math.Abs(shift) > 0.25)
                    scroll.ScrollToHorizontalOffset(Math.Clamp(scroll.HorizontalOffset + shift, 0, scroll.ScrollableWidth));
            }
            finally { _tabResizePending = false; }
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
