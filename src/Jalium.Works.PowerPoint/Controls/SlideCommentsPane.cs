using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

/// <summary>A template-driven surface for presentation comment threads.</summary>
public sealed class SlideCommentsPane : Control
{
    private FrameworkElement? _surface;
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
        if (_surface is not null) _surface.DataContext = TemplateState;
    }

    internal void SetTemplateState(object? state)
    {
        SetValue(TemplateStatePropertyKey, state);
        if (_surface is not null) _surface.DataContext = state;
    }
}

public partial class PowerPointEditor
{
    private sealed class SlideCommentTools : Bindable
    {
        private readonly PowerPointEditor _owner;
        private bool _open;
        private int _scope;
        private Guid? _replyTo;
        private string _author = "本地审阅者", _body = "", _summary = "", _target = "";
        private CommentRow[] _rows = [];

        [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CommentRow))]
        [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(MessageRow))]
        internal SlideCommentTools(PowerPointEditor owner)
        {
            _owner = owner;
            Send = new(SendComment, () => owner.CanEdit && owner.CurrentSlide is not null &&
                !string.IsNullOrWhiteSpace(Body) && SlideComments.ValidText(Author.Trim(), SlideComments.MaximumAuthor) &&
                !string.IsNullOrWhiteSpace(Author));
            NewThread = new(() => { _replyTo = null; Refresh(); }, () => _replyTo is not null);
        }

        public bool IsOpen => _open;
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility EditorVisibility => UiState.Visible(_owner.CanEdit);
        public WorksCommand Send { get; }
        public WorksCommand NewThread { get; }
        public string[] Scopes { get; } = ["当前幻灯片", "所有幻灯片"];
        public int Scope
        {
            get => _scope;
            set
            {
                if (value is < 0 or > 1 || !Set(ref _scope, value)) return;
                _replyTo = null;
                Refresh();
            }
        }
        public string Author { get => _author; set { if (Set(ref _author, value)) Send.Requery(); } }
        public string Body { get => _body; set { if (Set(ref _body, value)) Send.Requery(); } }
        public string Summary { get => _summary; private set => Set(ref _summary, value); }
        public string Target { get => _target; private set => Set(ref _target, value); }
        public string SendLabel => _replyTo is null ? "添加批注" : "发送回复";
        public CommentRow[] Rows => _rows;
        public Visibility NewThreadVisibility => UiState.Visible(_replyTo is not null);

        internal void Open()
        {
            if (Set(ref _open, true, nameof(IsOpen))) Notify(nameof(Visibility));
            Refresh();
        }

        internal void Close(bool resetDraft = false)
        {
            if (Set(ref _open, false, nameof(IsOpen))) Notify(nameof(Visibility));
            if (resetDraft)
            {
                _replyTo = null;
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
            if (_replyTo is { } selected && !threads.Any(thread => thread.Id == selected)) _replyTo = null;
            int resolved = threads.Count(thread => thread.Resolved);
            Summary = threads.IsEmpty ? "暂无批注" : $"{threads.Length - resolved} 待处理 · {resolved} 已解决";
            _rows = threads.Select(thread =>
            {
                var anchor = thread.Anchor;
                bool hasSlide = slides.TryGetValue(anchor.SlideId, out var location);
                var targetShape = hasSlide && anchor.ObjectId is { } objectId
                    ? SlideObjectTree.All(location.slide.Objects).FirstOrDefault(item => item.Id == objectId) : null;
                string place = hasSlide ? $"第 {location.Number} 张" : "所在页已删除";
                if (anchor.ObjectId is not null)
                    place += targetShape is null ? " · 对象已移除" : " · " + ObjectCaption(targetShape, anchor.ObjectLabel);
                return new CommentRow(thread, place, anchor.ObjectLabel, _replyTo == thread.Id,
                    new(() => Locate(thread), () => hasSlide), new(() => { _replyTo = thread.Id; Refresh(); }, () => _owner.CanEdit),
                    new(() => Apply(new SetSlideCommentResolved(thread.Id, !thread.Resolved)), () => _owner.CanEdit),
                    new(() => Apply(new DeleteSlideComment(thread.Id)), () => _owner.CanEdit));
            }).ToArray();
            Target = _replyTo is { } threadId
                ? $"回复 {threads.First(thread => thread.Id == threadId).Messages[0].Author}"
                : _owner.SelectedObject is { } shape ? $"批注 · {ObjectCaption(shape, "")}" : "批注 · 当前幻灯片";
            Notify(nameof(Rows));
            Notify(nameof(SendLabel));
            Notify(nameof(EditorVisibility));
            Notify(nameof(NewThreadVisibility));
            Send.Requery();
            NewThread.Requery();
        }

        private void SendComment()
        {
            if (_owner.CurrentSlide is not { } slide) return;
            var message = PowerPointSdk.CommentMessage(Author, Body);
            DocumentEdit edit = _replyTo is { } threadId ? new ReplyToSlideComment(threadId, message)
                : new AddSlideComment(Guid.NewGuid(), slide.Id, _owner.SelectedObject?.Id, message);
            if (Apply(edit)) Body = "";
        }

        private bool Apply(DocumentEdit edit) => _owner.TryCommitInput() && _owner.Execute(edit);

        private void Locate(SlideCommentThread thread)
        {
            if (!_owner.TryCommitInput()) return;
            _owner.Select(thread.Anchor.SlideId);
            if (_owner.CurrentSlide is not { } slide || slide.Id != thread.Anchor.SlideId) return;
            _owner._picked = thread.Anchor.ObjectId is { } id ? SlideObjectTree.RootOf(slide.Objects, id) : null;
            _owner.UpdateStage(refreshThumbnails: false);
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

        public sealed class CommentRow(SlideCommentThread thread, string place, string originalLabel, bool selected,
            WorksCommand locate, WorksCommand reply, WorksCommand resolve, WorksCommand delete)
        {
            public string Place => place;
            public string OriginalLabel => originalLabel;
            public string State => thread.Resolved ? "已解决" : "待处理";
            public string ResolveLabel => thread.Resolved ? "重新打开" : "解决";
            public bool Selected => selected;
            public MessageRow[] Messages { get; } = thread.Messages.Select(message =>
                new MessageRow(message.Author, message.Body, message.CreatedAt?.ToLocalTime().ToString("MM-dd HH:mm") ?? "")).ToArray();
            public WorksCommand Locate => locate;
            public WorksCommand Reply => reply;
            public WorksCommand Resolve => resolve;
            public WorksCommand Delete => delete;
        }

        public sealed record MessageRow(string Author, string Body, string Date);
    }
}
