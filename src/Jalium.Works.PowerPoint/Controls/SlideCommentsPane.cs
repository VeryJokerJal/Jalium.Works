using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

internal interface ISlideCommentComposer
{
    WorksCommand Send { get; }
    WorksCommand NewThread { get; }
}

/// <summary>A template-driven surface for presentation comment threads.</summary>
[TemplatePart(Name = "PART_CommentsSurface", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_CommentBody", Type = typeof(TextBox))]
[TemplatePart(Name = "PART_CommentThreads", Type = typeof(ListBox))]
public sealed class SlideCommentsPane : Control
{
    private FrameworkElement? _surface;
    private TextBox? _composer;
    private static readonly DependencyPropertyKey TemplateStatePropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(TemplateState), typeof(object), typeof(SlideCommentsPane), new PropertyMetadata(null));
    public static readonly DependencyProperty TemplateStateProperty = TemplateStatePropertyKey.DependencyProperty;
    public object? TemplateState => GetValue(TemplateStateProperty);

    static SlideCommentsPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(SlideCommentsPane),
        new FrameworkPropertyMetadata(typeof(SlideCommentsPane)));

    public override void OnApplyTemplate()
    {
        _surface?.ClearValue(DataContextProperty);
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_CommentsSurface") as FrameworkElement;
        _composer = GetTemplateChild("PART_CommentBody") as TextBox;
        if (_surface is not null) _surface.DataContext = TemplateState;
    }

    internal void FocusComposer() => _composer?.Focus();

    internal void RevealMessage(object row, object message) => Dispatcher.BeginInvoke(() =>
    {
        if (GetTemplateChild("PART_CommentThreads") is not ListBox { IsVisible: true } list || !list.Items.Contains(row)) return;
        list.ScrollIntoView(row);
        list.UpdateLayout();
        if (list.ItemContainerGenerator.ContainerFromItem(row) is FrameworkElement container)
            FindMessage(container)?.BringIntoView();

        FrameworkElement? FindMessage(DependencyObject node)
        {
            if (node is FrameworkElement element && ReferenceEquals(element.DataContext, message)) return element;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                if (VisualTreeHelper.GetChild(node, i) is { } child && FindMessage(child) is { } result) return result;
            return null;
        }
    });

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled || _composer?.IsKeyboardFocusWithin != true || TemplateState is not ISlideCommentComposer editor) return;
        if (e.Key == Key.Enter && e.KeyboardModifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            editor.Send.Execute(null);
        }
        else if (e.Key == Key.Escape && e.KeyboardModifiers == ModifierKeys.None && editor.NewThread.CanExecute(null))
        {
            e.Handled = true;
            editor.NewThread.Execute(null);
        }
    }

    internal void SetTemplateState(object? state)
    {
        SetValue(TemplateStatePropertyKey, state);
        if (_surface is not null) _surface.DataContext = state;
    }
}

public partial class PowerPointEditor
{
    private sealed class SlideCommentTools : Bindable, ISlideCommentComposer
    {
        private readonly PowerPointEditor _owner;
        private bool _open;
        private int _scope;
        private Guid? _replyThread, _replyTo, _searchHit;
        private (Guid Slide, Guid Shape, SlideCommentTextRange Range)? _textTarget;
        private bool _pendingOnly;
        private string _author = "本地审阅者", _body = "", _summary = "", _target = "";
        private CommentRow[] _rows = [];

        [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CommentRow))]
        [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(MessageRow))]
        internal SlideCommentTools(PowerPointEditor owner)
        {
            _owner = owner;
            Send = new(SendComment, () => owner.CanEdit && owner.CurrentSlide is not null &&
                !string.IsNullOrWhiteSpace(Body) && SlideComments.ValidText(Author.Trim(), SlideComments.MaximumAuthor) &&
                !string.IsNullOrWhiteSpace(Author) && HasCurrentTarget);
            NewThread = new(() => SelectReply(null, null), () => _replyThread is not null || _textTarget is not null);
            TogglePending = new(() =>
            {
                _pendingOnly = !_pendingOnly;
                Notify(nameof(PendingOnly));
                Refresh();
            });
        }

        public bool IsOpen => _open;
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility EditorVisibility => UiState.Visible(_owner.CanEdit);
        public WorksCommand Send { get; }
        public WorksCommand NewThread { get; }
        public WorksCommand Dismiss => _owner._tools.ToggleCommentsCommand;
        public WorksCommand TogglePending { get; }
        public bool PendingOnly => _pendingOnly;
        public Visibility EmptyVisibility => UiState.Visible(_rows.Length == 0);
        public string EmptyHint => _pendingOnly ? "没有待处理的批注" : _owner.CanEdit
            ? "选中对象或幻灯片，在下方写批注。" : "此范围内暂无批注。";
        public string[] Scopes { get; } = ["当前幻灯片", "所有幻灯片"];
        public int Scope
        {
            get => _scope;
            set
            {
                if (value is < 0 or > 1 || !Set(ref _scope, value)) return;
                Refresh();
            }
        }
        public string Author { get => _author; set { if (Set(ref _author, value)) Send.Requery(); } }
        public string Body { get => _body; set { if (Set(ref _body, value)) Send.Requery(); } }
        public string Summary { get => _summary; private set => Set(ref _summary, value); }
        public string Target { get => _target; private set => Set(ref _target, value); }
        public string SendLabel => _replyThread is null ? "添加批注" : "发送回复";
        public CommentRow[] Rows => _rows;
        public string CancelLabel => _textTarget is null ? "取消回复" : "取消引用";
        public Visibility NewThreadVisibility => UiState.Visible(_replyThread is not null || _textTarget is not null);
        private bool HasCurrentTarget => _textTarget is not { } target ||
            _owner.CurrentSlide?.Id == target.Slide && _owner.SelectedObject is { } shape && shape.Id == target.Shape &&
            target.Range.Matches(shape);

        internal void StartTextComment(Guid slide, Guid shape, SlideCommentTextRange range)
        {
            if (!IsOpen) return;
            _replyThread = _replyTo = null;
            _textTarget = (slide, shape, range);
            Refresh();
            _owner.Dispatcher.BeginInvoke(() =>
            {
                if (IsOpen && _textTarget is not null) _owner._commentsPane?.FocusComposer();
            });
        }

        internal void Open()
        {
            if (Set(ref _open, true, nameof(IsOpen))) Notify(nameof(Visibility));
            Refresh();
        }

        internal void Close(bool resetDraft = false)
        {
            _searchHit = null;
            if (Set(ref _open, false, nameof(IsOpen))) Notify(nameof(Visibility));
            if (resetDraft)
            {
                _replyThread = _replyTo = null;
                _textTarget = null;
                if (Set(ref _pendingOnly, false, nameof(PendingOnly))) Notify(nameof(EmptyHint));
                Set(ref _scope, 0, nameof(Scope));
                Body = "";
                _rows = [];
                Notify(nameof(Rows));
            }
        }

        internal void Refresh()
        {
            if (!IsOpen || _owner._document is not { } deck || _owner.CurrentSlide is not { } current) return;
            var slides = deck.Slides.Select((slide, index) => (slide, Number: index + 1)).ToDictionary(item => item.slide.Id);
            var threads = Scope == 0 ? deck.CommentThreads.Where(item => item.Anchor.SlideId == current.Id).ToImmutableArray() : deck.CommentThreads;
            int resolved = threads.Count(thread => thread.Resolved);
            Summary = threads.IsEmpty ? "暂无批注" : $"{threads.Length - resolved} 待处理 · {resolved} 已解决";
            if (_pendingOnly) threads = [.. threads.Where(thread => !thread.Resolved)];
            var recipient = _replyThread is { } selected
                ? threads.FirstOrDefault(thread => thread.Id == selected)?.Messages.FirstOrDefault(message => message.Id == _replyTo)
                : null;
            if (recipient is null) _replyThread = _replyTo = null;
            _rows = threads.Select(thread =>
            {
                var anchor = thread.Anchor;
                bool hasSlide = slides.TryGetValue(anchor.SlideId, out var location);
                var targetShape = hasSlide && anchor.ObjectId is { } objectId
                    ? SlideObjectTree.All(location.slide.Objects).FirstOrDefault(item => item.Id == objectId) : null;
                string place = hasSlide ? $"第 {location.Number} 张" : "所在页已删除";
                if (anchor.ObjectId is not null)
                    place += targetShape is null ? " · 对象已移除" : anchor.TextRange is { } range
                        ? (range.Matches(targetShape) ? " · " : " · 原文已变 ") + Quote(range)
                        : " · " + ObjectCaption(targetShape, anchor.ObjectLabel);
                var messages = thread.Messages.ToDictionary(message => message.Id);
                var rows = thread.Messages.Select(message =>
                {
                    var quoted = message.ReplyTo is { } parent && parent != thread.Messages[0].Id ? messages.GetValueOrDefault(parent) : null;
                    return new MessageRow(message, quoted, _replyTo == message.Id, _searchHit == message.Id,
                        new(() => SelectReply(thread.Id, message.Id), () => _owner.CanEdit));
                }).ToArray();
                return new CommentRow(thread, place, rows, rows[0].Selected,
                    new(() => Locate(thread), () => hasSlide), rows[0].Reply,
                    new(() => Apply(new SetSlideCommentResolved(thread.Id, !thread.Resolved)), () => _owner.CanEdit),
                    new(() => Apply(new DeleteSlideComment(thread.Id)), () => _owner.CanEdit));
            }).ToArray();
            Target = recipient is not null ? $"回复 {recipient.Author}" :
                _textTarget is { } pinned ? (HasCurrentTarget ? "批注 " : "选区已变 ") + Quote(pinned.Range) :
                _owner.SelectedObject is { } shape ? $"批注 · {ObjectCaption(shape, "")}" : "批注 · 当前幻灯片";
            Notify(nameof(Rows));
            Notify(nameof(EmptyVisibility));
            Notify(nameof(EmptyHint));
            Notify(nameof(SendLabel));
            Notify(nameof(CancelLabel));
            Notify(nameof(EditorVisibility));
            Notify(nameof(NewThreadVisibility));
            Send.Requery();
            NewThread.Requery();
        }

        internal bool Reveal(SlideSearchComment hit)
        {
            if (!IsOpen) return false;
            if (hit.AnchorState == SlideCommentAnchorState.SlideRemoved) Set(ref _scope, 1, nameof(Scope));
            if (hit.Resolved) Set(ref _pendingOnly, false, nameof(PendingOnly));
            _searchHit = hit.MessageId;
            Refresh();
            if (_rows.FirstOrDefault(row => row.Id == hit.ThreadId) is not { } thread ||
                thread.Messages.FirstOrDefault(row => row.Id == hit.MessageId) is not { } message)
            {
                _searchHit = null;
                return false;
            }
            _owner._commentsPane?.RevealMessage(thread, message);
            return true;
        }

        internal void ClearSearchHit()
        {
            if (_searchHit is null) return;
            _searchHit = null;
            Refresh();
        }

        private void SelectReply(Guid? thread, Guid? message)
        {
            _textTarget = null;
            _replyThread = thread;
            _replyTo = message;
            Refresh();
            _owner._commentsPane?.FocusComposer();
        }

        private void SendComment()
        {
            if (!_owner.TryCommitInput() || !HasCurrentTarget || _owner.CurrentSlide is not { } slide) return;
            var message = PowerPointSdk.CommentMessage(Author, Body);
            DocumentEdit edit = _replyThread is { } threadId ? new ReplyToSlideComment(threadId, message with { ReplyTo = _replyTo })
                : new AddSlideComment(Guid.NewGuid(), slide.Id, _owner.SelectedObject?.Id, message) { TextRange = _textTarget?.Range };
            if (!_owner.Execute(edit)) return;
            Body = "";
            if (_replyThread is not null || _textTarget is not null) SelectReply(null, null);
        }

        private bool Apply(DocumentEdit edit) => _owner.TryCommitInput() && _owner.Execute(edit);

        private void Locate(SlideCommentThread thread)
        {
            if (!_owner.TryCommitInput()) return;
            _owner.Select(thread.Anchor.SlideId);
            if (_owner.CurrentSlide is not { } slide || slide.Id != thread.Anchor.SlideId) return;
            _owner._picked = thread.Anchor.ObjectId is { } id ? SlideObjectTree.RootOf(slide.Objects, id) : null;
            _owner.UpdateStage(refreshThumbnails: false);
            if (thread.Anchor.TextRange is not { } range || _owner.SelectedObject is not { } shape || shape.Id != thread.Anchor.ObjectId) return;
            if (!range.Matches(shape))
            {
                _owner.Report?.Invoke("原文已变更，已定位到原来的对象。");
                return;
            }
            if (_owner.SelectedRichTextTarget && _owner._richTextPane is not null)
            {
                _owner.ToggleRichTextPane();
                _owner._tools.RichText.SelectQuote(range);
            }
        }

        private static string Quote(SlideCommentTextRange range)
        {
            if (range.Length == 0) return "文字插入点";
            string value = range.Quote.ReplaceLineEndings(" ");
            int end = Math.Min(value.Length, 64);
            if (char.IsHighSurrogate(value[end - 1])) end--;
            return "「" + value[..end] + (end < value.Length ? "…" : "") + "」";
        }

        private static string ObjectCaption(SlideObject item, string fallback)
        {
            if (!string.IsNullOrWhiteSpace(fallback)) return fallback;
            string label = item.Text.Length > 0 ? item.Text : item.AlternateText;
            if (label.Length > 0)
            {
                int end = label.AsSpan().IndexOfAny('\r', '\n');
                int length = Math.Min(28, end >= 0 ? end : label.Length);
                if (length > 0 && char.IsHighSurrogate(label[length - 1])) length--;
                if (length > 0) return label[..length] + (length < label.Length ? "…" : "");
            }
            return item.Kind switch
            {
                SlideObjectKind.Text => "文本框", SlideObjectKind.Image => "图片", SlideObjectKind.Table => "表格", _ => "形状"
            };
        }

        public sealed class CommentRow(SlideCommentThread thread, string place, MessageRow[] messages, bool selected,
            WorksCommand locate, WorksCommand reply, WorksCommand resolve, WorksCommand delete)
        {
            public Guid Id => thread.Id;
            public string Place => place;
            public string State => thread.Resolved ? "已解决" : "待处理";
            public Visibility PendingVisibility => UiState.Visible(!thread.Resolved);
            public Visibility ResolvedVisibility => UiState.Visible(thread.Resolved);
            public Visibility ManageVisibility => UiState.Visible(Reply.CanExecute(null));
            public string ResolveLabel => thread.Resolved ? "重新打开" : "解决";
            public bool Selected => selected;
            public MessageRow[] Messages => messages;
            public WorksCommand Locate => locate;
            public WorksCommand Reply => reply;
            public WorksCommand Resolve => resolve;
            public WorksCommand Delete => delete;
        }

        public sealed class MessageRow(SlideCommentMessage message, SlideCommentMessage? quoted, bool selected, bool searchHit,
            WorksCommand reply)
        {
            private readonly DateTimeOffset? _time = message.CreatedAt?.ToLocalTime();
            public Guid Id => message.Id;
            public Visibility SearchHitVisibility => UiState.Visible(searchHit);
            public string Author => message.Author;
            public string Body => message.Body;
            public string Initial => StringInfo.GetNextTextElement(string.IsNullOrEmpty(message.Initials) ? message.Author : message.Initials);
            public string Date => _time?.ToString(_time.Value.Date == DateTime.Today ? "t" : "g", CultureInfo.CurrentCulture) ?? "";
            public string Timestamp => _time?.ToString("f", CultureInfo.CurrentCulture) ?? "";
            public string QuotedText => quoted is null ? "" : $"{quoted.Author}　{quoted.Body}";
            public string ReplyName => $"回复 {message.Author} 的消息";
            public bool Selected => selected;
            public Visibility RootVisibility => UiState.Visible(message.ReplyTo is null);
            public Visibility ReplyVisibility => UiState.Visible(message.ReplyTo is not null);
            public Visibility ReplyActionVisibility => UiState.Visible(message.ReplyTo is not null && Reply.CanExecute(null));
            public string MatchLabel => message.ReplyTo.HasValue ? "匹配的回复" : "匹配的批注";
            public Visibility QuoteVisibility => UiState.Visible(quoted is not null);
            public WorksCommand Reply => reply;
        }
    }
}
