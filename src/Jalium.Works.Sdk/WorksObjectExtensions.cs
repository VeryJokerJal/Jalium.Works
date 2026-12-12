using System.Collections.Immutable;
using Jalium.Works.Engine;
using static Jalium.Works.Sdk.WorksObjectSnapshot;

namespace Jalium.Works.Sdk;

/// <summary>Scope of a trusted, statically registered document extension. Formats apply to opened files.</summary>
public sealed record WorksExtensionManifest(string Id, string Name, Version Version, int ObjectApiVersion,
    DocumentKind DocumentKind, ImmutableArray<DocumentFormat> Formats, bool AcceptNewDocuments,
    ImmutableArray<WorksObjectKind> Objects, WorksObjectPermissions Permissions);

public sealed record WorksExtensionLimits(TimeSpan Timeout, int MaxChanges = 256, int MaxCharacters = 65_536);

public sealed record WorksExtensionProposal(string Summary, ImmutableArray<WorksObjectEdit> Changes);
public sealed record WorksExtensionPreview(WorksExtensionManifest Manifest, long Revision, string Summary, WorksObjectBatch? Batch);

/// <summary>Receives only a filtered view, never a writable session. The host reviews and applies any resulting batch.</summary>
public delegate Task<WorksExtensionProposal> WorksDocumentExtension(WorksObjectSnapshot objects, CancellationToken cancellationToken);

/// <summary>Revocable host registration. A single invocation may be active, including a cancelled handler still winding down.</summary>
public sealed class WorksExtensionRegistration : IDisposable
{
    private readonly WorksSession _session;
    private readonly WorksDocumentExtension _handler;
    private readonly WorksExtensionLimits _limits;
    private readonly ImmutableHashSet<WorksObjectKind> _kinds;
    private readonly CancellationTokenSource _revocation = new();
    private readonly CancellationToken _revoked;
    private int _running, _disposed;

    internal WorksExtensionRegistration(WorksSession session, WorksExtensionManifest manifest, WorksDocumentExtension handler,
        WorksExtensionLimits limits)
    {
        _session = session;
        Manifest = manifest;
        _kinds = manifest.Objects.ToImmutableHashSet();
        _handler = handler;
        _limits = limits;
        _revoked = _revocation.Token;
    }

    public WorksExtensionManifest Manifest { get; }

    public Task<WorksExtensionPreview> PreviewAsync(Guid idempotencyKey, string actorId, CancellationToken cancellationToken = default)
    {
        if (idempotencyKey == Guid.Empty || !TextRevisions.IsAuthor(actorId) || actorId.Length > 128)
            throw Invalid("请提供有效的操作标识和操作者。");
        if (_revoked.IsCancellationRequested) throw Denied("此扩展的授权已撤销。");
        return _session.RunEditorOperationAsync(async (engine, lifetime) =>
        {
            if (!_session.AcceptsFormat(Manifest)) throw Denied("扩展不适用于当前来源格式。");
            using var timeout = new CancellationTokenSource(_limits.Timeout);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime, _revoked, timeout.Token);
            var token = stop.Token;
            token.ThrowIfCancellationRequested();
            var snapshot = _session.ExtensionView(Manifest.Permissions, _kinds, token);
            if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
                throw WorksSdk.Error("EXTENSION_BUSY", "extensions", "上一次扩展调用尚未结束。", "等待原调用退出后再试。", true);

            var work = Task.Run(async () =>
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    var proposal = await InvokeAsync(snapshot, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (proposal is null || string.IsNullOrWhiteSpace(proposal.Summary) || proposal.Summary.Length > 2048 ||
                        proposal.Changes.IsDefault || proposal.Changes.Length > _limits.MaxChanges || proposal.Changes.Any(c => c is null) ||
                        proposal.Changes.Sum(c => (long)c.Value.Length) > _limits.MaxCharacters)
                        throw WorksSdk.Error("EXTENSION_INVALID_RESULT", "extensions", "扩展结果缺少说明或超出宿主限额。", "减少本次修改数量或文字长度。");
                    var batch = proposal.Changes.IsEmpty ? null :
                        _session.PrepareObjectsCore(snapshot, proposal.Changes, idempotencyKey, actorId, Manifest, _revoked, token);
                    token.ThrowIfCancellationRequested();
                    return new WorksExtensionPreview(Manifest, snapshot.Revision, proposal.Summary, batch);
                }
                finally { Volatile.Write(ref _running, 0); }
            }, CancellationToken.None);
            try
            {
                var result = await work.WaitAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return result;
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                // Observe a late failure without holding the session open for a handler ignoring cancellation.
                _ = work.ContinueWith(static t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                lifetime.ThrowIfCancellationRequested();
                if (_revoked.IsCancellationRequested) throw Denied("此扩展的授权已撤销。");
                throw WorksSdk.Error("EXTENSION_TIMEOUT", "extensions", "扩展未在时限内返回，已放弃该结果。", "缩小处理范围后重试。", true);
            }
            catch (Exception ex) when (ex is not (WorksSdkException or OutOfMemoryException))
            {
                throw WorksSdk.Error("EXTENSION_FAILED", "extensions", "扩展执行失败，未写入文档。", "检查扩展实现或禁用该扩展。", error: ex);
            }
        }, cancellationToken);
    }

    private async Task<WorksExtensionProposal> InvokeAsync(WorksObjectSnapshot snapshot, CancellationToken token)
    {
        // A delegate may register blocking or throwing callbacks. Never run them on the
        // caller's cancellation, session shutdown or timer thread.
        var handlerStop = new CancellationTokenSource();
        Task cancelled = Task.CompletedTask;
        var relay = token.Register(() => cancelled = handlerStop.CancelAsync());
        try
        {
            token.ThrowIfCancellationRequested();
            return await _handler(snapshot, handlerStop.Token).ConfigureAwait(false);
        }
        finally
        {
            snapshot.Expire();
            relay.Dispose();
            await cancelled.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            handlerStop.Dispose();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _revocation.Cancel(); }
        finally { _revocation.Dispose(); }
    }
}

public sealed partial class WorksSession
{
    /// <summary>Registers trusted in-process code. A manifest restricts the objects exposed by this API.
    /// It does not isolate the delegate from the operating system or other host resources.</summary>
    public WorksExtensionRegistration RegisterExtension(WorksExtensionManifest manifest, WorksDocumentExtension handler,
        WorksObjectPermissions granted, WorksExtensionLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(handler);
        RequireObjectApi(manifest.ObjectApiVersion);
        limits ??= new(TimeSpan.FromSeconds(10));
        if (limits.Timeout <= TimeSpan.Zero || limits.Timeout > TimeSpan.FromMinutes(2) ||
            limits.MaxChanges is < 0 or > ObjectEdits.MaximumChanges || limits.MaxCharacters is < 0 or > ObjectEdits.MaximumCharacters)
            throw Invalid("扩展限额无效。");
        if (manifest.Id is not { Length: >= 1 and <= 48 } || manifest.Id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')) ||
            string.IsNullOrWhiteSpace(manifest.Name) || manifest.Name.Length > 80 || manifest.Name.Any(char.IsControl) ||
            manifest.Version is null || manifest.Objects.IsDefaultOrEmpty || manifest.Objects.Length > 32 ||
            manifest.Formats.IsDefault || manifest.Formats.Length > 128 || manifest.Formats.Any(f => !Enum.IsDefined(f)) ||
            manifest.Objects.Distinct().Count() != manifest.Objects.Length ||
            manifest.Objects.Any(kind => !Supported(manifest.DocumentKind, kind)))
            throw Invalid("扩展标识、版本、格式或对象类型无效。");
        if (manifest.DocumentKind != Kind || !AcceptsFormat(manifest))
            throw Denied("扩展未声明支持此文档种类或来源格式。");
        if ((manifest.Permissions & ~WorksObjectPermissions.All) != 0 ||
            (manifest.Permissions & WorksObjectPermissions.Read) == 0 || (manifest.Permissions & granted) != manifest.Permissions)
            throw Denied("扩展所需权限超出宿主授权。");
        return new(this, manifest, handler, limits);

        static bool Supported(DocumentKind document, WorksObjectKind kind) => document switch
        {
            DocumentKind.Text => kind is WorksObjectKind.Paragraph or WorksObjectKind.Table or WorksObjectKind.TableParagraph,
            DocumentKind.Workbook => kind is WorksObjectKind.Worksheet or WorksObjectKind.Cell,
            DocumentKind.Presentation => kind is WorksObjectKind.Slide or WorksObjectKind.SlideElement or WorksObjectKind.SlideNotes or WorksObjectKind.SlideTableCell,
            _ => false
        };
    }

    internal bool AcceptsFormat(WorksExtensionManifest manifest) =>
        SourceFormat is { } format ? manifest.Formats.Contains(format) : manifest.AcceptNewDocuments;

    internal WorksObjectSnapshot ExtensionView(WorksObjectPermissions permissions, ImmutableHashSet<WorksObjectKind> kinds,
        CancellationToken token) => new(_objectOwner, GetSnapshot(), permissions, kinds, token);
}
