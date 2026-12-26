using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed partial class DocumentArchive
{
    private const int MaximumSearchIndexes = 12;
    private readonly object _searchCacheLock = new();
    private readonly Dictionary<SearchKey, DocumentSearchIndex> _searchCache = [];
    // Indexing cannot consume the four import and write slots. One slow revision should not
    // stall the rest of the query or trigger duplicate parses for concurrent readers.
    private readonly SemaphoreSlim _indexWorkers = new(2, 2);
    private readonly HashSet<SearchKey> _indexing = [];
    private readonly Dictionary<SearchKey, WorksServiceCircuit> _indexRecovery = [];

    internal async Task<RemoteDocumentSearchResult> SearchAsync(ServicePrincipal caller, RemoteDocumentSearchQuery query, CancellationToken token)
    {
        string term = query.Text?.Trim() ?? "";
        if (term.Length is < 1 or > 128 || term.Any(char.IsControl) || query.Limit is < 1 or > 100 ||
            query.Kind is { } kind && !Enum.IsDefined(kind) || query.Field is { } field && !Enum.IsDefined(field) || query.DocumentId == Guid.Empty)
            throw Invalid("搜索词、筛选条件或结果上限无效。");

        var candidates = await SearchCandidates(caller, query, token);
        var pending = new List<SearchMatches>(candidates.Length);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        foreach (var record in candidates)
        {
            token.ThrowIfCancellationRequested();
            bool titleOnly = query.Field == RemoteSearchField.Metadata && record.Kind != DocumentKind.Workbook;
            bool pdf = record.Kind == DocumentKind.Pdf;
            bool readComments = pdf && query.IncludePdfAnnotations && query.Field is null or RemoteSearchField.Comment;
            bool metadataOnly = titleOnly || pdf && (!query.IncludePdfText || query.Field == RemoteSearchField.Comment);
            var index = metadataOnly || budget.IsCancellationRequested
                ? DocumentSearchIndex.Build(record, null, token) : await SearchIndexAsync(record, token);
            var hits = index.Find(term, query.Field, query.Limit + 1, query.IncludeWorksheetComments, token);
            bool incomplete = index.Incomplete && !titleOnly && !(readComments && query.Field == RemoteSearchField.Comment);
            // A scanned page may have accessible discussion even when it has no selectable text.
            // Keep the two cache entries and recovery budgets independent, including for legacy requests.
            if (readComments)
            {
                if (budget.IsCancellationRequested) incomplete = true;
                else
                {
                    var comments = await SearchIndexAsync(record, token, pdfAnnotations: true);
                    hits = hits.AddRange(comments.Find(term, RemoteSearchField.Comment, query.Limit + 1, false, token));
                    incomplete |= comments.Incomplete;
                }
            }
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
            : await SearchIndexAsync(record, token, record.Kind == DocumentKind.Pdf && location.Kind == RemoteSearchLocationKind.PdfAnnotation);
        bool valid = index.HasLocation(location);
        return await Locked(async () =>
        {
            var (allowed, _) = await Authorize(caller, id, RemoteDocumentRole.Reader, token);
            RequireRevision(allowed, request.Revision);
            if (Key(allowed) == Key(record) && index.Incomplete && !valid)
                throw Error(503, "SEARCH_INCOMPLETE", "暂时无法核对此搜索位置。", "请稍后重新搜索。", true);
            if (Key(allowed) != Key(record) || !valid)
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

    private async Task<DocumentSearchIndex> SearchIndexAsync(ArchiveDocument record, CancellationToken token, bool pdfAnnotations = false)
    {
        var key = Key(record) with { PdfAnnotations = pdfAnnotations };
        WorksServiceCircuit recovery;
        lock (_searchCacheLock)
        {
            if (_searchCache.TryGetValue(key, out var known)) return known;
            if (!_indexRecovery.TryGetValue(key, out recovery!))
                recovery = new(retryLimit: null, initialDelay: TimeSpan.FromSeconds(5));
            if (!recovery.Snapshot.CanAttempt || _indexing.Contains(key) || !_indexWorkers.Wait(0, token))
                return DocumentSearchIndex.Build(record, null, token);
            _indexing.Add(key);
        }
        try
        {
            DocumentSearchIndex created;
            try
            {
                created = await recovery.ExecuteAsync(async ct =>
                {
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    attempt.CancelAfter(TimeSpan.FromSeconds(3));
                    await using var session = await OpenAsync(Blob(record, record.Current.Sha256), record.Current.Name,
                        readOnly: true, attempt.Token);
                    var model = session.GetSnapshot().Document;
                    return pdfAnnotations && model is PdfDocument pdf
                        ? DocumentSearchIndex.BuildAnnotations(record, pdf, attempt.Token)
                        : DocumentSearchIndex.Build(record, model, attempt.Token);
                }, IndexFailure, token);
            }
            catch (Exception error) when (IndexFailure(error) && !token.IsCancellationRequested)
            {
                lock (_searchCacheLock)
                {
                    if (_indexRecovery.Count >= 64 && !_indexRecovery.ContainsKey(key))
                        _indexRecovery.Remove(_indexRecovery.First().Key);
                    _indexRecovery[key] = recovery;
                }
                // Report partial projection only if this revision is still permitted when results are emitted.
                return DocumentSearchIndex.Build(record, null, token);
            }

            lock (_searchCacheLock)
            {
                _indexRecovery.Remove(key);
                foreach (var older in _searchCache.Keys.Where(value => value.Tenant == key.Tenant && value.Document == key.Document &&
                             (value.Revision != key.Revision || value.Sha256 != key.Sha256 || value.Name != key.Name)).ToArray())
                    _searchCache.Remove(older);
                if (_searchCache.Count >= MaximumSearchIndexes) _searchCache.Remove(_searchCache.First().Key);
                return _searchCache[key] = created;
            }
        }
        finally
        {
            lock (_searchCacheLock) _indexing.Remove(key);
            _indexWorkers.Release();
        }

        static bool IndexFailure(Exception error) => error is IOException or InvalidDataException or WorksSdkException
            or UnauthorizedAccessException or OperationCanceledException or NotSupportedException or FormatException;
    }

    private static SearchKey Key(ArchiveDocument record) => new(record.Tenant, record.Id, record.Current.Revision, record.Current.Sha256, record.Name);
    private readonly record struct SearchKey(Guid Tenant, Guid Document, long Revision, string Sha256, string Name, bool PdfAnnotations = false);
    private sealed record SearchMatches(ArchiveDocument Record, ImmutableArray<DocumentSearchIndex.Match> Matches, bool Incomplete);
}
