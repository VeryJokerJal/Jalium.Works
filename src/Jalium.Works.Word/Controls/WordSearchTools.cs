using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private void BindSearch()
    {
        if (_searchPane is not null) _searchPane.PreviewKeyDown -= SearchKeyDown;
        _searchPane = GetTemplateChild("PART_SearchPane") as FrameworkElement;
        if (_searchPane is not null) _searchPane.PreviewKeyDown += SearchKeyDown;
        _searchBox = GetTemplateChild("PART_SearchText") as TextBox;
        _searchResults = GetTemplateChild("PART_SearchResults") as ListBox;
    }

    private readonly LatestUiRequest _searchLocation = new();
    private FrameworkElement? _searchPane;
    private ListBox? _searchResults;

    private void SearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) _tools.Search.Close();
        else if (e.Key == Key.Enter && _searchBox?.IsKeyboardFocusWithin == true) _tools.Search.Step(e.IsShiftDown ? -1 : 1);
        else return;
        e.Handled = true;
    }

    private WordSearchSelection? CaptureSearchSelection(TextDocument document)
    {
        var editor = _inlineCellDraft is null ? _editor : _inlineCellEditor;
        if (editor?.Selection is not { IsEmpty: false } selection) return null;
        var start = Point(selection.Start);
        var end = Point(selection.End);
        return start is not null && end is not null && start != end ? new(start, end) : null;

        TextRangePoint? Point(Jalium.UI.Documents.TextPointer pointer)
        {
            if (pointer.Paragraph is not { } paragraph) return null;
            var model = _inlineCellDraft is { } draft
                ? draft.Projected.TryGetValue(paragraph, out var cell) ? cell.Model : null
                : _paragraphMap.TryGetValue(paragraph, out var identity) ? document.Paragraphs.FirstOrDefault(item => item.Id == identity.Id) : null;
            if (model is null) return null;
            int visual = Math.Max(0, paragraph.ContentStart.GetOffsetToPosition(pointer) - ListPrefixLength(paragraph));
            return new(model.Id, TextOffset(model.Runs, visual));
        }
    }

    private void ClearSearchLocation()
    {
        _searchLocation.Cancel();
        _pageView?.ClearSearchRange();
    }

    private void RevealSearchMatch(WordSearchMatch match)
    {
        ClearSearchLocation();
        if (Session?.Snapshot is not { Document: TextDocument } snapshot) return;
        var location = match.Location;
        var story = location.Story;
        if (match.SourceRange is { } range)
        {
            if (!IsPageViewOpen && story == WordSearchStory.Body &&
                NavigateTo(range.Start, range.End, keepSearch: true)) return;
            // The inline table view is drawn as a retained scene. The fixed page has exact text geometry.
            if (!IsPageViewOpen && !ShowPageView(focus: false)) return;
            if (_pageView is not { } view || !ReferenceEquals(Session?.Snapshot, snapshot)) return;
            if (!view.TryShowSearchRange(snapshot, range))
                _ = RevealSearchPageAsync(snapshot, view, match, range, new(range.Start.ParagraphId, range.Start.Offset));
            return;
        }

        if (story is WordSearchStory.Footnote or WordSearchStory.Endnote && location.ItemId is { } note)
        {
            if (NotesVisibility != Visibility.Visible) ToggleNotes();
            _notes?.RevealSearchNote(note, story == WordSearchStory.Footnote ? TextNoteKind.Footnote : TextNoteKind.Endnote,
                match.Start, match.Text.Length);
            if (IsPageViewOpen && _pageView is { } view)
                _ = RevealSearchPageAsync(snapshot, view, match, null, new(note, 0, WordAnchorKind.NoteContent));
            return;
        }

        if (story == WordSearchStory.Comment && location.ContainerId is { } thread && location.ItemId is { } message)
        {
            if (CommentVisibility != Visibility.Visible) ToggleComments();
            if (_comments?.RevealSearchMessage(thread, message) != true) return;
        }

        if (location.ParagraphId is not { } anchor) return;
        if (!IsPageViewOpen) NavigateTo(anchor, location.AnchorOffset, 0, keepSearch: true);
        else if (_pageView is { } view)
            _ = RevealSearchPageAsync(snapshot, view, match, null, new(anchor, location.AnchorOffset));
    }

    private async Task RevealSearchPageAsync(DocumentSnapshot snapshot, WordPageView view, WordSearchMatch match,
        WordTextRange? range, WordLayoutAnchor anchor)
    {
        using var request = _searchLocation.Begin();
        if (request is null) return;
        bool showHidden = view.ShowsHiddenText;
        try
        {
            var layout = await DocumentOutput.LocateWordAnchorsAsync(snapshot, [anchor], request.Token, showHidden).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                if (!IsPageViewOpen || !ReferenceEquals(_pageView, view) || !ReferenceEquals(Session?.Snapshot, snapshot) ||
                    _tools.Search.Selected?.Match != match) return;
                if (view.ShowsHiddenText != showHidden)
                {
                    RevealSearchMatch(match);
                    return;
                }
                if (!layout.Locations.TryGetValue(anchor, out var page)) return;
                if (range is null) view.NavigateOutlinePage(page.Page);
                else view.ShowSearchRange(snapshot, range, page.Page);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            await UiState.PublishAsync(Dispatcher, request, () => _tools.Search.LocationError(error.Message)).ConfigureAwait(false);
        }
    }

    private sealed record SearchRow(WordSearchMatch Match, WordReplacement? Replacement, bool ShowParagraphMarks)
    {
        public string Label => Match.EndParagraph is null ? Match.Location.Label : Match.Location.Label + " · 跨段";
        public string Before => Display(Match.Before);
        public string Found => Display(Match.Text);
        public string After => Display(Match.After);
        public Visibility PreviewVisibility => UiState.Visible(Replacement is not null);
        public string Outcome => Replacement is not { } item ? "" : item.BlockedReason ??
            (item.WillChange ? item.Replacement.Length == 0 ? "移除这段文字" : $"换成  {Display(item.Replacement)}" : "文字相同");

        private string Display(string text)
        {
            if (text.Length > 180) text = text[..(char.IsHighSurrogate(text[179]) ? 179 : 180)] + "…";
            return text.Replace('\r', ' ').Replace('\n', ShowParagraphMarks ? '¶' : ' ').Replace('\v', '↵').Replace('\t', ' ');
        }
    }

    private sealed class SearchTools : Bindable
    {
        private readonly WordEditor _owner;
        private readonly LatestUiRequest _latest = new();
        private string _query = "", _replacement = "", _status = "";
        private WordSearchPattern _pattern;
        private WordSearchScope _scope = WordSearchScope.All;
        private WordSearchSelection? _selection;
        private WordPageTextSelection? _pageSelection;
        private long _selectionRevision = -1, _revision = -1;
        private bool _open, _showOptions, _showReplace, _busy, _matchCase, _wholeWord, _ignoreWidth, _selectionOnly, _bold, _italic, _underline;
        private bool _acrossParagraphs;
        private bool _updatingRows, _applying;
        private SearchRow? _selected;
        private SearchRow[] _rows = [];
        private WordReplacePreview? _preview;
        private int _total, _pendingStep;

        internal SearchTools(WordEditor owner)
        {
            _owner = owner;
            Dismiss = new(() => Close());
            ShowFind = new(() => SetReplace(false));
            ShowReplace = new(() => SetReplace(true), () => CanReplace);
            ToggleOptions = new(() => ShowOptions(!_showOptions));
            Previous = new(() => Step(-1), () => Rows.Length > 0);
            Next = new(() => Step(1), () => Rows.Length > 0);
            UsePattern = new(value =>
            {
                if (value is not string name || !Enum.TryParse(name, out WordSearchPattern pattern) || pattern == _pattern) return;
                _pattern = pattern;
                Notify(nameof(TextPattern)); Notify(nameof(WildcardPattern)); Notify(nameof(RegexPattern)); Notify(nameof(QueryHint));
                Changed();
            });
            Preview = new(() => { ShowOptions(false); _ = SearchAsync(preview: true); }, () => CanReplace && HasQuery && !_busy);
            Confirm = new(() => { if (_preview is { } preview) Apply(preview); }, () => CanReplace && _preview?.ChangeCount > 0 && !_busy);
            ConfirmSelected = new(() => _ = SearchAsync(preview: true, only: Selected?.Match),
                () => CanReplace && !_busy && Selected?.Replacement is { WillChange: true });
            Clear = new(() => { Query = ""; owner._searchBox?.Focus(); }, () => Query.Length > 0);
        }

        public WorksCommand Dismiss { get; }
        public WorksCommand ShowFind { get; }
        public WorksCommand ShowReplace { get; }
        public WorksCommand ToggleOptions { get; }
        public WorksCommand UsePattern { get; }
        public WorksCommand Previous { get; }
        public WorksCommand Next { get; }
        public WorksCommand Preview { get; }
        public WorksCommand Confirm { get; }
        public WorksCommand ConfirmSelected { get; }
        public WorksCommand Clear { get; }
        public SearchRow[] Rows { get => _rows; private set => Set(ref _rows, value); }
        public string Query { get => _query; set { if (Set(ref _query, value ?? "")) Changed(); } }
        public string Replacement { get => _replacement; set { if (Set(ref _replacement, value ?? "") && (_preview is not null || _busy)) Changed(); } }
        public string QueryHint => (_pattern, AcrossParagraphs) switch
        {
            (WordSearchPattern.RegularExpression, true) => @"正则表达式 · \n 查段落标记",
            (_, true) => "搜索文字 · ^p 查段落标记",
            (WordSearchPattern.Wildcard, false) => "输入文字、* 或 ?",
            (WordSearchPattern.RegularExpression, false) => "输入正则表达式",
            _ => "搜索文档内容"
        };
        public IReadOnlyList<string> Scopes { get; } = ["整个文档", "正文与表格", "当前选区", "页眉与页脚", "脚注与尾注", "批注", "文本框与艺术字"];
        public int ScopeIndex
        {
            get => _selectionOnly ? 2 : _scope switch
            {
                WordSearchScope.All => 0, WordSearchScope.PageBands => 3, WordSearchScope.Notes => 4,
                WordSearchScope.Comments => 5, WordSearchScope.Shapes => 6, _ => 1
            };
            set
            {
                if (value < 0 || value >= Scopes.Count || ScopeIndex == value) return;
                _selectionOnly = value == 2;
                _scope = value switch
                {
                    1 or 2 => WordSearchScope.Body | WordSearchScope.Tables, 3 => WordSearchScope.PageBands, 4 => WordSearchScope.Notes,
                    5 => WordSearchScope.Comments, 6 => WordSearchScope.Shapes, _ => WordSearchScope.All
                };
                Notify();
                Changed();
            }
        }
        public bool MatchCase { get => _matchCase; set { if (Set(ref _matchCase, value)) Changed(); } }
        public bool WholeWord { get => _wholeWord; set { if (Set(ref _wholeWord, value)) Changed(); } }
        public bool IgnoreWidth { get => _ignoreWidth; set { if (Set(ref _ignoreWidth, value)) Changed(); } }
        public bool AcrossParagraphs
        {
            get => _acrossParagraphs;
            set
            {
                if (!Set(ref _acrossParagraphs, value)) return;
                Notify(nameof(QueryHint));
                Changed();
            }
        }
        public bool Bold { get => _bold; set { if (Set(ref _bold, value)) Changed(); } }
        public bool Italic { get => _italic; set { if (Set(ref _italic, value)) Changed(); } }
        public bool Underline { get => _underline; set { if (Set(ref _underline, value)) Changed(); } }
        public bool TextPattern => _pattern == WordSearchPattern.Text;
        public bool WildcardPattern => _pattern == WordSearchPattern.Wildcard;
        public bool RegexPattern => _pattern == WordSearchPattern.RegularExpression;
        public bool OptionsCurrent => _showOptions;
        public bool FindCurrent => !_showReplace;
        public bool ReplaceCurrent => _showReplace;
        public bool IsOpen => _open;
        public Visibility Visibility => UiState.Visible(_open);
        public Visibility OptionsVisibility => UiState.Visible(_showOptions);
        public Visibility ReplacementVisibility => UiState.Visible(_showReplace);
        public Visibility ConfirmVisibility => UiState.Visible(_preview is not null);
        public Visibility PreviewVisibility => UiState.Visible(_preview is null);
        public Visibility ResultsVisibility => UiState.Visible(!_showOptions && Rows.Length > 0);
        public Visibility EmptyVisibility => UiState.Visible(!_showOptions && Rows.Length == 0);
        public Visibility CountVisibility => UiState.Visible(HasQuery);
        public string CountLabel => _busy ? "正在查找…" : $"{_total:N0} 处匹配";
        public string Status { get => _status; private set => Set(ref _status, value); }
        public string EmptyTitle => _busy ? "正在查找" : HasQuery ? "暂无结果" : "查找文档内容";
        public string EmptyDetail => HasQuery ? "可以调整关键词或查找范围。" : "输入关键词，或在查找选项中指定文字格式。";
        public string ConfirmLabel => $"替换 {_preview?.ChangeCount ?? 0:N0} 处";
        private bool HasQuery => Query.Length > 0 || Bold || Italic || Underline;
        private bool CanReplace => _owner.Session is { IsReadOnly: false } && !_owner._showingMergePreview;

        public SearchRow? Selected
        {
            get => _selected;
            set
            {
                if (!Set(ref _selected, value)) return;
                ConfirmSelected.Requery();
                if (value is null) _owner.ClearSearchLocation();
                if (_updatingRows || value is null || _owner.Session?.Snapshot.Revision != _revision) return;
                _owner.RevealSearchMatch(value.Match);
            }
        }

        internal void Open(WordSearchSelection? selection, WordPageTextSelection? pageSelection, long revision, bool replace)
        {
            _selection = selection;
            _pageSelection = pageSelection;
            _selectionRevision = revision;
            if (replace && CanReplace) SetReplace(true);
            if (!_open)
            {
                _open = true;
                Notify(nameof(IsOpen));
                Notify(nameof(Visibility));
                Changed();
            }
            else if (_selectionOnly) Changed();
        }

        internal void Close(bool restoreFocus = true)
        {
            if (!_open) return;
            _open = false;
            _latest.Cancel();
            _selection = null;
            _pageSelection = null;
            ClearResults();
            Notify(nameof(IsOpen));
            Notify(nameof(Visibility));
            if (restoreFocus) _owner.Activate();
        }

        internal void RefreshMode() => _owner.ClearSearchLocation();

        internal void LocationError(string message) => Status = $"无法定位当前匹配。{message}";

        internal void Refresh(long revision)
        {
            if (!_open || _applying || revision == _revision) return;
            Changed();
        }

        internal void Requery()
        {
            ShowReplace.Requery(); Previous.Requery(); Next.Requery(); Preview.Requery(); Confirm.Requery(); ConfirmSelected.Requery(); Clear.Requery();
        }

        internal void Dispose() => _latest.Dispose();

        internal void Step(int direction)
        {
            if (Rows.Length == 0)
            {
                if (_busy) _pendingStep = direction;
                return;
            }
            ShowOptions(false);
            int index = Selected is null ? (direction < 0 ? 0 : -1) : Array.IndexOf(Rows, Selected);
            Selected = Rows[(index + direction + Rows.Length) % Rows.Length];
            _owner._searchResults?.ScrollIntoView(Selected);
        }

        private void ShowOptions(bool open)
        {
            if (_showOptions == open) return;
            _showOptions = open;
            Notify(nameof(OptionsVisibility)); Notify(nameof(OptionsCurrent));
            Notify(nameof(ResultsVisibility)); Notify(nameof(EmptyVisibility));
        }

        private void SetReplace(bool replace)
        {
            if (_showReplace == replace) return;
            _showReplace = replace;
            Notify(nameof(ReplacementVisibility)); Notify(nameof(FindCurrent)); Notify(nameof(ReplaceCurrent));
            if (_preview is not null || _busy) Changed();
            _owner._searchBox?.Focus();
        }

        private void Changed()
        {
            _latest.Cancel();
            ClearResults();
            Status = "";
            if (_open && HasQuery) _ = SearchAsync(preview: false, delay: true);
        }

        private async Task SearchAsync(bool preview, bool delay = false, WordSearchMatch? only = null, string? completed = null)
        {
            if (_owner.Session is not { } session || !HasQuery) return;
            if (_selectionOnly && (_selection is null && _pageSelection is null || session.Snapshot.Revision != _selectionRevision ||
                _pageSelection is { } pinned && pinned.Revision != _selectionRevision))
            {
                Status = "请先在正文、表格或页面视图中选择文字，再打开查找。";
                return;
            }
            var snapshot = session.Snapshot;
            _revision = snapshot.Revision;
            var options = new WordSearchOptions(Query, _pattern, _scope, MatchCase, WholeWord, IgnoreWidth,
                Bold || Italic || Underline ? new(Bold ? true : null, Italic ? true : null, Underline ? true : null) : null,
                _selectionOnly ? _selection : null)
            { PageSelection = _selectionOnly ? _pageSelection : null, AcrossParagraphs = AcrossParagraphs };
            string replacement = Replacement;
            using var request = _latest.Begin();
            if (request is null) return;
            _busy = true;
            if (preview) Status = "正在准备替换预览…";
            Update();
            try
            {
                if (delay) await Task.Delay(130, request.Token).ConfigureAwait(false);
                SearchRow[] rows;
                int total;
                WordReplacePreview? plan = null;
                if (preview)
                {
                    plan = await Task.Run(() => WordSdk.PreviewReplace(session.SaveSessionId, snapshot, options, replacement, "Desktop",
                        request.Token, only), request.Token).ConfigureAwait(false);
                    total = plan.Replacements.Length;
                    rows = plan.Replacements.Select(item => new SearchRow(item.Match, item, options.AcrossParagraphs)).ToArray();
                }
                else
                {
                    var found = await Task.Run(() => WordSdk.Find(snapshot, options, request.Token), request.Token).ConfigureAwait(false);
                    total = found.Matches.Length;
                    rows = found.Matches.Select(item => new SearchRow(item, null, options.AcrossParagraphs)).ToArray();
                }
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    if (!_open || !ReferenceEquals(_owner.Session, session) || session.Snapshot.Revision != snapshot.Revision) return;
                    if (only is not null && plan is { ChangeCount: > 0 })
                    {
                        Apply(plan);
                        return;
                    }
                    _preview = plan;
                    _total = total;
                    _updatingRows = true;
                    try { Selected = null; Rows = rows; }
                    finally { _updatingRows = false; }
                    int direction = _pendingStep;
                    _pendingStep = 0;
                    if (direction != 0 && rows.Length > 0) Step(direction);
                    string summary = plan is null ? "" : $"可替换 {plan.ChangeCount:N0} 处" +
                        (total > plan.ChangeCount ? $" · 跳过 {total - plan.ChangeCount:N0} 处" : "");
                    Status = completed ?? summary;
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException or InvalidDataException or UnauthorizedAccessException)
            {
                await UiState.PublishAsync(_owner.Dispatcher, request, () => Status = error.Message).ConfigureAwait(false);
            }
            finally
            {
                await UiState.PublishAsync(_owner.Dispatcher, request, () => { _busy = false; Update(); }).ConfigureAwait(false);
            }
        }

        private void Apply(WordReplacePreview preview)
        {
            if (!CanReplace || preview.Edit is not { } edit || _owner.Session is not { } session || !_owner.TryCommitPendingInput()) return;
            try
            {
                var snapshot = session.Snapshot;
                preview.RequireCurrent(session, snapshot);
                _applying = true;
                _owner._typingGroup = Guid.Empty;
                session.Execute(EditCommand.Create(snapshot, edit, "Desktop"));
                ClearResults();
                Status = $"已替换 {preview.ChangeCount:N0} 处。可按 Ctrl+Z 撤销。";
                _revision = session.Snapshot.Revision;
                if (!_selectionOnly) _ = SearchAsync(preview: false, completed: Status);
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException or InvalidDataException or UnauthorizedAccessException)
            {
                ClearResults();
                Status = error.Message;
            }
            finally { _applying = false; }
        }

        private void ClearResults()
        {
            Selected = null;
            Rows = [];
            _preview = null;
            _busy = false;
            _total = 0;
            _pendingStep = 0;
            Update();
        }

        private void Update()
        {
            Notify(nameof(ResultsVisibility)); Notify(nameof(EmptyVisibility)); Notify(nameof(CountLabel));
            Notify(nameof(CountVisibility));
            Notify(nameof(PreviewVisibility)); Notify(nameof(ConfirmVisibility)); Notify(nameof(ConfirmLabel));
            Notify(nameof(EmptyTitle)); Notify(nameof(EmptyDetail));
            Requery();
        }
    }
}
