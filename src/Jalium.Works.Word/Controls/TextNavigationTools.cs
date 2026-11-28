using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using Jalium.UI;
using Jalium.UI.Documents;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private readonly record struct NavigationRange(Guid ParagraphId, int Start, int Length, string Text);

    private sealed record NavigationRow(Guid ParagraphId, string Title, string Detail, ParagraphLink? Link, ParagraphBookmark? Bookmark)
    {
        public Guid Id => Link?.Id ?? Bookmark!.Id;
        public int Start => Link?.Start ?? Bookmark!.Start;
        public int Length => Link?.Length ?? Bookmark!.Length;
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
        if (_editor is not { } editor) return null;
        var selection = editor.Selection;
        var start = selection.Start;
        var end = selection.End;
        if (start.Paragraph is null && selection.IsEmpty && editor.CaretPosition is { } caret)
            start = end = caret;
        if (start.Paragraph is null && selection.IsEmpty && start.DocumentOffset == 0 &&
            editor.Document.Blocks.OfType<Paragraph>().FirstOrDefault() is { } firstParagraph)
            start = end = firstParagraph.ContentStart;
        if (start.Paragraph is not { } paragraph || !ReferenceEquals(end.Paragraph, paragraph) ||
            !_paragraphMap.TryGetValue(paragraph, out var identity) ||
            document.Paragraphs.FirstOrDefault(item => item.Id == identity.Id) is not { } model)
            return null;
        string text = model.Text;
        int prefix = ListPrefixLength(paragraph);
        int first = TextOffset(model.Runs, Math.Max(0, paragraph.ContentStart.GetOffsetToPosition(start) - prefix));
        int last = TextOffset(model.Runs, Math.Max(0, paragraph.ContentStart.GetOffsetToPosition(end) - prefix));
        return first >= 0 && last >= first && last <= text.Length ? new NavigationRange(model.Id, first, last - first, text) : null;
    }

    private bool NavigateTo(Guid paragraphId, int start, int length, bool keepSearch = false)
    {
        RevealChapterParagraph(paragraphId);
        if (_editor is not { } editor) return false;
        var target = editor.Document.Blocks.OfType<Paragraph>()
            .FirstOrDefault(paragraph => _paragraphMap.TryGetValue(paragraph, out var identity) && identity.Id == paragraphId);
        if (target is null)
            return false;
        var runs = ReadInlines(target.Inlines).ToImmutableArray();
        int left = RichTextOffset(runs, start, afterPicture: true);
        int right = length == 0 ? left : RichTextOffset(runs, start + length, afterPicture: false);
        if (GetBodyPosition(target, left) is not { } first || GetBodyPosition(target, right) is not { } last)
            return false;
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
    }

    private sealed class NavigationTools : Bindable
    {
        private readonly WordEditor _owner;
        private bool _open, _bookmarkMode, _refreshing;
        private NavigationRow? _selected;
        private NavigationRange? _draft;
        private string _target = "", _status = "";

        internal NavigationTools(WordEditor owner)
        {
            _owner = owner;
            Toggle = new(ToggleOpen);
            SelectMode = new(value =>
            {
                if (value is not string mode || !Set(ref _bookmarkMode, mode == "Bookmarks", nameof(BookmarkMode))) return;
                Notify(nameof(LinkMode));
                Notify(nameof(TargetLabel));
                Notify(nameof(TargetHint));
                Notify(nameof(SaveLabel));
                Notify(nameof(LinkActions));
                Refresh();
                StartDraft();
            });
            New = new(StartDraft, () => _owner.CanEdit);
            Save = new(Commit, () => CanWrite && Target.Trim().Length != 0);
            Remove = new(Delete, () => _owner.CanEdit && Selected is not null);
            Locate = new(() =>
            {
                if (Selected is { } item && !_owner.NavigateTo(item.ParagraphId, item.Start, item.Length))
                    Status = "此位置已不可用。";
            }, () => Selected is not null);
            Follow = new(OpenTarget, () => Selected?.Link is { } link &&
                (link.Kind == TextLinkKind.Bookmark || TextNavigation.TryBrowserTarget(link, out _)));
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
        public string TargetHint => BookmarkMode ? "例如 Details" : "网址、邮件链接或 #书签名称";
        public string SaveLabel => BookmarkMode ? "添加书签" : "保存链接";
        public string Status { get => _status; private set => Set(ref _status, value); }
        public string Subject => Selected?.Title ?? (_draft is { } range
            ? range.Length == 0 ? "光标位置" : Caption(range.Text.AsSpan(range.Start, range.Length))
            : "请选择正文中的位置");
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
                Target = value?.Link is { } link ? (link.Kind == TextLinkKind.Bookmark ? "#" : "") + link.Target
                    : value?.Bookmark?.Name ?? "";
                Status = "";
                UpdateCommands();
            }
        }

        internal void Close()
        {
            if (Set(ref _open, false, nameof(IsOpen))) Notify(nameof(Visibility));
        }

        private void ToggleOpen()
        {
            if (IsOpen) { Close(); _owner.Activate(); return; }
            if (!_owner._tools.Pictures.Close()) return;
            if (_owner._tools.PageBands.IsOpen && !_owner._tools.PageBands.Close()) return;
            _owner.CommitPendingInput();
            _owner._tools.TablesVisible = false;
            _owner._tools.Sections.Close();
            _owner._tools.Protection.Close();
            _owner.CloseReferences();
            if (Set(ref _open, true, nameof(IsOpen))) Notify(nameof(Visibility));
            Refresh();
            StartDraft();
        }

        private void Refresh()
        {
            if (_owner.Session?.Snapshot.Document is TextDocument document) Refresh(document);
        }

        internal void Refresh(TextDocument document)
        {
            if (!IsOpen) return;
            var rows = new List<NavigationRow>();
            foreach (var paragraph in document.Paragraphs)
            {
                if (BookmarkMode)
                {
                    foreach (var bookmark in paragraph.Bookmarks)
                        rows.Add(new(paragraph.Id, bookmark.Name, Caption(paragraph.Text.AsSpan()), null, bookmark));
                }
                else if (!paragraph.Links.IsEmpty)
                {
                    string text = paragraph.Text;
                    foreach (var link in paragraph.Links)
                        rows.Add(new(paragraph.Id, Caption(text.AsSpan(link.Start, link.Length)),
                            (link.Kind == TextLinkKind.Bookmark ? "#" : "") + link.Target, link, null));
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
            Selected = null;
            _draft = _owner.Session?.Snapshot.Document is TextDocument document ? _owner.ReadNavigationRange(document) : null;
            if (LinkMode && _draft is { Length: 0 }) _draft = null;
            Target = "";
            Status = _draft is null && _owner.CanEdit
                ? BookmarkMode ? "把光标放在单个段落内。" : "选中一个段落中的文字，再从选区新建。"
                : "";
            UpdateCommands();
        }

        internal void UpdateCommands()
        {
            Notify(nameof(CanWrite));
            Notify(nameof(TargetReadOnly));
            Notify(nameof(Subject));
            Notify(nameof(RowActions));
            Notify(nameof(SaveVisibility));
            New.Requery();
            Save.Requery();
            Remove.Requery();
            Follow.Requery();
            Locate.Requery();
        }

        private void Commit()
        {
            if (_owner.Session?.Snapshot.Document is not TextDocument document) return;
            var paragraph = document.Paragraphs.FirstOrDefault(item => item.Id == (Selected?.ParagraphId ?? _draft?.ParagraphId));
            if (paragraph is null || Selected is null && paragraph.Text != _draft?.Text)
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
                var range = _draft!.Value;
                var bookmark = new ParagraphBookmark(Guid.NewGuid(), value, range.Start, range.Length);
                if (_owner.Execute(new SetParagraphNavigation(paragraph.Id, paragraph.Links, paragraph.Bookmarks.Add(bookmark))))
                    SelectCommitted(bookmark.Id, "已添加书签。");
                return;
            }
            var existing = Selected?.Link;
            var candidate = existing ?? new ParagraphLink(Guid.NewGuid(), _draft!.Value.Start, _draft.Value.Length, TextLinkKind.External, "");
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
                var external = candidate with
                {
                    Kind = TextLinkKind.External, Target = value,
                    TargetAnchor = existing?.Target == value ? existing.TargetAnchor : null
                };
                if (existing?.Target != value && !TextNavigation.TryBrowserTarget(external, out _) &&
                    !(Uri.TryCreate(value, UriKind.Absolute, out var file) && file.IsFile))
                {
                    Status = "请输入网址、mailto 链接、文件地址或 #书签名称。";
                    return;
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
            if (Selected is not { } item || _owner.Session?.Snapshot.Document is not TextDocument document ||
                document.Paragraphs.FirstOrDefault(paragraph => paragraph.Id == item.ParagraphId) is not { } paragraph)
                return;
            if (_owner.Execute(new SetParagraphNavigation(paragraph.Id,
                item.Link is { } link ? paragraph.Links.Remove(link) : paragraph.Links,
                item.Bookmark is { } bookmark ? paragraph.Bookmarks.Remove(bookmark) : paragraph.Bookmarks)))
                Status = "已移除。";
        }

        private void OpenTarget()
        {
            if (Selected?.Link is not { } link) return;
            if (link.Kind == TextLinkKind.Bookmark)
            {
                if (_owner.Session?.Snapshot.Document is TextDocument document)
                    foreach (var paragraph in document.Paragraphs)
                        if (paragraph.Bookmarks.FirstOrDefault(bookmark => bookmark.Name.Equals(link.Target, StringComparison.OrdinalIgnoreCase)) is { } match
                            && _owner.NavigateTo(paragraph.Id, match.Start, match.Length))
                            return;
                Status = "没有找到目标书签。";
                return;
            }
            if (!TextNavigation.TryBrowserTarget(link, out var address) || address is null) return;
            try { Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
            catch (Win32Exception) { Status = "系统没有可打开此地址的应用。"; }
        }

        private static string Caption(ReadOnlySpan<char> text)
            => text[..Math.Min(text.Length, 120)].ToString().ReplaceLineEndings(" ").Trim();
    }
}
