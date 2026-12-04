using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

public sealed record WorksOfflineEditStatus(Guid CheckoutId, Guid TargetDocumentId, long BaseRevision,
    bool HasPendingChanges, bool IsConflictCopy, bool WriteAccessUnavailable)
{
    public bool IsSynchronized { get; init; }
}

/// <summary>Owns an editable snapshot opened from a pinned file on this device.</summary>
public sealed class WorksOfflineEditSession
{
    internal WorksOfflineEditSession(WorksOfflineFileCache owner, Guid pinId, Guid checkoutId, Guid? savedKey, DocumentSession document)
    {
        Owner = owner;
        PinId = pinId;
        CheckoutId = checkoutId;
        SavedKey = savedKey;
        Document = document;
    }

    internal WorksOfflineFileCache Owner { get; }
    internal Guid? SavedKey { get; set; }
    public Guid PinId { get; }
    public Guid CheckoutId { get; }
    public DocumentSession Document { get; }
}

public sealed partial class WorksOfflineFileCache
{
    public async Task<WorksOfflineEditSession> OpenEditingAsync(Guid id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var access = Lock();
        var state = await LoadAsync(cancellationToken).ConfigureAwait(false);
        var file = state.Files.FirstOrDefault(item => item.Id == id) ?? throw UnavailableEdit();
        var checkout = FindCheckout(state, id);
        if (file.Version is not { } cached || (checkout is null && !CanStartEdit(file)))
            throw UnavailableEdit();

        bool renew = checkout is not null && checkout.TargetId == file.DocumentId && !checkout.HasPendingChanges &&
            !checkout.Unavailable && CanStartEdit(file) && cached.Revision > checkout.Baseline.Revision;
        var selected = renew || checkout is null ? new OfflineCheckout(file.Id, Guid.NewGuid(), file.DocumentId, cached) : checkout;
        var (path, name, version) = selected.Saved is { } working
            ? (EditPath(file.Id, working.Key), working.Source.Name, ArtifactVersion(selected.Baseline, working))
            : (Blob(file.Id, selected.Baseline), selected.Baseline.Name, selected.Baseline);
        if (!await VerifyAsync(path, version, cancellationToken).ConfigureAwait(false))
            throw WorksSdk.Error("OFFLINE_EDIT_INTEGRITY", "offline-files", "离线编辑副本缺失或内容已变化。", "保留此条目并检查本机存储。");

        await using var content = WorksArtifactDownload.ReadFile(path);
        var document = await DocumentStore.OpenAsync(content, name, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (document.IsReadOnly || document.Snapshot.Document.Id != selected.Baseline.ModelId)
            throw UnavailableEdit();

        if (document.Snapshot.Document is WorkbookDocument { Coordinates: null } book)
            document = DocumentSession.FromDocument(WorkbookCoordinateHistory.Initialize(book, selected.Baseline.Sha256));

        if (selected != checkout)
        {
            var changed = WithCheckout(state, selected);
            await SaveAsync(changed, cancellationToken).ConfigureAwait(false);
            ClearEditArtifacts(selected);
        }

        return new(this, file.Id, selected.Id, selected.Saved?.Key, document);
    }

    /// <summary>Commits an editor snapshot to local storage for a later synchronized upload.</summary>
    public async Task<WorksOfflineEditStatus> SaveEditingAsync(WorksOfflineEditSession editing, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(editing);
        if (!ReferenceEquals(editing.Owner, this))
            throw new ArgumentException("编辑会话属于另一个离线缓存。", nameof(editing));

        cancellationToken.ThrowIfCancellationRequested();
        using var access = Lock();
        var state = await LoadAsync(cancellationToken).ConfigureAwait(false);
        var checkout = FindCheckout(state, editing.PinId);
        if (checkout is null || checkout.Id != editing.CheckoutId || checkout.Saved?.Key != editing.SavedKey)
            throw WorksSdk.Error("OFFLINE_EDIT_MOVED", "offline-files", "另一个编辑会话已更新此副本。", "另存当前修改或重新打开离线编辑副本。");

        var document = editing.Document;
        var snapshot = document.Snapshot;
        if (snapshot.Document.Id != checkout.Baseline.ModelId || document.IsReadOnly || document.IsPasswordProtected)
            throw UnavailableEdit();
        var key = Guid.NewGuid();
        string path = EditPath(editing.PinId, key);
        Directory.CreateDirectory(EntryDirectory(editing.PinId));
        var receipt = await AtomicFile.WriteCheckedAsync(path, overwrite: false, async (stream, token) =>
        {
            var written = await DocumentStore.WriteCopyAsync(document, stream, DocumentFormat.Works,
                allowLoss: false, cancellationToken: token).ConfigureAwait(false);
            if (written.Revision != snapshot.Revision)
                throw WorksSdk.Error("OFFLINE_EDIT_MOVED", "offline-files", "保存开始前编辑内容已变化。", "保存当前修订后继续。");
            if (written.ByteLength > DocumentStore.MaximumFileBytes || UsedBytes() > _maximumBytes - written.ByteLength)
                throw Quota();
            return written;
        }, (staged, written, token) => AtomicFile.VerifyContentAsync(staged, written.ByteLength, written.Sha256, token),
            cancellationToken).ConfigureAwait(false);

        bool recorded = false;
        try
        {
            var info = new FileInfo(path);
            var source = new RemoteDocumentUploadSource(info.Name, receipt.ByteLength, receipt.Sha256,
                new RemoteSourceFileProperties(info.LastWriteTimeUtc, info.IsReadOnly));
            var next = checkout with { Saved = new OfflineEditArtifact(key, source) };
            await SaveAsync(WithCheckout(state, next), cancellationToken).ConfigureAwait(false);
            recorded = true;
            editing.SavedKey = key;
            document.AcknowledgeStoredSnapshot(snapshot);
            ClearEditArtifacts(next);
            return next.Status();
        }
        finally { if (!recorded) File.Delete(path); }
    }

    public static bool CanStartEdit(WorksOfflineFile file) => file.Version is not null &&
        (file.Role is RemoteDocumentRole.Owner or RemoteDocumentRole.Editor) &&
        (file.Kind is DocumentKind.Text or DocumentKind.Workbook or DocumentKind.Presentation);

    private async Task<(OfflineIndex State, int Uploaded, int Conflicts)> PushEditingAsync(WorksDocumentClient client,
        WorksOfflineFile file, OfflineIndex state, IProgress<WorksUploadProgress>? progress, CancellationToken token)
    {
        var checkout = FindCheckout(state, file.Id);
        if (checkout is null || !checkout.HasPendingChanges) return (state, 0, 0);
        int uploaded = 0, conflicts = 0;
        try
        {
            while (checkout.HasPendingChanges)
            {
                var target = await client.GetAsync(checkout.TargetId, token).ConfigureAwait(false);
                if (target.Role is not (RemoteDocumentRole.Owner or RemoteDocumentRole.Editor))
                    return (await MarkUnavailableAsync(state, checkout, token).ConfigureAwait(false), uploaded, conflicts);

                var pending = checkout.InFlight;
                if (pending is null)
                {
                    pending = new(checkout.Saved!, new(checkout.TargetId, checkout.Baseline.Revision, checkout.Baseline.Sha256));
                    checkout = checkout with { InFlight = pending };
                    state = WithCheckout(state, checkout);
                    await SaveAsync(state, token).ConfigureAwait(false);
                }

                var upload = new RemoteBeginDocumentUpload(pending.Artifact.Key, pending.Artifact.Source,
                    new RemoteUploadAccount(file.Account.TenantId, file.Account.SubjectId)) { RevisionTarget = pending.Target };
                string path = EditPath(file.Id, pending.Artifact.Key);
                var result = await client.UploadRevisionFileAsync(path, upload, progress, token).ConfigureAwait(false);
                var receipt = result.Receipt;
                checkout = checkout with
                {
                    TargetId = receipt.DocumentId,
                    Baseline = receipt.Version,
                    SynchronizedKey = pending.Artifact.Key,
                    InFlight = null,
                    Unavailable = false,
                    IsConflictTarget = checkout.IsConflictTarget || receipt.IsConflictCopy
                };
                state = WithCheckout(state, checkout);
                await SaveAsync(state, token).ConfigureAwait(false);
                ClearEditArtifacts(checkout);
                if (receipt.IsConflictCopy) conflicts++;
                else uploaded++;
            }
        }
        catch (WorksSdkException error) when (error.Diagnostic.Code is "DOCUMENT_NOT_FOUND" or "PERMISSION_DENIED" or
            "OFFLINE_EDIT_UNAVAILABLE" or "OFFLINE_BASE_CHANGED")
        {
            state = await MarkUnavailableAsync(state, checkout, token).ConfigureAwait(false);
        }
        return (state, uploaded, conflicts);
    }

    private async Task<OfflineIndex> MarkUnavailableAsync(OfflineIndex state, OfflineCheckout checkout, CancellationToken token)
    {
        if (checkout.Unavailable) return state;
        var changed = WithCheckout(state, checkout with { Unavailable = true });
        await SaveAsync(changed, token).ConfigureAwait(false);
        return changed;
    }

    private static OfflineCheckout? FindCheckout(OfflineIndex state, Guid id) =>
        state.Edits.FirstOrDefault(edit => edit.PinId == id);

    private static OfflineIndex WithCheckout(OfflineIndex state, OfflineCheckout checkout)
    {
        var old = FindCheckout(state, checkout.PinId);
        return state with { Edits = old is null ? state.Edits.Add(checkout) : state.Edits.Replace(old, checkout) };
    }

    private static RemoteDocumentVersion ArtifactVersion(RemoteDocumentVersion baseline, OfflineEditArtifact artifact) =>
        baseline with { Name = artifact.Source.Name, Sha256 = artifact.Source.Sha256, Bytes = artifact.Source.Bytes, Format = DocumentFormat.Works };

    private static bool ValidateCheckout(OfflineCheckout? checkout, OfflineIndex state)
    {
        if (checkout is null || checkout.PinId == Guid.Empty || checkout.Id == Guid.Empty || checkout.TargetId == Guid.Empty ||
            !state.Files.Any(file => file.Id == checkout.PinId) || checkout.Baseline is not { ModelId: var model, Revision: >= 0 } || model == Guid.Empty)
            return false;
        WorksArtifactDownload.Validate(checkout.Baseline);
        if (!ValidEditArtifact(checkout.Saved) || checkout.SynchronizedKey == Guid.Empty) return false;
        return checkout.InFlight is not { } pending || checkout.HasPendingChanges && pending.Artifact is not null &&
            ValidEditArtifact(pending.Artifact) &&
            pending.Target == new RemoteRevisionUploadTarget(checkout.TargetId, checkout.Baseline.Revision, checkout.Baseline.Sha256);
    }

    private static bool ValidEditArtifact(OfflineEditArtifact? artifact) => artifact is null ||
        artifact.Key != Guid.Empty && artifact.Source is { Bytes: > 0 and <= DocumentStore.MaximumFileBytes, Sha256.Length: 64 } source &&
        source.Sha256.All(Uri.IsHexDigit) && source.Name == artifact.Key.ToString("N") + ".jwork" && source.SourceFile is not null;

    private string EditPath(Guid pin, Guid key) => Path.Combine(EntryDirectory(pin), key.ToString("N") + ".jwork");

    private void ClearEditArtifacts(OfflineCheckout checkout) =>
        ClearEditArtifacts(checkout.PinId, checkout.Saved?.Key, checkout.InFlight?.Artifact.Key);

    private void ClearEditArtifacts(Guid pin, Guid? keep, Guid? pending)
    {
        foreach (string path in Directory.EnumerateFiles(EntryDirectory(pin), "*.jwork"))
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var key) && key != keep && key != pending)
                File.Delete(path);
    }

    private static WorksSdkException UnavailableEdit() =>
        WorksSdk.Error("OFFLINE_EDIT_UNAVAILABLE", "offline-files", "此文件当前无法打开离线编辑副本。", "检查已保存的修订和编辑权限。");
}

internal sealed record OfflineEditArtifact(Guid Key, RemoteDocumentUploadSource Source);
internal sealed record OfflineSubmission(OfflineEditArtifact Artifact, RemoteRevisionUploadTarget Target);
internal sealed record OfflineCheckout(Guid PinId, Guid Id, Guid TargetId, RemoteDocumentVersion Baseline,
    OfflineEditArtifact? Saved = null, Guid? SynchronizedKey = null, OfflineSubmission? InFlight = null, bool Unavailable = false)
{
    internal bool HasPendingChanges => Saved is { } artifact && artifact.Key != SynchronizedKey;
    internal WorksOfflineEditStatus Status() => new(Id, TargetId, Baseline.Revision, HasPendingChanges, IsConflictTarget, Unavailable)
    { IsSynchronized = SynchronizedKey.HasValue && !HasPendingChanges };

    public bool IsConflictTarget { get; init; }
}
