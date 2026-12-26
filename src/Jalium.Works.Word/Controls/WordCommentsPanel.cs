using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public enum WordCommentActionKind { Add, Reply, Locate, Resolve, Reopen, Reanchor }

public sealed record WordCommentAction(WordCommentActionKind Kind, Guid? ThreadId, string Author, string Body);

/// <summary>A themeable view for Word comment threads and their draft actions.</summary>
[TemplatePart(Name = "PART_CommentsSurface", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_CommentThreads", Type = typeof(ListBox))]
[TemplatePart(Name = "PART_CommentMessages", Type = typeof(ItemsControl))]
public sealed class WordCommentsPanel : Control
{
    private readonly CommentModel _model;

    static WordCommentsPanel() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WordCommentsPanel), new FrameworkPropertyMetadata(typeof(WordCommentsPanel)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CommentModel))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ThreadRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(MessageRow))]
    public WordCommentsPanel() => _model = new(this);

    public static readonly DependencyProperty ThreadsProperty = DependencyProperty.Register(nameof(Threads), typeof(IReadOnlyList<TextCommentThread>),
        typeof(WordCommentsPanel), new PropertyMetadata(null, (owner, _) => ((WordCommentsPanel)owner)._model.Refresh()));
    public static readonly DependencyProperty CanModifyProperty = DependencyProperty.Register(nameof(CanModify), typeof(bool),
        typeof(WordCommentsPanel), new PropertyMetadata(false, (owner, _) => ((WordCommentsPanel)owner)._model.Requery()));

    public IReadOnlyList<TextCommentThread>? Threads
    {
        get => (IReadOnlyList<TextCommentThread>?)GetValue(ThreadsProperty);
        set => SetValue(ThreadsProperty, value);
    }

    public bool CanModify { get => (bool)GetValue(CanModifyProperty)!; set => SetValue(CanModifyProperty, value); }
    public event EventHandler<WordCommentAction>? ActionRequested;
    public event EventHandler? Dismissed;

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_CommentsSurface") is FrameworkElement surface) surface.DataContext = _model;
    }

    internal void Select(Guid id) => _model.Selected = _model.Items.FirstOrDefault(item => item.Thread.Id == id);

    internal bool RevealSearchMessage(Guid id, Guid messageId)
    {
        if (_model.Selected?.Thread.Id != id && _model.Draft.Length != 0)
        {
            Message = "请先提交当前批注草稿，再定位匹配。";
            return false;
        }
        if (_model.Items.FirstOrDefault(item => item.Thread.Id == id) is not { } thread ||
            !thread.Thread.Messages.Any(message => message.Id == messageId)) return false;
        Message = "";
        _model.Selected = thread;
        var hit = _model.Highlight(messageId);
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (!IsVisible || !ReferenceEquals(_model.Selected, thread) || !_model.Messages.Contains(hit)) return;
            if (GetTemplateChild("PART_CommentThreads") is ListBox list) list.ScrollIntoView(thread);
            if (GetTemplateChild("PART_CommentMessages") is not ItemsControl messages) return;
            messages.UpdateLayout();
            if (messages.ItemContainerGenerator.ContainerFromItem(hit) is FrameworkElement item) item.BringIntoView();
        });
        return true;
    }

    internal void ClearDraft() => _model.Draft = "";

    internal string Message { set => _model.Status = value; }

    private sealed record ThreadRow(TextCommentThread Thread)
    {
        public string Author => Thread.Messages[0].Author;
        public string Snippet => Thread.Messages[0].Body.ReplaceLineEndings(" ");
        public string State => Thread.Resolved ? "已解决" : "待处理";
        public string Quote => Thread.Anchor.OriginalQuote;
        public string AnchorLabel => Thread.Anchor.State switch
        {
            TextCommentAnchorState.Edited => "锚点已随文字修改", TextCommentAnchorState.TextRemoved => "原选中文字已删除",
            TextCommentAnchorState.ParagraphRemoved => "原段落已删除", TextCommentAnchorState.Unmapped => "原文件中的位置无法确定",
            TextCommentAnchorState.AmbiguousEdit => "原文的修改位置无法确定",
            _ when Thread.Anchor.IsPoint => "段落中的插入点",
            _ when Thread.Anchor.End is not null => "跨段原文",
            _ => "锚定原文"
        };
    }

    private sealed record MessageRow(TextCommentMessage Message, bool IsMatch = false)
    {
        public string Author => Message.Author;
        public string Body => Message.Body;
        public Guid Id => Message.Id;
        public Visibility MatchVisibility => UiState.Visible(IsMatch);
        public Visibility ReplyVisibility => UiState.Visible(Message.ReplyTo.HasValue);
        public string Context => Message.ReplyTo.HasValue ? "匹配的回复" : "匹配的批注";
        public string Time => Message.CreatedAt is { } date ? date.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) : "时间未记录";
    }

    private sealed class CommentModel : Bindable
    {
        private readonly WordCommentsPanel _owner;
        private ThreadRow? _selected;
        private bool _draftNew;
        private string _author = "本机用户", _draft = "", _status = "";

        internal CommentModel(WordCommentsPanel owner)
        {
            _owner = owner;
            Close = new(() => owner.Dismissed?.Invoke(owner, EventArgs.Empty));
            New = new(() => { Selected = null; _draftNew = true; Draft = ""; Status = ""; NotifyState(); }, () => owner.CanModify);
            Send = new(() => Request(_draftNew ? WordCommentActionKind.Add : WordCommentActionKind.Reply),
                () => owner.CanModify && (_draftNew || Selected is not null) && !string.IsNullOrWhiteSpace(Draft) && !string.IsNullOrWhiteSpace(Author));
            Locate = new(() => Request(WordCommentActionKind.Locate), () => Selected?.Thread.Anchor.CanLocate == true);
            Resolve = new(() => Request(Selected?.Thread.Resolved == true ? WordCommentActionKind.Reopen : WordCommentActionKind.Resolve),
                () => owner.CanModify && Selected is not null && !string.IsNullOrWhiteSpace(Author));
            Reanchor = new(() => Request(WordCommentActionKind.Reanchor), () => owner.CanModify && Selected?.Thread.Anchor.CanLocate == false);
        }

        public ObservableCollection<ThreadRow> Items { get; } = [];
        public ObservableCollection<MessageRow> Messages { get; } = [];
        public WorksCommand Close { get; }
        public WorksCommand New { get; }
        public WorksCommand Send { get; }
        public WorksCommand Locate { get; }
        public WorksCommand Resolve { get; }
        public WorksCommand Reanchor { get; }
        public string Author { get => _author; set { if (Set(ref _author, value)) Requery(); } }
        public string Draft { get => _draft; set { if (Set(ref _draft, value)) Send.Requery(); } }
        public string Status { get => _status; set { if (Set(ref _status, value)) Notify(nameof(StatusVisibility)); } }
        public Visibility StatusVisibility => UiState.Visible(Status.Length > 0);
        public Visibility EmptyVisibility => UiState.Visible(Items.Count == 0);
        public string CountLabel => $"{Items.Count:N0} 条";
        public Visibility EditVisibility => UiState.Visible(_owner.CanModify);
        public Visibility DetailVisibility => UiState.Visible(Selected is not null);
        public Visibility DraftVisibility => UiState.Visible(_owner.CanModify && (_draftNew || Selected is not null));
        public Visibility ReanchorVisibility => UiState.Visible(_owner.CanModify && Selected?.Thread.Anchor.CanLocate == false);
        public Visibility LocateVisibility => UiState.Visible(Selected?.Thread.Anchor.CanLocate == true);
        public string SendLabel => _draftNew ? "添加批注" : "回复";
        public string ResolveLabel => Selected?.Thread.Resolved == true ? "重开" : "解决";
        public string DraftCaption => _draftNew ? "批注当前选区" : "回复所选线程";
        public string History => Selected?.Thread.History.LastOrDefault() is { } status
            ? $"{status.Author} · {status.At.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)}"
            : "";
        public Visibility HistoryVisibility => UiState.Visible(History.Length > 0);

        public ThreadRow? Selected
        {
            get => _selected;
            set
            {
                if (!Set(ref _selected, value)) return;
                if (value is not null) _draftNew = false;
                Messages.Clear();
                if (value is not null)
                    foreach (var message in value.Thread.Messages) Messages.Add(new(message));
                NotifyState();
            }
        }

        internal MessageRow Highlight(Guid messageId)
        {
            MessageRow? selected = null;
            for (int index = 0; index < Messages.Count; index++)
            {
                var row = Messages[index];
                bool match = row.Id == messageId;
                if (row.IsMatch != match) Messages[index] = row = row with { IsMatch = match };
                if (match) selected = row;
            }
            return selected ?? throw new InvalidOperationException("所选线程中找不到匹配的消息。");
        }

        internal void Refresh()
        {
            Guid? preserve = Selected?.Thread.Id;
            Items.Clear();
            if (_owner.Threads is { } threads)
                foreach (var thread in threads) Items.Add(new(thread));
            Selected = preserve is { } selected ? Items.FirstOrDefault(item => item.Thread.Id == selected) : null;
            Notify(nameof(EmptyVisibility));
            Notify(nameof(CountLabel));
            NotifyState();
        }

        internal void Requery()
        {
            New.Requery(); Send.Requery(); Locate.Requery(); Resolve.Requery(); Reanchor.Requery();
            Notify(nameof(DraftVisibility));
            Notify(nameof(EditVisibility));
            Notify(nameof(ReanchorVisibility));
        }

        private void NotifyState()
        {
            Notify(nameof(DetailVisibility)); Notify(nameof(LocateVisibility)); Notify(nameof(SendLabel)); Notify(nameof(ResolveLabel));
            Notify(nameof(DraftCaption)); Notify(nameof(History)); Notify(nameof(HistoryVisibility));
            Requery();
        }

        private void Request(WordCommentActionKind action) =>
            _owner.ActionRequested?.Invoke(_owner, new(action, Selected?.Thread.Id, Author, Draft));
    }
}
