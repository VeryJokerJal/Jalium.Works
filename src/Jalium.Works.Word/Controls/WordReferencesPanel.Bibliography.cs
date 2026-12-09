using System.Collections.Immutable;
using System.Collections.ObjectModel;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public sealed partial class WordReferencesPanel
{
    private sealed record SourceRow(WordBibliographySource Source, string Title, string Byline, string Tag);

    private sealed class BibliographyState : Bindable
    {
        private static readonly (string Native, string Label, string Container, string ContainerLabel)[] SourceTypes =
        [
            ("Book", "书籍", "Publisher", "出版社"),
            ("JournalArticle", "期刊论文", "JournalName", "期刊名称"),
            ("ArticleInAPeriodical", "期刊文章", "PeriodicalTitle", "刊物名称"),
            ("DocumentFromInternetSite", "网页", "InternetSiteTitle", "站点名称"),
            ("InternetSite", "网站", "InternetSiteTitle", "站点名称"),
            ("Report", "报告", "Institution", "发布机构"),
            ("ConferenceProceedings", "会议论文", "ConferenceName", "会议名称")
        ];

        private readonly ReferenceModel _panel;
        private ImmutableArray<TextCustomXmlItem> _items;
        private WordBibliographyStyleInfo _style = new(WordBibliographyStyle.ApaSixthEdition, "APA（第 6 版）", null);
        private SourceRow? _selected;
        private WordBibliographySource? _original;
        private bool _editing, _organization, _loading;
        private int _type, _selectedStyle;
        private string _title = "", _tag = "", _author = "", _year = "", _container = "", _location = "", _url = "", _pages = "", _citationPages = "";

        internal BibliographyState(ReferenceModel panel)
        {
            _panel = panel;
            New = new(() => Begin(null), () => panel.CanModify && !_editing);
            Edit = new(() => Begin(Selected!.Source), () => panel.CanModify && !_editing && Selected is not null);
            Remove = new(() => panel.Request(new(WordReferenceActionKind.RemoveBibliographySource, Text: Selected!.Tag)),
                () => panel.CanModify && !_editing && Selected is not null);
            Save = new(SaveDraft, () => panel.CanModify && _editing && !string.IsNullOrWhiteSpace(Title));
            Cancel = new(EndDraft);
            Insert = new(() => panel.Request(new(WordReferenceActionKind.InsertBibliographyCitation)
            {
                BibliographyCitation = new(Selected!.Tag) { Pages = string.IsNullOrWhiteSpace(CitationPages) ? null : CitationPages.Trim() }
            }), () => panel.CanModify && !_editing && Selected is not null && _style.BuiltIn is not null);
            Generate = new(() => panel.Request(new(WordReferenceActionKind.InsertBibliography)),
                () => panel.CanModify && !_editing && Sources.Count > 0 && _style.BuiltIn is not null);
        }

        public ObservableCollection<SourceRow> Sources { get; } = [];
        public WorksCommand New { get; }
        public WorksCommand Edit { get; }
        public WorksCommand Remove { get; }
        public WorksCommand Save { get; }
        public WorksCommand Cancel { get; }
        public WorksCommand Insert { get; }
        public WorksCommand Generate { get; }
        public IReadOnlyList<string> Styles => _style.BuiltIn is null
            ? ["APA（第 6 版）", "IEEE", _style.Name] : ["APA（第 6 版）", "IEEE"];
        public IReadOnlyList<string> Types => _original is { } source && Array.FindIndex(SourceTypes, type => type.Native == source.SourceType) < 0
            ? [.. SourceTypes.Select(type => type.Label), source.SourceType] : [.. SourceTypes.Select(type => type.Label)];

        public int StyleIndex
        {
            get => _selectedStyle;
            set
            {
                if (_loading || !_panel.CanModify || value == _selectedStyle || value is < 0 or > 1) return;
                _panel.Request(new(WordReferenceActionKind.SetBibliographyStyle) { BibliographyStyle = (WordBibliographyStyle)value });
            }
        }

        public int TypeIndex
        {
            get => _type;
            set
            {
                if (!Set(ref _type, value)) return;
                Container = _original?.Metadata.GetValueOrDefault(ContainerKey) ?? "";
                Notify(nameof(ContainerLabel));
            }
        }

        public SourceRow? Selected
        {
            get => _selected;
            set
            {
                if (_loading || !Set(ref _selected, value)) return;
                CitationPages = "";
                Requery();
            }
        }

        public Visibility LibraryVisibility => UiState.Visible(!_editing);
        public Visibility DraftVisibility => UiState.Visible(_editing);
        public Visibility EmptyVisibility => UiState.Visible(Sources.Count == 0);
        public Visibility ExternalStyleVisibility => UiState.Visible(_style.BuiltIn is null);
        public bool CanEditTag => _original is null && _panel.CanModify;
        public bool Organization { get => _organization; set => Set(ref _organization, value); }
        public string DraftTitle => _original is null ? "新建来源" : "编辑来源";
        public string Title { get => _title; set { if (Set(ref _title, value)) Save.Requery(); } }
        public string Tag { get => _tag; set => Set(ref _tag, value); }
        public string Author { get => _author; set => Set(ref _author, value); }
        public string Year { get => _year; set => Set(ref _year, value); }
        public string Container { get => _container; set => Set(ref _container, value); }
        public string Location { get => _location; set => Set(ref _location, value); }
        public string Url { get => _url; set => Set(ref _url, value); }
        public string Pages { get => _pages; set => Set(ref _pages, value); }
        public string CitationPages { get => _citationPages; set => Set(ref _citationPages, value); }
        public string ContainerLabel => TypeIndex >= 0 && TypeIndex < SourceTypes.Length ? SourceTypes[TypeIndex].ContainerLabel : "出版方";
        private string ContainerKey => TypeIndex >= 0 && TypeIndex < SourceTypes.Length ? SourceTypes[TypeIndex].Container : "Publisher";

        internal void Refresh(TextDocument? document)
        {
            var items = document?.CustomXmlItems ?? [];
            if (_items == items) return;
            _items = items;
            _loading = true;
            try
            {
                string? activeTag = Selected?.Tag;
                var store = document is null ? null : WordBibliographyStore.Read(document);
                _style = store?.Style ?? new(WordBibliographyStyle.ApaSixthEdition, "APA（第 6 版）", null);
                _selectedStyle = _style.BuiltIn is { } style ? (int)style : 2;
                Sources.Clear();
                foreach (var source in store?.Sources ?? [])
                {
                    string name = source.Organization ?? string.Join("、", source.Authors.Select(person => person.FamilyName));
                    string year = source.Metadata.GetValueOrDefault("Year") ?? "";
                    string byline = string.Join(" · ", new[] { name, year }.Where(part => part.Length > 0));
                    Sources.Add(new(source, source.Title.Length > 0 ? source.Title : source.Tag, byline, source.Tag));
                }
                _selected = Sources.FirstOrDefault(row => row.Tag == activeTag) ?? Sources.FirstOrDefault();
                Notify(nameof(Styles)); Notify(nameof(StyleIndex)); Notify(nameof(Selected));
                Notify(nameof(EmptyVisibility)); Notify(nameof(ExternalStyleVisibility));
            }
            finally { _loading = false; }
            Requery();
        }

        internal void Requery()
        {
            New.Requery(); Edit.Requery(); Remove.Requery(); Save.Requery(); Insert.Requery(); Generate.Requery();
            Notify(nameof(CanEditTag)); Notify(nameof(StyleIndex));
        }

        internal void EndDraft()
        {
            if (!_editing) return;
            _editing = false;
            _original = null;
            Notify(nameof(LibraryVisibility)); Notify(nameof(DraftVisibility));
            Requery();
        }

        private void Begin(WordBibliographySource? source)
        {
            _original = source;
            _editing = true;
            _type = source is null ? 0 : Array.FindIndex(SourceTypes, type => type.Native == source.SourceType);
            if (_type < 0) _type = SourceTypes.Length;
            Title = source?.Title ?? "";
            Tag = source?.Tag ?? "";
            Organization = source?.Organization is not null;
            Author = AuthorsText(source);
            Year = source?.Metadata.GetValueOrDefault("Year") ?? "";
            Container = source?.Metadata.GetValueOrDefault(ContainerKey) ?? "";
            Location = source?.Metadata.GetValueOrDefault("City") ?? "";
            Url = source?.Metadata.GetValueOrDefault("URL") ?? "";
            Pages = source?.Metadata.GetValueOrDefault("Pages") ?? "";
            Notify(nameof(Types)); Notify(nameof(TypeIndex)); Notify(nameof(ContainerLabel));
            Notify(nameof(DraftTitle)); Notify(nameof(LibraryVisibility)); Notify(nameof(DraftVisibility));
            Requery();
        }

        private void SaveDraft()
        {
            var original = _original;
            string tag = original?.Tag ?? (string.IsNullOrWhiteSpace(Tag) ? GenerateTag() : Tag.Trim());
            if (original is null && Sources.Any(row => row.Tag.Equals(tag, StringComparison.OrdinalIgnoreCase)))
            {
                _panel.Status = $"来源标识「{tag}」已存在。可在列表中选择这条来源。";
                return;
            }
            string type = TypeIndex >= 0 && TypeIndex < SourceTypes.Length ? SourceTypes[TypeIndex].Native : original?.SourceType ?? "Book";
            var metadata = original?.Metadata.ToBuilder() ?? ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
            SetMetadata("Year", Year); SetMetadata(ContainerKey, Container); SetMetadata("City", Location);
            SetMetadata("URL", Url); SetMetadata("Pages", Pages);
            ImmutableArray<WordBibliographyAuthor> authors = Organization ? [] : original is { Organization: null } && Author == AuthorsText(original)
                ? original.Authors : [.. Author.Split(['；', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Select(name => name.Split([',', '，'], 2, StringSplitOptions.TrimEntries))
                    .Select(parts => new WordBibliographyAuthor(parts[0], parts.Length == 2 ? parts[1] : null))];
            var source = new WordBibliographySource(tag, Title.Trim())
            {
                Id = original?.Id ?? Guid.Empty, SourceType = type, Metadata = metadata.ToImmutable(), Authors = authors,
                Organization = Organization && !string.IsNullOrWhiteSpace(Author) ? Author.Trim() : null
            };
            _panel.Request(new(WordReferenceActionKind.SaveBibliographySource) { BibliographySource = source });

            void SetMetadata(string key, string value)
            {
                if (string.IsNullOrWhiteSpace(value)) metadata.Remove(key);
                else metadata[key] = value.Trim();
            }
        }

        private string GenerateTag()
        {
            string seed = string.Concat((Author.Split([',', '，', ';', '；'], 2)[0] + Year)
                .Where(char.IsLetterOrDigit).Take(32));
            if (seed.Length == 0) seed = "Source";
            string tag = seed;
            var used = Sources.Select(row => row.Tag).ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (int suffix = 2; used.Contains(tag); suffix++) tag = seed + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return tag;
        }

        private static string AuthorsText(WordBibliographySource? source) => source?.Organization ??
            (source is null ? "" : string.Join("；", source.Authors.Select(person =>
                string.IsNullOrWhiteSpace(person.GivenName) ? person.FamilyName : person.FamilyName + ", " + person.GivenName +
                    (string.IsNullOrWhiteSpace(person.MiddleName) ? "" : " " + person.MiddleName))));
    }
}
