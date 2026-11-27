using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed partial class DocumentArchive
{
    private const int MaximumSearchIndexes = 12;
    private readonly object _searchCacheLock = new();
    private readonly Dictionary<SearchKey, DocumentSearchIndex> _searchCache = [];

    internal async Task<RemoteDocumentSearchResult> SearchAsync(ServicePrincipal caller, RemoteDocumentSearchQuery query, CancellationToken token)
    {
        string term = query.Text?.Trim() ?? "";
        if (term.Length is < 1 or > 128 || term.Any(char.IsControl) || query.Limit is < 1 or > 100 ||
            query.Kind is { } kind && !Enum.IsDefined(kind) || query.Field is { } field && !Enum.IsDefined(field) || query.DocumentId == Guid.Empty)
            throw Invalid("搜索词、筛选条件或结果上限无效。");

        var candidates = await SearchCandidates(caller, query, token);
        var pending = new List<SearchMatches>(candidates.Length);
        foreach (var record in candidates)
        {
            token.ThrowIfCancellationRequested();
            bool titleOnly = query.Field == RemoteSearchField.Metadata && record.Kind != DocumentKind.Workbook;
            var index = titleOnly ? DocumentSearchIndex.Build(record, null, token) : await SearchIndexAsync(record, token);
            var hits = index.Find(term, query.Field, query.Limit + 1, token);
            bool incomplete = index.Incomplete && !titleOnly;
            pending.Add(new(record, hits, incomplete));
        }

        return await Locked(async () =>
        {
            var workspace = await ReadFileSpaceAsync(caller.TenantId, token);
            var visible = ImmutableArray.CreateBuilder<RemoteDocumentSearchHit>();
            bool hasMore = false, incomplete = false;
            foreach (var (candidate, matches, limited) in pending)
            {
                var current = await ReadAsync(caller.TenantId, candidate.Id, token);
                if (current is null || RoleFor(current, caller) is null || workspace.IsTrashed(current.Id)) continue;
                if (Key(current) != Key(candidate)) { incomplete = true; continue; }
                incomplete |= limited;
                foreach (var match in matches)
                {
                    if (visible.Count >= query.Limit) { hasMore = true; break; }
                    var location = match.Entry.Location with { Start = match.Start, Length = match.Length };
                    visible.Add(new(current.Id, current.Current.Revision, current.Name, current.Kind, match.Entry.Field, location,
                        DocumentSearchIndex.Snippet(match)));
                }
            }
            return new RemoteDocumentSearchResult(visible.ToImmutable(), hasMore, incomplete);
        }, token);
    }

    internal async Task<RemoteSearchNavigation> ResolveSearchAsync(ServicePrincipal caller, Guid id, RemoteSearchNavigationRequest request,
        CancellationToken token)
    {
        var record = await Locked(async () =>
        {
            var (allowed, _) = await Authorize(caller, id, RemoteDocumentRole.Reader, token);
            RequireRevision(allowed, request.Revision);
            return allowed;
        }, token);
        var location = request.Location;
        if (location is null || !Enum.IsDefined(location.Kind) || location.TargetId == Guid.Empty || location.Start < 0 ||
            location.Length is < 1 or > 128 || location.ContainerId == Guid.Empty || location.Row is < 0 || location.Column is < 0)
            throw Invalid("搜索定位参数无效。");
        var index = location.Kind == RemoteSearchLocationKind.DocumentName ? DocumentSearchIndex.Build(record, null, token)
            : await SearchIndexAsync(record, token);
        return await Locked(async () =>
        {
            var (allowed, _) = await Authorize(caller, id, RemoteDocumentRole.Reader, token);
            RequireRevision(allowed, request.Revision);
            if (Key(allowed) != Key(record) || !index.HasLocation(location))
                throw Error(404, "SEARCH_LOCATION_NOT_FOUND", "该版本中找不到搜索位置。", "重新搜索文档。");
            if (!File.Exists(Blob(allowed, allowed.Current.Sha256)))
                throw Error(410, "ARTIFACT_MISSING", "此搜索版本的制品已不可用。", "通过追踪标识联系服务管理员。");
            return new RemoteSearchNavigation(allowed.Id, allowed.Current.Revision, allowed.Current.ModelId, location);
        }, token);
    }

    private Task<ImmutableArray<ArchiveDocument>> SearchCandidates(ServicePrincipal caller, RemoteDocumentSearchQuery query,
        CancellationToken token) => Locked(async () =>
    {
        var workspace = await ReadFileSpaceAsync(caller.TenantId, token);
        IEnumerable<Guid> ids;
        if (query.DocumentId is { } selected) ids = [selected];
        else
        {
            string root = Tenant(caller.TenantId);
            if (!Directory.Exists(root)) return [];
            ids = Directory.EnumerateDirectories(root).Select(Path.GetFileName).Select(name => Guid.TryParseExact(name, "N", out var id) ? id : Guid.Empty)
                .Where(id => id != Guid.Empty).Order().Take(MaximumDocuments);
        }
        var visible = ImmutableArray.CreateBuilder<ArchiveDocument>();
        foreach (Guid id in ids)
        {
            token.ThrowIfCancellationRequested();
            if (workspace.IsTrashed(id)) continue;
            var record = await ReadAsync(caller.TenantId, id, token);
            if (record is not null && RoleFor(record, caller) is not null && (query.Kind is null || record.Kind == query.Kind)) visible.Add(record);
        }
        return visible.OrderBy(record => record.Name, StringComparer.OrdinalIgnoreCase).ThenBy(record => record.Id).ToImmutableArray();
    }, token);

    private async Task<DocumentSearchIndex> SearchIndexAsync(ArchiveDocument record, CancellationToken token)
    {
        var key = Key(record);
        lock (_searchCacheLock)
            if (_searchCache.TryGetValue(key, out var known)) return known;
        await _work.WaitAsync(token);
        try
        {
            lock (_searchCacheLock)
                if (_searchCache.TryGetValue(key, out var known)) return known;

            DocumentSearchIndex created;
            if (record.Kind == DocumentKind.Pdf) created = DocumentSearchIndex.Build(record, null, token);
            else
            {
                try
                {
                    await using var session = await OpenAsync(Blob(record, record.Current.Sha256), record.Current.Name, readOnly: true, token);
                    created = DocumentSearchIndex.Build(record, session.GetSnapshot().Document, token);
                }
                catch (Exception error) when (error is IOException or InvalidDataException or WorksSdkException or UnauthorizedAccessException)
                {
                    // Report partial projection only if this revision is still permitted when results are emitted.
                    return DocumentSearchIndex.Build(record, null, token);
                }
            }

            lock (_searchCacheLock)
            {
                if (_searchCache.TryGetValue(key, out var prior)) return prior;
                foreach (var older in _searchCache.Keys.Where(value => value.Tenant == key.Tenant && value.Document == key.Document).ToArray())
                    _searchCache.Remove(older);
                if (_searchCache.Count >= MaximumSearchIndexes) _searchCache.Remove(_searchCache.First().Key);
                return _searchCache[key] = created;
            }
        }
        finally { _work.Release(); }
    }

    private static SearchKey Key(ArchiveDocument record) => new(record.Tenant, record.Id, record.Current.Revision, record.Current.Sha256);
    private readonly record struct SearchKey(Guid Tenant, Guid Document, long Revision, string Sha256);
    private sealed record SearchMatches(ArchiveDocument Record, ImmutableArray<DocumentSearchIndex.Match> Matches, bool Incomplete);
}
