using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Word;

public sealed record WordVersionReviewAction(WordVersionReviewCommand Command);
public enum WordVersionReviewCommand { Close, SelectOriginal, SelectIncoming, Review, OpenOriginal, OpenCurrent, OpenIncoming, OpenResult }

/// <summary>A templateable pane for comparing and merging Word versions.</summary>
public sealed class WordVersionReviewPane : Control
{
    private readonly ReviewView _view;

    static WordVersionReviewPane() =>
        DefaultStyleKeyProperty.OverrideMetadata(typeof(WordVersionReviewPane), new FrameworkPropertyMetadata(typeof(WordVersionReviewPane)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ReviewView))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ReviewRow))]
    public WordVersionReviewPane() => _view = new(this);

    public event EventHandler<WordVersionReviewAction>? ActionRequested;

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_VersionReviewSurface") is FrameworkElement surface) surface.DataContext = _view;
    }

    internal string Status { set => _view.Status = value; }
    internal bool IsMerge => _view.IsMerge;
    internal WordReviewFragment? OriginalLocation => _view.Selected?.Original;
    internal WordReviewFragment? CurrentLocation => _view.Selected?.Current;
    internal WordReviewFragment? IncomingLocation => _view.Selected?.Incoming;
    internal ImmutableDictionary<Guid, WordReviewDecision> Decisions => _view.Decisions.ToImmutableDictionary();
    internal void SetInputs(string? original, string? incoming) => _view.SetInputs(original, incoming);
    internal void SetBusy(bool busy) => _view.SetBusy(busy);
    internal void SetComparison(WordVersionComparison comparison) => _view.SetComparison(comparison);
    internal void SetMerge(WordVersionMerge merge) => _view.SetMerge(merge);

    private sealed record ReviewRow(Guid? Conflict, WordReviewPart Part, string Location, string Detail,
        WordReviewFragment? Original, WordReviewFragment? Current, WordReviewFragment? Incoming)
    {
        public string Category => Part switch
        {
            WordReviewPart.Text => "文字", WordReviewPart.CharacterFormat => "字符格式",
            WordReviewPart.ParagraphFormat => "段落格式", WordReviewPart.ParagraphStructure => "段落结构", WordReviewPart.SectionFormat => "分节版式", WordReviewPart.SectionStructure => "分节符",
            WordReviewPart.TableStructure => "表格结构", WordReviewPart.TableFormat => "表格格式", WordReviewPart.Comment => "批注", _ => "文档版式"
        };
    }

    private sealed class ReviewView : Bindable
    {
        private readonly WordVersionReviewPane _owner;
        private ReviewRow? _selected;
        private string? _original, _incoming;
        private string _status = "";
        private bool _busy, _merge, _hasResult;

        internal ReviewView(WordVersionReviewPane owner)
        {
            _owner = owner;
            Switch = new(value =>
            {
                if (value is not string mode || !Set(ref _merge, mode == "Merge", nameof(IsMerge))) return;
                ClearResult();
                Notify(nameof(IsCompare)); Notify(nameof(IncomingVisibility)); Notify(nameof(OriginalLabel)); Notify(nameof(ReviewLabel)); Notify(nameof(ReviewBasis));
            }, _ => !_busy);
            Close = new(() => Send(WordVersionReviewCommand.Close));
            SelectOriginal = new(() => Send(WordVersionReviewCommand.SelectOriginal), () => !_busy);
            SelectIncoming = new(() => Send(WordVersionReviewCommand.SelectIncoming), () => !_busy && IsMerge);
            Run = new(() => Send(WordVersionReviewCommand.Review), () => !_busy && _original is not null && (!IsMerge || _incoming is not null));
            OpenOriginal = new(() => Send(WordVersionReviewCommand.OpenOriginal), () => !_busy && _hasResult);
            OpenCurrent = new(() => Send(WordVersionReviewCommand.OpenCurrent), () => !_busy && _hasResult && IsMerge);
            OpenIncoming = new(() => Send(WordVersionReviewCommand.OpenIncoming), () => !_busy && _hasResult);
            OpenResult = new(() => Send(WordVersionReviewCommand.OpenResult), () => !_busy && _hasResult && Pending == 0);
            Decide = new(value =>
            {
                if (Selected?.Conflict is not { } id || value is not string name || !Enum.TryParse<WordReviewDecision>(name, out var choice)) return;
                Decisions[id] = choice;
                Requery();
            }, _ => !_busy && Selected?.Conflict is not null);
        }

        public IReadOnlyList<ReviewRow> Rows { get; private set; } = [];
        public Dictionary<Guid, WordReviewDecision> Decisions { get; } = [];
        public WorksCommand Switch { get; }
        public WorksCommand Close { get; }
        public WorksCommand SelectOriginal { get; }
        public WorksCommand SelectIncoming { get; }
        public WorksCommand Run { get; }
        public WorksCommand OpenOriginal { get; }
        public WorksCommand OpenCurrent { get; }
        public WorksCommand OpenIncoming { get; }
        public WorksCommand OpenResult { get; }
        public WorksCommand Decide { get; }
        public bool IsMerge => _merge;
        public bool IsCompare => !_merge;
        public Visibility IncomingVisibility => UiState.Visible(IsMerge);
        public Visibility ResultVisibility => UiState.Visible(_hasResult);
        public Visibility DetailVisibility => UiState.Visible(Selected is not null);
        public Visibility ConflictVisibility => UiState.Visible(Selected?.Conflict is not null);
        public Visibility StatusVisibility => UiState.Visible(Status.Length != 0);
        public string OriginalLabel => IsMerge ? "共同原稿" : "原稿";
        public string ReviewBasis => IsMerge ? "当前文档作为本方审阅稿" : "当前文档作为修订稿";
        public string OriginalFile => _original ?? "选择原稿…";
        public string IncomingFile => _incoming ?? "选择另一版…";
        public string ReviewLabel => IsMerge ? "核对合并" : "开始比较";
        public string ResultLabel => IsMerge ? "打开合并结果" : "打开比较结果";
        public string IncomingLabel => IsMerge ? "查看另一版" : "查看修订稿";
        public string CurrentDetail => Selected?.Current?.Summary ?? Selected?.Original?.Summary ?? "该位置不存在";
        public string IncomingDetail => Selected?.Incoming?.Summary ?? "该位置不存在";
        public string CurrentDetailLabel => IsMerge ? "本方" : "原稿";
        public string IncomingDetailLabel => IsMerge ? "另一版" : "修订稿";
        private int Pending => Rows.Count(row => row.Conflict is { } id && !Decisions.ContainsKey(id));
        public string Count => IsMerge ? $"{Rows.Count} 处冲突 · {Pending} 处待处理" : $"{Rows.Count} 处差异";
        public bool PreferCurrent => Selected?.Conflict is { } id && Decisions.TryGetValue(id, out var choice) && choice == WordReviewDecision.KeepCurrent;
        public bool PreferIncoming => Selected?.Conflict is { } id && Decisions.TryGetValue(id, out var choice) && choice == WordReviewDecision.UseIncoming;
        public bool PreserveBoth => Selected?.Conflict is { } id && Decisions.TryGetValue(id, out var choice) && choice == WordReviewDecision.KeepBoth;

        public ReviewRow? Selected
        {
            get => _selected;
            set { if (Set(ref _selected, value)) Requery(); }
        }

        public string Status { get => _status; set { if (Set(ref _status, value)) Notify(nameof(StatusVisibility)); } }

        internal void SetInputs(string? original, string? incoming)
        {
            _original = original;
            _incoming = incoming;
            Notify(nameof(OriginalFile)); Notify(nameof(IncomingFile));
            ClearResult();
        }

        internal void SetBusy(bool busy) { _busy = busy; Requery(); }

        internal void SetComparison(WordVersionComparison comparison)
        {
            ClearResult();
            Rows = [.. comparison.Changes.Select(change =>
            {
                var location = change.Revised?.Location ?? change.Original?.Location ?? "文档";
                string detail = change.HasRevision ? "可在修订窗格接受或拒绝" : change.Kind switch
                {
                    Jalium.Works.Sdk.DocumentChangeKind.Added => "新增", Jalium.Works.Sdk.DocumentChangeKind.Removed => "删除",
                    Jalium.Works.Sdk.DocumentChangeKind.Moved => "移动", _ => "属性或内容变化"
                };
                return new ReviewRow(null, change.Part, location, detail, change.Original, null, change.Revised);
            })];
            Finish();
        }

        internal void SetMerge(WordVersionMerge merge)
        {
            ClearResult();
            Rows = [.. merge.Conflicts.Select(conflict =>
                new ReviewRow(conflict.Id, conflict.Part, conflict.Location, "", conflict.Baseline, conflict.Current, conflict.Incoming))];
            Finish();
        }

        private void Finish()
        {
            _hasResult = true;
            Notify(nameof(Rows));
            Selected = Rows.FirstOrDefault();
            Notify(nameof(ResultVisibility));
            Requery();
        }

        private void ClearResult()
        {
            _hasResult = false;
            Decisions.Clear();
            Rows = [];
            Notify(nameof(Rows));
            Selected = null;
            Status = "";
            Notify(nameof(ResultVisibility)); Notify(nameof(ResultLabel)); Notify(nameof(IncomingLabel));
            Requery();
        }

        private void Requery()
        {
            Switch.Requery(); SelectOriginal.Requery(); SelectIncoming.Requery(); Run.Requery(); OpenOriginal.Requery();
            OpenCurrent.Requery(); OpenIncoming.Requery(); OpenResult.Requery(); Decide.Requery();
            Notify(nameof(Count)); Notify(nameof(DetailVisibility)); Notify(nameof(ConflictVisibility)); Notify(nameof(CurrentDetail));
            Notify(nameof(IncomingDetail)); Notify(nameof(CurrentDetailLabel)); Notify(nameof(IncomingDetailLabel));
            Notify(nameof(PreferCurrent)); Notify(nameof(PreferIncoming)); Notify(nameof(PreserveBoth));
        }

        private void Send(WordVersionReviewCommand command) => _owner.ActionRequested?.Invoke(_owner, new(command));
    }
}
