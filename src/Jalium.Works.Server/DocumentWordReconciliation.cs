using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed partial class DocumentArchive
{
    private const int WordMergeAttempts = 3;

    internal async Task<RemoteDocumentVersion> MergeSharedWordAsync(LinkTicket ticket, long baseline, Guid key, Stream input,
        CancellationToken token)
    {
        if (baseline < 0 || key == Guid.Empty) throw Invalid("合并需要有效的基线修订和幂等键。");
        _ = await Locked(() => RequireSharedWordAsync(ticket, token), token);
        string incoming = await BeginWork(token);
        string output = Path.Combine(_root, $".upload-{Guid.NewGuid():N}");
        try
        {
            string digest = await ConversionQueue.WriteInput(input, incoming, token);
            string signature = $"{WordMergePrefix(ticket)}{baseline}:{digest}";
            var capture = await ReadHead();
            if (capture.Replay is { } prior) return prior;
            var ancestor = FindVersion(capture.Record, baseline);
            string name = Path.GetFileNameWithoutExtension(capture.Record.Name) + ".jwork";
            await using var original = await OpenAsync(Blob(capture.Record, ancestor.Sha256), ancestor.Name, true, token);
            await using var uploaded = await OpenAsync(incoming, name, true, token);
            if (uploaded.SourceFormat != DocumentFormat.Works || uploaded.GetSnapshot().Document is not TextDocument draft ||
                original.GetSnapshot().Document is not TextDocument basis || draft.Id != basis.Id ||
                draft.Id != capture.Record.Current.ModelId)
                throw Invalid("合并需要同一 Word 文档的编辑副本。");

            for (int attempt = 0; attempt < WordMergeAttempts; attempt++)
            {
                token.ThrowIfCancellationRequested();
                var before = capture.Record.Current;
                await using var live = await OpenAsync(Blob(capture.Record, before.Sha256), before.Name, true, token);
                if (live.GetSnapshot().Document is not TextDocument head)
                    throw Invalid("合并基线不属于可编辑的 Word 文档。");
                TextDocument merged;
                try { merged = WordBodyReconciliation.Merge(basis, draft, head, token); }
                catch (EditConflictException error)
                {
                    throw Error(409, "REVISION_CONFLICT", error.Message, "保留本机副本，并核对最新修订。");
                }

                await using var working = WorksSdk.FromDocument(merged);
                WriteReceipt written;
                await using (var package = new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.None, 65_536,
                    FileOptions.Asynchronous))
                {
                    written = await working.SaveCopyAsync(package, DocumentFormat.Works, allowLoss: false, token);
                    package.Flush(flushToDisk: true);
                }
                var targets = head.Paragraphs.Zip(merged.Paragraphs)
                    .Where(pair => !ReferenceEquals(pair.First, pair.Second)).Select(pair => pair.Second.Id).ToImmutableArray();
                var receipt = await Locked(async () =>
                {
                    var record = await RequireSharedWordAsync(ticket, token);
                    if (Replay(record, ticket.Principal, key, signature) is { } replay) return replay;
                    if (record.Current.Revision != before.Revision) return null;
                    var version = new RemoteDocumentVersion(before.Revision + 1, name, head.Id, DateTimeOffset.UtcNow,
                        ticket.Subject, written.Sha256, written.ByteLength, DocumentFormat.Works, Targets: targets)
                    { RebasedFromRevision = baseline };
                    await Append(record, version, key, signature, output, token);
                    return version;
                }, token);
                if (receipt is not null) return receipt;
                capture = await ReadHead();
                if (capture.Replay is { } repeated) return repeated;
            }
            throw Error(409, "WORD_HEAD_MOVED", "Word 文档仍有新的提交。", "稍后使用同一草稿重试合并。", true);

            Task<(ArchiveDocument Record, RemoteDocumentVersion? Replay)> ReadHead() => Locked(async () =>
            {
                var record = await RequireSharedWordAsync(ticket, token);
                if (Replay(record, ticket.Principal, key, signature) is { } repeated) return (record, repeated);
                if (baseline >= record.Current.Revision)
                    throw Error(409, "REVISION_CONFLICT", "合并需要当前版本以前的共同基线。", "核对草稿的基线修订。");
                return (record, (RemoteDocumentVersion?)null);
            }, token);
        }
        finally
        {
            ConversionQueue.Clean(output);
            EndWork(incoming);
        }
    }

    internal async Task<(Stream Content, long Revision)> OpenSharedWordMergeAsync(LinkTicket ticket, Guid key, bool before,
        CancellationToken token)
    {
        var source = await Locked(async () =>
        {
            var record = await RequireSharedWordAsync(ticket, token);
            return (Record: record, Version: FindMergeVersion(record, ticket, key, before));
        }, token);
        if (source.Version.Format == DocumentFormat.Works)
        {
            return await Locked(async () =>
            {
                var current = await RequireSharedWordAsync(ticket, token);
                var version = FindMergeVersion(current, ticket, key, before);
                Stream content = new FileStream(Blob(current, version.Sha256), FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete, 65_536, FileOptions.Asynchronous);
                return (content, version.Revision);
            }, token);
        }

        // The preceding accepted version can be a restoration of an original Office file.
        string temporary = await BeginWork(token);
        bool leased = false;
        try
        {
            await using var original = await OpenAsync(Blob(source.Record, source.Version.Sha256), source.Version.Name, true, token);
            await using var normalized = WorksSdk.FromDocument(original.GetSnapshot().Document);
            await using (var target = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65_536, FileOptions.Asynchronous))
                await normalized.SaveCopyAsync(target, DocumentFormat.Works, allowLoss: false, token);
            if (new FileInfo(temporary).Length > ConversionQueue.MaximumInputBytes)
                throw Limit("合并编辑副本超过文件大小预算。");
            return await Locked(async () =>
            {
                var current = await RequireSharedWordAsync(ticket, token);
                var version = FindMergeVersion(current, ticket, key, before);
                Stream content = new FileStream(temporary, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                    65_536, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
                leased = true;
                return (content, version.Revision);
            }, token);
        }
        finally
        {
            if (leased) _work.Release();
            else EndWork(temporary);
        }
    }

    private static RemoteDocumentVersion FindMergeVersion(ArchiveDocument record, LinkTicket ticket, Guid key, bool before)
    {
        var prefix = WordMergePrefix(ticket);
        var entry = record.Versions.FirstOrDefault(version => version.Key == key && version.Public.CreatedBy == ticket.Subject &&
            version.Public.RebasedFromRevision is not null && version.Signature.StartsWith(prefix, StringComparison.Ordinal));
        if (entry is null)
            throw Error(404, "MERGE_RECEIPT_NOT_FOUND", "此共享会话没有相应的合并回执。", "使用提交合并的原共享链接重试。");
        return before ? FindVersion(record, entry.Public.Revision - 1) : entry.Public;
    }

    private async Task<ArchiveDocument> RequireSharedWordAsync(LinkTicket ticket, CancellationToken token)
    {
        var record = await RequireSharedEditor(ticket, token);
        if (record.Kind != DocumentKind.Text) throw Invalid("当前自动合并适用于 Word 文档。");
        return record;
    }

    private static string WordMergePrefix(LinkTicket ticket) => $"shared-word-merge:{ticket.Identity.Link:N}:";
}
