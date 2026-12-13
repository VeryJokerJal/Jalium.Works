using Jalium.UI;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

internal sealed partial class RemoteFilesWorkspace
{
    private WorksDocumentSearch? _search;

    private void DetachSearch()
    {
        if (_search is not { } panel) return;
        panel.OpenRequested -= SearchOpenRequested;
        panel.Client = null;
        panel.FileSpace = null;
        _search = null;
    }

    private void SearchOpenRequested(object? sender, WorksSearchOpenEventArgs args)
    {
        if (ReferenceEquals(sender, _search) && !_disposed)
            _view.OpenSearchResult(args);
    }

    private sealed partial class View
    {
        private WorksCommand? _showSearch;

        public WorksCommand ShowSearch => _showSearch ??= new(() =>
        {
            _selected = null;
            _organizing = _choosingDestination = false;
            FileName = Subject = "";
            Rebuild();
            _owner._search?.FocusSearch();
        }, () => _documents is not null && !_showOffline && _operation is null);

        internal void BindSearch()
        {
            if (_owner._search is not { } panel) return;
            bool available = DeviceDirectory is null && !_showOffline && !_organizing && _selected is null && _snapshot is not null;
            panel.Client = available ? _documents : null;
            panel.FileSpace = available ? _snapshot : null;
        }

        internal void OpenSearchResult(WorksSearchOpenEventArgs args) => _ = RunAsync(async token =>
        {
            if (_documents is not { } client || _showOffline || _owner._search?.Client != client ||
                Window.GetWindow(_owner) is not WorksWindow window) return;
            var nav = args.Navigation;
            var document = await client.GetAsync(nav.DocumentId, token);
            var version = document.CurrentVersion;
            if (document.Id != nav.DocumentId || version.ModelId != nav.ModelId || args.Hit.Kind != document.Kind ||
                version.Revision != nav.Revision || version.Bytes is < 1 or > 96L * 1024 * 1024 ||
                version.Sha256 is not { Length: 64 })
                throw new InvalidDataException("搜索结果已更新或版本信息不完整，请刷新后重新搜索。");

            using var content = new MemoryStream((int)version.Bytes);
            await DownloadVerifiedAsync(client, nav.DocumentId, version, content, token);
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(client, _documents) || !ReferenceEquals(window.Model.CurrentContent, _owner)) return;
            await window.Model.OpenSearchSnapshotAsync(_owner, content, document, nav, token, _http?.BaseAddress);
        });
    }
}
