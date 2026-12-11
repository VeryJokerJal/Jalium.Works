using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Documents;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private string? _pendingBookmark;

    /// <summary>Lets the host handle an explicit request to open a supported local file.</summary>
    public event EventHandler<TextFileLinkTarget>? FileLinkRequested;

    private readonly record struct NavigationRange(Guid ParagraphId, int Start, int Length, string Text);

    private abstract record NavigationDraft(long Revision, string Caption);
    private sealed record TableBookmarkDraft(Guid DocumentId, Guid TableId, CellRange Selection, long Revision)
        : NavigationDraft(Revision, $"表格选区 · {Selection}");

    private sealed record TextNavigationDraft(TextRangePoint Start, TextRangePoint End, long Revision, string Caption)
        : NavigationDraft(Revision, Caption)
    {
        public bool IsSingleParagraph => Start.ParagraphId == End.ParagraphId;
    }

    private sealed record NavigationRow(Guid ParagraphId, string Title, string Detail, ParagraphLink? Link, TextBookmarkRange? Bookmark)
    {
        public Guid Id => Link?.Id ?? Bookmark!.Id;
    }

    private void PresentParagraph(Paragraph visual, TextParagraph model, TextStyleResolver styles, TextStyleProperties style,
        WordTextCanvas? canvas = null, double? lineWidth = null)
    {
        canvas ??= _editor as WordTextCanvas;
        double width = lineWidth ?? PaperWidth - PaperPadding.Left - PaperPadding.Right;
        if (model.Links.IsEmpty)
        {
            foreach (var run in model.Runs)
                AddRun(run, false);
            return;
        }
        foreach (var segment in TextNavigation.Segments(model))
            AddRun(segment.Run, segment.Link is not null);

        void AddRun(TextRun run, bool linked)
        {
            bool projectStyle = run.Format.CharacterStyleId is not null || run.Format.Fonts is not null || run.Format.ThemeColor is not null ||
                linked || styles.HasDefaultCharacterStyle || style.Fonts is not null;
            if (!projectStyle || run.Picture is not null || run.Equation is not null || run.ContentControl is not null)
            {
                foreach (var inline in ProjectRun(run, canvas, width)) visual.Inlines.Add(inline);
                return;
            }
            var effective = styles.EffectiveRun(run.Format, style, linked);
            foreach (var fragment in TextScriptFontLayout.Split(run.Text, effective))
                foreach (var inline in ProjectRun(run with { Text = fragment.Text }, canvas, width, effective with { Font = fragment.Family }))
                    visual.Inlines.Add(inline);
        }
    }

    private NavigationRange? ReadNavigationRange(TextDocument document)
    {
        if (ReadNavigationSelection(document, includeCells: false) is not { } range ||
            range.First.Id != range.Last.Id || range.Start < 0 || range.Start > range.End || range.End > range.First.Text.Length) return null;
        return new(range.First.Id, range.Start, range.End - range.Start, range.First.Text);
    }

    private TextNavigationDraft? ReadNavigationDraft(TextDocument document, long revision)
    {
        if (ReadNavigationSelection(document, includeCells: true) is not { } selected) return null;
        var first = new TextRangePoint(selected.First.Id, selected.Start);
        var last = new TextRangePoint(selected.Last.Id, selected.End);
        var range = new TextBookmarkRange(Guid.Empty, "", first, last);
        if (!TextNavigation.CanLocate(document, range)) return null;
        string caption = first == last ? "光标位置" : NavigationTools.Caption(TextNavigation.BookmarkText(document, range, 120));
        return new(first, last, revision, caption);
    }

    private (TextParagraph First, int Start, TextParagraph Last, int End)? ReadNavigationSelection(TextDocument document, bool includeCells)
    {
        var cellDraft = includeCells ? _inlineCellDraft : null;
        var editor = cellDraft is null ? _editor : _inlineCellEditor;
        if (editor is null) return null;
        var selection = editor.Selection;
        var start = selection.Start;
        var end = selection.End;
        if (start.Paragraph is null && selection.IsEmpty && editor.CaretPosition is { } caret)
            start = end = caret;
        if (start.Paragraph is null && selection.IsEmpty)
        {
            var paragraphs = editor.Document.Blocks.OfType<Paragraph>();
            if (start.DocumentOffset == 0 && paragraphs.FirstOrDefault() is { } firstParagraph)
                start = end = firstParagraph.ContentStart;
            else if (start.DocumentOffset == editor.Document.ContentEnd.DocumentOffset && paragraphs.LastOrDefault() is { } lastParagraph)
                start = end = lastParagraph.ContentEnd;
        }
        return Point(start) is { } first && Point(end) is { } last ? (first.Model, first.Offset, last.Model, last.Offset) : null;

        (TextParagraph Model, int Offset)? Point(TextPointer pointer)
        {
            if (pointer.Paragraph is not { } paragraph) return null;
            var model = cellDraft is { } draft
                ? draft.Projected.TryGetValue(paragraph, out var cell) ? cell.Model : null
                : _paragraphMap.TryGetValue(paragraph, out var identity) ? document.Paragraphs.FirstOrDefault(item => item.Id == identity.Id) : null;
            if (model is null) return null;
            int visual = Math.Max(0, paragraph.ContentStart.GetOffsetToPosition(pointer) - ListPrefixLength(paragraph));
            return (model, TextOffset(model.Runs, visual));
        }
    }

    /// <summary>Reveals the current position of a named bookmark in this editor.</summary>
    public bool NavigateToBookmark(string name)
    {
        if (Session?.Snapshot.Document is not TextDocument document || TextNavigation.FindBookmark(document, name) is not { } bookmark)
            return false;
        if (_editor is null)
        {
            _pendingBookmark = bookmark.Name;
            return true;
        }
        if (IsPageViewOpen) ClosePageView(restoreFocus: false);
        return NavigateToBookmarkRange(bookmark, selectTableRange: false);
    }

    internal void StartTableBookmark(Guid tableId, CellRange selection, DocumentSnapshot snapshot)
    {
        if (!_tools.Navigation.StartTableBookmark(tableId, selection, snapshot)) return;
        if (GetTemplateChild("PART_NavigationTarget") is TextBox input && !input.Focus())
            Dispatcher.BeginInvoke(() =>
            {
                if (_tools.Navigation.IsOpen && ReferenceEquals(input, GetTemplateChild("PART_NavigationTarget")))
                    input.Focus();
            });
    }

    private bool NavigateToBookmarkRange(TextBookmarkRange bookmark, bool selectTableRange)
    {
        if (bookmark.TableColumns is null) return NavigateTo(bookmark.Start, bookmark.End);
        if (!TryCommitPendingInput() || Session?.Snapshot.Document is not TextDocument document ||
            TextNavigation.FindBookmark(document, bookmark.Name) is not { TableColumns: { } columns } current ||
            current.Id != bookmark.Id || !TextNavigation.TryGetTableBookmarkRange(document, current, out var range))
            return false;

        bool revealed = NavigateTo(current.Start, current.End);
        if (revealed && !selectTableRange && !_tools.TablesVisible) return true;
        if (_tables is not { } tables || _tools.PageBands.IsOpen && !_tools.PageBands.Close()) return revealed;
        _tools.TablesVisible = true;
        return _tools.TablesVisible && tables.SelectRange(columns.TableId, range, focus: selectTableRange) || revealed;
    }

    private bool HasFileLinkHost => FileLinkRequested is not null;
    private void RequestFileLink(TextFileLinkTarget target) => FileLinkRequested?.Invoke(this, target);

    private bool NavigateTo(Guid paragraphId, int start, int length, bool keepSearch = false) =>
        NavigateTo(new(paragraphId, start), new(paragraphId, start + length), keepSearch);

    private bool NavigateTo(TextRangePoint start, TextRangePoint end, bool keepSearch = false)
    {
        if (!TryCommitInlineCell()) return false;
        if (UnfoldForVisibleParagraphs([start.ParagraphId, end.ParagraphId])) RefreshFolds();
        if (_editor is not { } editor || Session?.Snapshot.Document is not TextDocument document) return false;
        var first = Position(start, afterPicture: true);
        if (first is null)
        {
            if (editor is not WordTextCanvas canvas) return false;
            foreach (var table in document.Tables)
            foreach (var cell in table.Rows.SelectMany(row => row.Cells))
            {
                if (!cell.Paragraphs.Any(paragraph => paragraph.Id == start.ParagraphId) ||
                    canvas.LocateInlineCell(table.Id, cell.Id) is not { } placement) continue;
                if (!keepSearch) _tools.Search.Close(restoreFocus: false);
                SelectBodyCell(placement.Cell);
                canvas.BringIntoView(placement.Bounds);
                return true;
            }
            return false;
        }
        var last = start == end ? first : Position(end, afterPicture: false) ?? first;
        if (!keepSearch)
        {
            _tools.Search.Close(restoreFocus: false);
            editor.Focus();
        }
        editor.Selection.Select(first, last);
        editor.CaretPosition = first;
        var bounds = first.GetCharacterRect(LogicalDirection.Forward);
        if (!bounds.IsEmpty) editor.BringIntoView(bounds);
        editor.InvalidateVisual();
        return true;

        TextPointer? Position(TextRangePoint point, bool afterPicture)
        {
            var paragraph = editor.Document.Blocks.OfType<Paragraph>()
                .FirstOrDefault(item => _paragraphMap.TryGetValue(item, out var identity) && identity.Id == point.ParagraphId);
            return paragraph is null ? null : GetBodyPosition(paragraph,
                RichTextOffset(ReadInlines(paragraph.Inlines).ToImmutableArray(), point.Offset, afterPicture));
        }
    }

    private sealed class NavigationTools : Bindable
    {
        private readonly WordEditor _owner;
        private bool _open, _bookmarkMode, _refreshing;
        private NavigationRow? _selected;
        private NavigationDraft? _draft;
        private string _target = "", _status = "";

        internal NavigationTools(WordEditor owner)
        {
            _owner = owner;
            Toggle = new(ToggleOpen);
            SelectMode = new(value =>
            {
                if (value is not string mode || !SetBookmarkMode(mode == "Bookmarks")) return;
                Refresh();
                StartDraft();
            });
            New = new(StartDraft, () => _owner.CanEdit);
            Save = new(Commit, () => CanWrite && Target.Trim().Length != 0);
            Remove = new(Delete, () => _owner.CanEdit && Selected is not null);
            Locate = new(() =>
            {
                if (Selected is { } item && !(item.Bookmark is { } mark
                    ? _owner.NavigateToBookmarkRange(mark, selectTableRange: true)
                    : item.Link is { } link && _owner.NavigateTo(item.ParagraphId, link.Start, link.Length)))
                    Status = "此位置已不可用。";
            }, () => Selected is not null);
            Follow = new(OpenTarget, () => Selected?.Link is { } link &&
                (link.Kind == TextLinkKind.Bookmark || TextNavigation.TryBrowserTarget(link, out _) ||
                    _owner.HasFileLinkHost && TextNavigation.TryFileTarget(link, _owner.Session?.Path, out _)));
        }

        public ObservableCollection<NavigationRow> Rows { get; } = [];
        public WorksCommand Toggle { get; }
        public WorksCommand SelectMode { get; }
        public WorksCommand New { get; }
        public WorksCommand Save { get; }
        public WorksCommand Remove { get; }
        public WorksCommand Locate { get; }
        public WorksCommand Follow { get; }
        public bool IsOpen => _open;
        public bool BookmarkMode => _bookmarkMode;
        public bool LinkMode => !BookmarkMode;
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility EmptyVisibility => UiState.Visible(Rows.Count == 0);
        public Visibility LinkActions => UiState.Visible(LinkMode);
        public Visibility RowActions => UiState.Visible(Selected is not null);
        public Visibility SaveVisibility => UiState.Visible(_owner.CanEdit && (LinkMode || Selected is null));
        public bool CanWrite => _owner.CanEdit && (Selected?.Link is not null || Selected is null && _draft is { });
        public bool TargetReadOnly => !CanWrite;
        public string TargetLabel => BookmarkMode ? "书签名称" : "链接目标";
        public string TargetHint => BookmarkMode ? "例如 Details" : "网址、文件或 #书签";
        public string SaveLabel => BookmarkMode ? "添加书签" : "保存链接";
        public string NewLabel => BookmarkMode ? "新建书签" : "从选区新建";
        public string LocateLabel => Selected?.Bookmark?.TableColumns is not null ? "定位选区" : "定位原文";
        public string Status { get => _status; private set => Set(ref _status, value); }
        public string Subject => Selected?.Title ?? _draft?.Caption ?? "请选择正文中的位置";
        public string Target
        {
            get => _target;
            set { if (Set(ref _target, value)) Save.Requery(); }
        }

        public NavigationRow? Selected
        {
            get => _selected;
            set
            {
                if (_refreshing || !Set(ref _selected, value)) return;
                _draft = null;
                Target = value?.Link is { } link ? DisplayTarget(link)
                    : value?.Bookmark?.Name ?? "";
                Status = "";
                UpdateCommands();
            }
        }

        internal void Close()
        {
            if (Set(ref _open, false, nameof(IsOpen))) Notify(nameof(Visibility));
        }

        internal void ClearDocument()
        {
            Close();
            Rows.Clear();
            Selected = null;
            _draft = null;
            Target = "";
            Status = "";
            UpdateCommands();
        }

        private void ToggleOpen()
        {
            if (IsOpen) { Close(); _owner.Activate(); return; }
            if (!Open()) return;
            Refresh();
            StartDraft();
        }

        private bool Open()
        {
            if (IsOpen) return true;
            if (!_owner._tools.Pictures.Close() ||
                _owner._tools.PageBands.IsOpen && !_owner._tools.PageBands.Close() ||
                !_owner.TryCommitPendingInput()) return false;
            _owner._tools.TablesVisible = false;
            _owner._tools.Sections.Close();
            _owner._tools.Protection.Close();
            _owner.CloseReferences();
            if (Set(ref _open, true, nameof(IsOpen))) Notify(nameof(Visibility));
            return true;
        }

        private bool SetBookmarkMode(bool bookmarks)
        {
            if (!Set(ref _bookmarkMode, bookmarks, nameof(BookmarkMode))) return false;
            Notify(nameof(LinkMode));
            Notify(nameof(TargetLabel));
            Notify(nameof(TargetHint));
            Notify(nameof(NewLabel));
            Notify(nameof(SaveLabel));
            Notify(nameof(LinkActions));
            return true;
        }

        internal bool StartTableBookmark(Guid tableId, CellRange selection, DocumentSnapshot snapshot)
        {
            if (!_owner.CanEdit || !Open()) return false;
            SetBookmarkMode(true);
            Refresh();
            SetDraft(new TableBookmarkDraft(snapshot.Document.Id, tableId, selection, snapshot.Revision));
            return true;
        }

        private void Refresh()
        {
            if (_owner.Session?.Snapshot.Document is TextDocument document) Refresh(document);
        }

        internal void Refresh(TextDocument document)
        {
            if (!IsOpen) return;
            var rows = new List<NavigationRow>();
            foreach (var paragraph in TextNavigation.Story(document))
            {
                if (BookmarkMode)
                {
                    foreach (var bookmark in paragraph.Bookmarks)
                    {
                        var mark = TextNavigation.Range(paragraph, bookmark);
                        string text = paragraph.Text;
                        string detail = mark.TableColumns is not null && TextNavigation.TryGetTableBookmarkRange(document, mark, out var selection)
                            ? $"表格选区 · {selection}"
                            : bookmark.End is not null ? "跨段选区 · " + Caption(text.AsSpan(bookmark.Start)) :
                                bookmark.Length == 0 ? "光标位置 · " + Caption(text) : Caption(text.AsSpan(bookmark.Start, bookmark.Length));
                        rows.Add(new(paragraph.Id, mark.Name, detail.TrimEnd(' ', '·'), null, mark));
                    }
                }
                else if (!paragraph.Links.IsEmpty)
                {
                    string text = paragraph.Text;
                    foreach (var link in paragraph.Links)
                        rows.Add(new(paragraph.Id, Caption(text.AsSpan(link.Start, link.Length)),
                            DisplayTarget(link), link, null));
                }
            }
            if (Rows.SequenceEqual(rows)) return;
            var selectedId = Selected?.Id;
            _refreshing = true;
            try
            {
                Rows.Clear();
                foreach (var row in rows) Rows.Add(row);
            }
            finally { _refreshing = false; }
            if (selectedId is { } id) Selected = rows.FirstOrDefault(row => row.Id == id);
            Notify(nameof(EmptyVisibility));
        }

        private void StartDraft()
        {
            var range = _owner.Session?.Snapshot is { Document: TextDocument document } snapshot
                ? _owner.ReadNavigationDraft(document, snapshot.Revision) : null;
            if (LinkMode && range is not null && (!range.IsSingleParagraph || range.Start == range.End)) range = null;
            SetDraft(range);
        }

        private void SetDraft(NavigationDraft? draft)
        {
            Selected = null;
            _draft = draft;
            Target = "";
            Status = _draft is null && _owner.CanEdit
                ? BookmarkMode ? "在正文中放置光标或选中文字。" : "选中一个段落中的文字，再从选区新建。"
                : "";
            UpdateCommands();
        }

        internal void UpdateCommands()
        {
            Notify(nameof(CanWrite));
            Notify(nameof(TargetReadOnly));
            Notify(nameof(Subject));
            Notify(nameof(RowActions));
            Notify(nameof(LocateLabel));
            Notify(nameof(SaveVisibility));
            New.Requery();
            Save.Requery();
            Remove.Requery();
            Follow.Requery();
            Locate.Requery();
        }

        private void Commit()
        {
            if (_owner.Session is not { IsReadOnly: false } session || session.Snapshot is not { Document: TextDocument document } snapshot)
                return;
            if (Selected is null && (_draft?.Revision != snapshot.Revision ||
                _draft is TableBookmarkDraft tableDraft && tableDraft.DocumentId != document.Id))
            {
                Status = "正文已变化，请重新选定范围。";
                return;
            }
            string value = Target.Trim();
            if (BookmarkMode)
            {
                if (!TextNavigation.IsBookmarkName(value))
                {
                    Status = "书签名称以字母或下划线开头，可包含数字。";
                    return;
                }
                if (TextNavigation.FindBookmark(document, value) is not null)
                {
                    Status = "文档中已有同名书签。";
                    return;
                }
                var id = Guid.NewGuid();
                try
                {
                    var bookmark = _draft switch
                    {
                        TextNavigationDraft range => new TextBookmarkRange(id, value, range.Start, range.End),
                        TableBookmarkDraft table => TextNavigation.CreateTableColumnBookmark(document, id, value, table.TableId, table.Selection),
                        _ => null
                    };
                    if (bookmark is not null &&
                        session.Execute(EditCommand.Create(snapshot, new SetTextBookmark(id, bookmark), "Desktop")).Changed)
                        SelectCommitted(id, "已添加书签。");
                }
                catch (Exception error) when (error is ArgumentException or InvalidDataException or InvalidOperationException)
                {
                    Status = error.Message;
                }
                return;
            }
            var draft = _draft as TextNavigationDraft;
            var paragraph = TextNavigation.Story(document).FirstOrDefault(item => item.Id == (Selected?.ParagraphId ?? draft?.Start.ParagraphId));
            if (paragraph is null) return;
            var existing = Selected?.Link;
            var candidate = existing ?? new ParagraphLink(Guid.NewGuid(), draft!.Start.Offset,
                draft.End.Offset - draft.Start.Offset, TextLinkKind.External, "");
            if (value.StartsWith('#'))
            {
                if (!TextNavigation.IsBookmarkName(value[1..]))
                {
                    Status = "请输入有效的 #书签名称。";
                    return;
                }
                candidate = candidate with { Kind = TextLinkKind.Bookmark, Target = value[1..], TargetAnchor = null };
            }
            else
            {
                bool unchanged = existing is not null && DisplayTarget(existing) == value;
                var external = candidate with
                {
                    Kind = TextLinkKind.External, Target = unchanged ? existing!.Target : value,
                    TargetAnchor = unchanged ? existing!.TargetAnchor : null
                };
                if (!unchanged && !TextNavigation.TryBrowserTarget(external, out _))
                {
                    if (!TextNavigation.TryFileTarget(external, _owner.Session?.Path, out var file))
                    {
                        Status = "输入网址、mailto 地址或本地文档。相对路径以当前文件所在文件夹为准。";
                        return;
                    }
                    if (file?.Bookmark is { } anchor)
                    {
                        if (!TextNavigation.IsBookmarkName(anchor))
                        {
                            Status = "文件路径后的 # 需要接有效的 Word 书签名称。";
                            return;
                        }
                        external = external with { Target = value[..value.IndexOf('#')], TargetAnchor = anchor };
                    }
                }
                candidate = external;
            }
            var links = existing is null ? paragraph.Links.Add(candidate) : paragraph.Links.Replace(existing, candidate);
            if (candidate == existing || _owner.Execute(new SetParagraphNavigation(paragraph.Id, links, paragraph.Bookmarks)))
                SelectCommitted(candidate.Id, "已保存链接。");
        }

        private void SelectCommitted(Guid id, string message)
        {
            Selected = Rows.FirstOrDefault(row => row.Id == id);
            Status = message;
        }

        private void Delete()
        {
            if (Selected is not { } item || _owner.Session?.Snapshot.Document is not TextDocument document) return;
            if (item.Bookmark is { } bookmark && _owner.Execute(new SetTextBookmark(bookmark.Id, null)))
                Status = "已移除书签。";
            else if (item.Link is { } link && TextNavigation.Story(document).FirstOrDefault(para => para.Id == item.ParagraphId) is { } paragraph &&
                _owner.Execute(new SetParagraphNavigation(paragraph.Id, paragraph.Links.Remove(link), paragraph.Bookmarks)))
                Status = "已移除链接。";
        }

        private void OpenTarget()
        {
            if (Selected?.Link is not { } link) return;
            if (link.Kind == TextLinkKind.Bookmark)
            {
                if (!_owner.NavigateToBookmark(link.Target)) Status = "没有找到可定位的目标书签。";
                return;
            }
            if (!TextNavigation.TryBrowserTarget(link, out var address) || address is null)
            {
                if (TextNavigation.TryFileTarget(link, _owner.Session?.Path, out var file) && file is not null)
                    _owner.RequestFileLink(file);
                return;
            }
            try { Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
            catch (Win32Exception) { Status = "系统没有可打开此地址的应用。"; }
        }

        private static string DisplayTarget(ParagraphLink link) => link.Kind == TextLinkKind.Bookmark ? "#" + link.Target :
            link.TargetAnchor is { Length: > 0 } anchor ? link.Target + "#" + anchor : link.Target;

        internal static string Caption(ReadOnlySpan<char> text)
        {
            int length = Math.Min(text.Length, 120);
            if (length < text.Length && char.IsHighSurrogate(text[length - 1])) length--;
            return text[..length].ToString().ReplaceLineEndings(" ").Trim();
        }
    }
}
