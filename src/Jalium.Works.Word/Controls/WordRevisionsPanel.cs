using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public enum WordRevisionActionKind { ToggleTracking, Locate, Accept, Reject, Move }
public sealed record WordRevisionAction(WordRevisionActionKind Kind, ImmutableArray<Guid> Ids, string Author);

/// <summary>Provides review commands and a replaceable template for Word text revisions.</summary>
public sealed class WordRevisionsPanel : Control
{
    private readonly ReviewModel _model;

    static WordRevisionsPanel() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WordRevisionsPanel), new FrameworkPropertyMetadata(typeof(WordRevisionsPanel)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ReviewModel))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(RevisionRow))]
    public WordRevisionsPanel() => _model = new(this);

    public static readonly DependencyProperty DocumentProperty = DependencyProperty.Register(nameof(Document), typeof(TextDocument),
        typeof(WordRevisionsPanel), new PropertyMetadata(null, (owner, _) => ((WordRevisionsPanel)owner)._model.Refresh()));
    public static readonly DependencyProperty CanModifyProperty = DependencyProperty.Register(nameof(CanModify), typeof(bool),
        typeof(WordRevisionsPanel), new PropertyMetadata(false, (owner, _) => ((WordRevisionsPanel)owner)._model.Requery()));

    public TextDocument? Document { get => (TextDocument?)GetValue(DocumentProperty); set => SetValue(DocumentProperty, value); }
    public bool CanModify { get => (bool)GetValue(CanModifyProperty)!; set => SetValue(CanModifyProperty, value); }
    public event EventHandler<WordRevisionAction>? ActionRequested;
    public event EventHandler? Dismissed;

    internal string Author => _model.Author.Trim();
    internal string Status { set => _model.Status = value; }
    internal bool MovePending { set => _model.MovePending = value; }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_ReviewSurface") is FrameworkElement surface) surface.DataContext = _model;
    }

    private sealed record RevisionRow(TextRevision Item, string Excerpt)
    {
        public string Kind => Item.Kind switch
        {
            TextRevisionKind.Insertion => "插入", TextRevisionKind.Deletion => "删除", TextRevisionKind.Formatting => "字符格式",
            TextRevisionKind.MoveFrom => "移出", _ => "移入"
        };
        public string Author => Item.Author;
        public string Time => Item.At is { } timestamp ? timestamp.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) : "时间未记录";
    }

    private sealed class ReviewModel : Bindable
    {
        private readonly WordRevisionsPanel _owner;
        private RevisionRow? _selected;
        private string _author = "本机用户", _filter = "", _status = "";
        private bool _movePending;

        internal ReviewModel(WordRevisionsPanel owner)
        {
            _owner = owner;
            Close = new(() => owner.Dismissed?.Invoke(owner, EventArgs.Empty));
            ToggleTracking = new(() => Send(WordRevisionActionKind.ToggleTracking, []), () => owner.CanModify && ValidAuthor);
            Move = new(() => Send(WordRevisionActionKind.Move, []), () => owner.CanModify && IsTracking && ValidAuthor);
            Locate = new(() => SendSelected(WordRevisionActionKind.Locate), () => Selected is not null);
            Accept = new(() => SendSelected(WordRevisionActionKind.Accept), () => owner.CanModify && Selected is not null);
            Reject = new(() => SendSelected(WordRevisionActionKind.Reject), () => owner.CanModify && Selected is not null);
            AcceptList = new(() => Send(WordRevisionActionKind.Accept, Ids()), () => owner.CanModify && Items.Count > 0);
            RejectList = new(() => Send(WordRevisionActionKind.Reject, Ids()), () => owner.CanModify && Items.Count > 0);
        }

        public WorksCommand Close { get; }
        public WorksCommand Locate { get; }
        public WorksCommand ToggleTracking { get; }
        public WorksCommand Move { get; }
        public WorksCommand Accept { get; }
        public WorksCommand Reject { get; }
        public WorksCommand AcceptList { get; }
        public WorksCommand RejectList { get; }
        public ObservableCollection<RevisionRow> Items { get; } = [];
        public RevisionRow? Selected { get => _selected; set { if (Set(ref _selected, value)) Requery(); } }
        public bool IsTracking => _owner.Document?.TrackTextRevisions == true;
        public string TrackingText => IsTracking ? "正在追踪" : "追踪修订";
        public bool MovePending { get => _movePending; set { if (Set(ref _movePending, value)) Notify(nameof(MoveText)); } }
        public string MoveText => MovePending ? "移到当前插入点" : "记录选区移动";
        public string Filter { get => _filter; set { if (Set(ref _filter, value)) Refresh(); } }
        public string Author { get => _author; set { if (Set(ref _author, value)) Requery(); } }
        public string Status { get => _status; set { if (Set(ref _status, value)) Notify(nameof(StatusVisibility)); } }
        public Visibility StatusVisibility => UiState.Visible(Status.Length > 0);
        public Visibility EmptyVisibility => UiState.Visible(Items.Count == 0);
        public string Count => $"{Items.Count:N0} 条修订";
        private bool ValidAuthor => TextRevisions.IsAuthor(_owner.Author);

        internal void Refresh()
        {
            Guid? selected = Selected?.Item.Id;
            Items.Clear();
            if (_owner.Document is { } document && !document.Revisions.IsEmpty)
            {
                var paragraphs = TextComments.Paragraphs(document).ToDictionary(item => item.Id, item => item.Text);
                foreach (var item in document.Revisions.Where(item => item.Author.Contains(Filter.Trim(), StringComparison.CurrentCultureIgnoreCase)))
                {
                    string excerpt = item.Length == 0 ? TextRevisions.RunText(item.PreviousRuns) : paragraphs[item.ParagraphId].Substring(item.Start, item.Length);
                    if (excerpt.Length > 120) excerpt = excerpt[..(char.IsHighSurrogate(excerpt[119]) ? 119 : 120)] + "…";
                    Items.Add(new(item, excerpt.ReplaceLineEndings(" ").Replace('\t', ' ')));
                }
            }
            Selected = Items.FirstOrDefault(item => item.Item.Id == selected) ?? Items.FirstOrDefault();
            Notify(nameof(Count)); Notify(nameof(EmptyVisibility)); Notify(nameof(IsTracking)); Notify(nameof(TrackingText));
            Requery();
        }

        internal void Requery()
        {
            ToggleTracking.Requery(); Move.Requery(); Locate.Requery(); Accept.Requery(); Reject.Requery(); AcceptList.Requery(); RejectList.Requery();
        }

        private ImmutableArray<Guid> Ids() => Items.Select(row => row.Item.Id).ToImmutableArray();
        private void SendSelected(WordRevisionActionKind kind) { if (Selected is { } row) Send(kind, [row.Item.Id]); }
        private void Send(WordRevisionActionKind kind, ImmutableArray<Guid> ids) => _owner.ActionRequested?.Invoke(_owner, new(kind, ids, _owner.Author));
    }
}
