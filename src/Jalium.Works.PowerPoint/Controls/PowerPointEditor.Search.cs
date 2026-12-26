using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

[TemplatePart(Name = "PART_DeckSearchPane", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_DeckSearch", Type = typeof(TextBox))]
[TemplatePart(Name = "PART_DeckSearchResults", Type = typeof(ListBox))]
[TemplatePart(Name = "PART_DeckNotes", Type = typeof(TextBox))]
public partial class PowerPointEditor
{
    private FrameworkElement? _searchPane;
    private ListBox? _searchResults;
    private TextBox? _searchBox;
    private TextBox? _notesEditor;

    /// <summary>Opens the presentation search pane with replacement enabled.</summary>
    public void FindAndReplace() => OpenSearch(replace: true);

    private void OpenSearch(bool replace)
    {
        if (Session is null || !TryCommitPendingInput()) return;
        _tools.SetSide("Pages");
        _tools.Search.Open(replace);
        _searchBox?.Focus();
        _searchBox?.SelectAll();
    }

    private void BindSearchParts()
    {
        if (_searchPane is not null) _searchPane.PreviewKeyDown -= SearchKeyDown;
        _searchPane = GetTemplateChild("PART_DeckSearchPane") as FrameworkElement;
        _searchBox = GetTemplateChild("PART_DeckSearch") as TextBox;
        _searchResults = GetTemplateChild("PART_DeckSearchResults") as ListBox;
        _notesEditor = GetTemplateChild("PART_DeckNotes") as TextBox;
        if (_searchPane is not null) _searchPane.PreviewKeyDown += SearchKeyDown;
    }

    private void SearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) _tools.Search.Close();
        else if (e.Key == Key.Enter && _searchBox?.IsKeyboardFocusWithin == true) _tools.Search.Step(e.IsShiftDown ? -1 : 1);
        else return;
        e.Handled = true;
    }

    private bool NavigateSearchMatch(SlideSearchMatch match, long revision)
    {
        if (!TryCommitPendingInput() || Session?.Snapshot.Revision != revision) return false;
        var location = match.Location;
        if (location.Comment is { AnchorState: SlideCommentAnchorState.SlideRemoved } removed)
            return RevealReview(removed);
        Select(location.SlideId);
        if (CurrentSlide is not { } slide || slide.Id != location.SlideId) return false;

        SlideTableRange? cell = null;
        if (location is { Story: SlideTextStory.TableCell, Row: int row, Column: int column } &&
            location.RootObjectId == location.ObjectId &&
            slide.Objects.FirstOrDefault(item => item.Id == location.ObjectId)?.Table is { } table)
        {
            cell = table.ResolveCell(row, column);
        }

        if (cell is null) _tableSelection = _tableFocus = _tableAnchor = null;
        Picked(this, new SlidePick(location.RootObjectId, cell));
        if (location.Comment is { } comment) return RevealReview(comment);
        _tools.Comments.ClearSearchHit();
        var field = location.Story == SlideTextStory.SpeakerNotes ? _notesEditor : cell is not null ? _tableTextBox : null;
        if (field is not null && match.Start <= field.Text.Length - match.Text.Length &&
            field.Text.AsSpan(match.Start, match.Text.Length).SequenceEqual(match.Text))
        {
            field.Select(match.Start, match.Text.Length);
        }
        return true;

        bool RevealReview(SlideSearchComment review)
        {
            if (!_tools.Comments.IsOpen) _tools.ToggleCommentsCommand.Execute(null);
            return _tools.Comments.Reveal(review);
        }
    }

    private sealed record SlideSearchRow(int Index, SlideSearchMatch Match, SlideReplacement? Replacement)
    {
        public string Location => Match.Location.SlideNumber == 0 ? "所在页已删除" : $"第 {Match.Location.SlideNumber} 张";
        public string Story => Match.Location.Story switch
        {
            SlideTextStory.SpeakerNotes => "演讲备注",
            SlideTextStory.AlternativeText => "替代文本",
            SlideTextStory.ChartTitle => "图表标题",
            SlideTextStory.Comment when Match.Location.Comment is { } review =>
                $"{(review.ReplyTo.HasValue ? "回复" : "批注")} · {Compact(review.Author, 14)}",
            SlideTextStory.TableCell => $"表格 · {Match.Location.Row + 1} 行 {Match.Location.Column + 1} 列",
            _ when Match.Location.RootObjectId != Match.Location.ObjectId => "组合内文字",
            _ => "幻灯片文字"
        };
        public string Original => Compact(Match.Text, 60);
        public string Context => Plain(Match.Before + "【" + Compact(Match.Text, 32) + "】" + Match.After);
        public string Outcome => Replacement switch
        {
            { BlockedReason: { } reason } => reason,
            { WillChange: true, Replacement.Length: 0 } => "删除匹配文字",
            { WillChange: true } row => "替换为  " + Compact(row.Replacement, 72),
            _ => "原文已与替换文字一致"
        };
        public Visibility PreviewVisibility => UiState.Visible(Replacement is not null);
        public Visibility ContextVisibility => UiState.Visible(Match.Before.Length != 0 || Match.After.Length != 0);

        private static string Compact(string text, int limit)
        {
            if (text.Length <= limit) return Plain(text);
            int end = char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;
            return Plain(text[..end]) + "…";
        }

        private static string Plain(string text) => text.ReplaceLineEndings(" ↵ ").Replace('\t', ' ');
    }

    private sealed class SearchTools : Bindable, IDisposable
    {
        private const int PageSize = 128;
        private readonly PowerPointEditor _owner;
        private readonly LatestUiRequest _requests = new();
        private ImmutableArray<SlideSearchMatch> _matches = [];
        private SlideReplacePreview? _preview;
        private SlideSearchSelection? _selection;
        private Guid? _slideId;
        private bool _open, _replace, _options, _busy, _bindingRows, _applying;
        private bool _case, _wholeWord, _regex, _bold, _italic, _underline, _notes = true, _metadata = true, _comments = true;
        private int _scope, _page;
        private long _revision = -1;
        private string _query = "", _replacement = "", _status = "", _scopeLabel = "";
        private SlideSearchRow[] _rows = [];
        private SlideSearchRow? _selected;

        internal SearchTools(PowerPointEditor owner)
        {
            _owner = owner;
            Find = new(() => owner.OpenSearch(replace: false), () => owner.Session is not null);
            FindMode = new(() => SetMode(false));
            ReplaceMode = new(() => SetMode(true));
            Dismiss = new(() => Close());
            ToggleOptions = new(() => ShowOptions(!_options));
            UpdateScope = new(() => { CaptureScope(); Queue(); }, () => _scope != 0);
            ClearQuery = new(() => Query = "", () => Query.Length != 0);
            Previous = new(() => Step(-1), () => _matches.Length != 0);
            Next = new(() => Step(1), () => _matches.Length != 0);
            PreviousPage = new(() => SetPage(_page - 1), () => _page > 0);
            NextPage = new(() => SetPage(_page + 1), () => _page + 1 < PageCount);
            Preview = new(() => _ = RequestPreview(), () => owner.CanEdit && !_busy && _matches.Length != 0);
            ApplyAll = new(() => Apply(_preview!), () => CanApply && _preview!.ChangeCount != 0);
            ApplyOne = new(() => _ = RequestPreview(Selected!.Match), () => CanApply && Selected?.Replacement?.WillChange == true);
        }

        public WorksCommand Find { get; }
        public WorksCommand FindMode { get; }
        public WorksCommand ReplaceMode { get; }
        public WorksCommand Dismiss { get; }
        public WorksCommand ToggleOptions { get; }
        public WorksCommand UpdateScope { get; }
        public WorksCommand ClearQuery { get; }
        public WorksCommand Previous { get; }
        public WorksCommand Next { get; }
        public WorksCommand PreviousPage { get; }
        public WorksCommand NextPage { get; }
        public WorksCommand Preview { get; }
        public WorksCommand ApplyAll { get; }
        public WorksCommand ApplyOne { get; }

        public Visibility Visibility => UiState.Visible(_open);
        public Visibility NavigatorVisibility => UiState.Visible(!_open);
        public Visibility ReplaceVisibility => UiState.Visible(_replace);
        public Visibility OptionsVisibility => UiState.Visible(_options);
        public Visibility ResultsVisibility => UiState.Visible(!_options);
        public Visibility ScopeVisibility => UiState.Visible(_scope != 0);
        public Visibility PagingVisibility => UiState.Visible(!_options && PageCount > 1);
        public Visibility PreviewVisibility => UiState.Visible(_replace && _preview is null);
        public Visibility ConfirmVisibility => UiState.Visible(_replace && _preview is not null);
        public bool FindCurrent => !_replace;
        public bool ReplaceCurrent => _replace;
        public bool OptionsCurrent => _options;
        public string CountLabel => _matches.Length == 0 ? "" : $"{_matches.Length:N0} 处匹配";
        public string PageLabel => $"{_page + 1} / {PageCount}";
        public string ApplyLabel => $"应用 {_preview?.ChangeCount ?? 0} 处";
        public string ScopeLabel { get => _scopeLabel; private set => Set(ref _scopeLabel, value); }
        public string Status { get => _status; private set => Set(ref _status, value); }
        public SlideSearchRow[] Rows { get => _rows; private set => Set(ref _rows, value); }
        public IReadOnlyList<string> Scopes { get; } = ["整份演示文稿", "当前幻灯片", "当前选区"];

        public string Query { get => _query; set { if (Set(ref _query, value ?? "")) Queue(); } }
        public string Replacement { get => _replacement; set { if (Set(ref _replacement, value ?? "")) Queue(); } }
        public bool MatchCase { get => _case; set { if (Set(ref _case, value)) Queue(); } }
        public bool MatchWholeWord { get => _wholeWord; set { if (Set(ref _wholeWord, value)) Queue(); } }
        public bool Regex { get => _regex; set { if (Set(ref _regex, value)) Queue(); } }
        public bool Bold { get => _bold; set { if (Set(ref _bold, value)) Queue(); } }
        public bool Italic { get => _italic; set { if (Set(ref _italic, value)) Queue(); } }
        public bool Underline { get => _underline; set { if (Set(ref _underline, value)) Queue(); } }
        public bool IncludeNotes { get => _notes; set { if (Set(ref _notes, value)) Queue(); } }
        public bool IncludeMetadata { get => _metadata; set { if (Set(ref _metadata, value)) Queue(); } }
        public bool IncludeComments { get => _comments; set { if (Set(ref _comments, value)) Queue(); } }

        public int ScopeIndex
        {
            get => _scope;
            set
            {
                if (value is < 0 or > 2 || !Set(ref _scope, value)) return;
                CaptureScope();
                Notify(nameof(ScopeVisibility));
                Queue();
            }
        }

        public SlideSearchRow? Selected
        {
            get => _selected;
            set
            {
                if (_bindingRows || !Set(ref _selected, value)) return;
                ApplyOne.Requery();
                if (value is not null && !_owner.NavigateSearchMatch(value.Match, _revision))
                    Status = "内容已更新，请从最新结果重新定位。";
            }
        }

        private int PageCount => (_matches.Length + PageSize - 1) / PageSize;
        private bool CanApply => !_busy && _preview is not null && _owner.CanEdit && _owner.Session?.Snapshot.Revision == _preview.Revision;

        internal void Open(bool replace)
        {
            SetMode(replace);
            if (_open) return;
            _open = true;
            Notify(nameof(Visibility));
            Notify(nameof(NavigatorVisibility));
            CaptureScope();
            Queue();
        }

        internal void Close(bool activate = true)
        {
            if (!_open) return;
            _owner._tools.Comments.ClearSearchHit();
            _open = false;
            _requests.Cancel();
            _busy = false;
            _preview = null;
            _matches = [];
            _revision = -1;
            SetPage(0);
            Notify(nameof(Visibility));
            Notify(nameof(NavigatorVisibility));
            if (activate)
            {
                if (_owner._tools.PagesActive) _owner._tools.SetSide("");
                _owner.Activate();
            }
        }

        internal void Observe(DocumentSnapshot snapshot)
        {
            if (_open && !_applying && snapshot.Revision != _revision) Queue();
        }

        internal void Requery() => Find.Requery();

        internal void Step(int delta)
        {
            if (_matches.Length == 0) return;
            ShowOptions(false);
            int index = Selected is { } row ? (row.Index + delta + _matches.Length) % _matches.Length :
                delta > 0 ? 0 : _matches.Length - 1;
            if (_page != index / PageSize) SetPage(index / PageSize);
            Selected = Rows[index % PageSize];
            if (Selected is { } selected) _owner._searchResults?.ScrollIntoView(selected);
        }

        private void SetMode(bool replace)
        {
            if (replace == _replace) return;
            _replace = replace;
            Notify(nameof(FindCurrent));
            Notify(nameof(ReplaceCurrent));
            Notify(nameof(ReplaceVisibility));
            UpdateState();
        }

        private void ShowOptions(bool show)
        {
            if (show == _options) return;
            _options = show;
            Notify(nameof(OptionsCurrent));
            Notify(nameof(OptionsVisibility));
            Notify(nameof(ResultsVisibility));
            Notify(nameof(PagingVisibility));
        }

        private void CaptureScope()
        {
            _slideId = _scope != 0 ? _owner.CurrentSlide?.Id : null;
            _selection = _scope == 2 && _slideId is { } id && _owner._selection.Count != 0
                ? new(id, [.. _owner._selection], _owner._tableSelection) : null;
            ScopeLabel = _scope switch
            {
                1 when _slideId is not null => $"第 {_owner._index + 1} 张幻灯片",
                2 when _selection is null => "请先在画布中选择对象或表格单元格。",
                2 when _selection.TableCells is not null => $"第 {_owner._index + 1} 张 · 表格选区",
                2 => $"第 {_owner._index + 1} 张 · {_selection.ObjectIds.Length} 个对象",
                _ => ""
            };
        }

        private void Queue(string? completion = null)
        {
            _owner._tools.Comments.ClearSearchHit();
            _requests.Cancel();
            _matches = [];
            _preview = null;
            _busy = false;
            SetPage(0);
            if (!_open || _owner.Session is not { } session) return;
            Status = completion ?? "";
            bool hasQuery = Query.Length != 0 || Bold || Italic || Underline;
            if (hasQuery && (_scope != 2 || _selection is not null))
                _ = RunAsync(session, preview: false, only: null, completion);
            else if (hasQuery)
                Status = ScopeLabel;
        }

        private Task RequestPreview(SlideSearchMatch? only = null)
        {
            if (_owner.Session is not { IsReadOnly: false } session || !_owner.TryCommitPendingInput()) return Task.CompletedTask;
            if (only is not null && !CanApply) return Task.CompletedTask;
            ShowOptions(false);
            return RunAsync(session, preview: true, only, completion: null);
        }

        private async Task RunAsync(DocumentSession session, bool preview, SlideSearchMatch? only, string? completion)
        {
            using var request = _requests.Begin();
            if (request is null) return;
            var snapshot = session.Snapshot;
            var options = new SlideSearchOptions(Query, Regex ? SlideSearchPattern.RegularExpression : SlideSearchPattern.Text,
                MatchCase, Content(), _slideId, _selection, new(Bold ? true : null, Italic ? true : null, Underline ? true : null))
                { MatchWholeWord = MatchWholeWord };
            string replacement = Replacement;
            _revision = snapshot.Revision;
            _busy = true;
            Status = completion ?? (preview ? "正在生成替换预览…" : "正在查找…");
            UpdateState();
            try
            {
                if (!preview && completion is null) await Task.Delay(140, request.Token).ConfigureAwait(false);
                var result = await Task.Run(() =>
                {
                    var plan = preview ? PowerPointSdk.PreviewReplace(session, snapshot, options, replacement, request.Token, only) : null;
                    var matches = plan is not null ? [.. plan.Replacements.Select(row => row.Match)] :
                        PowerPointSdk.Find(snapshot, options, request.Token).Matches;
                    return (Plan: plan, Matches: matches);
                }, request.Token).ConfigureAwait(false);
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    if (!_open || !ReferenceEquals(session, _owner.Session) || snapshot.Revision != session.Snapshot.Revision) return;
                    _busy = false;
                    if (only is not null && result.Plan is { ChangeCount: > 0 } one)
                    {
                        Apply(one);
                        return;
                    }
                    if (only is not null)
                    {
                        Status = result.Plan?.Replacements.FirstOrDefault()?.BlockedReason ?? "所选匹配已变化，请重新预览。";
                        UpdateState();
                        return;
                    }
                    int? previous = preview ? Selected?.Index : null;
                    _preview = result.Plan;
                    _matches = result.Matches;
                    SetPage(preview ? _page : 0, previous);
                    Status = completion ?? (result.Plan is { } plan
                        ? PreviewStatus(plan)
                        : _matches.Length == 0 ? "没有匹配项" : "");
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
            catch (Exception error)
            {
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    _busy = false;
                    Status = error.Message;
                    UpdateState();
                }).ConfigureAwait(false);
            }
        }

        private SlideSearchContent Content()
        {
            var content = SlideSearchContent.Shapes | SlideSearchContent.Tables;
            if (IncludeNotes) content |= SlideSearchContent.Notes;
            if (IncludeComments) content |= SlideSearchContent.Comments;
            if (IncludeMetadata) content |= SlideSearchContent.AlternativeText | SlideSearchContent.ChartTitles;
            return content;
        }

        private void Apply(SlideReplacePreview preview)
        {
            if (_owner.Session is not { IsReadOnly: false } session || !_owner.TryCommitPendingInput()) return;
            try
            {
                var snapshot = session.Snapshot;
                preview.RequireCurrent(session, snapshot);
                if (preview.Edit is null) return;
                _applying = true;
                session.Execute(EditCommand.Create(snapshot, preview.Edit, "Desktop"));
                Queue($"已替换 {preview.ChangeCount} 处。可按 Ctrl+Z 撤销。");
            }
            catch (Exception error)
            {
                _preview = null;
                SetPage(_page);
                Status = error.Message;
            }
            finally { _applying = false; }
        }

        private void SetPage(int page, int? selected = null)
        {
            _page = Math.Clamp(page, 0, Math.Max(0, PageCount - 1));
            int start = _page * PageSize;
            int end = Math.Min(start + PageSize, _matches.Length);
            var rows = new SlideSearchRow[end - start];
            for (int index = start; index < end; index++)
                rows[index - start] = new(index, _matches[index], _preview?.Replacements[index]);
            _bindingRows = true;
            try
            {
                Rows = rows;
                _selected = selected is int index && index >= start && index < end ? rows[index - start] : null;
                Notify(nameof(Selected));
            }
            finally { _bindingRows = false; }
            UpdateState();
            if (!_options && Rows.Length != 0) _owner._searchResults?.ScrollIntoView(Selected ?? Rows[0]);
        }

        private void UpdateState()
        {
            Notify(nameof(CountLabel));
            Notify(nameof(PageLabel));
            Notify(nameof(PagingVisibility));
            Notify(nameof(PreviewVisibility));
            Notify(nameof(ConfirmVisibility));
            Notify(nameof(ApplyLabel));
            ClearQuery.Requery();
            UpdateScope.Requery();
            Previous.Requery();
            Next.Requery();
            PreviousPage.Requery();
            NextPage.Requery();
            Preview.Requery();
            ApplyOne.Requery();
            ApplyAll.Requery();
        }

        private static string PreviewStatus(SlideReplacePreview preview)
        {
            int blocked = preview.Replacements.Count(row => row.BlockedReason is not null);
            if (blocked > 0) return $"可替换 {preview.ChangeCount} 处，{blocked} 处受保护。";
            return preview.ChangeCount == 0 ? "没有需要替换的文字。" : $"可替换 {preview.ChangeCount} 处。请核对预览。";
        }

        public void Dispose() => _requests.Dispose();
    }
}
