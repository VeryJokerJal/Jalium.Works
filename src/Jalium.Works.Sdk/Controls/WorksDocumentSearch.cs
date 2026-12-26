using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.UI.Threading;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk.UI;

public sealed class WorksSearchOpenEventArgs(RemoteDocumentSearchHit hit, RemoteSearchNavigation navigation) : EventArgs
{
    public RemoteDocumentSearchHit Hit { get; } = hit;
    public RemoteSearchNavigation Navigation { get; } = navigation;
}

/// <summary>Lookless full-text search. Only explicit searches send the entered text to the service.</summary>
[TemplatePart(Name = "PART_SearchSurface", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_SearchText", Type = typeof(TextBox))]
[TemplatePart(Name = "PART_ExcerptsBack", Type = typeof(WorkButton))]
public sealed partial class WorksDocumentSearch : Control
{
    internal static string LocationLabel(RemoteSearchLocation location)
    {
        string label = location.Kind switch
        {
            RemoteSearchLocationKind.WorksheetNote => "备注",
            RemoteSearchLocationKind.SlideNotes => "演讲备注",
            RemoteSearchLocationKind.PdfPageText => $"第 {location.PageNumber} 页",
            RemoteSearchLocationKind.PdfAnnotation => $"第 {location.PageNumber} 页 · 批注",
            RemoteSearchLocationKind.TextNote => "脚注或尾注",
            RemoteSearchLocationKind.TextComment or RemoteSearchLocationKind.SlideComment or
                RemoteSearchLocationKind.WorksheetComment => "批注",
            RemoteSearchLocationKind.DocumentName => "名称",
            _ => "正文"
        };
        if (location.Kind is RemoteSearchLocationKind.WorksheetCell or RemoteSearchLocationKind.WorksheetNote or
            RemoteSearchLocationKind.WorksheetComment && location is { Row: int row, Column: int column } &&
            (uint)row < CellAddress.RowCount && (uint)column < CellAddress.ColumnCount)
            label += $" · {new CellAddress(row, column)}";
        return label;
    }

    private readonly SearchState _state;
    private FrameworkElement? _surface;
    private TextBox? _input;

    static WorksDocumentSearch() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WorksDocumentSearch),
        new FrameworkPropertyMetadata(typeof(WorksDocumentSearch)));

    // The search template can be used without loading a DocumentPane.
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties, typeof(WorkButton))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties, typeof(WorkGlyph))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties, typeof(WorkItemsControl))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SearchState))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(Filter))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(Result))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(WorksDocumentSearch))]
    public WorksDocumentSearch()
    {
        _state = new(this);
        Unloaded += (_, _) => Clear();
    }

    public static readonly DependencyProperty ClientProperty = DependencyProperty.Register(nameof(Client),
        typeof(WorksDocumentClient), typeof(WorksDocumentSearch), new PropertyMetadata(null, static (o, _) => ((WorksDocumentSearch)o).Clear()));

    public WorksDocumentClient? Client
    {
        get => (WorksDocumentClient?)GetValue(ClientProperty);
        set => SetValue(ClientProperty, value);
    }

    /// <summary>Optional additional projection onto the current account's file list and revisions.</summary>
    public static readonly DependencyProperty FileSpaceProperty = DependencyProperty.Register(nameof(FileSpace),
        typeof(RemoteFileSpaceSnapshot), typeof(WorksDocumentSearch), new PropertyMetadata(null, static (o, _) => ((WorksDocumentSearch)o).Clear()));

    public RemoteFileSpaceSnapshot? FileSpace
    {
        get => (RemoteFileSpaceSnapshot?)GetValue(FileSpaceProperty);
        set => SetValue(FileSpaceProperty, value);
    }

    /// <summary>Raised only after the service resolves the selected document, revision and location again.</summary>
    public event EventHandler<WorksSearchOpenEventArgs>? OpenRequested;
    public void Clear() => _state.Reset();
    public void FocusSearch() => _input?.Focus();

    public override void OnApplyTemplate()
    {
        if (_input is not null) _input.PreviewKeyDown -= InputKey;
        _surface?.ClearValue(DataContextProperty);
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_SearchSurface") as FrameworkElement;
        _input = GetTemplateChild("PART_SearchText") as TextBox;
        if (_surface is not null) _surface.DataContext = _state;
        if (_input is not null) _input.PreviewKeyDown += InputKey;
    }

    private void InputKey(object sender, KeyEventArgs e)
    {
        if (InputMethod.IsComposing) return;
        if (e.Key == Key.Escape) _state.Cancel.Execute(null);
        else if (e.Key == Key.Enter) _state.Search.Execute(null);
        else return;
        e.Handled = true;
    }

    private sealed record Filter(string Name, bool Selected, WorksCommand Choose);

    private sealed partial class SearchState : Bindable
    {
        private readonly WorksDocumentSearch _owner;
        private readonly LatestUiRequest _requests = new();
        private readonly DispatcherTimer _expiry = new() { Interval = TimeSpan.FromMinutes(2) };
        private readonly DispatcherTimer _retry = new() { Interval = TimeSpan.FromSeconds(1) };
        private string _text = "";
        private RemoteSearchField? _field;
        private DocumentKind? _kind;
        private bool _busy, _unavailable;
        private long _generation;

        internal SearchState(WorksDocumentSearch owner)
        {
            _owner = owner;
            _expiry.Tick += (_, _) => Invalidate("搜索结果已过期，请重新搜索。");
            _retry.Tick += (_, _) => UpdateRetry();
            Search = new(() => _ = RequestAsync(null), () => !_busy && !_retry.IsEnabled &&
                _owner.Client is not null && Text.Trim().Length is > 0 and <= 128);
            Cancel = new(() => Invalidate("搜索已取消。"));
            Review = new(() => _ = ReviewAsync(), () => !_busy && _selection.Count > 0);
            Back = new(BackToResults, () => !_busy && Excerpts.Length > 0);
            ClearSelection = new(Unselect, () => !_busy && _selection.Count > 0);
            BuildFilters();
        }

        public string Text
        {
            get => _text;
            set { if (Set(ref _text, value ?? "")) Invalidate(""); }
        }
        public WorksCommand Search { get; }
        public WorksCommand Cancel { get; }
        public Filter[] Fields { get; private set; } = [];
        public Filter[] Types { get; private set; } = [];
        public Result[] Results { get; private set; } = [];
        public string Message { get; private set; } = "";
        public Visibility SearchVisible => UiState.Visible(!_busy);
        public Visibility CancelVisible => UiState.Visible(_busy);
        public Visibility EmptyVisible => UiState.Visible(!_busy && Results.Length == 0 && Excerpts.Length == 0);
        public string EmptyTitle => _unavailable ? "本地文件仍可编辑和保存" :
            Message.Length != 0 ? "试试其他关键词或筛选条件" : "查找文件中的内容";
        public string EmptyDetail => _unavailable ? "可按文件名筛选，或打开已保存在此设备的离线文件。" :
            "可查找段落、单元格、讲者备注和批注。";

        internal void Reset()
        {
            _field = null;
            _kind = null;
            Set(ref _text, "", nameof(Text));
            BuildFilters();
            Invalidate("");
        }

        private void BuildFilters()
        {
            Fields = [Field("全部", null), Field("正文", RemoteSearchField.Content),
                Field("批注", RemoteSearchField.Comment), Field("名称", RemoteSearchField.Metadata)];
            Types = [Kind("全部类型", null), Kind("文字", DocumentKind.Text), Kind("表格", DocumentKind.Workbook),
                Kind("演示", DocumentKind.Presentation), Kind("PDF", DocumentKind.Pdf)];
            Notify(nameof(Fields));
            Notify(nameof(Types));

            Filter Field(string label, RemoteSearchField? value) => new(label, _field == value, new(() =>
            {
                if (_field == value) return;
                _field = value;
                ChangedFilter();
            }));
            Filter Kind(string label, DocumentKind? value) => new(label, _kind == value, new(() =>
            {
                if (_kind == value) return;
                _kind = value;
                ChangedFilter();
            }));
        }

        private void ChangedFilter()
        {
            bool refresh = Results.Length != 0;
            Invalidate("");
            BuildFilters();
            if (refresh) Search.Execute(null);
        }

        private void Invalidate(string message)
        {
            _requests.Cancel();
            Publish(false, message, []);
        }

        private void UpdateRetry()
        {
            if (_owner.Client?.SearchCircuit.Snapshot is { State: WorksCircuitState.CoolingDown } state)
                Message = $"搜索暂不可用，{Math.Max(1, Math.Ceiling(state.RetryAfter.TotalSeconds))} 秒后可重试。";
            else
            {
                _retry.Stop();
                Message = "可以重新搜索。";
                Search.Requery();
            }
            Notify(nameof(Message));
        }

        private void Publish(bool busy, string message, Result[] rows, bool unavailable = false, Result[]? excerpts = null)
        {
            _expiry.Stop();
            _retry.Stop();
            _unavailable = unavailable;
            _busy = busy;
            _selection.Clear();
            Excerpts = excerpts ?? [];
            Results = rows;
            if (rows.Length == 0 && Excerpts.Length == 0) _generation++;
            else _expiry.Start();
            Message = message;
            if (unavailable && _owner.Client?.SearchCircuit.Snapshot.State == WorksCircuitState.CoolingDown)
            {
                _retry.Start();
                UpdateRetry();
            }
            foreach (var property in new[] { nameof(Results), nameof(Message), nameof(EmptyVisible), nameof(EmptyTitle),
                nameof(EmptyDetail), nameof(SearchVisible), nameof(CancelVisible) }) Notify(property);
            NotifySelection();
            Notify(nameof(Excerpts));
            Notify(nameof(ExcerptTitle));
            Notify(nameof(ExcerptVisibility));
            Notify(nameof(ResultsVisibility));
            Back.Requery();
            Search.Requery();
        }

        private async Task RequestAsync(RemoteDocumentSearchHit? hit)
        {
            if (_busy || _owner.Client is not { } client) return;
            var query = new RemoteDocumentSearchQuery(Text.Trim(), _kind, _field, Limit: 40)
            {
                IncludeWorksheetComments = true, IncludePdfText = true, IncludePdfAnnotations = true
            };
            using var request = _requests.Begin();
            if (request is null) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(request.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(18));
            Publish(true, hit is null ? "正在搜索有权查看的文档…" : "正在核对修订和访问权限…", []);
            try
            {
                if (hit is not null)
                {
                    var nav = await client.ResolveSearchHitAsync(hit, timeout.Token);
                    if (!request.IsCurrent) return;
                    timeout.Token.ThrowIfCancellationRequested();
                    if (nav.DocumentId != hit.DocumentId || nav.Revision != hit.Revision || nav.ModelId == Guid.Empty ||
                        nav.Location != hit.Location || !Allowed(hit))
                        throw new InvalidDataException();
                    Publish(false, "已核对修订和访问权限。", []);
                    _owner.OpenRequested?.Invoke(_owner, new(hit, nav));
                    return;
                }

                var page = await client.SearchAsync(query, timeout.Token);
                if (!request.IsCurrent) return;
                timeout.Token.ThrowIfCancellationRequested();
                if (page.Hits.IsDefault || page.Hits.Length > query.Limit) throw new InvalidDataException();
                var rows = page.Hits.Where(h => h is not null && Allowed(h) &&
                    (_field is null || _field == h.Field) && (_kind is null || _kind == h.Kind))
                    .Select(h => Row(h, _generation)).ToArray();
                string summary = rows.Length == 0 ? "没有匹配的结果" : $"{rows.Length} 条结果";
                if (rows.Length == page.Hits.Length && page.HasMore) summary += " · 请缩小搜索范围";
                if (page.Incomplete) summary += " · 部分内容尚未索引";
                Publish(false, summary, rows);
            }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException or
                OperationCanceledException or InvalidDataException or TimeoutException or ArgumentException)
            {
                if (!request.IsCurrent) return;
                string message = error is WorksSdkException { Diagnostic.Retryable: false } || hit is not null
                        ? "无法核对修订或权限，请刷新文件空间后重新搜索。"
                        : "搜索暂不可用，请稍后重试。";
                Publish(false, message, [], unavailable: true);
            }
        }

        private bool Allowed(RemoteDocumentSearchHit hit) =>
            hit.DocumentId != Guid.Empty && hit.Revision >= 0 && hit.Name is { Length: > 0 and <= 512 } &&
            hit.Snippet is { Length: <= 512 } && hit.Location is { TargetId: var target, Start: >= 0, Length: > 0 and <= 128 } &&
            target != Guid.Empty && Enum.IsDefined(hit.Field) && Enum.IsDefined(hit.Kind) && Enum.IsDefined(hit.Location.Kind) &&
            (_owner.FileSpace is not { } space || !space.Files.IsDefault && space.Files.Any(file =>
                file.DocumentId == hit.DocumentId && file.DocumentRevision == hit.Revision && file.Kind == hit.Kind && file.TrashedAt is null));

        private Result Row(RemoteDocumentSearchHit hit, long generation, string? number = null, string? summary = null)
        {
            var (type, glyph) = hit.Kind switch
            {
                DocumentKind.Workbook => ("表格", "\uE80A"),
                DocumentKind.Presentation => ("演示", "\uE7F8"),
                DocumentKind.Pdf => ("PDF", "\uEA90"),
                _ => ("文字", "\uE8A5")
            };
            string field = LocationLabel(hit.Location);
            string detail = $"{type}  ·  {field}  ·  修订 {hit.Revision}";
            return new(this, hit, glyph, detail, number, summary,
                new(() => { if (generation == _generation) _ = RequestAsync(hit); }));
        }
    }
}
