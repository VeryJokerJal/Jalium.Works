using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Net.Http;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

internal sealed class ApprovalsPane : Control
{
    static ApprovalsPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(ApprovalsPane),
        new FrameworkPropertyMetadata(typeof(ApprovalsPane)));
}

internal sealed partial class RemoteFilesWorkspace
{
    private sealed partial class View
    {
        private async Task<bool> OpenApprovalsAsync(Guid documentId, CancellationToken token, Guid? reveal = null)
        {
            if (_http is not { } connection || _documents is not { } documents ||
                Window.GetWindow(_owner) is not WorksWindow window) return false;

            string? name = _selected is { DocumentId: var selectedId } selected && selectedId == documentId ? selected.Name : null;
            var client = new WorksApprovalClient(connection, _shareCredentials);
            await using var view = new ApprovalView(client, documentId, name, reveal, token);
            var dialog = new ContentDialog
            {
                Title = "审批与签核", Content = new ApprovalsPane { DataContext = view },
                Width = Math.Min(840, Math.Max(420, window.ActualWidth - 52)),
                PrimaryButtonText = "打开送审修订", CloseButtonText = "关闭", IsPrimaryButtonEnabled = false
            };
            void UpdatePrimary(object? sender, PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(ApprovalView.CanOpen)) dialog.IsPrimaryButtonEnabled = view.CanOpen;
            }
            view.PropertyChanged += UpdatePrimary;
            dialog.Opened += (_, _) => view.Refresh.Execute(null);
            using var closeWithWorkspace = token.Register(() => _ = _owner.Dispatcher.BeginInvoke(dialog.Hide));
            ContentDialogResult result;
            try { result = await window.ShowContentDialogAsync(dialog); }
            finally { view.PropertyChanged -= UpdatePrimary; }

            if (result == ContentDialogResult.Primary && view.Selected is { Approval: var approval })
                await OpenReviewRevisionAsync(documents, documentId, view.DocumentName, approval.Revision, token, approval.Sha256);
            return view.Revealed;
        }
    }
}

internal sealed class ApprovalView : Bindable, IAsyncDisposable
{
    private readonly WorksApprovalClient _client;
    private readonly Guid _documentId;
    private readonly string? _fileName;
    private readonly CancellationTokenSource _lifetime;
    private readonly List<Guid> _reviewers = [];
    private RemoteApprovalBoard? _board;
    private Guid? _reveal;
    private ApprovalRow? _selected;
    private RemoteReviewRecipient[] _candidates = [];
    private int _candidateIndex = -1;
    private long _draftRevision;
    private RemoteApprovalSubmission? _pendingSubmission;
    private RemoteApprovalDecision? _pendingDecision;
    private Task? _operation;
    private bool _composing, _busy;
    private string _title = "", _note = "", _status = "";

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ApprovalView))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ApprovalRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ApprovalStageRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ApprovalReviewerRow))]
    public ApprovalView(WorksApprovalClient client, Guid documentId, string? fileName, Guid? reveal, CancellationToken token)
    {
        _client = client;
        _documentId = documentId;
        _fileName = fileName;
        _reveal = reveal;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        Refresh = Run(ct => LoadAsync(ct));
        NewSubmission = new(BeginCompose, () => Ready && !_composing && _board?.CanSubmit == true);
        CancelSubmission = new(CancelCompose, () => Ready && _composing);
        UseCurrentRevision = new(SetDraftRevision, () => CanEditSubmission && _board?.CanSubmit == true && _draftRevision != _board.Current.Revision);
        AddReviewer = new(() => ChangeReviewers(list => list.Add(_candidates[CandidateIndex].SubjectId)),
            () => CanEditSubmission && _reviewers.Count < RemoteApprovalSubmission.MaximumApprovers && CandidateIndex >= 0 && CandidateIndex < _candidates.Length);
        Submit = Run(SubmitAsync, CanSubmit);
        Approve = Run(ct => DecideAsync(RemoteApprovalAction.Approve, ct), () => CanDecide(RemoteApprovalAction.Approve));
        Return = Run(ct => DecideAsync(RemoteApprovalAction.Return, ct), () => CanDecide(RemoteApprovalAction.Return));
        Withdraw = Run(ct => DecideAsync(RemoteApprovalAction.Withdraw, ct), () => CanDecide(RemoteApprovalAction.Withdraw));
    }

    public ApprovalRow[] Rows { get; private set; } = [];
    public ApprovalReviewerRow[] Reviewers { get; private set; } = [];
    public string[] CandidateNames { get; private set; } = [];
    public ApprovalRow? Selected
    {
        get => _selected;
        set
        {
            Guid? prior = _selected?.Approval.Id;
            if (!Set(ref _selected, value)) return;
            if (prior != value?.Approval.Id)
            {
                _pendingDecision = null;
                Note = "";
            }
            else if (_pendingDecision is { } pending && pending.BaseVersion != value!.Approval.Version)
                _pendingDecision = null;
            UpdateView();
        }
    }
    public int CandidateIndex { get => _candidateIndex; set { if (Set(ref _candidateIndex, value)) AddReviewer.Requery(); } }
    public string Title { get => _title; set { if (Set(ref _title, value)) Submit.Requery(); } }
    public string Note
    {
        get => _note;
        set
        {
            if (!Set(ref _note, value)) return;
            Approve.Requery();
            Return.Requery();
            Withdraw.Requery();
        }
    }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public string DocumentName => _fileName ?? _board?.Current.Name ?? "文件修订";
    public string CurrentState
    {
        get
        {
            if (_board is null) return "正在读取当前修订";
            var revision = _board.Current.Revision;
            var current = Rows.FirstOrDefault(row => row.Approval.IsCurrent);
            return current is null ? $"当前修订 {revision} · 暂无签核记录" : $"当前修订 {revision} · {current.State}";
        }
    }
    public string DraftBaseline => $"送审修订 {_draftRevision}";
    public string SubmitLabel => _pendingSubmission is null ? "提交审批" : "重试提交";
    public string NoteHint => Selected?.Approval.CanDecide == true ? "审批意见（退回时必填）" : "撤回说明（可选）";
    public bool Revealed { get; private set; }
    public bool Ready => !_busy && !_lifetime.IsCancellationRequested;
    public bool CanSelect => Ready && !_composing;
    public bool CanOpen => CanSelect && Selected is not null;
    public bool CanEditSubmission => Ready && _composing && _pendingSubmission is null;
    public bool CanEditNote => Ready && _pendingDecision is null;
    public Visibility StartVisibility => UiState.Visible(!_composing && _board?.CanSubmit == true);
    public Visibility DetailVisibility => UiState.Visible(!_composing && Selected is not null);
    public Visibility EmptyVisibility => UiState.Visible(_board is { Approvals.IsEmpty: true });
    public Visibility FormVisibility => UiState.Visible(_composing);
    public Visibility RevisionChangedVisibility => UiState.Visible(_composing && _board is not null && _draftRevision != _board.Current.Revision);
    public Visibility DecideVisibility => UiState.Visible(Selected?.Approval.CanDecide == true);
    public Visibility WithdrawVisibility => UiState.Visible(Selected?.Approval.CanWithdraw == true);
    public Visibility NoteVisibility => UiState.Visible(DecideVisibility == Visibility.Visible || WithdrawVisibility == Visibility.Visible);

    public WorksCommand Refresh { get; }
    public WorksCommand NewSubmission { get; }
    public WorksCommand CancelSubmission { get; }
    public WorksCommand UseCurrentRevision { get; }
    public WorksCommand AddReviewer { get; }
    public WorksCommand Submit { get; }
    public WorksCommand Approve { get; }
    public WorksCommand Return { get; }
    public WorksCommand Withdraw { get; }

    private WorksCommand Run(Func<CancellationToken, Task> action, Func<bool>? enabled = null) =>
        new(() => _operation = RunAsync(action), () => Ready && (enabled?.Invoke() ?? true));

    private async Task LoadAsync(CancellationToken token, Guid? selection = null)
    {
        var next = await _client.GetAsync(_documentId, token);
        _board = next;
        var target = _reveal ?? selection ?? Selected?.Approval.Id;
        bool revealing = _reveal.HasValue;
        _reveal = null;
        PublishRows(target, revealing);
        if (revealing)
        {
            Revealed = Selected?.Approval.Id == target;
            if (!Revealed) Status = "此通知关联的审批记录已无法访问。";
        }
        _reviewers.RemoveAll(id => !next.EligibleReviewers.Any(person => person.SubjectId == id));
        UpdateReviewers();
        UpdateView();
    }

    private void PublishRows(Guid? target, bool reveal = false)
    {
        Rows = [.. _board!.Approvals.OrderByDescending(item => item.CreatedAt).ThenBy(item => item.Id).Select(item => new ApprovalRow(item))];
        Notify(nameof(Rows));
        var match = Rows.FirstOrDefault(item => item.Approval.Id == target);
        Selected = reveal ? match : match ?? Rows.FirstOrDefault();
        Notify(nameof(DocumentName));
        Notify(nameof(CurrentState));
    }

    private void BeginCompose()
    {
        _composing = true;
        _draftRevision = _board!.Current.Revision;
        Status = "";
        UpdateReviewers();
        UpdateView();
    }

    private void CancelCompose()
    {
        _composing = false;
        _pendingSubmission = null;
        _reviewers.Clear();
        Title = "";
        CandidateIndex = -1;
        UpdateView();
    }

    private void SetDraftRevision()
    {
        _draftRevision = _board!.Current.Revision;
        Status = "";
        UpdateView();
    }

    private void ChangeReviewers(Action<List<Guid>> change)
    {
        change(_reviewers);
        UpdateReviewers();
    }

    private void UpdateReviewers()
    {
        var eligible = _board?.EligibleReviewers ?? [];
        _candidates = [.. eligible.Where(person => !_reviewers.Contains(person.SubjectId))];
        var duplicateNames = eligible.GroupBy(person => person.Name, StringComparer.Ordinal).Where(group => group.Count() > 1)
            .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        string DisplayName(RemoteReviewRecipient person) => duplicateNames.Contains(person.Name)
            ? $"{person.Name}（{person.SubjectId:N}）" : person.Name;
        CandidateNames = [.. _candidates.Select(DisplayName)];
        Reviewers = [.. _reviewers.Select((id, index) =>
        {
            string name = DisplayName(eligible.First(person => person.SubjectId == id));
            return new ApprovalReviewerRow($"{index + 1}. {name}",
                new(() => ChangeReviewers(list => (list[index], list[index - 1]) = (list[index - 1], list[index])),
                    () => CanEditSubmission && index > 0),
                new(() => ChangeReviewers(list => (list[index], list[index + 1]) = (list[index + 1], list[index])),
                    () => CanEditSubmission && index + 1 < _reviewers.Count),
                new(() => ChangeReviewers(list => list.Remove(id)), () => CanEditSubmission));
        })];
        CandidateIndex = -1;
        Notify(nameof(CandidateNames));
        Notify(nameof(Reviewers));
        AddReviewer.Requery();
        Submit.Requery();
    }

    private bool CanSubmit() => _composing && (_pendingSubmission is not null ||
        _board is { CanSubmit: true } board && _draftRevision == board.Current.Revision &&
        _reviewers.Count is > 0 and <= RemoteApprovalSubmission.MaximumApprovers &&
        Title.Length <= RemoteApprovalSubmission.MaximumTitleLength && !string.IsNullOrWhiteSpace(Title) && !Title.Any(char.IsControl));

    private bool CanDecide(RemoteApprovalAction action)
    {
        if (_composing || Selected is not { Approval: var approval }) return false;
        if (_pendingDecision is { } pending) return pending.Action == action;
        if (Note.Length > RemoteApprovalDecision.MaximumNoteLength ||
            Note.Any(character => char.IsControl(character) && character is not ('\t' or '\n' or '\r'))) return false;
        return action == RemoteApprovalAction.Withdraw ? approval.CanWithdraw :
            approval.CanDecide && (action != RemoteApprovalAction.Return || !string.IsNullOrWhiteSpace(Note));
    }

    private async Task SubmitAsync(CancellationToken token)
    {
        _pendingSubmission ??= new(_draftRevision, Guid.NewGuid(), [.. _reviewers], Title.Trim());
        var approval = await _client.SubmitAsync(_documentId, _pendingSubmission, token);
        CancelCompose();
        await ReceiveAsync(approval, "已提交审批。", token);
    }

    private async Task DecideAsync(RemoteApprovalAction action, CancellationToken token)
    {
        var current = Selected!.Approval;
        _pendingDecision ??= new(current.Version, Guid.NewGuid(), action, string.IsNullOrWhiteSpace(Note) ? null : Note.Trim());
        var next = await _client.DecideAsync(_documentId, current.Id, _pendingDecision, token);
        _pendingDecision = null;
        Note = "";
        string message = action switch
        {
            RemoteApprovalAction.Approve when next.Status == RemoteApprovalStatus.Pending => "已通过此环节，审批已交给下一位。",
            RemoteApprovalAction.Approve => "该修订已签核。",
            RemoteApprovalAction.Return => "已退回该修订。",
            _ => "已撤回审批。"
        };
        await ReceiveAsync(next, message, token);
    }

    private async Task ReceiveAsync(RemoteApproval approval, string message, CancellationToken token)
    {
        var board = _board!;
        var rows = board.Approvals;
        var prior = rows.FirstOrDefault(item => item.Id == approval.Id);
        bool hasActive = approval.IsCurrent && approval.Status is RemoteApprovalStatus.Pending or RemoteApprovalStatus.Approved;
        _board = board with { Approvals = prior is null ? rows.Add(approval) : rows.Replace(prior, approval),
            CanSubmit = board.CanSubmit && !hasActive };
        PublishRows(approval.Id);
        try
        {
            await LoadAsync(token, approval.Id);
            Status = message;
        }
        catch (Exception error) when (error is WorksSdkException or IOException or HttpRequestException or OperationCanceledException)
        {
            Status = message + "可刷新查看当前状态。";
        }
    }

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        _busy = true;
        Status = "";
        UpdateView();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await action(timeout.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (WorksSdkException error)
        {
            if (!error.Diagnostic.Retryable ||
                error.Diagnostic.Code is "REVISION_CONFLICT" or "APPROVAL_CONFLICT" or "APPROVAL_CLOSED" or
                    "APPROVAL_EXISTS" or "APPROVAL_RECIPIENT_UNAVAILABLE")
            {
                _pendingSubmission = null;
                _pendingDecision = null;
                await RefreshAfterConflictAsync();
            }
            Status = error.Diagnostic.Message;
        }
        catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException)
        {
            Status = "连接中断。可重试当前操作。";
        }
        finally { _busy = false; UpdateView(); }
    }

    private async Task RefreshAfterConflictAsync()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try { await LoadAsync(timeout.Token); }
        catch (Exception error) when (error is WorksSdkException or IOException or HttpRequestException or OperationCanceledException) { }
    }

    private void UpdateView()
    {
        foreach (var property in new[] { nameof(Ready), nameof(CanSelect), nameof(CanOpen), nameof(CanEditSubmission),
                     nameof(CanEditNote), nameof(StartVisibility), nameof(DetailVisibility), nameof(EmptyVisibility),
                     nameof(FormVisibility), nameof(RevisionChangedVisibility), nameof(DecideVisibility), nameof(WithdrawVisibility),
                     nameof(NoteVisibility), nameof(NoteHint), nameof(DraftBaseline), nameof(SubmitLabel) })
            Notify(property);
        foreach (var command in new[] { Refresh, NewSubmission, CancelSubmission, UseCurrentRevision, AddReviewer, Submit, Approve, Return, Withdraw })
            command.Requery();
        foreach (var reviewer in Reviewers)
        {
            reviewer.Up.Requery();
            reviewer.Down.Requery();
            reviewer.Remove.Requery();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        if (_operation is not null) await _operation;
        _lifetime.Dispose();
    }

    internal sealed record ApprovalReviewerRow(string Label, WorksCommand Up, WorksCommand Down, WorksCommand Remove);

    internal sealed class ApprovalRow
    {
        internal ApprovalRow(RemoteApproval approval)
        {
            Approval = approval;
            int activeIndex = approval.Status == RemoteApprovalStatus.Pending
                ? Array.FindIndex(approval.Stages.ToArray(), stage => stage.Decision is null) : -1;
            Stages = [.. approval.Stages.Select((stage, index) => new ApprovalStageRow(stage, index + 1, index == activeIndex, approval.Status))];
        }

        public RemoteApproval Approval { get; }
        public string Title => Approval.Title;
        public string Version => Approval.IsCurrent ? $"当前修订 {Approval.Revision}" : $"历史修订 {Approval.Revision}";
        public string State => Approval.Status switch
        {
            RemoteApprovalStatus.Approved => "已签核",
            RemoteApprovalStatus.Returned => "已退回",
            RemoteApprovalStatus.Withdrawn => "已撤回",
            RemoteApprovalStatus.Superseded => "修订已更新",
            _ => "待审批"
        };
        public string Receipt => $"由 {Approval.SubmittedBy} 提交 · {Approval.CreatedAt.ToLocalTime():g}";
        public string Sha256 => Approval.Sha256;
        public string Closure => Approval.ClosedAt is { } at && Approval.Status == RemoteApprovalStatus.Withdrawn
            ? $"由 {Approval.ClosedBy} 撤回 · {at.ToLocalTime():g}" : "";
        public Visibility ClosureVisibility => UiState.Visible(Closure.Length != 0);
        public string OutcomeNote => Approval.OutcomeNote ?? "";
        public Visibility OutcomeVisibility => UiState.Visible(!string.IsNullOrWhiteSpace(OutcomeNote) &&
            !Stages.Any(stage => stage.Note == OutcomeNote));
        public string AccessibleName => $"{Title}，{Version}，{State}";
        public ApprovalStageRow[] Stages { get; }
    }

    internal sealed class ApprovalStageRow(RemoteApprovalStage stage, int order, bool active, RemoteApprovalStatus outcome)
    {
        public string Reviewer => stage.IsMine ? $"{order}. {stage.Reviewer}（我）" : $"{order}. {stage.Reviewer}";
        public string State => stage.Decision switch
        {
            RemoteApprovalAction.Approve => "通过",
            RemoteApprovalAction.Return => "退回",
            _ when active => "待审批",
            _ when outcome == RemoteApprovalStatus.Pending => "等候前序通过",
            _ => "已结束"
        };
        public string Time => stage.DecidedAt?.ToLocalTime().ToString("g") ?? "";
        public Visibility TimeVisibility => UiState.Visible(stage.DecidedAt.HasValue);
        public string Note => stage.Note ?? "";
        public Visibility NoteVisibility => UiState.Visible(!string.IsNullOrEmpty(Note));
    }
}
