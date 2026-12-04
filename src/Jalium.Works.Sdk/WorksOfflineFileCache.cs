using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

public sealed record WorksOfflineAccount(Uri ServiceAddress, Guid TenantId, Guid SubjectId);

public sealed record WorksOfflineFile(Guid Id, WorksOfflineAccount Account, Guid DocumentId, string Name, DocumentKind Kind,
    RemoteDocumentVersion? Version, RemoteDocumentVersion? PendingVersion)
{
    public RemoteDocumentRole? Role { get; init; }

    [JsonIgnore]
    public WorksOfflineEditStatus? Editing { get; init; }
}

public sealed record WorksOfflineCatalog(ImmutableArray<WorksOfflineFile> Files, long UsedBytes, long MaximumBytes);

public readonly record struct WorksOfflineSyncResult(int Updated, int Current, int Unavailable)
{
    public int Uploaded { get; init; }
    public int ConflictCopies { get; init; }
    public int PendingEdits { get; init; }
}

/// <summary>Stores explicit, verified offline copies and resumable downloads in a host-owned directory.</summary>
public sealed partial class WorksOfflineFileCache
{
    private const int MaximumFiles = 256;
    private const string IndexName = "files.json";
    private readonly string _directory;
    private readonly long _maximumBytes;

    public WorksOfflineFileCache(string directory, long maximumBytes = WorksArtifactDownload.MaximumBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        _directory = Path.GetFullPath(directory);
        _maximumBytes = maximumBytes;
    }

    public async Task<WorksOfflineCatalog> InspectAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var access = Lock();
        var state = await LoadAsync(cancellationToken).ConfigureAwait(false);
        return new([.. state.Files.Select(file => file with { Editing = FindCheckout(state, file.Id)?.Status() })], UsedBytes(), _maximumBytes);
    }

    /// <summary>Pins the current revision of a file readable by the authenticated account.</summary>
    public async Task<WorksOfflineFile> PinAsync(WorksFileSpaceClient remote, Guid documentId,
        IProgress<WorksDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(remote);
        if (documentId == Guid.Empty) throw new ArgumentException("请选择要离线保存的文档。", nameof(documentId));
        var snapshot = await remote.GetAsync(cancellationToken).ConfigureAwait(false);
        var account = Account(remote, snapshot);
        var file = snapshot.Files.FirstOrDefault(item => item.DocumentId == documentId && item.TrashedAt is null)
            ?? throw WorksSdk.Error("OFFLINE_FILE_UNAVAILABLE", "offline-files", "此文件无法离线保存。", "刷新文件空间并检查访问权限。");
        using var access = Lock();
        var state = await LoadAsync(cancellationToken).ConfigureAwait(false);
        var id = CacheId(account, documentId);
        var entry = state.Files.FirstOrDefault(item => item.Id == id) ?? new(id, account, file.DocumentId, file.Name, file.Kind, null, null);
        if (state.Files.Length >= MaximumFiles && !state.Files.Any(item => item.Id == id))
            throw Quota();
        return (await UpdateAsync(remote, file, entry, state, progress, cancellationToken).ConfigureAwait(false)).File;
    }

    /// <summary>Checks pinned files for the current account and transfers only changed artifacts.</summary>
    public Task<WorksOfflineSyncResult> SynchronizeAsync(WorksFileSpaceClient remote,
        IProgress<WorksDownloadProgress>? progress = null, CancellationToken cancellationToken = default) =>
        SynchronizeEditingAsync(remote, progress, uploadProgress: null, cancellationToken);

    /// <summary>Publishes saved local edits and then updates pinned revisions for the authenticated account.</summary>
    public async Task<WorksOfflineSyncResult> SynchronizeEditingAsync(WorksFileSpaceClient remote,
        IProgress<WorksDownloadProgress>? downloadProgress = null, IProgress<WorksUploadProgress>? uploadProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(remote);
        var snapshot = await remote.GetAsync(cancellationToken).ConfigureAwait(false);
        var account = Account(remote, snapshot);
        var documents = new WorksDocumentClient(remote.OfflineTransport);
        var files = snapshot.Files.Where(file => file.TrashedAt is null).ToDictionary(file => file.DocumentId);
        using var access = Lock();
        var state = await LoadAsync(cancellationToken).ConfigureAwait(false);
        int updated = 0, current = 0, unavailable = 0, uploaded = 0, conflicts = 0;
        foreach (var entry in state.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Account != account) continue;
            var pushed = await PushEditingAsync(documents, entry, state, uploadProgress, cancellationToken).ConfigureAwait(false);
            state = pushed.State;
            uploaded += pushed.Uploaded;
            conflicts += pushed.Conflicts;
            if (!files.TryGetValue(entry.DocumentId, out var file))
            {
                state = await MarkPinUnavailableAsync(state, entry, cancellationToken).ConfigureAwait(false);
                unavailable++;
                continue;
            }

            (WorksOfflineFile File, OfflineIndex State) result;
            try { result = await UpdateAsync(remote, file, entry, state, downloadProgress, cancellationToken).ConfigureAwait(false); }
            catch (WorksSdkException error) when (error.Diagnostic.Code == "DOCUMENT_NOT_FOUND")
            {
                state = await MarkPinUnavailableAsync(state, entry, cancellationToken).ConfigureAwait(false);
                unavailable++;
                continue;
            }
            state = result.State;
            if (entry.Version?.Revision == result.File.Version?.Revision && entry.Version?.Sha256 == result.File.Version?.Sha256 &&
                entry.Name == result.File.Name) current++;
            else updated++;
        }
        int pending = state.Edits.Count(checkout => checkout.HasPendingChanges &&
            state.Files.Any(file => file.Id == checkout.PinId && file.Account == account));
        return new(updated, current, unavailable) { Uploaded = uploaded, ConflictCopies = conflicts, PendingEdits = pending };
    }

    private async Task<OfflineIndex> MarkPinUnavailableAsync(OfflineIndex state, WorksOfflineFile file, CancellationToken token)
    {
        var changed = file.Role is null ? state : WithEntry(state, file with { Role = null });
        if (FindCheckout(state, file.Id) is { Unavailable: false } checkout && checkout.TargetId == file.DocumentId)
            changed = WithCheckout(changed, checkout with { Unavailable = true });
        if (!ReferenceEquals(changed, state)) await SaveAsync(changed, token).ConfigureAwait(false);
        return changed;
    }

    /// <summary>Opens and verifies a saved revision without contacting the service. The caller owns the returned stream.</summary>
    public async Task<(WorksOfflineFile File, Stream Content)> OpenReadAsync(Guid id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var access = Lock();
        var state = await LoadAsync(cancellationToken).ConfigureAwait(false);
        var entry = state.Files.FirstOrDefault(item => item.Id == id);
        if (entry?.Version is not { } version || !File.Exists(Blob(id, version)))
            throw WorksSdk.Error("OFFLINE_COPY_MISSING", "offline-files", "此文件尚无完整的离线副本。", "连接文件空间后继续下载。");

        var content = WorksArtifactDownload.ReadFile(Blob(id, version));
        try
        {
            if (!await WorksArtifactDownload.MatchesAsync(content, version, cancellationToken).ConfigureAwait(false))
                throw WorksSdk.Error("OFFLINE_COPY_INTEGRITY", "offline-files", "离线副本的内容已变化。", "连接后更新此文件。");
            return (entry, content);
        }
        catch { await content.DisposeAsync().ConfigureAwait(false); throw; }
    }

    /// <summary>Removes one locally pinned copy and its checkpoint.</summary>
    public async Task RemoveAsync(Guid id, CancellationToken cancellationToken = default)
        => await RemoveAsync(id, discardEdits: false, cancellationToken).ConfigureAwait(false);

    /// <summary>Removes a pin and explicitly discards any saved local editing work for it.</summary>
    public async Task RemoveAsync(Guid id, bool discardEdits, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var access = Lock();
        var state = await LoadAsync(cancellationToken).ConfigureAwait(false);
        if (state.Files.FirstOrDefault(item => item.Id == id) is not { } entry) return;
        var checkout = FindCheckout(state, id);
        if (!discardEdits && checkout?.HasPendingChanges == true)
            throw WorksSdk.Error("OFFLINE_EDIT_PENDING", "offline-files", "此文件还保留着待同步的本地修改。", "另存本地副本或同步后移除。");
        var edits = checkout is null ? state.Edits : state.Edits.Remove(checkout);
        await SaveAsync(state with { Files = state.Files.Remove(entry), Edits = edits }, cancellationToken).ConfigureAwait(false);
        if (Directory.Exists(EntryDirectory(id)))
        {
            WorksArtifactDownload.Discard(Incoming(id));
            File.Delete(Incoming(id));
            ClearBlobs(id, keep: null);
            ClearEditArtifacts(id, keep: null, pending: null);
            if (!Directory.EnumerateFileSystemEntries(EntryDirectory(id)).Any())
                Directory.Delete(EntryDirectory(id));
        }
    }

    private async Task<(WorksOfflineFile File, OfflineIndex State)> UpdateAsync(WorksFileSpaceClient remote, RemoteSpaceFile source,
        WorksOfflineFile entry, OfflineIndex state, IProgress<WorksDownloadProgress>? progress, CancellationToken token)
    {
        var documents = new WorksDocumentClient(remote.OfflineTransport);
        var document = await documents.GetAsync(source.DocumentId, token).ConfigureAwait(false);
        var version = document.CurrentVersion;
        WorksArtifactDownload.Validate(version);
        string directory = EntryDirectory(entry.Id);
        Directory.CreateDirectory(directory);
        string ready = Blob(entry.Id, version);
        string incoming = Incoming(entry.Id);
        var prior = entry.PendingVersion;

        bool readyExists = await VerifyAsync(ready, version, token).ConfigureAwait(false);
        if (!readyExists)
        {
            if (!SameContent(prior, version))
            {
                WorksArtifactDownload.Discard(incoming);
                File.Delete(incoming);
            }

            bool incomingReady = await VerifyAsync(incoming, version, token).ConfigureAwait(false);
            long staged = incomingReady ? version.Bytes :
                WorksArtifactDownload.StagedBytes(incoming, entry.Account.ServiceAddress, entry.DocumentId, version);
            long remaining = version.Bytes - staged;
            if (UsedBytes() > _maximumBytes - remaining)
                throw Quota();
            if (OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(directory)!).AvailableFreeSpace < remaining)
                throw WorksSdk.Error("OFFLINE_DISK_FULL", "offline-files", "本机磁盘空间不足，无法保存完整的离线副本。", "释放磁盘空间后继续下载。");

            var pending = entry with { Name = source.Name, Kind = document.Kind, PendingVersion = version, Role = document.Role };
            state = WithEntry(state, pending);
            await SaveAsync(state, token).ConfigureAwait(false);
            if (!incomingReady)
                await documents.DownloadVersionToFileAsync(source.DocumentId, version, incoming, overwrite: true,
                    restoreReadOnly: false, progress, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(incoming, ready, overwrite: true);
        }

        var published = entry with { Name = source.Name, Kind = document.Kind, Version = version, PendingVersion = null, Role = document.Role };
        var updated = WithEntry(state, published);
        if (!updated.Files.SequenceEqual(state.Files))
            await SaveAsync(updated, token).ConfigureAwait(false);

        WorksArtifactDownload.Discard(incoming);
        File.Delete(incoming);
        var checkout = FindCheckout(updated, entry.Id);
        ClearBlobs(entry.Id, ready, checkout is { Saved: null } ? Blob(entry.Id, checkout.Baseline) : null);
        return (published, updated);
    }

    private static async Task<bool> VerifyAsync(string path, RemoteDocumentVersion version, CancellationToken token)
    {
        if (!File.Exists(path)) return false;
        WorksArtifactDownload.CheckRegularFile(path);
        await using var stream = WorksArtifactDownload.ReadFile(path);
        return await WorksArtifactDownload.MatchesAsync(stream, version, token).ConfigureAwait(false);
    }

    private static bool SameContent(RemoteDocumentVersion? old, RemoteDocumentVersion current) =>
        old is not null && old.Bytes == current.Bytes && old.Sha256.Equals(current.Sha256, StringComparison.OrdinalIgnoreCase);

    private static OfflineIndex WithEntry(OfflineIndex state, WorksOfflineFile entry)
    {
        var previous = state.Files.FirstOrDefault(file => file.Id == entry.Id);
        return state with { Files = previous is null ? state.Files.Add(entry) : state.Files.Replace(previous, entry) };
    }

    private static WorksOfflineAccount Account(WorksFileSpaceClient remote, RemoteFileSpaceSnapshot snapshot)
    {
        if (snapshot.SubjectId == Guid.Empty || snapshot.TenantId == Guid.Empty)
            throw WorksSdk.Error("OFFLINE_ACCOUNT_REQUIRED", "offline-files", "文件空间服务未提供离线账户标识。", "更新服务后重新连接。");
        Uri address = remote.OfflineTransport.ServiceAddress;
        if (!IsAccountAddress(address))
            throw WorksSdk.Error("OFFLINE_SERVICE_ADDRESS", "offline-files", "离线账户需要不含凭据及查询参数的服务地址。", "使用普通服务地址与独立凭据重新连接。");
        return new(address, snapshot.TenantId, snapshot.SubjectId);
    }

    private static bool IsAccountAddress(Uri? address) =>
        address is { IsAbsoluteUri: true, UserInfo.Length: 0, Query.Length: 0, Fragment.Length: 0 } &&
        WorksServiceCredentials.IsServiceAddress(address);

    private static Guid CacheId(WorksOfflineAccount account, Guid documentId) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"{account.ServiceAddress.AbsoluteUri}\n{account.TenantId:D}\n{account.SubjectId:D}\n{documentId:D}")).AsSpan(0, 16));

    private async Task<OfflineIndex> LoadAsync(CancellationToken token)
    {
        string path = Path.Combine(_directory, IndexName);
        if (!File.Exists(path)) return new(1, []);
        WorksArtifactDownload.CheckRegularFile(path);
        await using var input = WorksArtifactDownload.ReadFile(path);
        if (input.Length > 2 * 1024 * 1024)
            throw new InvalidDataException("离线文件目录超出了大小限制。");
        OfflineIndex? state;
        try { state = await JsonSerializer.DeserializeAsync(input, OfflineFileCacheJson.Default.OfflineIndex, token).ConfigureAwait(false); }
        catch (JsonException error) { throw new InvalidDataException("离线文件目录的数据无效。", error); }
        if (state is not { Schema: 1 or 2 } || state.Files.IsDefault || state.Files.Length > MaximumFiles ||
            state.Files.Any(file => file?.Account is not { } account || !IsAccountAddress(account.ServiceAddress) ||
                file.Id != CacheId(file.Account, file.DocumentId) || file.Name is null ||
                file.Version is null && file.PendingVersion is null) ||
            state.Files.Select(file => file.Id).Distinct().Count() != state.Files.Length)
            throw new InvalidDataException("离线文件目录的数据无效。");
        foreach (var file in state.Files)
        {
            if (file.Version is { } version) WorksArtifactDownload.Validate(version);
            if (file.PendingVersion is { } pending) WorksArtifactDownload.Validate(pending);
        }
        if (state.Edits.IsDefault || state.Edits.Length > MaximumFiles ||
            state.Edits.Any(edit => !ValidateCheckout(edit, state)) ||
            state.Edits.Select(edit => edit.PinId).Distinct().Count() != state.Edits.Length)
            throw new InvalidDataException("离线编辑目录的数据无效。");
        return state;
    }

    private Task SaveAsync(OfflineIndex state, CancellationToken token) =>
        AtomicFile.WriteAsync(Path.Combine(_directory, IndexName),
            JsonSerializer.SerializeToUtf8Bytes(state.Edits.IsEmpty ? state : state with { Schema = 2 },
                OfflineFileCacheJson.Default.OfflineIndex), overwrite: true, token);

    private FileStream Lock()
    {
        Directory.CreateDirectory(_directory);
        string path = Path.Combine(_directory, ".offline.lock");
        WorksArtifactDownload.CheckRegularFile(path);
        return new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    private string EntryDirectory(Guid id)
    {
        string path = Path.Combine(_directory, id.ToString("N"));
        if (new DirectoryInfo(path).LinkTarget is not null)
            throw new IOException("离线文件目录包含链接。");
        return path;
    }

    private string Incoming(Guid id) => Path.Combine(EntryDirectory(id), "incoming");
    private string Blob(Guid id, RemoteDocumentVersion version) =>
        Path.Combine(EntryDirectory(id), version.Sha256.ToUpperInvariant() + ".blob");

    private long UsedBytes() => Directory.EnumerateDirectories(_directory)
        .Where(path => Guid.TryParseExact(Path.GetFileName(path), "N", out _) && new DirectoryInfo(path).LinkTarget is null)
        .SelectMany(path => Directory.EnumerateFiles(path))
        .Where(path => IsBlob(path) || Path.GetFileName(path) == "incoming" || path.EndsWith(".part", StringComparison.Ordinal) ||
            Path.GetExtension(path) == ".jwork" && Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _))
        .Sum(path => new FileInfo(path).Length);

    private void ClearBlobs(Guid id, string? keep, string? workingBase = null)
    {
        foreach (string file in Directory.EnumerateFiles(EntryDirectory(id), "*.blob"))
            if (IsBlob(file) && !string.Equals(file, keep, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(file, workingBase, StringComparison.OrdinalIgnoreCase))
                File.Delete(file);
    }

    private static bool IsBlob(string path)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        return Path.GetExtension(path) == ".blob" && name.Length == 64 && name.All(Uri.IsHexDigit);
    }

    private static WorksSdkException Quota() =>
        WorksSdk.Error("OFFLINE_QUOTA", "offline-files", "离线文件缓存的空间不足。", "在离线文件列表移除不再需要的副本后重试。");
}

internal sealed record OfflineIndex(int Schema, ImmutableArray<WorksOfflineFile> Files)
{
    public ImmutableArray<OfflineCheckout> Edits { get; init; } = [];
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(OfflineIndex))]
internal sealed partial class OfflineFileCacheJson : JsonSerializerContext;
