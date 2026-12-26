using Jalium.UI;

namespace Jalium.Works.Desktop;

internal sealed partial class WorkspaceModel
{
    private string _tabFilter = "";
    private DocumentTab[] _menuTabs = [];

    public string TabFilter
    {
        get => _tabFilter;
        set { if (Set(ref _tabFilter, value ?? "")) RefreshTabMenu(); }
    }

    public IReadOnlyList<DocumentTab> MenuTabs => _menuTabs;
    public string TabMenuCount => string.IsNullOrWhiteSpace(TabFilter) ? $"{Tabs.Count} 份" : $"{_menuTabs.Length} / {Tabs.Count}";
    public Visibility TabMenuEmpty => Visible(_menuTabs.Length == 0);
    public double TabMenuWidth => MoreTabMenuOpen ? 408 : 258;

    internal void RefreshTabMenu()
    {
        if (!MoreTabMenuOpen) return;
        var words = TabFilter.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var matches = Tabs.Where(tab => tab.MatchesTabQuery(words)).ToArray();
        if (!_menuTabs.SequenceEqual(matches))
        {
            _menuTabs = matches;
            Notify(nameof(MenuTabs));
            Notify(nameof(TabMenuEmpty));
            _window.WorkspaceView.RevealMenuSelection(this);
        }
        Notify(nameof(TabMenuCount));
    }

    internal void CycleTabs(bool previous)
    {
        if (Tabs.Count == 0 || !CanRunCommands) return;
        var active = ActiveTab;
        if (active is not null && !active.Document.TryCommitInput()) return;
        int origin = active is null ? (previous ? 0 : -1) : Tabs.IndexOf(active);
        SelectTab(Tabs[(origin + (previous ? -1 : 1) + Tabs.Count) % Tabs.Count]);
    }
}
