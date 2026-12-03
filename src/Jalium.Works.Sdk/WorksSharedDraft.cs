using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

/// <summary>Owns a local recovery file and an exact, replayable shared-edit submission.</summary>
public sealed class WorksSharedDraft : IDisposable
{
    private const int SchemaVersion = 1;
    private const int MetadataBudget = 16 * 1024;
    private const string MetadataEntry = "draft.json";
    private const string WorkingEntry = "working.json";
    private const string SubmissionEntry = "submission.jwork";
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly bool _legacyOnline;
    private readonly FileStream _lease;
    private SharedDraftState _state;
    private byte[]? _submission;
    private DocumentSnapshot? _submittedSnapshot;
    private bool _disposed;

    private WorksSharedDraft(string path, FileStream lease, SharedDraftState state, bool legacyOnline)
    {
        Path = path;
        _lease = lease;
        _state = state;
        _legacyOnline = legacyOnline;
    }

    public string Path { get; }
    public Uri ServiceAddress => new(_state.ServiceAddress);
    public string Name => _state.Name;
    public Guid DocumentId => _state.DocumentId;
    public long BaseRevision => _state.BaseRevision;
    public long? StoredWorkingRevision { get; private set; }
    public bool HasPendingSubmission => _state.Pending is not null;
    public bool HasConflict => _state.Conflict;
    public bool CanReconnect => _state.Scope.HasValue;

    /// <summary>Claims a new workspace-owned draft path. Storage is created on the first checkpoint.</summary>
    public static WorksSharedDraft Create(string path, WorksSharedDocumentSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        var document = session.Document;
        if (document.Access != RemoteLinkAccess.Edit || document.Kind == DocumentKind.Pdf)
            throw new ArgumentException("离线草稿需要可编辑的共享文档。", nameof(session));
        var fullPath = System.IO.Path.GetFullPath(path);
        var lease = Lease(fullPath);
        try
        {
            if (File.Exists(fullPath)) throw new IOException("此位置已有共享草稿。");
            var state = new SharedDraftState(SchemaVersion, session.ServiceAddress.AbsoluteUri, session.DraftScope,
                document.DocumentId, document.Version.ModelId, document.Name, document.Kind, document.Version.Revision);
            Validate(state);
            return new(fullPath, lease, state, legacyOnline: session.DraftScope is null);
        }
        catch { lease.Dispose(); throw; }
    }

    /// <summary>Opens a local draft without making any service requests.</summary>
    public static async Task<(WorksSharedDraft Draft, DocumentSession Session)> OpenAsync(string path, CancellationToken token = default)
    {
        var fullPath = System.IO.Path.GetFullPath(path);
        var lease = Lease(fullPath);
        try
        {
            await using var input = File.OpenRead(fullPath);
            if (input.Length > 2L * DocumentStore.MaximumFileBytes + MetadataBudget + 65_536)
                throw new InvalidDataException("共享草稿超出读取预算。");
            using var package = new ZipArchive(input, ZipArchiveMode.Read);
            var metadata = await ReadEntryAsync(package, MetadataEntry, MetadataBudget, token).ConfigureAwait(false);
            var state = JsonSerializer.Deserialize(metadata, SharedDraftJson.Default.SharedDraftState) ??
                throw new InvalidDataException("共享草稿缺少存储信息。");
            Validate(state);
            if (package.Entries.Count != (state.Pending is null ? 2 : 3))
                throw new InvalidDataException("共享草稿结构不完整。");
            var working = await ReadEntryAsync(package, WorkingEntry, DocumentStore.MaximumFileBytes, token).ConfigureAwait(false);
            var session = DocumentStore.Recover(working, token);
            if (session.Snapshot.Document.Id != state.ModelId || session.Snapshot.Document.Kind != state.Kind)
                throw new InvalidDataException("共享草稿与文档信息不一致。");
            var draft = new WorksSharedDraft(fullPath, lease, state, legacyOnline: false)
            {
                StoredWorkingRevision = session.Snapshot.Revision
            };
            if (state.Pending is { } pending)
            {
                var frozen = await ReadEntryAsync(package, SubmissionEntry, DocumentStore.MaximumFileBytes, token).ConfigureAwait(false);
                if (pending.WorkingRevision > session.Snapshot.Revision || DocumentStore.Digest(frozen) != pending.Digest)
                    throw new InvalidDataException("待同步修订的内容校验失败。");
                draft._submission = frozen;
            }
            return (draft, session);
        }
        catch { lease.Dispose(); throw; }
    }

    /// <summary>Tests whether a freshly authorized connection belongs to the original share and reviewer.</summary>
    public bool Matches(WorksSharedDocumentSession session) =>
        CanReconnect && MatchesDocument(session) && _state.Scope == session.DraftScope;

    public async Task CheckpointAsync(DocumentSession working, CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            CheckWorking(working);
            if (working.IsDirty || HasPendingSubmission)
                await StoreAsync(_state, working, _submission, token).ConfigureAwait(false);
            else
                RemoveCheckpoint();
        }
        finally { _gate.Release(); }
    }

    /// <summary>Stages a submission before contacting the service. Repeated calls replay the captured bytes and operation ID.</summary>
    public async Task<RemoteDocumentVersion?> SubmitAsync(WorksSharedDocumentSession connection, DocumentSession working,
        CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            CheckWorking(working);
            if (!MatchesDocument(connection) || !Matches(connection) && !(_legacyOnline && connection.DraftScope is null))
                throw new InvalidOperationException("请使用此草稿原来的共享链接和账户。");
            if (HasConflict)
                throw new InvalidOperationException("文件空间已有新修订，可以另存本地副本。");
            if (_state.Pending is null)
            {
                if (!working.IsDirty) return null;
                await StageAsync(working, token).ConfigureAwait(false);
            }
            else if (!File.Exists(Path))
                await StoreAsync(_state, working, _submission, token).ConfigureAwait(false);
            var pending = _state.Pending!;
            RemoteDocumentVersion receipt;
            try
            {
                var authorized = await connection.GetAsync(token).ConfigureAwait(false);
                if (authorized.DocumentId != DocumentId || authorized.Access != RemoteLinkAccess.Edit ||
                    authorized.Version.ModelId != _state.ModelId)
                    throw new InvalidOperationException("当前共享会话无法提交此草稿。");
                if (pending.UsesMerge)
                    receipt = await SendSnapshotAsync(connection, pending, token).ConfigureAwait(false);
                else
                {
                    try
                    {
                        if (pending.PresentationWriteLease && authorized.SupportsPresentationReconciliation &&
                            authorized.Version.Revision == _state.BaseRevision)
                            await connection.AcquirePresentationWriteLeaseAsync(_state.BaseRevision, pending.Key, token).ConfigureAwait(false);
                        receipt = await SendSnapshotAsync(connection, pending, token).ConfigureAwait(false);
                    }
                    catch (WorksSdkException error) when (error.Diagnostic.Code == "REVISION_CONFLICT" &&
                        SupportsMerge(authorized))
                    {
                        // Persist the chosen endpoint before publishing. A lost response
                        // must replay the same operation after recovery.
                        pending = pending with
                        {
                            WordMerge = _state.Kind == DocumentKind.Text,
                            WorkbookMerge = _state.Kind == DocumentKind.Workbook,
                            PresentationMerge = _state.Kind == DocumentKind.Presentation
                        };
                        await StoreAsync(_state with { Pending = pending }, working, _submission, token).ConfigureAwait(false);
                        receipt = await SendSnapshotAsync(connection, pending, token).ConfigureAwait(false);
                    }
                }
            }
            catch (WorksSdkException error) when (error.Diagnostic.Code == "REVISION_CONFLICT")
            {
                await StoreAsync(_state with { Conflict = true }, working, _submission, token).ConfigureAwait(false);
                throw;
            }

            if (pending.UsesMerge)
            {
                await AdoptMergeAsync(connection, working, pending, receipt, token).ConfigureAwait(false);
                return receipt;
            }
            if (receipt.RebasedFromRevision is not null || receipt.Revision != _state.BaseRevision + 1 || receipt.ModelId != _state.ModelId ||
                !string.Equals(receipt.Sha256, pending.Digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("服务回执与待提交的修订不一致。");

            var current = working.Snapshot;
            var acknowledged = _submittedSnapshot ?? (current.Revision == pending.WorkingRevision ? current : null);
            var next = _state with { BaseRevision = receipt.Revision, Pending = null };
            if (acknowledged is not null && ReferenceEquals(current.Document, acknowledged.Document))
            {
                RemoveCheckpoint();
                _state = next;
            }
            else
                await StoreAsync(next, working, null, token).ConfigureAwait(false);

            _submission = null;
            _submittedSnapshot = null;
            if (acknowledged is not null) working.AcknowledgeStoredSnapshot(acknowledged);
            return receipt;
        }
        finally { _gate.Release(); }
    }

    private bool SupportsMerge(RemoteSharedDocument document) => _state.Kind switch
    {
        DocumentKind.Text => document.SupportsWordReconciliation,
        DocumentKind.Workbook => document.SupportsWorkbookReconciliation,
        DocumentKind.Presentation => document.SupportsPresentationReconciliation,
        _ => false
    };

    private async Task<RemoteDocumentVersion> SendSnapshotAsync(WorksSharedDocumentSession connection, SharedDraftSubmission pending,
        CancellationToken token)
    {
        using var input = new MemoryStream(_submission!, writable: false);
        var send = pending switch
        {
            { WordMerge: true } => connection.MergeWordEditingSnapshotAsync(input, _state.BaseRevision, pending.Key, token),
            { WorkbookMerge: true } => connection.MergeWorkbookEditingSnapshotAsync(input, _state.BaseRevision, pending.Key, token),
            { PresentationMerge: true } => connection.MergePresentationEditingSnapshotAsync(input, _state.BaseRevision, pending.Key, token),
            _ => connection.SubmitEditingSnapshotAsync(input, _state.BaseRevision, pending.Key, token)
        };
        return await send.ConfigureAwait(false);
    }

    private async Task AdoptMergeAsync(WorksSharedDocumentSession connection, DocumentSession working,
        SharedDraftSubmission pending, RemoteDocumentVersion receipt, CancellationToken token)
    {
        if (receipt.RebasedFromRevision != _state.BaseRevision || receipt.Revision <= _state.BaseRevision + 1 ||
            receipt.ModelId != _state.ModelId || receipt.Format != DocumentFormat.Works)
            throw new InvalidDataException("服务回执与待合并的修订不一致。");
        var accepted = await ReadMergeSnapshotAsync(connection, pending.Key, before: false, receipt, token).ConfigureAwait(false);
        var previous = await ReadMergeSnapshotAsync(connection, pending.Key, before: true, receipt, token).ConfigureAwait(false);
        bool undoLocalChanges = (previous, accepted) switch
        {
            (TextDocument old, TextDocument next) => !WordBodyReconciliation.EqualModel(old, next),
            (WorkbookDocument old, WorkbookDocument next) => !WorkbookCellReconciliation.EqualModel(old, next),
            (PresentationDocument old, PresentationDocument next) => !PresentationReconciliation.EqualModel(old, next),
            _ => throw new InvalidDataException("合并副本的文档类型不一致。")
        };
        var uploaded = _submittedSnapshot?.Document;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var observed = working.Snapshot;
            var rebased = accepted;
            if (observed.Revision != pending.WorkingRevision)
            {
                if (uploaded is null)
                {
                    using var frozen = new MemoryStream(_submission!, writable: false);
                    uploaded = await ReadSnapshotAsync(frozen, token).ConfigureAwait(false);
                }
                try
                {
                    rebased = await Task.Run(() => (uploaded, observed.Document, accepted) switch
                    {
                        (TextDocument old, TextDocument source, TextDocument next) =>
                            (OfficeDocument)WordBodyReconciliation.Merge(old, source, next, token),
                        (WorkbookDocument old, WorkbookDocument source, WorkbookDocument next) =>
                            WorkbookCellReconciliation.Merge(old, source, next, token),
                        (PresentationDocument old, PresentationDocument source, PresentationDocument next) =>
                            PresentationReconciliation.Merge(old, source, next, token),
                        _ => throw new InvalidDataException("待提交的草稿与合并副本类型不一致。")
                    }, token).ConfigureAwait(false);
                }
                catch (EditConflictException)
                {
                    if (!ReferenceEquals(working.Snapshot, observed)) continue;
                    await StoreAsync(_state with { Conflict = true }, working, _submission, token).ConfigureAwait(false);
                    throw new EditConflictException("先前修改已合并提交，之后的本机修改与合并结果重叠。可另存本机副本。");
                }
            }
            if (!working.TryAdoptSharedMerge(observed, previous, accepted, rebased, undoLocalChanges)) continue;

            _state = _state with { BaseRevision = receipt.Revision, Pending = null };
            _submittedSnapshot = null;
            _submission = null;
            if (working.IsDirty)
                await StoreAsync(_state, working, null, token).ConfigureAwait(false);
            else
                RemoveCheckpoint();
            return;
        }
        throw new InvalidOperationException("应用合并时草稿仍在修改，请稍后重试。");
    }

    private async Task<OfficeDocument> ReadMergeSnapshotAsync(WorksSharedDocumentSession connection, Guid key, bool before,
        RemoteDocumentVersion receipt, CancellationToken token)
    {
        using var content = new MemoryStream();
        var download = _state.Kind switch
        {
            DocumentKind.Workbook => connection.DownloadWorkbookMergeSnapshotAsync(key, content, before, token),
            DocumentKind.Presentation => connection.DownloadPresentationMergeSnapshotAsync(key, content, before, token),
            _ => connection.DownloadWordMergeSnapshotAsync(key, content, before, token)
        };
        await download.ConfigureAwait(false);
        if (content.Length > DocumentStore.MaximumFileBytes || !before && (receipt.Bytes != content.Length ||
            !string.Equals(DocumentStore.Digest(content.GetBuffer().AsSpan(0, (int)content.Length)), receipt.Sha256,
                StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("下载的合并修订与服务回执不一致。");
        return await ReadSnapshotAsync(content, token).ConfigureAwait(false);
    }

    private async Task<OfficeDocument> ReadSnapshotAsync(MemoryStream input, CancellationToken token)
    {
        input.Position = 0;
        var source = await DocumentStore.OpenAsync(input, "merge.jwork", cancellationToken: token).ConfigureAwait(false);
        var model = source.Snapshot.Document;
        if (model.Id != _state.ModelId || model.Kind != _state.Kind)
            throw new InvalidDataException("合并副本不属于此文档。");
        return model;
    }

    private async Task StageAsync(DocumentSession working, CancellationToken token)
    {
        var snapshot = working.Snapshot;
        using var buffer = new MemoryStream();
        var receipt = await DocumentStore.WriteCopyAsync(working, buffer, DocumentFormat.Works, allowLoss: false, token).ConfigureAwait(false);
        if (receipt.Revision != snapshot.Revision)
            throw new InvalidOperationException("文档在生成提交副本时已变化，请重试。");
        if (buffer.Length > DocumentStore.MaximumFileBytes)
            throw new InvalidDataException("待提交的修订超过服务的 96 MiB 上限。");
        var frozen = buffer.ToArray();
        var pending = new SharedDraftSubmission(Guid.NewGuid(), snapshot.Revision, receipt.Sha256,
            PresentationWriteLease: working.RequiresPresentationWriteLease(snapshot));
        await StoreAsync(_state with { Pending = pending }, working, frozen, token).ConfigureAwait(false);
        _submittedSnapshot = snapshot;
        _submission = frozen;
    }

    private async Task StoreAsync(SharedDraftState state, DocumentSession working, byte[]? submission, CancellationToken token)
    {
        var record = DocumentStore.CaptureRecovery(working, System.IO.Path.GetFileNameWithoutExtension(Name));
        var content = await Task.Run(() => DocumentStore.EncodeRecovery(record, token), token).ConfigureAwait(false);
        var header = JsonSerializer.SerializeToUtf8Bytes(state, SharedDraftJson.Default.SharedDraftState);
        if (header.Length > MetadataBudget)
            throw new InvalidDataException("共享草稿的服务或文件信息超出读取预算。");
        await AtomicFile.WriteAsync(Path, overwrite: true, async (stream, ct) =>
        {
            using var package = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
            await WriteEntryAsync(package, MetadataEntry, header, CompressionLevel.Fastest, ct).ConfigureAwait(false);
            await WriteEntryAsync(package, WorkingEntry, content, CompressionLevel.Fastest, ct).ConfigureAwait(false);
            if (submission is not null)
                await WriteEntryAsync(package, SubmissionEntry, submission, CompressionLevel.NoCompression, ct).ConfigureAwait(false);
            return true;
        }, token).ConfigureAwait(false);
        _state = state;
        StoredWorkingRevision = record.Revision;
    }

    private void RemoveCheckpoint()
    {
        if (StoredWorkingRevision is null) return;
        File.Delete(Path);
        StoredWorkingRevision = null;
    }

    private bool MatchesDocument(WorksSharedDocumentSession session) =>
        session.ServiceAddress == ServiceAddress && session.Document is { Access: RemoteLinkAccess.Edit } file &&
        file.DocumentId == DocumentId && file.Kind == _state.Kind && file.Version.ModelId == _state.ModelId;

    private void CheckWorking(DocumentSession working)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(working);
        if (working.IsReadOnly || working.IsPasswordProtected || working.Path is not null ||
            working.Snapshot.Document.Id != _state.ModelId || working.Snapshot.Document.Kind != _state.Kind)
            throw new ArgumentException("共享草稿需要匹配的可编辑会话。", nameof(working));
        if (working.Snapshot.Revision < StoredWorkingRevision)
            throw new InvalidOperationException("此草稿包含更新的本地修订。");
    }

    private static FileStream Lease(string path)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
            bufferSize: 1, FileOptions.DeleteOnClose);
    }

    private static void Validate(SharedDraftState state)
    {
        if (state.Schema != SchemaVersion || !Uri.TryCreate(state.ServiceAddress, UriKind.Absolute, out var uri) ||
            !WorksServiceCredentials.IsServiceAddress(uri) || state.Scope == Guid.Empty ||
            state.DocumentId == Guid.Empty || state.ModelId == Guid.Empty || state.BaseRevision is < 0 or long.MaxValue ||
            state.Kind is not (DocumentKind.Text or DocumentKind.Workbook or DocumentKind.Presentation) ||
            string.IsNullOrWhiteSpace(state.Name) || state.Name.Length > 255 || state.Name.IndexOfAny(['/', '\\']) >= 0 ||
            state.Pending is { } pending && (pending.Key == Guid.Empty || pending.WorkingRevision < 0 ||
                pending.WordMerge && state.Kind != DocumentKind.Text || pending.WorkbookMerge && state.Kind != DocumentKind.Workbook ||
                (pending.PresentationMerge || pending.PresentationWriteLease) && state.Kind != DocumentKind.Presentation ||
                pending.Digest is not { Length: 64 } || !pending.Digest.All(char.IsAsciiHexDigit)))
            throw new InvalidDataException("共享草稿信息不受支持或已损坏。");
    }

    private static async Task<byte[]> ReadEntryAsync(ZipArchive package, string name, int limit, CancellationToken token)
    {
        if (package.GetEntry(name) is not { } entry || entry.Length is <= 0 || entry.Length > limit)
            throw new InvalidDataException("共享草稿的内容超出预算或丢失。");
        await using var input = entry.Open();
        var content = GC.AllocateUninitializedArray<byte>((int)entry.Length);
        await input.ReadExactlyAsync(content, token).ConfigureAwait(false);
        if (input.ReadByte() != -1) throw new InvalidDataException("共享草稿条目长度不一致。");
        return content;
    }

    private static async Task WriteEntryAsync(ZipArchive package, string name, byte[] bytes, CompressionLevel compression, CancellationToken token)
    {
        await using var entry = package.CreateEntry(name, compression).Open();
        await entry.WriteAsync(bytes, token).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _gate.Wait();
        try
        {
            if (_disposed) return;
            _disposed = true;
            _submission = null;
            _submittedSnapshot = null;
            _lease.Dispose();
        }
        finally { _gate.Release(); }
    }
}

internal sealed record SharedDraftState(int Schema, string ServiceAddress, Guid? Scope, Guid DocumentId, Guid ModelId,
    string Name, DocumentKind Kind, long BaseRevision, SharedDraftSubmission? Pending = null, bool Conflict = false);
internal sealed record SharedDraftSubmission(Guid Key, long WorkingRevision, string Digest,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool WordMerge = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool WorkbookMerge = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool PresentationMerge = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool PresentationWriteLease = false)
{
    [JsonIgnore]
    internal bool UsesMerge => WordMerge || WorkbookMerge || PresentationMerge;
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(SharedDraftState))]
internal sealed partial class SharedDraftJson : JsonSerializerContext;
