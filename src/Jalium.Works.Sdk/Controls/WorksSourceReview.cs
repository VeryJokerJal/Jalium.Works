using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Sdk.UI;

/// <summary>Lookless review of one external read and the current document's recent source activity.</summary>
[TemplatePart(Name = "PART_SourceSurface", Type = typeof(FrameworkElement))]
public sealed class WorksSourceReview : Control
{
    private readonly ReviewState _state;
    private FrameworkElement? _surface;
    private WorksSourceAccess? _observed;
    private TaskCompletionSource<bool>? _answer;

    static WorksSourceReview() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WorksSourceReview),
        new FrameworkPropertyMetadata(typeof(WorksSourceReview)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ReviewState))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(WorksSourceReview))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties, typeof(WorkButton))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties, typeof(WorkGlyph))]
    public WorksSourceReview()
    {
        _state = new(this);
        Loaded += (_, _) => Observe(Access);
        Unloaded += (_, _) => Observe(null);
    }

    public static readonly DependencyProperty AccessProperty = DependencyProperty.Register(nameof(Access),
        typeof(WorksSourceAccess), typeof(WorksSourceReview), new PropertyMetadata(null,
            static (o, _) => ((WorksSourceReview)o).AccessChanged()));

    public WorksSourceAccess? Access
    {
        get => (WorksSourceAccess?)GetValue(AccessProperty);
        set => SetValue(AccessProperty, value);
    }

    public override void OnApplyTemplate()
    {
        _answer?.TrySetResult(false);
        _surface?.ClearValue(DataContextProperty);
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_SourceSurface") as FrameworkElement;
        if (_surface is not null) _surface.DataContext = _state;
        if (IsLoaded) Observe(Access);
    }

    /// <summary>Request one linked picture read on the UI thread. Closing or rebinding declines the request.</summary>
    public async ValueTask<bool> ConfirmAsync(WorksSourceRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Record.Kind != WorksSourceKind.Picture || !Dispatcher.CheckAccess() || !IsLoaded ||
            !IsVisible || _surface is null || _answer is not null ||
            _observed is not { } access || !access.GetHistory().Contains(request.Record)) return false;

        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _answer = answer;
        try
        {
            _state.Prompt(request);
            return await answer.Task.WaitAsync(cancellationToken) && ReferenceEquals(_observed, access) && IsVisible;
        }
        finally
        {
            _answer = null;
            _state.Prompt(null);
        }
    }

    private void AccessChanged() => Observe(IsLoaded ? Access : null);

    private void Observe(WorksSourceAccess? next)
    {
        if (ReferenceEquals(_observed, next)) return;
        _answer?.TrySetResult(false);
        _state.Prompt(null);
        if (_observed is not null) _observed.Changed -= OnChange;
        _observed = next;
        if (next is not null) next.Changed += OnChange;
        _state.Reset();
    }

    private void OnChange()
    {
        if (Dispatcher.HasShutdownStarted) return;
        try
        {
            if (Dispatcher.CheckAccess()) _state.Reload();
            else _ = Dispatcher.InvokeAsync(_state.Reload);
        }
        catch (InvalidOperationException) when (Dispatcher.HasShutdownStarted) { }
    }

    private sealed class ReviewState : Bindable
    {
        private readonly WorksSourceReview _owner;
        private ImmutableArray<WorksSourceRecord> _history = [];
        private WorksSourceRequest? _request;
        private int _index;

        internal ReviewState(WorksSourceReview owner)
        {
            _owner = owner;
            Allow = new(() => owner._answer?.TrySetResult(true), () => _request is not null);
            Decline = new(() => owner._answer?.TrySetResult(false), () => _request is not null);
            Earlier = new(() => { _index++; Refresh(); }, () => _index + 1 < _history.Length);
            Later = new(() => { _index--; Refresh(); }, () => _index > 0);
            Stop = new(() => { if (Current is { } row) owner._observed?.Cancel(row.RequestId); },
                () => Current is { FinishedAt: null });
        }

        public WorksCommand Allow { get; }
        public WorksCommand Decline { get; }
        public WorksCommand Earlier { get; }
        public WorksCommand Later { get; }
        public WorksCommand Stop { get; }
        private WorksSourceRecord? Current => _index >= 0 && _index < _history.Length ? _history[_index] : null;
        public Visibility ApprovalVisible => UiState.Visible(_request is not null);
        public Visibility HistoryVisible => UiState.Visible(_request is null && Current is not null);
        public Visibility StopVisible => UiState.Visible(Current is { FinishedAt: null });
        public Visibility PagingVisible => UiState.Visible(_history.Length > 1);
        public string Location => _request?.Location ?? "";
        public string Question => _request?.Record.Scope switch
        {
            WorksSourceScope.Web => "仅本次向此网站请求图片，不跟随重定向。地址中的查询参数已隐藏。",
            WorksSourceScope.NetworkShare => "仅本次读取网络共享中的图片。系统可能需要连接文件服务器。",
            _ => "仅读取下方图片一次，用于更新当前文档中的预览。"
        };
        public string Heading => Current?.Kind switch
        {
            WorksSourceKind.Picture => "图片读取记录",
            WorksSourceKind.WorkbookLink => "工作簿读取记录",
            WorksSourceKind.RichValue => "数据卡片读取记录",
            _ => "数据连接记录"
        };
        public bool Good => Current?.Status == WorksSourceStatus.Completed;
        public bool Warning => Current?.Status is WorksSourceStatus.Denied or WorksSourceStatus.Failed or WorksSourceStatus.Superseded;
        public string Scope => Current is not { } row ? "" : row.Scope switch
        {
            WorksSourceScope.Web => row.Origin ?? "网站",
            WorksSourceScope.File => "本地文件",
            WorksSourceScope.Folder => "本地文件夹",
            WorksSourceScope.NetworkShare => "网络共享",
            WorksSourceScope.Database => "数据库连接",
            _ => "宿主提供的数据"
        };
        public string Status => Current?.Status switch
        {
            WorksSourceStatus.AwaitingApproval => "等待许可",
            WorksSourceStatus.Reading => "正在读取",
            WorksSourceStatus.Completed => "已读取",
            WorksSourceStatus.Denied => "未授权",
            WorksSourceStatus.Canceled => "已取消",
            WorksSourceStatus.Superseded => "修订已变更",
            WorksSourceStatus.Failed => "读取失败",
            _ => ""
        };
        public string Detail => Current is not { } row ? "" :
            $"{row.RequestedAt.ToLocalTime():HH:mm:ss}  ·  修订 {row.Revision}" + (row.ApprovedAt is null ? "" : "  ·  单次读取");
        public string Position => $"{_index + 1} / {_history.Length}";

        internal void Prompt(WorksSourceRequest? request)
        {
            _request = request;
            Notify(nameof(Location));
            Notify(nameof(Question));
            Notify(nameof(ApprovalVisible));
            Notify(nameof(HistoryVisible));
            Allow.Requery();
            Decline.Requery();
        }

        internal void Reset() { _index = 0; Reload(); }

        internal void Reload()
        {
            var previous = Current;
            _history = _owner._observed?.GetHistory() ?? [];
            _index = previous is null ? 0 : Math.Max(0, _history.IndexOf(previous));
            if (_history is [{ FinishedAt: null }, ..]) _index = 0;
            Refresh();
        }

        private void Refresh()
        {
            foreach (var property in new[] { nameof(HistoryVisible), nameof(Heading), nameof(Scope), nameof(Status), nameof(Good), nameof(Warning),
                nameof(Detail), nameof(StopVisible), nameof(PagingVisible), nameof(Position) }) Notify(property);
            Earlier.Requery();
            Later.Requery();
            Stop.Requery();
        }
    }
}
