using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Sdk.UI;
using static Jalium.Works.Sdk.UI.UiState;

namespace Jalium.Works.Visio;

public sealed partial class VisioWorkspace
{
    /// <summary>Open a review preview without modifying the current diagram. The user decides which grants to allow.</summary>
    public void PreviewReview(DiagramDocument issued, DiagramDocument submitted)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        view.PreviewReview(issued, submitted);
    }

    private void FocusComment() => Dispatcher.BeginInvoke(() =>
    {
        if (disposed || !loaded || !view.ReviewOpen) return;
        UpdateLayout();
        (GetTemplateChild("PART_Comment") as TextBox)?.Focus();
    });

    private sealed record ThreadItem(string Name, string Header, string Text, string Replies, Visibility HasReplies,
        string Resolution, Visibility CanReply, WorksCommand Select, WorksCommand Reply, WorksCommand Resolve);

    private sealed partial class View
    {
        private DiagramDocument? initial, issued, submitted;
        private DiagramReviewPlan? reviewPlan;
        private bool reviewing, differences, positions;
        private string author = "我", commentText = "";
        private Guid? reply;
        private readonly HashSet<Guid> marked = [];
        public bool ReviewOpen => reviewing;
        public bool ShowDifferences => differences;
        public bool ShowThreads => !differences;
        public bool AllowPositions => positions;
        public Visibility ReviewPanel => Visible(reviewing);
        public Visibility ThreadsPanel => Visible(!differences);
        public Visibility DifferencePanel => Visible(differences);
        public Visibility PendingReview => Visible(reviewPlan is not null);
        public Visibility NoThreads => Visible(Threads.Length == 0);
        public Visibility NoDifferences => Visible(Differences.Length == 0);
        public Visibility CancelComment => Visible(commentText.Length > 0 || reply is not null);
        public Visibility PositionNotice => Visible(positions);
        public double ReviewWidth => compact ? 259 : 294;
        public string ReviewTitle => Scene is null ? "评审" : $"评审  ·  {Page.Comments.Count(x => x.ReplyTo is null && !x.Resolved)}";
        public string CommentAnchor => reply is not null ? "回复 · " + NameOf(Selected ?? pageId) :
            Selected is { } id ? "批注 · " + NameOf(id) : "页面批注";
        public string CommentAuthor { get => author; set { if (Set(ref author, value ?? "")) Notify(nameof(CanPost)); } }
        public string CommentText
        {
            get => commentText;
            set
            {
                if (!reviewing || !Ready || !Set(ref commentText, value ?? "")) return;
                Dirty = commentText.Length > 0;
                Message = Dirty ? "Ctrl + Enter 发布批注，Esc 取消" : "可为本页或选中的对象添加批注";
                StateChanged();
                Notify(nameof(CancelComment));
            }
        }
        public bool CanPost => Ready && reviewing && !differences && !string.IsNullOrWhiteSpace(commentText) &&
            !string.IsNullOrWhiteSpace(author);
        public bool CanMerge => Editable && reviewPlan is { CanApply: true } && reviewPlan.Draft.Revision == Document.Revision;
        public string DifferenceStatus { get; private set; } = "";
        public ThreadItem[] Threads { get; private set; } = [];
        public Choice[] Differences { get; private set; } = [];

        internal void OpenReview(bool show, bool compare = false)
        {
            if (!Guard()) return;
            ResetTool();
            reviewing = show;
            differences = compare;
            CancelPost();
            if (!show || !compare) ClearPlan();
            if (reviewing) SetInspector(false);
            ReadReview();
            Changed(nameof(ReviewOpen), nameof(ReviewPanel), nameof(ShowInspector), nameof(Inspector));
        }

        private void CancelPost()
        {
            reply = null;
            commentText = "";
            if (reviewing) Dirty = false;
            Changed(nameof(CommentText), nameof(CommentAnchor), nameof(CancelComment));
            StateChanged();
        }

        private void Post()
        {
            if (!CanPost) return;
            var target = Selected ?? pageId;
            Commit(() => VisioSdk.AddComment(Document, pageId, target, author.Trim(), commentText.Trim(),
                DateTimeOffset.UtcNow, reply), Selected, reply is null ? "已添加批注" : "已回复批注", allowDraft: true);
        }

        private void ResetReview()
        {
            ClearPlan();
            CancelPost();
            ReadReview();
        }

        private void ReadReview()
        {
            if (Scene is null) return;
            marked.Clear();
            Threads = [];
            Differences = [];
            if (reviewing)
            {
                if (differences) ReadDifferences();
                else
                {
                    var replies = Page.Comments.Where(c => c.ReplyTo is not null).ToLookup(c => c.ReplyTo!.Value);
                    var visible = Nodes.Concat(Lines).Select(node => node.Id).Append(pageId).ToHashSet();
                    Threads = Page.Comments.Where(c => c.ReplyTo is null && visible.Contains(c.TargetId))
                        .OrderBy(c => c.Resolved).ThenByDescending(c => c.CreatedUtc).Select(c =>
                        {
                            if (!c.Resolved) marked.Add(c.TargetId);
                            string details = string.Join("\n", replies[c.Id].OrderBy(note => note.CreatedUtc)
                                .Select(note => $"{note.Author} · {note.Text}"));
                            return new ThreadItem(NameOf(c.TargetId), $"{c.Author}   {c.CreatedUtc.ToLocalTime():MM-dd HH:mm}", c.Text,
                                details, Visible(details.Length > 0), c.Resolved ? "重新打开" : "解决", Visible(!c.Resolved),
                                new(() => LocateReview(c.TargetId)), new(() => ReplyTo(c)), new(() =>
                                    Commit(() => VisioSdk.SetCommentResolved(Document, pageId, c.Id, !c.Resolved),
                                        Selected, c.Resolved ? "已重新打开批注" : "已解决批注")));
                        }).ToArray();
                }
            }
            MarkObjects();
            Changed(nameof(Threads), nameof(Differences), nameof(ReviewTitle), nameof(CommentAnchor), nameof(CanPost),
                nameof(CanMerge), nameof(NoThreads), nameof(NoDifferences), nameof(ThreadsPanel), nameof(DifferencePanel),
                nameof(ShowDifferences), nameof(ShowThreads), nameof(DifferenceStatus), nameof(PendingReview),
                nameof(AllowPositions), nameof(PositionNotice));
        }

        private void MarkObjects()
        {
            foreach (var item in Nodes.Concat(Lines)) item.Marked = marked.Contains(item.Id);
        }

        private void LocateReview(Guid target)
        {
            if (!Guard()) return;
            Select(Nodes.Concat(Lines).Any(item => item.Id == target) ? target : null);
            CenterSelection();
        }

        private void ReplyTo(DiagramComment root)
        {
            if (!Guard()) return;
            LocateReview(root.TargetId);
            reply = root.Id;
            Changed(nameof(CommentAnchor), nameof(CancelComment));
            owner.FocusComment();
        }

        private void ClearPlan()
        {
            reviewPlan = null;
            issued = submitted = null;
            positions = false;
        }

        internal void PreviewReview(DiagramDocument baseline, DiagramDocument returned)
        {
            if (!Editable || Scene is null || !baseline.Pages.Any(p => p.Id == pageId))
                throw new InvalidOperationException("请切换到原绘图页并完成当前编辑。");
            var plan = VisioSdk.PlanReview(baseline, Document, returned, token: token);
            positions = false;
            issued = baseline;
            submitted = returned;
            reviewPlan = plan;
            OpenReview(true, true);
        }

        private void TogglePositions()
        {
            if (issued is null || submitted is null) return;
            var access = positions ? DiagramReviewAccess.CommentsOnly : DiagramReviewAccess.CommentsAndPositions;
            reviewPlan = VisioSdk.PlanReview(issued, Document, submitted, access, token);
            positions = !positions;
            ReadReview();
        }

        private void MergeReview()
        {
            if (!CanMerge || reviewPlan is null) return;
            var draft = reviewPlan.Draft;
            Commit(() => draft, Selected, $"已合并 {reviewPlan.Changes.Length} 项评审更改，可整体撤销");
        }

        private void ReadDifferences()
        {
            if (reviewPlan is { Conflicts.Length: > 0 } blocked)
            {
                Differences = blocked.Conflicts.Select(c =>
                    new Choice(c.Message, new(() => LocateReview(c.TargetId)), Detail: NameOf(c.TargetId))).ToArray();
                DifferenceStatus = $"{Differences.Length} 处冲突，尚未合并";
                marked.UnionWith(blocked.Conflicts.Select(c => c.TargetId));
                return;
            }
            var changes = reviewPlan?.Changes ?? (initial?.Pages.Any(page => page.Id == pageId) == true
                ? VisioSdk.ComparePage(initial, Document, pageId, token)
                : [new DiagramDifference(pageId, pageId, DiagramChangeKind.Added)]);
            Differences = changes.Select(d =>
            {
                string action = d.Kind switch
                {
                    DiagramChangeKind.Added => "新增", DiagramChangeKind.Removed => "移除",
                    DiagramChangeKind.Comment => "批注", DiagramChangeKind.Moved => "移动", _ => "修改"
                };
                string name = d.Kind == DiagramChangeKind.Removed ?
                    initial?.Pages.FirstOrDefault(p => p.Id == pageId)?.Shapes.FirstOrDefault(s => s.Id == d.TargetId)?.Label
                        ?? "已删除对象" : NameOf(d.TargetId);
                string detail = action;
                if (reviewPlan is { } plan)
                {
                    if (d.Kind == DiagramChangeKind.Moved)
                    {
                        var shape = plan.Draft.Pages.First(p => p.Id == pageId).Shapes.First(s => s.Id == d.TargetId);
                        detail += $" 到 ({shape.X:0.#}, {shape.Y:0.#})";
                    }
                    if (d.Kind == DiagramChangeKind.Comment)
                    {
                        var note = plan.Draft.Pages.First(p => p.Id == pageId).Comments
                            .FirstOrDefault(c => c.Id == d.CommentId);
                        if (note is not null) detail = $"{note.Author} · {note.Text}";
                    }
                }
                marked.Add(d.TargetId);
                return new Choice(detail, new(() => LocateReview(d.TargetId)), Detail: name);
            }).ToArray();
            DifferenceStatus = reviewPlan is null ? $"自打开以来  ·  {Differences.Length} 项变化" : $"合并预览  ·  {Differences.Length} 项";
        }

        private async void ChooseReview()
        {
            if (!Guard() || Window.GetWindow(owner) is not { } window) return;
            try
            {
                var picker = new Microsoft.Win32.OpenFileDialog { Title = "第 1 步 · 选择保留的评审原件", Filter = "图示|*.jdiagram" };
                if (picker.ShowDialog(window) != true) return;
                string first = picker.FileName;
                picker = new Microsoft.Win32.OpenFileDialog { Title = "第 2 步 · 选择对方返回的评审副本", Filter = "图示|*.jdiagram" };
                if (picker.ShowDialog(window) != true) return;
                Busy = true;
                StateChanged();
                var baseline = await VisioSdk.OpenAsync(first, token);
                var returned = await VisioSdk.OpenAsync(picker.FileName, token);
                token.ThrowIfCancellationRequested();
                Busy = false;
                PreviewReview(baseline.Current, returned.Current);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception e) when (Expected(e)) { Message = e.Message; }
            finally
            {
                Busy = false;
                if (!token.IsCancellationRequested) StateChanged();
            }
        }
    }
}
