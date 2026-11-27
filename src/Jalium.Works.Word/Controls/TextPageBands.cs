using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private sealed class HeaderFooterTools : Bindable
    {
        private enum Variant { Regular, First, Even }

        private readonly WordEditor _owner;
        private readonly Func<bool> _canOpen;
        private Guid? _anchor;
        private PageHeaderFooter? _baseline;
        private PageHeaderFooter _draft = new();
        private Variant _variant;
        private bool _isOpen, _changed, _loading, _draftFirst, _draftEven, _inheritHeader, _inheritFooter;
        private string _header = "", _footer = "";
        private ParagraphAlignment _headerAlignment, _footerAlignment;

        internal HeaderFooterTools(WordEditor owner, Func<bool> canOpen)
        {
            _owner = owner;
            _canOpen = canOpen;
            ToggleCommand = new(Toggle);
            SwitchCommand = new(value => { if (value is string current && Enum.TryParse<Variant>(current, out var variant)) Switch(variant); });
            AlignHeaderCommand = new(() => { _headerAlignment = Next(_headerAlignment); InheritHeader = false; MarkChanged(); Notify(nameof(HeaderAlignment)); }, () => !IsReadOnly);
            AlignFooterCommand = new(() => { _footerAlignment = Next(_footerAlignment); InheritFooter = false; MarkChanged(); Notify(nameof(FooterAlignment)); }, () => !IsReadOnly);
            InsertFieldCommand = new(value =>
            {
                var field = (value as string) switch { "Page" => "{PAGE}", "PageCount" => "{NUMPAGES}", _ => "" };
                if (field.Length > 0 && _footer.Length + field.Length <= RunningPageText.MaximumLength)
                    Footer += field;
            }, _ => !IsReadOnly);
            ApplyCommand = new(() => Commit(), () => !IsReadOnly && _changed);
            DiscardCommand = new(() =>
            {
                if (_owner.Session?.Snapshot.Document is TextDocument text)
                    LoadDocument(text);
            }, () => _changed);
        }

        public WorksCommand ToggleCommand { get; }
        public WorksCommand SwitchCommand { get; }
        public WorksCommand AlignHeaderCommand { get; }
        public WorksCommand AlignFooterCommand { get; }
        public WorksCommand InsertFieldCommand { get; }
        public WorksCommand ApplyCommand { get; }
        public WorksCommand DiscardCommand { get; }

        public bool IsReadOnly => !_owner.CanEdit;
        public bool IsEditable => !IsReadOnly;
        public Visibility SectionOptions => UiState.Visible(_anchor is not null);
        public Visibility FirstSectionOptions => UiState.Visible(_anchor is null);
        public bool IsOpen
        {
            get => _isOpen;
            private set { if (Set(ref _isOpen, value)) Notify(nameof(Visibility)); }
        }
        public Visibility Visibility => UiState.Visible(IsOpen);
        public bool RegularActive => _variant == Variant.Regular;
        public bool FirstActive => _variant == Variant.First;
        public bool EvenActive => _variant == Variant.Even;
        public bool DifferentFirst
        {
            get => _draftFirst;
            set { if (Set(ref _draftFirst, value)) MarkChanged(); }
        }
        public bool DifferentEven
        {
            get => _draftEven;
            set { if (Set(ref _draftEven, value)) MarkChanged(); }
        }
        public bool InheritHeader { get => _inheritHeader; set { if (Set(ref _inheritHeader, value)) MarkChanged(); } }
        public bool InheritFooter { get => _inheritFooter; set { if (Set(ref _inheritFooter, value)) MarkChanged(); } }
        public string Header
        {
            get => _header;
            set
            {
                if (!Set(ref _header, value)) return;
                if (!_loading) InheritHeader = false;
                MarkChanged();
            }
        }
        public string Footer
        {
            get => _footer;
            set
            {
                if (!Set(ref _footer, value)) return;
                if (!_loading) InheritFooter = false;
                MarkChanged();
            }
        }
        public string HeaderAlignment => Caption(_headerAlignment);
        public string FooterAlignment => Caption(_footerAlignment);

        private void Toggle()
        {
            if (IsOpen)
            {
                Close();
                return;
            }
            Open(null);
        }

        internal void Open(Guid? anchor)
        {
            if (_owner.Session?.Snapshot.Document is not TextDocument text || !_canOpen()) return;
            Switch(Variant.Regular);
            SetAnchor(anchor);
            LoadDocument(text);
            IsOpen = true;
        }

        internal bool Close()
        {
            if (!Commit()) return false;
            IsOpen = false;
            return true;
        }

        internal void Refresh(TextDocument document)
        {
            if (_changed) return;
            var section = FindSection(document);
            var content = _anchor is null ? document.HeaderFooter : section?.HeaderFooter;
            if (_anchor is not null && section is null || content != _baseline) LoadDocument(document);
        }

        private TextSectionBreak? FindSection(TextDocument document) => _anchor is { } anchor
            ? document.SectionBreaks.FirstOrDefault(section => section.AfterParagraphId == anchor) : null;

        private void SetAnchor(Guid? anchor)
        {
            if (_anchor == anchor) return;
            _anchor = anchor;
            Notify(nameof(SectionOptions));
            Notify(nameof(FirstSectionOptions));
        }

        private void LoadDocument(TextDocument document)
        {
            var section = FindSection(document);
            if (_anchor is not null && section is null) SetAnchor(null);
            if (section is null) Load(document.HeaderFooter);
            else
            {
                var effective = document.GetSectionLayouts()[document.SectionBreaks.IndexOf(section) + 1].HeaderFooter;
                Load(section.HeaderFooter, effective);
            }
        }

        private void Load(PageHeaderFooter? content, PageHeaderFooter? effective = null)
        {
            _baseline = content;
            _draft = content ?? new PageHeaderFooter(HeaderDistance: effective?.HeaderDistance ?? 24,
                FooterDistance: effective?.FooterDistance ?? 24);
            _loading = true;
            DifferentFirst = _draft.DifferentFirstPage;
            DifferentEven = _draft.DifferentEvenPages;
            ReadVariant();
            _loading = false;
            _changed = false;
            ApplyCommand.Requery();
            DiscardCommand.Requery();
        }

        private void Switch(Variant variant)
        {
            if (_variant == variant) return;
            WriteVariant();
            _variant = variant;
            _loading = true;
            ReadVariant();
            _loading = false;
            Notify(nameof(RegularActive));
            Notify(nameof(FirstActive));
            Notify(nameof(EvenActive));
        }

        private void ReadVariant()
        {
            var (header, footer) = _variant switch
            {
                Variant.First => (_draft.FirstHeader, _draft.FirstFooter),
                Variant.Even => (_draft.EvenHeader, _draft.EvenFooter),
                _ => (_draft.Header, _draft.Footer)
            };
            Header = header?.Template ?? "";
            Footer = footer?.Template ?? "";
            InheritHeader = _anchor is not null && header is null;
            InheritFooter = _anchor is not null && footer is null;
            _headerAlignment = header?.Alignment ?? ParagraphAlignment.Left;
            _footerAlignment = footer?.Alignment ?? ParagraphAlignment.Right;
            Notify(nameof(HeaderAlignment));
            Notify(nameof(FooterAlignment));
        }

        private void WriteVariant()
        {
            var header = InheritHeader || _anchor is null && Header.Length == 0 ? null : new RunningPageText(Header.ReplaceLineEndings("\n"), _headerAlignment);
            var footer = InheritFooter || _anchor is null && Footer.Length == 0 ? null : new RunningPageText(Footer.ReplaceLineEndings("\n"), _footerAlignment);
            _draft = _variant switch
            {
                Variant.First => _draft with { FirstHeader = header, FirstFooter = footer },
                Variant.Even => _draft with { EvenHeader = header, EvenFooter = footer },
                _ => _draft with { Header = header, Footer = footer }
            };
        }

        internal bool Commit()
        {
            if (!_changed || _owner.Session is not { IsReadOnly: false } session)
                return true;
            var snapshot = session.Snapshot;
            var text = snapshot.Document as TextDocument;
            var section = text is null ? null : FindSection(text);
            if (text is null || _anchor is not null && section is null || (_anchor is null ? text.HeaderFooter : section?.HeaderFooter) != _baseline)
            {
                _owner.Report?.Invoke("页眉或页脚已经变化。请放弃草稿以重新载入，然后再编辑。");
                return false;
            }
            WriteVariant();
            _draft = _draft with { DifferentFirstPage = DifferentFirst, DifferentEvenPages = DifferentEven };
            PageHeaderFooter? content = _draft == new PageHeaderFooter() ? null : _draft;
            try
            {
                DocumentEdit edit = section is null ? new SetPageHeaderFooter(content) : new SetTextSectionBreak(section with { HeaderFooter = content });
                session.Execute(EditCommand.Create(snapshot, edit, "Desktop"));
                if (session.Snapshot.Document is TextDocument updated) LoadDocument(updated);
                return true;
            }
            catch (Exception error)
            {
                _owner.Report?.Invoke(error.Message);
                return false;
            }
        }

        private void MarkChanged()
        {
            if (_loading || _changed) return;
            _changed = true;
            ApplyCommand.Requery();
            DiscardCommand.Requery();
        }

        internal void RefreshCommands()
        {
            Notify(nameof(IsReadOnly));
            Notify(nameof(IsEditable));
            AlignHeaderCommand.Requery();
            AlignFooterCommand.Requery();
            InsertFieldCommand.Requery();
            ApplyCommand.Requery();
            DiscardCommand.Requery();
        }

        private static ParagraphAlignment Next(ParagraphAlignment alignment) => alignment switch
        {
            ParagraphAlignment.Left => ParagraphAlignment.Center,
            ParagraphAlignment.Center => ParagraphAlignment.Right,
            _ => ParagraphAlignment.Left
        };

        private static string Caption(ParagraphAlignment alignment) => alignment switch
        {
            ParagraphAlignment.Center => "居中",
            ParagraphAlignment.Right => "右对齐",
            _ => "左对齐"
        };
    }
}
