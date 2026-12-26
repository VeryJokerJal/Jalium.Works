using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private FrameworkElement? _searchPane;
    private ListBox? _searchResults;

    private void BindSearch()
    {
        if (_searchPane is not null) _searchPane.PreviewKeyDown -= SearchKeyDown;
        _searchPane = GetTemplateChild("PART_ExcelSearchPane") as FrameworkElement;
        if (_searchPane is not null) _searchPane.PreviewKeyDown += SearchKeyDown;
        _searchBox = GetTemplateChild("PART_SheetSearch") as TextBox;
        _searchResults = GetTemplateChild("PART_ExcelSearchResults") as ListBox;
    }

    /// <summary>Opens workbook search with the replacement field visible.</summary>
    public void FindAndReplace() => OpenSearch(replace: true);

    private void OpenSearch(bool replace)
    {
        if (ActiveSheet is null || Session is null || !TryCommitPendingInput() || _tools.Validation.AcceptReviewVisibility == Visibility.Visible) return;
        CancelCut();
        _tools.RangeFill.Close();
        _tools.Management.Close();
        _tools.Search.Open(replace);
        _searchBox?.Focus();
        _searchBox?.SelectAll();
    }

    private void SearchKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape) _tools.Search.Close();
        else if (args.Key == Key.Enter && _searchBox?.IsKeyboardFocusWithin == true) _tools.Search.Step(args.IsShiftDown ? -1 : 1);
        else return;
        args.Handled = true;
    }

    private sealed record SearchRow(int Index, ExcelSearchMatch Match, ExcelReplacement? Replacement)
    {
        public string Location => $"{Match.SheetName}  ·  {Match.Address}";
        public string Kind => Match.Target switch
        {
            ExcelSearchTarget.Formulas => "公式",
            ExcelSearchTarget.Notes => "备注",
            ExcelSearchTarget.Values => "显示值",
            ExcelSearchTarget.ThreadedComments when Match.Comment is { } comment => $"{(comment.IsReply ? "回复" : "批注")} · {comment.Author}",
            _ => "内容"
        };
        public string Original => Clip(Match.Text, Match.FirstMatch);
        public Visibility PreviewVisibility => UiState.Visible(Replacement is not null);
        public string Outcome
        {
            get
            {
                if (Replacement is not { } row) return "";
                if (row.BlockedReason is { } issue) return issue;
                if (!row.WillChange) return "保留内容";
                if (row.After.Length == 0) return Match.Comment is null ? "清除内容" : "清空正文";
                return "替换为  " + Clip(row.After, Math.Min(row.Match.FirstMatch, row.After.Length));
            }
        }
        public string MentionImpact => Replacement is { RemovedMentionCount: > 0 } row ? $"移除 {row.RemovedMentionCount:N0} 个提及关联" : "";
        public Visibility MentionImpactVisibility => UiState.Visible(Replacement?.RemovedMentionCount > 0);

        private static string Clip(string text, int focus)
        {
            int first = Math.Max(0, focus - 16);
            if (first > 0 && char.IsLowSurrogate(text[first])) first--;
            int end = Math.Min(first + 160, text.Length);
            if (end < text.Length && char.IsLowSurrogate(text[end])) end--;
            return (first > 0 ? "…" : "") + text[first..end].Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ') +
                (end < text.Length ? "…" : "");
        }
    }

    private sealed class SearchTools : Bindable
    {
        private const int PageSize = 250;
        private readonly ExcelEditor _owner;
        private readonly LatestUiRequest _latest = new();
        private string _query = "", _replacement = "", _status = "", _formatLabel = "全部格式";
        private int _target, _scope, _pattern, _pendingStep, _page;
        private bool _open, _replace, _options, _matchCase, _wholeCell, _wholeWord, _visibleOnly = true, _busy, _updating, _applying;
        private (Guid Sheet, CellRange Range)? _selection;
        private CellStyle? _format;
        private long _revision = -1;
        private ImmutableArray<ExcelSearchMatch> _matches = [];
        private ExcelReplacePreview? _preview;
        private SearchRow[] _rows = [];
        private SearchRow? _selected;

        internal SearchTools(ExcelEditor owner)
        {
            _owner = owner;
            Dismiss = new(() => Close());
            FindMode = new(() => SetMode(false));
            ReplaceMode = new(() => SetMode(true), () => owner.CanEdit);
            ToggleOptions = new(() => ShowOptions(!_options));
            ClearQuery = new(() => { Query = ""; owner._searchBox?.Focus(); }, () => Query.Length != 0);
            Stop = new(() => { _latest.Cancel(); _busy = false; Status = "已停止查找。"; Refresh(); }, () => _busy);
            CaptureFormat = new(() =>
            {
                if (owner.ActiveSheet is not { } sheet || owner._grid is not { } grid) return;
                _format = sheet.Cells.GetValueOrDefault(grid.Anchor)?.Style ?? new();
                FormatLabel = $"与 {sheet.Name} · {grid.Anchor} 格式相同";
                Invalidate();
            }, () => owner.ActiveSheet is not null && owner._grid is not null);
            ClearFormat = new(() => { _format = null; FormatLabel = "全部格式"; Invalidate(); }, () => _format is not null);
            Previous = new(() => Step(-1), () => Count != 0);
            Next = new(() => Step(1), () => Count != 0);
            PreviousPage = new(() => SetPage(_page - 1), () => _page > 0);
            NextPage = new(() => SetPage(_page + 1), () => (_page + 1) * PageSize < Count);
            Preview = new(() => { ShowOptions(false); _ = RunAsync(preview: true); }, () => owner.CanEdit && !_busy && Query.Length != 0);
            Confirm = new(() => { if (_preview is { } plan) Apply(plan); }, () => owner.CanEdit && !_busy && _preview is { Command: not null, ChangeCount: > 0 });
            ReplaceOne = new(() => _ = RunAsync(preview: true, only: Selected?.Match), () =>
                owner.CanEdit && !_busy && Selected?.Replacement is { WillChange: true });
        }

        public WorksCommand Dismiss { get; }
        public WorksCommand FindMode { get; }
        public WorksCommand ReplaceMode { get; }
        public WorksCommand ToggleOptions { get; }
        public WorksCommand ClearQuery { get; }
        public WorksCommand Stop { get; }
        public WorksCommand CaptureFormat { get; }
        public WorksCommand ClearFormat { get; }
        public WorksCommand Previous { get; }
        public WorksCommand Next { get; }
        public WorksCommand PreviousPage { get; }
        public WorksCommand NextPage { get; }
        public WorksCommand Preview { get; }
        public WorksCommand Confirm { get; }
        public WorksCommand ReplaceOne { get; }

        public IReadOnlyList<string> Targets { get; } = ["单元格内容", "显示值", "公式", "备注", "线程批注"];
        public IReadOnlyList<string> Scopes { get; } = ["当前工作表", "整个工作簿", "所选区域"];
        public IReadOnlyList<string> Patterns { get; } = ["普通文字", "通配符", "正则表达式"];
        public int PatternIndex
        {
            get => _pattern;
            set
            {
                if (value < 0 || value >= Patterns.Count || !Set(ref _pattern, value)) return;
                Notify(nameof(PatternHint));
                Notify(nameof(PatternHintVisibility));
                Invalidate();
            }
        }
        public string PatternHint => PatternIndex switch
        {
            1 => "用 * 匹配任意长度，? 匹配单个字符，~ 转义。",
            2 => @"例如 FY\d{2} 匹配 FY26。替换文字按原样写入，$1 保持不变。",
            _ => ""
        };
        public Visibility PatternHintVisibility => UiState.Visible(PatternIndex != 0);
        public int TargetIndex
        {
            get => _target;
            set
            {
                if (value < 0 || value >= Targets.Count || !Set(ref _target, value)) return;
                Notify(nameof(WholeMatchLabel));
                Invalidate();
            }
        }
        public int ScopeIndex
        {
            get => _scope;
            set
            {
                if (value is < 0 or > 2 || !Set(ref _scope, value)) return;
                if (value == 2) CaptureSelection();
                else Notify(nameof(SelectionVisibility));
                Invalidate();
            }
        }
        public bool MatchCase { get => _matchCase; set { if (Set(ref _matchCase, value)) Invalidate(); } }
        public bool MatchWholeCell { get => _wholeCell; set { if (Set(ref _wholeCell, value)) Invalidate(); } }
        public bool MatchWholeWord { get => _wholeWord; set { if (Set(ref _wholeWord, value)) Invalidate(); } }
        public bool VisibleOnly { get => _visibleOnly; set { if (Set(ref _visibleOnly, value)) Invalidate(); } }
        public string Query { get => _query; set { if (Set(ref _query, value ?? "")) Invalidate(); } }
        public string Replacement { get => _replacement; set { if (Set(ref _replacement, value ?? "") && (_preview is not null || _busy)) Invalidate(); } }
        public string Status
        {
            get => _status;
            private set { if (Set(ref _status, value)) Notify(nameof(StatusVisibility)); }
        }
        public Visibility StatusVisibility => UiState.Visible(Status.Length > 0);
        public string FormatLabel { get => _formatLabel; private set => Set(ref _formatLabel, value); }
        public SearchRow[] Rows { get => _rows; private set => Set(ref _rows, value); }
        public bool IsOpen => _open;
        public bool FindCurrent => !_replace;
        public bool ReplaceCurrent => _replace;
        public bool OptionsCurrent => _options;
        public Visibility Visibility => UiState.Visible(_open);
        public Visibility OptionsVisibility => UiState.Visible(_options);
        public Visibility ResultsVisibility => UiState.Visible(!_options && Count > 0);
        public Visibility EmptyVisibility => UiState.Visible(!_options && Count == 0);
        public Visibility ReplaceVisibility => UiState.Visible(_replace);
        public Visibility CountVisibility => UiState.Visible(HasQuery);
        public Visibility PagingVisibility => UiState.Visible(!_options && Count > PageSize);
        public Visibility BusyVisibility => UiState.Visible(_busy);
        public Visibility PreviewVisibility => UiState.Visible(_preview?.Command is null);
        public Visibility ConfirmVisibility => UiState.Visible(_preview?.Command is not null);
        public string PageLabel => $"{_page + 1:N0} / {Math.Max(1, (Count + PageSize - 1) / PageSize):N0}";
        public string CountLabel => _busy ? "正在查找…" : _preview is { BatchError: null } plan
            ? $"匹配 {plan.OccurrenceCount:N0} 处 · 可替换 {plan.ChangeCount:N0} 条" : $"匹配 {Count:N0} {ResultUnit}";
        public string WholeMatchLabel => (ExcelSearchTarget)_target switch
        {
            ExcelSearchTarget.ThreadedComments => "匹配整条消息",
            ExcelSearchTarget.Notes => "匹配整条备注",
            _ => "匹配整格"
        };
        public string EmptyLabel => _busy ? "正在查找" : HasQuery ? "暂无结果" : "查找工作表内容";
        public string EmptyHint => HasQuery ? "可以调整查找文字或范围。" : "输入文字，或从选项中指定单元格格式。";
        public string ReplaceLabel => $"替换 {_preview?.ChangeCount ?? 0:N0} {((ExcelSearchTarget)_target == ExcelSearchTarget.ThreadedComments ? "条" : "个")}";
        public string SelectionLabel => _scope == 2 && _selection is { } area ? area.Range.ToString() : "";
        public Visibility SelectionVisibility => UiState.Visible(_scope == 2 && _selection is not null);
        private bool HasQuery => Query.Length != 0 || _format is not null;
        private int Count => _preview?.Replacements.Length ?? _matches.Length;
        private string ResultUnit => (ExcelSearchTarget)_target == ExcelSearchTarget.ThreadedComments ? "条消息" : "个单元格";

        public SearchRow? Selected
        {
            get => _selected;
            set
            {
                if (!Set(ref _selected, value)) return;
                ReplaceOne.Requery();
                if (_updating || value is null || _owner.Session?.Snapshot.Revision != _revision) return;
                Navigate(value.Match);
            }
        }

        internal void Open(bool replace)
        {
            CaptureSelection();
            SetMode(replace && _owner.CanEdit);
            if (!_open)
            {
                _open = true;
                Notify(nameof(IsOpen)); Notify(nameof(Visibility));
                Invalidate();
            }
            else if (_scope == 2) Invalidate();
        }

        internal void Close(bool restoreFocus = true)
        {
            if (!_open) return;
            _open = false;
            _latest.Cancel();
            Reset();
            Notify(nameof(IsOpen)); Notify(nameof(Visibility));
            if (restoreFocus) _owner.Activate();
        }

        internal void Dispose() => _latest.Dispose();
        internal void OnRevision(long revision) { if (_open && !_applying && _revision != revision) Invalidate(); }
        internal void OnSheetChange() { if (_open && _scope == 0) Invalidate(); }
        internal void Invalidate()
        {
            _latest.Cancel();
            Reset();
            Status = "";
            if (_open && HasQuery) _ = RunAsync(preview: false, delay: true);
        }

        internal void Step(int direction)
        {
            if (Count == 0)
            {
                if (_busy) _pendingStep = direction;
                return;
            }
            ShowOptions(false);
            int index = Selected is { } row ? (row.Index + direction + Count) % Count : direction > 0 ? 0 : Count - 1;
            SetPage(index / PageSize, index);
            if (Selected is not null) _owner._searchResults?.ScrollIntoView(Selected);
        }

        private void CaptureSelection()
        {
            _selection = _owner._grid is { } grid && _owner.ActiveSheet is { } sheet ? (sheet.Id, grid.Selection) : null;
            Notify(nameof(SelectionLabel));
            Notify(nameof(SelectionVisibility));
        }

        private void SetMode(bool replace)
        {
            if (_replace == replace) return;
            _replace = replace;
            Notify(nameof(ReplaceVisibility)); Notify(nameof(FindCurrent)); Notify(nameof(ReplaceCurrent));
            if (_preview is not null || _busy) Invalidate();
            _owner._searchBox?.Focus();
        }

        private void ShowOptions(bool open)
        {
            if (_options == open) return;
            _options = open;
            Notify(nameof(OptionsVisibility)); Notify(nameof(OptionsCurrent));
            Notify(nameof(ResultsVisibility)); Notify(nameof(EmptyVisibility)); Notify(nameof(PagingVisibility));
        }

        private void Navigate(ExcelSearchMatch match)
        {
            if (_owner._workbook?.Sheets.FirstOrDefault(sheet => sheet.Id == match.SheetId) is { IsVisible: false })
            {
                Status = "匹配项位于隐藏工作表。";
                return;
            }
            if (match.Comment is { } comment)
            {
                if (!_owner._tools.Comments.CanReveal(match.SheetId, match.Address))
                {
                    Status = "请先发送或放弃批注草稿，再定位这条消息。";
                    return;
                }
                _owner.SelectSheet(match.SheetId, fromSearch: true);
                _owner._tools.Comments.Reveal(match.Address, comment, _revision);
                return;
            }
            if (!match.IsVisible) { Status = $"{match.SheetName} · {match.Address} 位于隐藏行或列。"; return; }
            _owner.SelectSheet(match.SheetId, fromSearch: true);
            if (_owner.Session?.Snapshot.Revision == _revision)
                _owner._grid?.Select(match.Address, match.Address, scroll: true);
        }

        private async Task RunAsync(bool preview, bool delay = false, ExcelSearchMatch? only = null, string? completed = null)
        {
            if (_owner.Session is not { } session || _owner.ActiveSheet is not { } sheet || !HasQuery) return;
            if (_scope == 2 && _selection is null) { Status = "请选择要查找的单元格区域。"; return; }
            var snapshot = session.Snapshot;
            _revision = snapshot.Revision;
            var options = new ExcelSearchOptions(Query, (ExcelSearchTarget)_target, _scope switch { 1 => null, 2 => _selection?.Sheet, _ => sheet.Id },
                _scope == 2 ? _selection?.Range : null, MatchCase, MatchWholeCell, PatternIndex == 1, VisibleOnly, _format,
                _owner.FormulaLocale, CultureInfo.CurrentCulture.Name)
            {
                UseRegularExpression = PatternIndex == 2, MatchWholeWord = MatchWholeWord
            };
            if (only is { } selected)
                options = options with { SheetId = selected.SheetId, Selection = new CellRange(selected.Address, selected.Address),
                    CommentMessageId = selected.Comment?.MessageId };
            string replacement = Replacement;
            using var request = _latest.Begin();
            if (request is null) return;
            _busy = true;
            if (preview) Status = "正在核对替换…";
            Refresh();
            var progress = new Progress<WorksheetSearchProgress>(value =>
            {
                if (value.ScannedCells > 0 && value.ScannedCells < value.TotalCells)
                    _ = UiState.PublishAsync(_owner.Dispatcher, request, () =>
                    {
                        if (_busy) Status = $"已查找 {value.ScannedCells:N0} / {value.TotalCells:N0} 个单元格";
                    });
            });
            try
            {
                if (delay) await Task.Delay(140, request.Token).ConfigureAwait(false);
                ExcelReplacePreview? plan = preview ? await Task.Run(() => ExcelSdk.PreviewReplace(session.SaveSessionId, snapshot, options, replacement, progress,
                    request.Token), request.Token).ConfigureAwait(false) : null;
                var found = plan is null ? (await Task.Run(() => ExcelSdk.FindMatches(snapshot, options, progress, request.Token),
                    request.Token).ConfigureAwait(false)).Matches : [];
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    if (!_open || !ReferenceEquals(session, _owner.Session) || session.Snapshot.Revision != _revision) return;
                    if (only is not null && plan is { Command: not null, ChangeCount: > 0 }) { Apply(plan); return; }
                    _matches = found;
                    _preview = plan;
                    SetPage(0);
                    Status = completed ?? (plan is null ? "" : plan.BatchError ?? ImpactSummary(plan));
                    int step = _pendingStep;
                    _pendingStep = 0;
                    if (step != 0 && Count > 0) Step(step);
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException or InvalidDataException or UnauthorizedAccessException)
            {
                await UiState.PublishAsync(_owner.Dispatcher, request, () => Status = error.Message).ConfigureAwait(false);
            }
            finally
            {
                await UiState.PublishAsync(_owner.Dispatcher, request, () => { _busy = false; Refresh(); }).ConfigureAwait(false);
            }
        }

        private void Apply(ExcelReplacePreview plan)
        {
            if (!_owner.RequireSingleWorksheet()) return;
            if (plan.Command is not { } edit || _owner.Session is not { } session || !_owner.TryCommitPendingInput() ||
                _owner._tools.Validation.AcceptReviewVisibility == Visibility.Visible) return;
            try
            {
                var snapshot = session.Snapshot;
                plan.RequireOwner(session);
                if (snapshot.Document.Id != plan.DocumentId || snapshot.Revision != plan.Revision)
                    throw new EditConflictException("工作簿已更新，请重新预览替换。");
                _applying = true;
                session.Execute(EditCommand.Create(snapshot, edit, "Desktop"));
                Reset();
                Status = $"已替换 {plan.ChangeCount:N0} {ResultUnit}。可按 Ctrl+Z 撤销。";
                _ = RunAsync(preview: false, completed: Status);
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException or InvalidDataException or UnauthorizedAccessException)
            {
                Reset();
                Status = error.Message;
            }
            finally { _applying = false; }
        }

        private void SetPage(int page, int? select = null)
        {
            _page = page;
            int start = page * PageSize;
            _updating = true;
            try
            {
                Selected = null;
                Rows = Enumerable.Range(start, Math.Min(PageSize, Count - start)).Select(index => _preview is { } plan
                    ? new SearchRow(index, plan.Replacements[index].Match, plan.Replacements[index]) : new(index, _matches[index], null)).ToArray();
            }
            finally { _updating = false; }
            if (select is { } indexWithinResults) Selected = Rows[indexWithinResults - start];
            Refresh();
            if (select is null && !_options && Rows.Length > 0) _owner._searchResults?.ScrollIntoView(Rows[0]);
        }

        private void Reset()
        {
            _busy = false;
            _pendingStep = 0;
            _matches = [];
            _preview = null;
            SetPage(0);
        }

        internal void Refresh()
        {
            Notify(nameof(CountVisibility)); Notify(nameof(CountLabel)); Notify(nameof(ResultsVisibility)); Notify(nameof(EmptyVisibility));
            Notify(nameof(EmptyLabel)); Notify(nameof(EmptyHint)); Notify(nameof(BusyVisibility)); Notify(nameof(PagingVisibility));
            Notify(nameof(PageLabel)); Notify(nameof(PreviewVisibility)); Notify(nameof(ConfirmVisibility)); Notify(nameof(ReplaceLabel));
            FindMode.Requery(); ReplaceMode.Requery(); Preview.Requery(); Confirm.Requery(); ReplaceOne.Requery(); Stop.Requery();
            ClearQuery.Requery(); CaptureFormat.Requery(); ClearFormat.Requery(); Previous.Requery(); Next.Requery(); PreviousPage.Requery(); NextPage.Requery();
        }

        private static string ImpactSummary(ExcelReplacePreview preview)
        {
            int skipped = preview.Replacements.Count(row => row.BlockedReason is not null);
            var effects = new List<string>();
            if (skipped > 0) effects.Add($"跳过 {skipped:N0} 条");
            if (preview.RemovedMentionCount > 0) effects.Add($"移除 {preview.RemovedMentionCount:N0} 个提及关联");
            if (preview.RelatedCellChanges > 0) effects.Add($"同步更新 {preview.RelatedCellChanges:N0} 个引用");
            return string.Join(" · ", effects);
        }
    }
}
