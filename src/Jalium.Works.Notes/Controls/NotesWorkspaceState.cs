using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Notes;

public sealed partial class NotesWorkspace
{
    private sealed record NavigationRow(NotesNode Node, int Depth, bool Locked, bool Protected)
    {
        public string Title => Node.Title;
        public Thickness Indent => new(8 + 13 * Depth, 4, 4, 4);
        public string State => Locked ? "已锁定" : Protected ? "已解锁" : "";
        public string Icon => Locked ? "\uE72E" : Node.Kind switch { NotesNodeKind.Notebook => "\uE82D", NotesNodeKind.SectionGroup => "\uE8B7", NotesNodeKind.Section => "\uE8A5", _ => "\uE7C3" };
        public override string ToString() => Title;
    }

    private sealed record SearchRow(NotesHit Hit, string PageTitle)
    {
        public string Excerpt => Hit.Excerpt;
        public string Location => $"{PageTitle} · " + (Hit.Kind switch
        {
            NotesSearchKind.Tag => "标签", NotesSearchKind.Ocr => $"OCR 第 {Hit.SourcePage ?? 1} 页",
            NotesSearchKind.TimeNote => $"录音笔记 {Hit.StartsAt:mm\\:ss\\.f}",
            NotesSearchKind.Transcript => $"转录 {Hit.StartsAt:mm\\:ss\\.f}", NotesSearchKind.TableCell => "表格", _ => "笔记"
        });
        public override string ToString() => Excerpt;
    }

    private sealed partial class WorkspaceState : Bindable, IDisposable
    {
        private readonly NotesWorkspace _owner;
        private ImmutableArray<CardState> _cards = [];
        private NavigationRow[] _navigation = [];
        private SearchRow[] _hits = [];
        private NotesNode[] _destinations = [];
        private Guid? _pageId;
        private NavigationRow? _selected;
        private SearchRow? _searchHit;
        private CardState? _currentCard;
        private double _zoom = 1;
        private bool _refreshing, _committingForSave;
        private int _newKind = 3, _moveIndex = -1;
        private string _query = "", _pageTitle = "", _rename = "", _tag = "", _status = "正在读取笔记…";

        internal WorkspaceState(NotesWorkspace owner)
        {
            _owner = owner;
            Library = new(parameter => OnLibraryAction(parameter as string ?? ""));
            NewNode = new(() => CreateNode(), () => Session is not null);
            RenameNode = new(Rename, () => _selected is not null && !string.IsNullOrWhiteSpace(NodeName));
            MovePage = new(MoveCurrentPage, () => _pageId.HasValue && _moveIndex >= 0 && _moveIndex < _destinations.Length);
            AddText = new(() => AddCard(NotesText.FromText(""), 330, 172), () => _pageId.HasValue);
            AddTable = new(() => AddCard(new NotesTable([["", ""], ["", ""], ["", ""]]), 330, 182), () => _pageId.HasValue);
            AddAttachment = new(() => _ = ImportAttachmentAsync(), () => _pageId.HasValue);
            Commit = new(() => _ = SaveAsync(), () => Session is not null);
            CopyPage = new(CopyText, () => _pageId.HasValue);
            CopyLink = new(CopyCurrentLink, () => _pageId.HasValue);
            ZoomIn = new(() => ChangeZoom(1), () => _zoom < 2.5);
            ZoomOut = new(() => ChangeZoom(-1), () => _zoom > .35);
            AddTag = new(TagCurrent, () => _currentCard is not null && !string.IsNullOrWhiteSpace(Tag));
            ToFront = new(() => Reorder(true), () => _currentCard is not null);
            ToBack = new(() => Reorder(false), () => _currentCard is not null);
            ClearSearch = new(() => Query = "", () => Query.Length != 0);
            EditCards = new(() => SetInkMode(InkCanvasEditingMode.None), CanUseInk);
            DrawInk = new(() => SetInkMode(InkCanvasEditingMode.Ink), CanUseInk);
            LassoInk = new(() => SetInkMode(InkCanvasEditingMode.Select), CanUseInk);
            EraseInk = new(() => SetInkMode(InkCanvasEditingMode.EraseByStroke), CanUseInk);
            RecognizeText = new(() => _ = _owner.RecognizeAsync(NotesInkRecognitionKind.Text), _owner.CanRecognize);
            RecognizeMath = new(() => _ = _owner.RecognizeAsync(NotesInkRecognitionKind.Mathematics), _owner.CanRecognize);
            CopyRecognition = new(() =>
            {
                if (Recognition?.Value is not { } value) return;
                Clipboard.SetText(value);
                Status = "已复制识别结果";
            }, () => Recognition is not null);
        }

        internal NotesSession? Session { get; private set; }
        internal double Zoom => _zoom;
        public WorksCommand NewNode { get; }
        public WorksCommand RenameNode { get; }
        public WorksCommand MovePage { get; }
        public WorksCommand AddText { get; }
        public WorksCommand AddTable { get; }
        public WorksCommand AddAttachment { get; }
        public WorksCommand Commit { get; }
        public WorksCommand CopyPage { get; }
        public WorksCommand CopyLink { get; }
        public WorksCommand ZoomIn { get; }
        public WorksCommand ZoomOut { get; }
        public WorksCommand AddTag { get; }
        public WorksCommand ToFront { get; }
        public WorksCommand ToBack { get; }
        public WorksCommand ClearSearch { get; }
        public IReadOnlyList<NavigationRow> Navigation => _navigation;
        public IReadOnlyList<SearchRow> SearchResults => _hits;
        public IReadOnlyList<CardState> Cards => _cards;
        public IReadOnlyList<string> MoveDestinations => _destinations.Select(node => node.Title).ToArray();
        public string ZoomLabel => _zoom.ToString("P0", CultureInfo.InvariantCulture);
        public string Status { get => _status; set { if (Set(ref _status, value)) Notify(nameof(BlankHint)); } }
        public string PageTitle
        {
            get => _pageTitle;
            set { if (Set(ref _pageTitle, value ?? "")) DraftChanged(); }
        }
        public string NodeName { get => _rename; set { if (Set(ref _rename, value ?? "")) RenameNode.Requery(); } }
        public string Tag { get => _tag; set { if (Set(ref _tag, value ?? "")) AddTag.Requery(); } }
        public int NewKind { get => _newKind; set => Set(ref _newKind, value); }
        public int MoveIndex { get => _moveIndex; set { if (Set(ref _moveIndex, value)) MovePage.Requery(); } }
        public double CanvasWidth => Math.Max(960, Math.Max(_inkRight * _zoom,
            _cards.Select(card => card.Left + card.Width).DefaultIfEmpty().Max()) + 128);
        public double CanvasHeight => Math.Max(730, Math.Max(_inkBottom * _zoom,
            _cards.Select(card => card.Top + card.Height).DefaultIfEmpty().Max()) + 128);
        public Visibility NavigationVisibility => UiState.Visible(_query.Length == 0);
        public Visibility SearchVisibility => UiState.Visible(_query.Length != 0);
        public Visibility SelectionVisibility => UiState.Visible(_currentCard is not null);
        public Visibility EmptyVisibility => UiState.Visible(_pageId.HasValue && _cards.IsEmpty && _ink.IsEmpty && IsEditingCards);
        public Visibility PageVisibility => UiState.Visible(_pageId.HasValue && !Browsing);
        public string SearchCount => _hits.Length == 0 ? "没有匹配的笔记" : $"{_hits.Length} 个匹配结果";
        public string SelectedTags => _currentCard is { } card ? string.Join("  ", card.Model.Tags.Select(tag => "#" + tag)) : "";
        public string PageTrail => Session is { } session && _pageId is { } page
            ? string.Join("  /  ", Ancestors(session.Snapshot, page).Skip(1).Reverse().Select(node => node.Title)) : "";
        public string Query
        {
            get => _query;
            set
            {
                if (!Set(ref _query, value ?? "")) return;
                Find();
                Notify(nameof(NavigationVisibility)); Notify(nameof(SearchVisibility)); ClearSearch.Requery();
            }
        }

        public NavigationRow? SelectedNode
        {
            get => _selected;
            set
            {
                if (_refreshing || PanelOpen || value is null || value == _selected) return;
                if (!CommitPending()) return;
                SelectNode(value.Node.Id);
                if (value.Node.Kind is NotesNodeKind.Page or NotesNodeKind.Section) Browse(false);
            }
        }

        public SearchRow? SearchHit
        {
            get => _searchHit;
            set
            {
                if (PanelOpen || value is null || value == _searchHit || !CommitPending()) return;
                var snapshot = Session?.Snapshot;
                if (snapshot is null || NotesSdk.ResolveTarget(snapshot, value.Hit.Target) is not { } target) return;
                Set(ref _searchHit, value);
                SelectNode(target.PageId, target.ObjectId);
                Browse(false);
                if (value.Hit.StartsAt.HasValue && _currentCard is { HasAudio: true } recording)
                    OpenVoicePanel(recording.Model.Id, value.Hit.ItemIndex);
                else if (value.Hit.Kind == NotesSearchKind.Text && value.Hit.ItemIndex is { } index &&
                    _currentCard is { Model.Content: NotesText body } text && index < body.Blocks.Length &&
                    body.Blocks[index].Text.AsSpan().Contains(Query.Trim(), StringComparison.OrdinalIgnoreCase))
                    text.FocusHit(index, value.Hit.Offset, Query.Trim().Length);
            }
        }

        internal void Attach(NotesSession session)
        {
            if (Session is not null)
            {
                Session.Changed -= OnChanged;
                if (!ReferenceEquals(Session, session)) Session.Dispose();
            }
            DisposeCards();
            Session = session;
            NeedsReview = false;
            ResetLibrary();
            Query = Tag = "";
            Recognition = null;
            session.Changed += OnChanged;
            _selected = null;
            _pageId = FirstPage(session.Snapshot);
            Status = session.Path is null ? "内存工作区" : "本地笔记";
            Refresh(session.Snapshot, full: true);
        }

        internal bool CommitPending() => CollectAndCommit([]);

        internal bool CollectAndCommit(NotesEdit[] extra)
        {
            if (Session is not { } session) return true;
            try
            {
                var snapshot = session.Snapshot;
                var edits = new List<NotesEdit>();
                if (_pageId is { } id && snapshot.Nodes.FirstOrDefault(node => node.Id == id) is { } page)
                {
                    string title = PageTitle.Trim();
                    if (title.Length == 0 && !_committingForSave) { Status = "请输入页面标题"; return false; }
                    if (title.Length > 0 && title != page.Title) edits.Add(new SetNotesNode(page with { Title = title }));
                }
                foreach (var card in _cards)
                    if (card.MakeEdit() is { } edit) edits.Add(edit);
                edits.AddRange(extra);
                if (edits.Count != 0) session.Apply(snapshot.Revision, [.. edits]);
                return true;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or InvalidOperationException)
            {
                Status = error.Message;
                return false;
            }
        }

        private void OnChanged(object? sender, NotesSnapshot snapshot)
        {
            if (!ReferenceEquals(Session, sender)) return;
            if (_owner.Dispatcher.CheckAccess()) Update(); else _ = _owner.Dispatcher.InvokeAsync(Update).Task;

            void Update()
            {
                if (_owner._disposed || !ReferenceEquals(Session, sender)) return;
                if (Session!.Snapshot.Revision != snapshot.Revision) return;
                Refresh(snapshot, full: false);
                if (Session.HasPendingChanges && !_committingForSave) _owner.QueueSave();
            }
        }

        private void Refresh(NotesSnapshot snapshot, bool full)
        {
            var hidden = NotesSdk.TrashedPages(snapshot);
            if (_pageId is { } pageId && (hidden.Contains(pageId) || !snapshot.Nodes.Any(node => node.Id == pageId)))
                _pageId = FirstPage(snapshot);
            var locked = snapshot.LockedSections.Select(s => s.SectionId).ToHashSet();
            var opened = snapshot.UnlockedSections.ToHashSet();
            _refreshing = true;
            try
            {
                var children = snapshot.Nodes.Where(node => !hidden.Contains(node.Id)).ToLookup(node => node.ParentId);
                _navigation = children[null].SelectMany(node => Walk(node, 0)).ToArray();
                _selected = _navigation.FirstOrDefault(row => row.Node.Id == _selected?.Node.Id)
                    ?? _navigation.FirstOrDefault(row => row.Node.Id == _pageId)
                    ?? _navigation.FirstOrDefault(row => row.Node.Kind == NotesNodeKind.Section)
                    ?? _navigation.FirstOrDefault();
                if (_selected?.Locked == true) _pageId = null;
                NodeName = _selected?.Title ?? "";
                if (!_committingForSave) PageTitle = snapshot.Nodes.FirstOrDefault(node => node.Id == _pageId)?.Title ?? "";
                var sectionId = Ancestors(snapshot, _pageId).FirstOrDefault(node => node.Kind == NotesNodeKind.Section)?.Id;
                _destinations = _pageId.HasValue && sectionId.HasValue && !opened.Contains(sectionId.Value)
                    ? snapshot.Nodes.Where(node => node.Kind == NotesNodeKind.Section && node.Id != sectionId &&
                        !locked.Contains(node.Id) && !opened.Contains(node.Id)).ToArray() : [];
                if (MoveIndex >= _destinations.Length) MoveIndex = -1;
                RefreshCards(snapshot, full);
                Notify(nameof(Navigation)); Notify(nameof(SelectedNode)); Notify(nameof(PageTrail)); Notify(nameof(PageVisibility));
                Notify(nameof(MoveDestinations)); Notify(nameof(EmptyVisibility));
                Find();
                Requery();
                LibraryChanged();

                IEnumerable<NavigationRow> Walk(NotesNode node, int depth)
                {
                    yield return new(node, depth, locked.Contains(node.Id), opened.Contains(node.Id));
                    foreach (var child in children[node.Id])
                        foreach (var row in Walk(child, depth + 1)) yield return row;
                }
            }
            finally { _refreshing = false; }
        }

        private void RefreshCards(NotesSnapshot snapshot, bool full)
        {
            Guid? selection = _currentCard?.Model.Id;
            var previous = _cards;
            var old = full ? new Dictionary<Guid, CardState>() : _cards.ToDictionary(card => card.Model.Id);
            if (full) DisposeCards();
            _ink = [.. snapshot.Objects.Where(item => item.PageId == _pageId && item.Content is NotesInk { Strokes.IsEmpty: false })];
            _inkRight = _ink.Select(item => item.Bounds.X + item.Bounds.Width).DefaultIfEmpty().Max();
            _inkBottom = _ink.Select(item => item.Bounds.Y + item.Bounds.Height).DefaultIfEmpty().Max();
            _cards = [.. snapshot.Objects.Where(item => item.PageId == _pageId && item.Content is not NotesInk).Select(item =>
            {
                if (old.Remove(item.Id, out var card)) { card.Update(item); return card; }
                return new CardState(this, snapshot, item);
            })];
            foreach (var card in old.Values) card.Dispose();
            SetSelection(_cards.FirstOrDefault(card => card.Model.Id == selection));
            // Preserve native text editors, selection and IME state when an autosave only changed their models.
            if (full || !_cards.SequenceEqual(previous)) Notify(nameof(Cards));
            NotifyExtent();
            _owner.SyncInk();
        }

        private void SelectNode(Guid id, Guid? objectId = null)
        {
            if (Session?.Snapshot is not { } snapshot || _navigation.FirstOrDefault(row => row.Node.Id == id) is not { } row) return;
            var nextPage = row.Node.Kind switch
            {
                NotesNodeKind.Page => id,
                NotesNodeKind.Section => _navigation.FirstOrDefault(r => r.Node.Kind == NotesNodeKind.Page &&
                    r.Node.ParentId == id)?.Node.Id,
                _ => _pageId
            };
            bool changePage = _pageId != nextPage;
            _selected = row;
            _pageId = nextPage;
            Refresh(snapshot, full: changePage);
            if (changePage) _owner.ResetViewport();
            if (objectId is { } target && snapshot.Objects.FirstOrDefault(item => item.Id == target && item.PageId == _pageId) is { } item)
            {
                SetSelection(_cards.FirstOrDefault(card => card.Model.Id == target));
                _owner.Reveal(item.Bounds);
            }
        }

        internal void NavigateTo(NotesTarget target)
        {
            Expand(null, refocus: false);
            SelectNode(target.PageId, target.ObjectId);
        }

        private void Find()
        {
            var snapshot = Session?.Snapshot;
            var pages = snapshot?.Nodes.Where(node => node.Kind == NotesNodeKind.Page).ToDictionary(node => node.Id, node => node.Title);
            _hits = snapshot is null ? [] : [.. NotesSdk.Search(snapshot, _query).Select(hit => new SearchRow(hit, pages![hit.Target.PageId]))];
            _searchHit = null;
            Notify(nameof(SearchResults)); Notify(nameof(SearchHit)); Notify(nameof(SearchCount));
        }

        private void CreateNode(string? requestedTitle = null)
        {
            if (!CommitPending() || Session?.Snapshot is not { } snapshot || NewKind is < 0 or > 4) return;
            var kind = NewKind switch { 0 => NotesNodeKind.Notebook, 1 => NotesNodeKind.SectionGroup, 2 => NotesNodeKind.Section, _ => NotesNodeKind.Page };
            var active = Ancestors(snapshot, _selected?.Node.Id ?? _pageId).ToArray();
            var parent = NewKind switch
            {
                0 => null,
                4 => snapshot.Nodes.FirstOrDefault(node => node.Id == _pageId),
                3 => active.FirstOrDefault(node => node.Kind == NotesNodeKind.Section),
                _ => active.FirstOrDefault(node => node.Kind is NotesNodeKind.SectionGroup or NotesNodeKind.Notebook)
            };
            if (NewKind == 3 && parent is null)
                parent = snapshot.Nodes.FirstOrDefault(node => node.Kind == NotesNodeKind.Section && Ancestors(snapshot, node.Id).Any(item => item.Id == _selected?.Node.Id));
            if (NewKind != 0 && parent is null)
            {
                Status = NewKind == 3 ? "请先选择分区。" : "请先选择笔记本或页面。";
                return;
            }
            string title = kind switch { NotesNodeKind.Notebook => "新笔记本", NotesNodeKind.SectionGroup => "新分区组",
                NotesNodeKind.Section => "新分区", _ => NewKind == 4 ? "未命名子页" : "未命名页面" };
            if (!string.IsNullOrWhiteSpace(requestedTitle)) title = requestedTitle.Trim();
            var newNode = new NotesNode(Guid.NewGuid(), kind, title, parent?.Id);
            if (CollectAndCommit([new SetNotesNode(newNode)])) SelectNode(newNode.Id);
        }

        private static IEnumerable<NotesNode> Ancestors(NotesSnapshot snapshot, Guid? id)
        {
            while (id is { } current && snapshot.Nodes.FirstOrDefault(node => node.Id == current) is { } node)
            {
                yield return node;
                id = node.ParentId;
            }
        }

        private static Guid? FirstPage(NotesSnapshot snapshot)
        {
            var sections = snapshot.Nodes.Where(node => node.Kind == NotesNodeKind.Section).Select(node => node.Id).ToHashSet();
            return snapshot.Nodes.FirstOrDefault(node => node.Kind == NotesNodeKind.Page && node.DeletedUtc is null &&
                node.ParentId is { } parent && sections.Contains(parent))?.Id;
        }

        private void Rename()
        {
            if (_selected?.Node is not { } node || string.IsNullOrWhiteSpace(NodeName)) return;
            string name = NodeName.Trim();
            if (node.Id == _pageId) PageTitle = name;
            CollectAndCommit([new SetNotesNode(node with { Title = name })]);
        }

        private void MoveCurrentPage()
        {
            if (_pageId is { } page && _moveIndex >= 0 && _moveIndex < _destinations.Length)
                CollectAndCommit([new MoveNotesNode(page, _destinations[_moveIndex].Id)]);
        }

        private void AddCard(NotesContent content, double width, double height, params NotesEdit[] before)
        {
            if (_pageId is not { } page || !CommitPending()) return;
            var item = new NotesObject(Guid.NewGuid(), page, NextCardBounds(width, height), content);
            if (!CollectAndCommit([.. before, new SetNotesObject(item)])) return;
            if (_cards.FirstOrDefault(card => card.Model.Id == item.Id) is { } card)
            {
                SetSelection(card);
                ExpandIfNeeded(card);
                card.FocusText(0);
            }
            _owner.Reveal(item.Bounds);
        }

        private NotesBounds NextCardBounds(double width, double height)
        {
            double y = Math.Max(52, Math.Max(_inkBottom,
                _cards.Select(card => card.Model.Bounds.Y + card.Model.Bounds.Height).DefaultIfEmpty().Max()) + 22);
            return new(48, Math.Clamp(y, 0, NotesValidation.CoordinateLimit - height), width, height);
        }

        internal void SetSelection(CardState? card)
        {
            if (_currentCard == card) return;
            if (_expandedCard is not null) Expand(null, refocus: false);
            if (_currentCard is { } preceding) preceding.IsSelected = false;
            _currentCard = card;
            Tag = "";
            if (card is not null) card.IsSelected = true;
            ToolbarChanged();
            Notify(nameof(SelectionVisibility)); Notify(nameof(SelectedTags));
            AddTag.Requery(); ToFront.Requery(); ToBack.Requery();
        }

        internal void MoveCard(CardState card, double x, double y)
        {
            var bounds = card.Model.Bounds;
            CollectAndCommit([new MoveNotesObject(card.Model.Id, bounds with { X = x, Y = y })]);
        }

        internal void NotifyExtent()
        {
            Notify(nameof(CanvasWidth)); Notify(nameof(CanvasHeight));
        }

        private void TagCurrent()
        {
            if (_currentCard is not { } card) return;
            string tag = Tag.Trim().TrimStart('#').TrimStart();
            if (tag.Length == 0) { Status = "请输入标签名称"; return; }
            if (!CommitPending()) return;
            if (card.Model.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase)) { Status = "该对象已有此标签"; return; }
            if (card.Model.Tags.Length >= 24) { Status = "每个对象可添加 24 个标签"; return; }
            if (CollectAndCommit([new SetNotesObject(card.Model with { Tags = card.Model.Tags.Add(tag) })]))
            { Tag = ""; Notify(nameof(SelectedTags)); }
        }

        private void Reorder(bool front)
        {
            if (_currentCard is { } card) CollectAndCommit([new SetNotesObjectLayer(card.Model.Id, front)]);
        }

        internal bool CommitForSave()
        {
            _committingForSave = true;
            try { return CommitPending(); }
            finally { _committingForSave = false; }
        }

        internal void DraftChanged()
        {
            if (_refreshing || _owner._disposed) return;
            if (Session?.Path is not null) _owner.QueueSave();
            if (!NeedsReview) Status = "有未保存的修改";
        }

        internal void ChangeZoom(int delta)
        {
            _zoom = Math.Clamp(Math.Round(_zoom + delta * .15, 2), .35, 2.5);
            foreach (var card in _cards) card.NotifyPosition();
            Notify(nameof(ZoomLabel)); NotifyExtent(); ZoomIn.Requery(); ZoomOut.Requery();
            _owner.SyncInk();
        }

        private async Task SaveAsync()
        {
            if (!CommitPending() || Session is not { } session) return;
            try
            {
                if (session.Path is null) { Status = "当前笔记保存在内存中"; return; }
                await session.SaveAsync(_owner._lifetime.Token);
                if (!_owner._disposed && Session == session)
                {
                    NeedsReview = false;
                    Status = session.HasPendingChanges ? "有未保存的修改" : "已保存到此设备";
                }
            }
            catch (OperationCanceledException) when (_owner._disposed) { }
            catch (Exception error) when (Expected(error))
            {
                if (_owner._disposed || Session != session) return;
                if (error is NotesConflictException) NeedsReview = true;
                Status = error.Message;
            }
        }

        private void CopyText()
        {
            if (CommitPending() && Session?.Snapshot is { } snapshot && _pageId is { } page)
            { Clipboard.SetText(NotesSdk.ExportPageText(snapshot, page)); Status = "已复制页面文字"; }
        }

        private void CopyCurrentLink()
        {
            if (Session?.Snapshot is { } snapshot && _pageId is { } page)
            { Clipboard.SetText(NotesSdk.CreateLink(snapshot, new(page))); Status = "已复制页面链接"; }
        }

        private void Requery()
        {
            NewNode.Requery(); RenameNode.Requery(); MovePage.Requery(); AddText.Requery(); AddTable.Requery(); AddAttachment.Requery();
            Commit.Requery(); CopyPage.Requery(); CopyLink.Requery();
            RequeryInk();
        }

        private void DisposeCards()
        {
            SetSelection(null);
            foreach (var card in _cards) card.Dispose();
            _cards = [];
        }

        public void Dispose()
        {
            ResetVoice();
            if (Session is not null)
            {
                Session.Changed -= OnChanged;
                Session.Dispose();
                Session = null;
            }
            DisposeCards();
        }
    }
}
