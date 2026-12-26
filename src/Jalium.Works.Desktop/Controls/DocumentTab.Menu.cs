namespace Jalium.Works.Desktop;

internal sealed partial class DocumentTab
{
    public Jalium.UI.Visibility CurrentTabMark => WorkspaceModel.Visible(IsCurrent);
    public string TabSaveState => Document.SharedStorage is not null || Document.OfflineStorage is not null ||
        Document.LocalSaveFailed || Busy ? FileStatus :
        Session.IsReadOnly ? "只读" : IsUncreated ? "尚未保存" : IsModifiedFile ? "未保存更改" : "已保存";

    public string TabLocation
    {
        get
        {
            var origin = FileSourceLabels.Origin(Document);
            if (origin is not null)
            {
                var host = string.IsNullOrWhiteSpace(origin.Host) ? "" : " · " + origin.Host;
                if (Document.SearchLocationLabel is { } location) return location + " · " + origin.Label + host;
                return origin.Label + host + (origin.Revision is { } revision ? $" · 修订 {revision}" : "");
            }
            if (Session.SourceInfo.LocalPath is not { Length: > 0 } path ||
                Path.GetDirectoryName(path) is not { Length: > 0 } folder)
                return FileSourceLabels.OriginLabel(Document);

            // Keep the nearest folders readable when a deep path would be ellipsized.
            if (folder.Length <= 28) return folder;
            var parent = Path.GetDirectoryName(folder);
            var start = parent is null ? "" : Path.GetFileName(parent);
            var leaf = Path.GetFileName(folder);
            return "…" + Path.DirectorySeparatorChar + (start.Length == 0 ? leaf : Path.Combine(start, leaf));
        }
    }

    public string TabFormat => Session.SourceInfo.Format is { } format ? FileSourceLabels.Format(format) : KindLabel;
    public string TabDetail => $"{TabFormat} · {TabLocation}";
    public string TabDescription => $"{ViewTitle}，{FileStatus}，{TabFormat}，{Session.SourceInfo.LocalPath ?? TabLocation}";

    internal bool MatchesTabQuery(string[] words)
    {
        if (words.Length == 0) return true;
        string text = $"{TabDescription} {KindLabel} {TabLocation} {TabSaveState}";
        return words.All(word => text.Contains(word, StringComparison.OrdinalIgnoreCase));
    }

    private void RefreshTabDescription()
    {
        Notify(nameof(TabSaveState));
        Notify(nameof(TabDetail));
        Notify(nameof(TabDescription));
        _workspace.RefreshTabMenu();
    }
}
