using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed partial class DocumentArchive
{
    internal static Guid NewRevisionUploadId(ServicePrincipal caller, Guid key, Guid target) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"offline/{caller.TenantId:N}/{caller.SubjectId:N}/{target:N}/{key:N}")).AsSpan(0, 16));

    internal async Task CheckRevisionUploadAsync(ServicePrincipal caller, RemoteRevisionUploadTarget target, CancellationToken token)
    {
        _ = await Locked(() => AuthorizeOfflineRevisionAsync(caller, target, token), token);
    }

    internal Task<RemoteRevisionUploadReceipt?> ReadRevisionUploadAsync(ServicePrincipal caller, Guid id, RemoteBeginDocumentUpload request,
        CancellationToken token) => Locked(async () =>
    {
        var record = await AuthorizeOfflineRevisionAsync(caller, request.RevisionTarget!, token);
        return await ReplayOfflineRevisionAsync(record, caller, id, request.Key, OfflineSignature(request), token);
    }, token);

    internal async Task<RemoteRevisionUploadReceipt> CommitRevisionUploadAsync(ServicePrincipal caller, Guid id,
        RemoteBeginDocumentUpload request, Stream input, CancellationToken token)
    {
        var target = request.RevisionTarget!;
        var initial = await Locked(() => AuthorizeOfflineRevisionAsync(caller, target, token), token);
        string temporary = await BeginWork(token);
        try
        {
            var source = request.Source;
            string digest = await ConversionQueue.WriteInput(input, temporary, token);
            if (digest != source.Sha256)
                throw Error(422, "UPLOAD_INTEGRITY", "离线编辑副本的完整摘要不符。", "保留本地修改并重新开始同步。");

            string name = Path.GetFileNameWithoutExtension(initial.Name) + ".jwork";
            await using var verified = await OpenAsync(temporary, name, true, token);
            if (verified.SourceFormat != DocumentFormat.Works || verified.Kind != initial.Kind ||
                verified.DocumentId != FindVersion(initial, target.BaseRevision).ModelId)
                throw Invalid("离线修订需要与原文档匹配的 JWORK 编辑副本。");

            string signature = OfflineSignature(request);
            return await Locked(async () =>
            {
                var record = await AuthorizeOfflineRevisionAsync(caller, target, token);
                if (await ReplayOfflineRevisionAsync(record, caller, id, request.Key, signature, token) is { } prior)
                    return prior;

                var modified = DateTimeOffset.UtcNow;
                if (record.Current.Revision == target.BaseRevision)
                {
                    var version = new RemoteDocumentVersion(target.BaseRevision + 1, name, verified.DocumentId, modified,
                        caller.SubjectId, digest, source.Bytes, DocumentFormat.Works, Targets: []) { SourceFile = source.SourceFile };
                    await Append(record, version, request.Key, signature, temporary, token);
                    return new RemoteRevisionUploadReceipt(record.Id, version, false);
                }

                string conflictName = ConflictName(record.Name, modified, id);
                var copyVersion = new RemoteDocumentVersion(0, conflictName, verified.DocumentId, modified, caller.SubjectId,
                    digest, source.Bytes, DocumentFormat.Works, Targets: []) { SourceFile = source.SourceFile, ConflictOf = record.Id, ConflictBaseRevision = target.BaseRevision };
                var copy = new ArchiveDocument(id, caller.TenantId, caller.SubjectId, conflictName, record.Kind, verified.Compatibility,
                    [new ArchiveVersion(copyVersion, request.Key, signature)], ImmutableDictionary<Guid, RemoteShare>.Empty);
                RequireDocumentCapacity(caller.TenantId);
                var conflict = new RemoteSyncConflict(RemoteSyncConflictKind.OfflineCopy, target.BaseRevision, record.Current.Revision);
                var notified = await AddSyncConflictNoticeAsync(copy, id, caller.SubjectId, copyVersion.Revision, conflict, token);
                await Commit(notified, temporary, token);
                return new RemoteRevisionUploadReceipt(id, copyVersion, true);
            }, token);
        }
        finally { EndWork(temporary); }
    }

    private async Task<ArchiveDocument> AuthorizeOfflineRevisionAsync(ServicePrincipal caller, RemoteRevisionUploadTarget target,
        CancellationToken token)
    {
        var (record, _) = await Authorize(caller, target.DocumentId, RemoteDocumentRole.Editor, token);
        if (record.Kind is not (DocumentKind.Text or DocumentKind.Workbook or DocumentKind.Presentation))
            throw Error(409, "OFFLINE_EDIT_UNAVAILABLE", "此文档类型暂不支持离线编辑同步。", "保留本地编辑副本。");
        if (target.BaseRevision > record.Current.Revision ||
            !FindVersion(record, target.BaseRevision).Sha256.Equals(target.BaseSha256, StringComparison.OrdinalIgnoreCase))
            throw Error(409, "OFFLINE_BASE_CHANGED", "服务中没有匹配的离线编辑基线。", "保留本地编辑副本并核对服务版本。");
        return record;
    }

    private async Task<RemoteRevisionUploadReceipt?> ReplayOfflineRevisionAsync(ArchiveDocument record, ServicePrincipal caller,
        Guid id, Guid key, string signature, CancellationToken token)
    {
        if (Replay(record, caller, key, signature) is { } revision)
            return new(record.Id, revision, false);
        if (await FindImportAsync(caller.TenantId, id, token) is not { } branch) return null;
        _ = ImportReplay(branch, caller, signature);
        return new(id, branch.Versions[0].Public, true);
    }

    private static string OfflineSignature(RemoteBeginDocumentUpload request)
    {
        var target = request.RevisionTarget!;
        return FormattableString.Invariant($"offline-revision:{target.DocumentId:N}:{target.BaseRevision}:{target.BaseSha256}:{ImportSignature(request.Source.Name, request.Source.Sha256, request.Source.SourceFile)}");
    }

    private static string ConflictName(string name, DateTimeOffset modified, Guid id)
    {
        string suffix = "（离线冲突 " + modified.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture) + " " + id.ToString("N")[..6] + "）.jwork";
        string stem = Path.GetFileNameWithoutExtension(name);
        return stem[..Math.Min(stem.Length, 160 - suffix.Length)] + suffix;
    }
}
