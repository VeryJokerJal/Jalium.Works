using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Desktop;

[TemplatePart(Name = "PART_TabMenuFilter", Type = typeof(TextBox))]
[TemplatePart(Name = "PART_TabMenuItems", Type = typeof(WorkItemsControl))]
[TemplatePart(Name = "PART_NewTabButton", Type = typeof(WorkButton))]
[TemplatePart(Name = "PART_MoreTabsButton", Type = typeof(WorkButton))]
public partial class WorkspaceControl
{
    private WorkButton? MenuRow(DocumentTab tab)
    {
        if (GetTemplateChild("PART_TabMenuItems") is not WorkItemsControl items ||
            items.ItemContainerGenerator.ContainerFromItem(tab) is not ContentPresenter { ContentTemplate: { } template } item)
            return null;
        return template.FindName("TabMenuRow", item) as WorkButton;
    }

    internal void RevealMenuSelection(WorkspaceModel model) => Dispatcher.BeginInvoke(() =>
    {
        if (DataContext != model || !model.MoreTabMenuOpen ||
            GetTemplateChild("PART_TabMenuItems") is not WorkItemsControl items) return;
        items.UpdateLayout();
        var active = model.ActiveTab;
        var selected = string.IsNullOrWhiteSpace(model.TabFilter) && active is not null && model.MenuTabs.Contains(active)
            ? active : model.MenuTabs.FirstOrDefault();
        if (selected is not null) MenuRow(selected)?.BringIntoView();
    });

    internal void FocusTabMenu(WorkspaceModel model, string menu) => Dispatcher.BeginInvoke(() =>
    {
        if (DataContext != model || !(menu == "More" ? model.MoreTabMenuOpen : model.NewTabMenuOpen)) return;
        UpdateLayout();
        (GetTemplateChild(menu == "More" ? "PART_TabMenuFilter" : "PART_TabNewText") as FrameworkElement)?.Focus();
    });

    internal bool RouteTabKeys(WorkspaceModel model, KeyEventArgs e)
    {
        if (InputMethod.IsComposing || _tabDrag is not null || _incomingTabPanel is not null) return false;
        bool more = model.MoreTabMenuOpen;
        bool open = more || model.NewTabMenuOpen;
        var modifiers = e.KeyboardModifiers;
        if (e.Key == Key.Tab && (modifiers == ModifierKeys.Control || modifiers == (ModifierKeys.Control | ModifierKeys.Shift)) &&
            model.CanRunCommands && (model.ActiveTab is not null || open) && model.Tabs.Count > 0)
        {
            e.Handled = true;
            model.CycleTabs(modifiers != ModifierKeys.Control);
            return true;
        }
        if (!open) return false;
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            model.DismissTabMenu();
            (GetTemplateChild(more ? "PART_MoreTabsButton" : "PART_NewTabButton") as WorkButton)?.Focus();
            return true;
        }

        var filter = GetTemplateChild("PART_TabMenuFilter") as TextBox;
        if (more && filter?.IsKeyboardFocused == true && modifiers == ModifierKeys.None && e.Key == Key.Enter)
        {
            e.Handled = true;
            if (!e.IsRepeat && model.MenuTabs.Count > 0)
            {
                var match = string.IsNullOrWhiteSpace(model.TabFilter) && model.ActiveTab is { } active &&
                    model.MenuTabs.Contains(active) ? active : model.MenuTabs[0];
                match.SelectCommand.Execute(null);
            }
            return true;
        }

        bool tab = e.Key == Key.Tab && modifiers is ModifierKeys.None or ModifierKeys.Shift;
        bool arrow = e.Key is Key.Down or Key.Up && modifiers == ModifierKeys.None;
        // Leave text editing keys to Jalium without running shortcuts against the underlying document.
        if (!tab && !arrow) return true;
        var stops = new List<FrameworkElement>();
        if (more)
        {
            Add(filter);
            foreach (var item in model.MenuTabs) Add(MenuRow(item));
            AddButton("PART_TabOpenFile");
            AddButton("PART_TabCommands");
            AddButton("PART_TabDetach");
            AddButton("PART_TabSaveTemplate");
            AddButton("PART_TabExit");
        }
        else
        {
            AddButton("PART_TabNewText");
            AddButton("PART_TabNewSheet");
            AddButton("PART_TabNewDeck");
            AddButton("PART_TabTemplates");
        }
        if (stops.Count == 0) return true;
        bool backwards = e.Key == Key.Up || modifiers == ModifierKeys.Shift;
        int index = stops.FindIndex(stop => stop.IsKeyboardFocusWithin);
        if (index < 0) index = backwards ? 0 : -1;
        var next = stops[(index + (backwards ? -1 : 1) + stops.Count) % stops.Count];
        e.Handled = true;
        next.BringIntoView();
        next.Focus();
        return true;

        void AddButton(string name) => Add(GetTemplateChild(name) as WorkButton);
        void Add(FrameworkElement? control)
        {
            if (control is { IsEnabled: true, IsVisible: true }) stops.Add(control);
        }
    }
}
