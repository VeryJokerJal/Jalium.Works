using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public sealed partial class WordReferencesPanel
{
    private sealed class DirectoryState : Bindable
    {
        private readonly ReferenceModel _reference;
        private WordDirectoryKind _kind;
        private WordDirectoryMark? _editing;
        private string _main = "", _detail = "", _see = "";
        private int _bookmarkIndex, _categoryIndex;
        private bool _editingMark;

        internal DirectoryState(ReferenceModel reference)
        {
            _reference = reference;
            Switch = new(value =>
            {
                if (value is not string name || !Enum.TryParse<WordDirectoryKind>(name, out var kind) || kind == _kind) return;
                _kind = kind;
                EndDraft();
                _reference.Status = "";
                _reference.Refresh();
            });
            New = new(() => Edit(null), () => CanModify && !_editingMark);
            Change = new(() => Edit(_reference.Selected!.Mark), () => CanModify && !_editingMark && _reference.Selected?.Mark is not null);
            Remove = new(() => _reference.Request(new(WordReferenceActionKind.DeleteDirectoryMark) { DirectoryMark = _reference.Selected!.Mark }),
                () => CanModify && !_editingMark && _reference.Selected?.Mark is not null);
            Insert = new(() => _reference.Request(new(WordReferenceActionKind.InsertDirectory) { DirectoryKind = _kind }),
                () => CanModify && !_editingMark && _reference.Rows.Count > 0);
            Save = new(SaveMark, () => CanModify && _editingMark && !string.IsNullOrWhiteSpace(Main) &&
                (IsAuthority || string.IsNullOrWhiteSpace(See) || BookmarkIndex == 0));
            Cancel = new(EndDraft);
        }

        public WorksCommand Switch { get; }
        public WorksCommand New { get; }
        public WorksCommand Change { get; }
        public WorksCommand Remove { get; }
        public WorksCommand Insert { get; }
        public WorksCommand Save { get; }
        public WorksCommand Cancel { get; }
        public bool CanModify => _reference.CanModify;
        public bool IsIndex => _kind == WordDirectoryKind.Index;
        public bool IsAuthority => _kind == WordDirectoryKind.TableOfAuthorities;
        public Visibility IndexVisibility => UiState.Visible(IsIndex);
        public Visibility CategoryVisibility => UiState.Visible(IsAuthority);
        public Visibility ActionsVisibility => UiState.Visible(!_editingMark);
        public Visibility DraftVisibility => UiState.Visible(_editingMark);
        public Visibility SelectionVisibility => UiState.Visible(_reference.Selected?.Mark is not null);
        public string InsertLabel => IsIndex ? "插入索引" : "插入引文目录";
        public string MainLabel => IsIndex ? "主项" : "引文简称";
        public string DetailLabel => IsIndex ? "子项（可用 › 分层）" : "完整引文（简称可关联已有条目）";
        public string DraftTitle => _editing is null ? "新增标记" : "编辑标记";
        public IReadOnlyList<string> Categories { get; } = ["沿用已有引文类别", .. WordSdk.AuthorityCategories];
        public IReadOnlyList<string> RangeNames { get; private set; } = ["标记所在页"];
        public int CategoryIndex { get => _categoryIndex; set => Set(ref _categoryIndex, value); }
        public int BookmarkIndex { get => _bookmarkIndex; set { if (Set(ref _bookmarkIndex, value)) Save.Requery(); } }
        public string Main { get => _main; set { if (Set(ref _main, value)) Save.Requery(); } }
        public string Detail { get => _detail; set => Set(ref _detail, value); }
        public string See { get => _see; set { if (Set(ref _see, value)) Save.Requery(); } }

        internal IEnumerable<ReferenceRow> Read(TextDocument document)
        {
            string? selectedRange = RangeNames.ElementAtOrDefault(BookmarkIndex);
            RangeNames = ["标记所在页", .. TextNavigation.Bookmarks(document).Where(bookmark => bookmark.Start != bookmark.End)
                .Select(bookmark => bookmark.Name).Order(StringComparer.CurrentCultureIgnoreCase)];
            BookmarkIndex = Math.Max(0, RangeNames.ToList().IndexOf(selectedRange ?? ""));
            Notify(nameof(RangeNames));
            foreach (var mark in WordSdk.DirectoryMarks(document))
            {
                if (IsIndex && mark.IndexEntry is { } entry)
                    yield return new("索引", string.Join(" › ", entry.Levels), entry.CrossReference ??
                        (entry.PageRangeBookmark is { } bookmark ? $"范围 · {bookmark}" : "标记所在页"), Mark: mark);
                else if (IsAuthority && mark.Citation is { } citation)
                    yield return new("引文", citation.FullCitation ?? citation.ShortCitation,
                        $"{Categories[citation.Category ?? 0]} · {citation.ShortCitation}", Mark: mark);
            }
        }

        private void Edit(WordDirectoryMark? mark)
        {
            _editingMark = true;
            _editing = mark;
            Main = mark?.IndexEntry?.Levels[0] ?? mark?.Citation?.ShortCitation ?? "";
            Detail = mark?.IndexEntry is { } entry ? string.Join(" › ", entry.Levels.Skip(1)) : mark?.Citation?.FullCitation ?? "";
            See = mark?.IndexEntry?.CrossReference ?? "";
            CategoryIndex = mark?.Citation?.Category ?? 0;
            string? bookmark = mark?.IndexEntry?.PageRangeBookmark ?? mark?.Citation?.PageRangeBookmark;
            BookmarkIndex = Math.Max(0, RangeNames.ToList().IndexOf(bookmark ?? ""));
            _reference.Status = "";
            Requery();
        }

        private void SaveMark()
        {
            string? range = BookmarkIndex > 0 && BookmarkIndex < RangeNames.Count ? RangeNames[BookmarkIndex] : null;
            var action = new WordReferenceAction(WordReferenceActionKind.SaveDirectoryMark) { DirectoryMark = _editing };
            _reference.Request(IsIndex ? action with
            {
                IndexEntry = new([Main.Trim(), .. Detail.Split('›', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)],
                    range, Optional(See), _editing?.IndexEntry?.Identifier ?? "I")
            } : action with
            {
                Citation = new(Main.Trim(), Optional(Detail), CategoryIndex is >= 1 and <= 16 ? CategoryIndex : null, range)
            });

            static string? Optional(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        internal void EndDraft()
        {
            _editingMark = false;
            _editing = null;
            Requery();
        }

        internal void Requery()
        {
            New.Requery(); Change.Requery(); Remove.Requery(); Insert.Requery(); Save.Requery();
            Notify(nameof(CanModify)); Notify(nameof(IsIndex)); Notify(nameof(IsAuthority));
            Notify(nameof(IndexVisibility)); Notify(nameof(CategoryVisibility)); Notify(nameof(ActionsVisibility));
            Notify(nameof(DraftVisibility)); Notify(nameof(SelectionVisibility)); Notify(nameof(DraftTitle));
            Notify(nameof(InsertLabel)); Notify(nameof(MainLabel)); Notify(nameof(DetailLabel));
        }
    }
}
