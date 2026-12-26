using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed partial class DocumentArchive
{
    internal async Task<RemoteDocumentExcerpts> ReadExcerptsAsync(ServicePrincipal caller, RemoteExcerptRequest request,
        CancellationToken token)
    {
        if (!request.Valid()) throw Invalid("请选择同一次搜索中的一至八条正文或批注。");
        var documents = request.Sources.Select(source => source.DocumentId).Distinct().ToArray();
        var baseline = await Locked(AuthorizeAll, token);
        var excerpts = ImmutableArray.CreateBuilder<RemoteDocumentExcerpt>(request.Sources.Length);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            foreach (var source in request.Sources)
            {
                budget.Token.ThrowIfCancellationRequested();
                var record = baseline[source.DocumentId];
                bool annotations = record.Kind == DocumentKind.Pdf && source.Location.Kind == RemoteSearchLocationKind.PdfAnnotation;
                var index = await SearchIndexAsync(record, budget.Token, annotations);
                if (index.Excerpt(record, request.Text, source.Location) is not { } excerpt)
                {
                    if (index.Incomplete) throw Incomplete();
                    throw Error(404, "SEARCH_LOCATION_NOT_FOUND", "无法核对所选原文。", "重新搜索文档。");
                }
                excerpts.Add(excerpt);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && budget.IsCancellationRequested)
        {
            throw Incomplete();
        }

        // Authorization, expiry, trash state and content can change while a cold index is built.
        // Publish nothing from the batch until the last source has also passed the second check.
        return await Locked(async () =>
        {
            var current = await AuthorizeAll();
            foreach (var (id, record) in current)
            {
                if (Key(record) != Key(baseline[id]) || !File.Exists(Blob(record, record.Current.Sha256)))
                    throw Error(409, "REVISION_CONFLICT", "摘录来源已经变化。", "重新搜索并选择来源。");
            }
            token.ThrowIfCancellationRequested();
            return new RemoteDocumentExcerpts(excerpts.MoveToImmutable());
        }, token);

        async Task<Dictionary<Guid, ArchiveDocument>> AuthorizeAll()
        {
            var records = new Dictionary<Guid, ArchiveDocument>();
            foreach (Guid id in documents)
                records.Add(id, (await Authorize(caller, id, RemoteDocumentRole.Reader, token)).Record);
            if (records.Values.Any(record => RoleFor(record, caller) is null)) throw Missing();
            foreach (var source in request.Sources) RequireRevision(records[source.DocumentId], source.Revision);
            return records;
        }

        static JobFailure Incomplete() => Error(503, "SEARCH_INCOMPLETE", "暂时无法核对全部原文。", "请稍后重试。", true);
    }
}
