using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed partial class DocumentArchive
{
    private const int MergeAttempts = 3;
    private const int MaximumSharedConflictNoticeIds = 4096;

    internal async Task<RemoteDocumentVersion> MergeSharedAsync(LinkTicket ticket, DocumentKind kind, long baseline,
        Guid key, Stream input, CancellationToken token)
    {
        if (baseline < 0 || key == Guid.Empty) throw Invalid("合并需要有效的基线修订和幂等键。");
        _ = await Locked(() => RequireSharedMergeAsync(ticket, kind, token), token);
        string incoming = await BeginWork(token);
        string output = Path.Combine(_root, $".upload-{Guid.NewGuid():N}");
        try
        {
            string digest = await ConversionQueue.WriteInput(input, incoming, token);
            string signature = $"{MergePrefix(ticket, kind)}{baseline}:{digest}";
            var capture = await ReadHead();
            if (capture.Replay is { } prior) return prior;
            var ancestor = FindVersion(capture.Record, baseline);
            string name = Path.GetFileNameWithoutExtension(capture.Record.Name) + ".jwork";
            await using var original = await OpenAsync(Blob(capture.Record, ancestor.Sha256), ancestor.Name, true, token);
            await using var uploaded = await OpenAsync(incoming, name, true, token);
            var basis = EditingModel(original.GetSnapshot().Document, ancestor);
            var draft = uploaded.GetSnapshot().Document;
            if (uploaded.SourceFormat != DocumentFormat.Works || draft.Kind != kind || basis.Kind != kind ||
                draft.Id != basis.Id || draft.Id != capture.Record.Current.ModelId)
                throw Invalid("合并需要同一文档的编辑副本。");

            for (int attempt = 0; attempt < MergeAttempts; attempt++)
            {
                token.ThrowIfCancellationRequested();
                var before = capture.Record.Current;
                await using var live = await OpenAsync(Blob(capture.Record, before.Sha256), before.Name, true, token);
                var head = EditingModel(live.GetSnapshot().Document, before);
                OfficeDocument merged;
                try
                {
                    merged = (basis, draft, head) switch
                    {
                        (TextDocument old, TextDocument local, TextDocument shared) =>
                            WordBodyReconciliation.Merge(old, local, shared, token),
                        (WorkbookDocument old, WorkbookDocument local, WorkbookDocument shared) =>
                            WorkbookCellReconciliation.Merge(old, local, shared, token),
                        (PresentationDocument old, PresentationDocument local, PresentationDocument shared) =>
                            PresentationReconciliation.Merge(old, local, shared, token),
                        _ => throw Invalid("合并基线和提交副本的文档类型不一致。")
                    };
                }
                catch (EditConflictException error)
                {
                    capture = await ReadHead((before.Revision, error));
                    if (capture.Replay is { } accepted) return accepted;
                    continue;
                }

                await using var working = WorksSdk.FromDocument(merged);
                WriteReceipt written;
                await using (var package = new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.None, 65_536,
                    FileOptions.Asynchronous))
                {
                    written = await working.SaveCopyAsync(package, DocumentFormat.Works, allowLoss: false, token);
                    package.Flush(flushToDisk: true);
                }
                var targets = MergeTargets(head, merged);
                var receipt = await Locked(async () =>
                {
                    var record = await RequireSharedMergeAsync(ticket, kind, token);
                    if (Replay(record, ticket.Principal, key, signature) is { } replay) return replay;
                    if (record.Current.Revision != before.Revision) return null;
                    var version = new RemoteDocumentVersion(before.Revision + 1, name, head.Id, DateTimeOffset.UtcNow,
                        ticket.Subject, written.Sha256, written.ByteLength, DocumentFormat.Works, Targets: targets)
                    { RebasedFromRevision = baseline };
                    await Append(record, version, key, signature, output, token, ticket);
                    return version;
                }, token);
                if (receipt is not null) return receipt;
                capture = await ReadHead();
                if (capture.Replay is { } repeated) return repeated;
            }
            throw Error(409, kind switch
            {
                DocumentKind.Text => "WORD_HEAD_MOVED",
                DocumentKind.Workbook => "WORKBOOK_HEAD_MOVED",
                _ => "PRESENTATION_HEAD_MOVED"
            },
                "文档仍有新的提交。", "稍后使用同一草稿重试合并。", true);

            Task<(ArchiveDocument Record, RemoteDocumentVersion? Replay)> ReadHead(
                (long Revision, EditConflictException Error)? rejectedMerge = null) => Locked(async () =>
            {
                var record = await RequireSharedMergeAsync(ticket, kind, token);
                if (Replay(record, ticket.Principal, key, signature) is { } repeated) return (record, repeated);
                if (baseline >= record.Current.Revision)
                    throw Error(409, "REVISION_CONFLICT", "合并需要当前版本以前的共同基线。", "核对草稿的基线修订。");
                if (rejectedMerge is { } rejected && record.Current.Revision == rejected.Revision)
                {
                    await RecordSharedConflictAsync(record, ticket, key, baseline, token);
                    throw Error(409, "REVISION_CONFLICT", rejected.Error.Message, "保留本机副本，并核对最新修订。");
                }
                await RequirePresentationWriteAsync(record, ticket.Subject, key, ticket, token);
                return (record, (RemoteDocumentVersion?)null);
            }, token);
        }
        finally
        {
            ConversionQueue.Clean(output);
            EndWork(incoming);
        }
    }

    // Track the decision to deliver separately from the bounded inbox, including opted-out attempts.
    // Keeping the original IDs prevents evicted or revoked notices from reappearing on retry.
    private async Task RecordSharedConflictAsync(ArchiveDocument record, LinkTicket ticket, Guid key, long baseline, CancellationToken token)
    {
        if (ticket.Subject == ticket.Identity.Link || !HasDocumentAccountAccess(record, ticket.Subject) ||
            record.SharedConflictNoticeIds.Length >= MaximumSharedConflictNoticeIds) return;
        var scope = $"merge-conflict/{record.Tenant:N}/{record.Id:N}/{ticket.Identity.Link:N}/{ticket.Subject:N}/{key:N}";
        var noticeId = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(scope)).AsSpan(0, 16));
        if (record.SharedConflictNoticeIds.Contains(noticeId)) return;

        var conflict = new RemoteSyncConflict(RemoteSyncConflictKind.SharedMerge, baseline, record.Current.Revision);
        var recorded = record with { SharedConflictNoticeIds = record.SharedConflictNoticeIds.Add(noticeId) };
        var notified = await AddSyncConflictNoticeAsync(recorded, noticeId, ticket.Subject, record.Current.Revision, conflict, token);
        await Commit(notified, null, token);
    }

    internal static bool ValidSharedConflictNoticeIds(ArchiveDocument record) =>
        !record.SharedConflictNoticeIds.IsDefault && record.SharedConflictNoticeIds.Length <= MaximumSharedConflictNoticeIds &&
        !record.SharedConflictNoticeIds.Contains(Guid.Empty) &&
        record.SharedConflictNoticeIds.Distinct().Count() == record.SharedConflictNoticeIds.Length;

    internal async Task<(Stream Content, long Revision)> OpenSharedMergeAsync(LinkTicket ticket, DocumentKind kind,
        Guid key, bool before, CancellationToken token)
    {
        var source = await Locked(async () =>
        {
            var record = await RequireSharedMergeAsync(ticket, kind, token);
            return (Record: record, Version: FindMergeVersion(record, ticket, kind, key, before));
        }, token);
        if (source.Version.Format == DocumentFormat.Works && !(before && kind == DocumentKind.Workbook))
        {
            return await Locked(async () =>
            {
                var current = await RequireSharedMergeAsync(ticket, kind, token);
                var version = FindMergeVersion(current, ticket, kind, key, before);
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
            await using var normalized = WorksSdk.FromDocument(EditingModel(original.GetSnapshot().Document, source.Version));
            await using (var target = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65_536, FileOptions.Asynchronous))
                await normalized.SaveCopyAsync(target, DocumentFormat.Works, allowLoss: false, token);
            if (new FileInfo(temporary).Length > ConversionQueue.MaximumInputBytes)
                throw Limit("合并编辑副本超过文件大小预算。");
            return await Locked(async () =>
            {
                var current = await RequireSharedMergeAsync(ticket, kind, token);
                var version = FindMergeVersion(current, ticket, kind, key, before);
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

    private static RemoteDocumentVersion FindMergeVersion(ArchiveDocument record, LinkTicket ticket, DocumentKind kind, Guid key, bool before)
    {
        var prefix = MergePrefix(ticket, kind);
        var entry = record.Versions.FirstOrDefault(version => version.Key == key && version.Public.CreatedBy == ticket.Subject &&
            version.Public.RebasedFromRevision is not null && version.Signature.StartsWith(prefix, StringComparison.Ordinal));
        if (entry is null)
            throw Error(404, "MERGE_RECEIPT_NOT_FOUND", "此共享会话没有相应的合并回执。", "使用提交合并的原共享链接重试。");
        return before ? FindVersion(record, entry.Public.Revision - 1) : entry.Public;
    }

    private async Task<ArchiveDocument> RequireSharedMergeAsync(LinkTicket ticket, DocumentKind kind, CancellationToken token)
    {
        var record = await RequireSharedEditor(ticket, token);
        if (record.Kind != kind) throw Invalid("合并端点不适用于此文档类型。");
        return record;
    }

    private static string MergePrefix(LinkTicket ticket, DocumentKind kind) => kind switch
    {
        DocumentKind.Text => $"shared-word-merge:{ticket.Identity.Link:N}:",
        DocumentKind.Workbook => $"shared-workbook-merge:{ticket.Identity.Link:N}:",
        DocumentKind.Presentation => $"shared-presentation-merge:{ticket.Identity.Link:N}:",
        _ => throw Invalid("合并端点不适用于此文档类型。")
    };

    private static OfficeDocument EditingModel(OfficeDocument document, RemoteDocumentVersion version) =>
        document is WorkbookDocument book ? WorkbookCoordinateHistory.Initialize(book, version.Sha256) : document;

    private static ImmutableArray<Guid> MergeTargets(OfficeDocument previous, OfficeDocument current)
    {
        if (previous is TextDocument oldText && current is TextDocument text)
            return [.. oldText.Paragraphs.Zip(text.Paragraphs).Where(pair => !ReferenceEquals(pair.First, pair.Second))
                .Select(pair => pair.Second.Id)];
        if (previous is WorkbookDocument oldBook && current is WorkbookDocument book)
            return [.. oldBook.Sheets.Zip(book.Sheets).Where(pair => !ReferenceEquals(pair.First, pair.Second))
                .Select(pair => pair.Second.Id)];
        if (previous is PresentationDocument oldDeck && current is PresentationDocument deck)
        {
            var oldSlides = oldDeck.Slides.Select((slide, index) => (slide, index)).ToDictionary(entry => entry.slide.Id);
            var newSlides = deck.Slides.Select((slide, index) => (slide, index)).ToDictionary(entry => entry.slide.Id);
            return [.. deck.Slides.Where(slide => !oldSlides.TryGetValue(slide.Id, out var old) ||
                old.index != newSlides[slide.Id].index || !ReferenceEquals(old.slide, slide)).Select(slide => slide.Id),
                .. oldDeck.Slides.Where(slide => !newSlides.ContainsKey(slide.Id)).Select(slide => slide.Id)];
        }
        return [];
    }
}