using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Http;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

internal sealed class SharedReviewPane : Control
{
    static SharedReviewPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(SharedReviewPane),
        new FrameworkPropertyMetadata(typeof(SharedReviewPane)));
}

internal sealed partial class SharedReviewWorkspace : Bindable, IDisposable
{
    private readonly SharedDocumentConnection _connection;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DocumentKind _kind;
    private readonly long _previewRevision;

    private RemoteReviewPage _page;
    private RemoteReviewPost? _pending;
    private Guid? _reply, _repairThread;
    private RemoteReviewAnchorRepair? _pendingRepair;
    private int _documentPosition = 1;
    private string _position = "", _cell = "", _body = "", _quote = "", _repairQuote = "", _status = "";
    private bool _busy, _disposed;

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SharedReviewWorkspace))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ReviewRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(MentionChoice))]
    public SharedReviewWorkspace(SharedDocumentConnection connection, RemoteReviewPage page, long previewRevision)
    {
        _connection = connection;
        _kind = connection.Session.Document.Kind;
        _previewRevision = previewRevision;
        _page = page;
        PreviousTarget = Command(ct => ReadAsync(_page.Position - 1, null, 0, ct), () => _page.Position > 1);
        NextTarget = Command(ct => ReadAsync(_page.Position + 1, null, 0, ct), () => _page.Position < _page.TargetCount);
        Jump = Command(JumpAsync, () => _page.TargetCount != 0);
        LocateCell = Command(ct => ReadAsync(_page.Position, Cell, 0, ct), () => IsWorksheet && _page.Target is not null);
        Refresh = Command(ct => ReadAsync(Math.Max(1, _page.Position), _page.Target?.Cell, _page.Offset, ct), allowPending: true);
        PreviousMessages = Command(ct => ReadAsync(_page.Position, _page.Target?.Cell, _page.PreviousOffset ?? 0, ct), () => _page.PreviousOffset.HasValue);
        NextMessages = Command(ct => ReadAsync(_page.Position, _page.Target?.Cell, _page.NextOffset ?? 0, ct), () => _page.NextOffset.HasValue);
        Post = Command(PostAsync, CanPost, allowPending: true);
        CancelReply = new(() => SetReply(null), () => !_busy && _pending is null);
        ToggleDetached = Command(ToggleDetachedAsync, () => DetachedNavVisibility == Visibility.Visible);
        StartRepair = Command(StartRepairAsync, () => StartRepairVisibility == Visibility.Visible);
        RepairAnchor = Command(RepairAnchorAsync, CanRepair);
        CancelRepair = new(ResetRepair, () => !_busy && _repairThread.HasValue);
        ToggleMentions = Command(ToggleMentionsAsync, () => _page.CanMention);
        AssignTask = Command(AssignTaskAsync, CanAssignTask, allowTaskDraft: true);
        CancelTask = new(ResetTaskDraft, () => !_busy && _taskOrigin is not null);
        PlacePdfMark = new(BeginPdfMark, () => !_busy && _pending is null && _pdfReader is not null &&
            _page.Target is { CanPost: true, PdfPageNumber: not null } && EffectiveThread is null);
        ClearPdfMark = new(() => ResetPdfMark(), () => !_busy && _pending is null && (_pdfArmed || _pdfMark is not null));
        ShowPage(page);
    }

    public string VersionLabel => _page.Revision == _previewRevision
        ? $"修订 {_page.Revision}" : $"审阅修订 {_page.Revision} · 页面预览修订 {_previewRevision}";
    public string TargetLabel => _page.Target?.Label ?? "暂无可批注位置";
    public string Excerpt => _page.Target?.Excerpt ?? "";
    public string PositionCount => $" / {_page.TargetCount}";
    public string Position
    {
        get => _position;
        set
        {
            if (!Set(ref _position, value)) return;
            Post.Requery();
            RepairAnchor.Requery();
        }
    }
    public string Cell { get => _cell; set { if (Set(ref _cell, value)) Post.Requery(); } }
    public string Body { get => _body; set { if (Set(ref _body, value)) Post.Requery(); } }
    public string Quote { get => _quote; set => Set(ref _quote, value); }
    public string RepairQuote { get => _repairQuote; set => Set(ref _repairQuote, value); }
    public string DetachedNavLabel => _page.IsDetached ? "返回文档位置" : $"失去定位（{_page.DetachedThreadCount}）";
    public string Status { get => _status; private set => Set(ref _status, value); }
    public string MessageRange => _page.MessageCount == 0 ? "暂无批注" : $"第 {_page.Offset + 1}–{_page.Offset + _page.Messages.Length} 条，共 {_page.MessageCount} 条";
    public string ReplyLabel => EffectiveThread is not null ? "回复当前线程" : "";
    public string PostLabel => _pending is not null ? "重试提交" : EffectiveThread is not null ? "发送回复" : "发布批注";
    public Visibility CellVisibility => UiState.Visible(IsWorksheet);
    public Visibility QuoteVisibility => UiState.Visible(_kind == DocumentKind.Text && EffectiveThread is null && _page.Target is not null);
    public Visibility ComposerVisibility => UiState.Visible(!_page.IsDetached && !_repairThread.HasValue && _taskOrigin is null);
    public Visibility DetachedNavVisibility => UiState.Visible(!_repairThread.HasValue && (_page.IsDetached || _page.DetachedThreadCount > 0));
    public Visibility StartRepairVisibility => UiState.Visible(_page.IsDetached && _page.CanManageThreads && _page.Target is not null);
    public Visibility RepairVisibility => UiState.Visible(_repairThread.HasValue);
    public Visibility ReplyVisibility => UiState.Visible(EffectiveThread is not null);
    public Visibility CancelReplyVisibility => UiState.Visible(_reply.HasValue && !IsWorksheet);
    public Visibility PagerVisibility => UiState.Visible(_page.NextOffset.HasValue || _page.PreviousOffset.HasValue);
    public ReviewRow[] Messages { get; private set; } = [];
    public WorksCommand PreviousTarget { get; }
    public WorksCommand NextTarget { get; }
    public WorksCommand Jump { get; }
    public WorksCommand LocateCell { get; }
    public WorksCommand Refresh { get; }
    public WorksCommand PreviousMessages { get; }
    public WorksCommand NextMessages { get; }
    public WorksCommand Post { get; }
    public WorksCommand CancelReply { get; }
    public WorksCommand ToggleDetached { get; }
    public WorksCommand StartRepair { get; }
    public WorksCommand RepairAnchor { get; }
    public WorksCommand CancelRepair { get; }

    internal bool HasDraft => !string.IsNullOrWhiteSpace(Body) || _pending is not null || _pdfMark is not null ||
        _pendingRepair is not null || !string.IsNullOrWhiteSpace(RepairQuote) || _taskOrigin is not null;
    private bool IsWorksheet => _kind == DocumentKind.Workbook;
    private Guid? EffectiveThread => _reply ?? (IsWorksheet ? _page.Messages.FirstOrDefault()?.ThreadId : null);

    private WorksCommand Command(Func<CancellationToken, Task> action, Func<bool>? enabled = null, bool allowPending = false,
        bool allowTaskDraft = false) => new(() => _ = RunAsync(action), () => !_busy && !_disposed &&
            (allowPending || _pending is null) && (allowTaskDraft || _taskOrigin is null) && (enabled?.Invoke() ?? true));

    private bool CanPost() => _pending is not null ||
        !_repairThread.HasValue && _page.Target is { CanPost: true } target && CanComposePost() &&
        (!IsWorksheet || Cell.Trim().Equals(target.Cell, StringComparison.OrdinalIgnoreCase)) && AtLoadedPosition();

    private bool CanRepair() => _repairThread.HasValue && _page is { IsDetached: false, CanManageThreads: true, Target: not null } &&
        AtLoadedPosition();

    private bool AtLoadedPosition() =>
        int.TryParse(Position, NumberStyles.None, CultureInfo.InvariantCulture, out int position) && position == _page.Position;

    private Task JumpAsync(CancellationToken token)
    {
        if (!int.TryParse(Position, NumberStyles.None, CultureInfo.InvariantCulture, out int position) ||
            position < 1 || position > _page.TargetCount)
        {
            Status = $"请输入 1 至 {_page.TargetCount} 之间的位置。";
            return Task.CompletedTask;
        }
        return ReadAsync(position, null, 0, token);
    }

    private Task ReadAsync(int position, string? cell, int offset, CancellationToken token) =>
        ReadAsync(position, cell, offset, _page.IsDetached, token);

    private async Task ReadAsync(int position, string? cell, int offset, bool detached, CancellationToken token)
    {
        var page = await UseSessionAsync((session, ct) => detached
            ? session.ReadDetachedReviewAsync(position, offset, ct) : session.ReadReviewAsync(position, cell, offset, ct), token);
        if (!_disposed) ShowPage(page);
    }

    private Task ToggleDetachedAsync(CancellationToken token) =>
        ReadAsync(_page.IsDetached ? _documentPosition : 1, null, 0, !_page.IsDetached, token);

    private async Task StartRepairAsync(CancellationToken token)
    {
        var thread = _page.Target!.Id;
        await ReadAsync(_documentPosition, null, 0, detached: false, token);
        if (_disposed) return;
        _repairThread = thread;
        RepairQuote = "";
        RefreshComposer();
    }

    private void ResetRepair()
    {
        _repairThread = null;
        _pendingRepair = null;
        RepairQuote = "";
        RefreshComposer();
        Requery();
    }

    private async Task RepairAnchorAsync(CancellationToken token)
    {
        string quote = RepairQuote;
        var target = _page.Target!.Id;
        if (_pendingRepair is not { } pending || pending.BaseRevision != _page.Revision || pending.TargetId != target ||
            pending.ThreadId != _repairThread || pending.Quote != quote)
            _pendingRepair = new(_page.Revision, Guid.NewGuid(), target, _repairThread!.Value, quote);

        var request = _pendingRepair!;
        var accepted = await UseSessionAsync((session, ct) => session.RepairReviewAnchorAsync(request, ct), token);
        if (_disposed) return;
        ResetRepair();
        await RefreshAfterWriteAsync(accepted.Revision, _page.Offset, "已重新定位批注", token);
    }

    private async Task SetResolvedAsync(RemoteReviewResolution update, CancellationToken token)
    {
        var accepted = await UseSessionAsync((session, ct) => session.SetReviewThreadResolvedAsync(update, ct), token);
        if (!_disposed) await RefreshAfterWriteAsync(accepted.Revision, _page.Offset,
            update.Resolved ? "已解决线程" : "已重开线程", token);
    }

    private async Task PostAsync(CancellationToken token)
    {
        _pending ??= new RemoteReviewPost(_page.Revision, Guid.NewGuid(), _page.Target!.Id, Body.Trim(), _page.Target.Cell,
            EffectiveThread, QuoteVisibility == Visibility.Visible ? Quote.Trim() : null)
        {
            PdfPlacement = _page.Target.PdfPageNumber is { } page
                ? RequestPdfPlacement(page) : null,
            MentionedSubjects = _page.CanMention ? SelectedMentions() : default
        };
        var request = _pending;
        RemoteDocumentVersion accepted;
        try { accepted = await UseSessionAsync((session, ct) => session.PostReviewAsync(request, ct), token); }
        catch (WorksSdkException error) when (error.Diagnostic.Code == "REVIEW_RECIPIENT_UNAVAILABLE")
        {
            _pending = null;
            await ReadAsync(Math.Max(1, _page.Position), _page.Target?.Cell, _page.Offset, token);
            if (_disposed) return;
            if (_page.CanMention)
            {
                await RefreshMentionChoicesAsync(token);
                _mentionPicker = true;
                Notify(nameof(MentionPickerVisibility));
            }
            Status = "提及名单已更新。请确认收件人后重新发送。";
            return;
        }
        catch (WorksSdkException error) when (error.Diagnostic.Code is "REVISION_CONFLICT" or "INVALID_ARGUMENT" or "SHARE_PERMISSION_DENIED" or "SHARE_UNAVAILABLE" or "SHARE_REVIEW_UNSUPPORTED")
        {
            _pending = null;
            if (error.Diagnostic.Code == "REVISION_CONFLICT")
                throw new InvalidOperationException("文档已更新。草稿已保留，刷新批注后请确认位置。", error);
            throw;
        }
        _pending = null;
        if (Body.Trim() == request.Body) Body = "";
        if (Quote.Trim() == request.Quote) Quote = "";
        ClearMentions();
        SetReply(null);
        if (request.PdfPlacement is not null) ResetPdfMark();
        int offset = request.ThreadId.HasValue ? _page.Offset : _page.MessageCount;
        await RefreshAfterWriteAsync(accepted.Revision, offset, "已提交批注", token);
    }

    private async Task RefreshAfterWriteAsync(long revision, int offset, string action, CancellationToken token)
    {
        try
        {
            await ReadAsync(Math.Max(1, _page.Position), _page.Target?.Cell, offset, token);
            if (!_disposed) Status = $"{action}，修订 {revision}。";
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException ||
            error is WorksSdkException { Diagnostic.Code: not ("SHARE_UNAVAILABLE" or "SHARE_PERMISSION_DENIED") })
        {
            if (!_disposed) Status = $"{action}，修订 {revision}。请刷新列表。";
        }
    }

    private Task<T> UseSessionAsync<T>(Func<WorksSharedDocumentSession, CancellationToken, Task<T>> action,
        CancellationToken token) => _connection.UseAsync(action, token);

    internal (long Revision, RemotePresenceLocation? Location) PresencePosition()
    {
        var target = _page.Target;
        if (target is null || _page.IsDetached) return (_page.Revision, null);
        RemotePresenceLocation? location = _kind switch
        {
            DocumentKind.Text => new RemoteTextPresence(target.Id, 0, target.Id, 0, target.Id, 0),
            DocumentKind.Workbook when target.Cell is { } cell && CellAddress.TryParse(cell, out var address) =>
                new RemoteCellPresence(target.Id, address.Row, address.Column, address.Row, address.Column, address.Row, address.Column),
            DocumentKind.Presentation => new RemoteSlidePresence(target.Id, []),
            DocumentKind.Pdf when target.PdfPageNumber is { } page => new RemotePagePresence(page),
            _ => null
        };
        return (_page.Revision, location);
    }

    private void ShowPage(RemoteReviewPage page)
    {
        if (_page.IsDetached != page.IsDetached || _page.Target?.Id != page.Target?.Id || _page.Target?.Cell != page.Target?.Cell)
            _reply = null;
        if (IsPdf && (_page.Target?.Id != page.Target?.Id || _page.Revision != page.Revision))
            ResetPdfMark();
        _page = page;
        if (!page.CanMention && !page.IsDetached && !_repairThread.HasValue) ClearMentions();
        if (!page.IsDetached) _documentPosition = Math.Max(1, page.Position);
        if (page.Target?.PdfPageNumber is { } pdfPage) _pdfReader?.SelectReviewPage(pdfPage);
        Position = page.Position.ToString(CultureInfo.InvariantCulture);
        Cell = page.Target?.Cell ?? "";
        Messages = [.. page.Messages.Select(message => CreateRow(page, message))];
        Notify(nameof(VersionLabel));
        Notify(nameof(TargetLabel));
        Notify(nameof(Excerpt));
        Notify(nameof(PositionCount));
        Notify(nameof(Messages));
        Notify(nameof(MessageRange));
        Notify(nameof(PagerVisibility));
        RefreshComposer();
        Requery();
    }

    private ReviewRow CreateRow(RemoteReviewPage page, RemoteReviewMessage message)
    {
        RemoteReviewResolution? resolution = page is { CanManageThreads: true, IsDetached: false, Target: { } target } && !message.IsReply
            ? new(page.Revision, Guid.NewGuid(), target.Id, message.ThreadId, !message.IsResolved, target.Cell) : null;
        bool canAssign = page.CanAssignTasks && !message.IsReply;
        return new ReviewRow(message.Author, ReviewLabel(message),
            message.CreatedAt?.ToLocalTime().ToString("MM-dd HH:mm") ?? "", message.Body, message.IsResolved ? "已解决" : "",
            new(() => SetReply(message.ThreadId), () => !_busy && _pending is null && _taskOrigin is null && !_repairThread.HasValue && message.CanReply),
            new(() => LocatePdfMark(page, message), () => !_busy && _pending is null && _taskOrigin is null && message.PdfMarkup is not null),
            UiState.Visible(message.CanReply), UiState.Visible(message.PdfMarkup is not null),
            message.IsResolved ? "重开线程" : "解决线程", UiState.Visible(resolution is not null),
            Command(ct => SetResolvedAsync(resolution!, ct), () => resolution is not null && !_repairThread.HasValue),
            UiState.Visible(canAssign), Command(ct => StartTaskAsync(page, message, ct), () => canAssign && !_repairThread.HasValue),
            message.OpenTasks > 0 ? $"{message.OpenTasks} 项待办" : "");
    }

    private void SetReply(Guid? thread)
    {
        if (IsPdf && thread.HasValue) ResetPdfMark();
        _reply = thread;
        RefreshComposer();
        Requery();
    }

    private void RefreshComposer()
    {
        Notify(nameof(ReplyLabel));
        Notify(nameof(ReplyVisibility));
        Notify(nameof(CancelReplyVisibility));
        Notify(nameof(QuoteVisibility));
        Notify(nameof(PostLabel));
        Notify(nameof(PdfComposerVisibility));
        Notify(nameof(ComposerVisibility));
        Notify(nameof(DetachedNavVisibility));
        Notify(nameof(DetachedNavLabel));
        Notify(nameof(StartRepairVisibility));
        Notify(nameof(RepairVisibility));
        Notify(nameof(MentionActionVisibility));
        Notify(nameof(MentionPickerVisibility));
        Notify(nameof(TaskEditorVisibility));
        Notify(nameof(TaskEditorEnabled));
        Notify(nameof(AssignTaskLabel));
    }

    private void Requery()
    {
        foreach (var command in new[] { PreviousTarget, NextTarget, Jump, LocateCell, Refresh, PreviousMessages, NextMessages, Post,
                     CancelReply, ToggleDetached, StartRepair, RepairAnchor, CancelRepair, ToggleMentions, AssignTask, CancelTask })
            command.Requery();
        OnMentionsChanged();
        PlacePdfMark.Requery();
        ClearPdfMark.Requery();
        foreach (var row in Messages)
        {
            row.Reply.Requery();
            row.Locate.Requery();
            row.Resolve.Requery();
            row.StartTask.Requery();
        }
    }

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (_disposed || _busy) return;
        _busy = true;
        Status = "";
        Notify(nameof(TaskEditorEnabled));
        Requery();
        try { await action(_lifetime.Token); }
        catch (OperationCanceledException) when (_disposed) { }
        catch (WorksSdkException error)
        {
            if (_disposed) return;
            if (error.Diagnostic.Code is "SHARE_UNAVAILABLE" or "SHARE_PERMISSION_DENIED")
            {
                _pending = null;
                _reply = null;
                ResetRepair();
                ResetTaskDraft();
                ShowPage(new(_page.Revision, 0, 0, null, 0, 0, []));
            }
            Status = error.Diagnostic.Message;
        }
        catch (InvalidOperationException error) { if (!_disposed) Status = error.Message; }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException)
        {
            if (!_disposed) Status = "服务连接中断。可重试或刷新批注确认当前状态。";
        }
        finally
        {
            _busy = false;
            if (!_disposed)
            {
                RefreshComposer();
                Requery();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
        if (_pdfReader is { } pdf)
        {
            pdf.ReviewPageChanged -= OnPdfPageChanged;
            pdf.ClearReviewCue();
        }
    }

    internal sealed record ReviewRow(string Author, string Kind, string Time, string Body, string State, WorksCommand Reply,
        WorksCommand Locate, Visibility ReplyVisibility, Visibility LocateVisibility,
        string ResolutionLabel, Visibility ResolutionVisibility, WorksCommand Resolve,
        Visibility AssignVisibility, WorksCommand StartTask, string TaskCount);
}
