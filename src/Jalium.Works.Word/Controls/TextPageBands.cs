using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private sealed class HeaderFooterTools : Bindable
    {
        private readonly WordEditor _owner;
        private readonly Func<bool> _canOpen;
        private TextDocument? _document;
        private Guid? _anchor;
        private int _sectionIndex;
        private PageHeaderFooter? _baseline;
        private PageHeaderFooter _draft = new(), _loaded = new();
        private TextPageVariant _variant;
        private bool _isOpen;

        internal HeaderFooterTools(WordEditor owner, Func<bool> canOpen)
        {
            _owner = owner;
            _canOpen = canOpen;
            ToggleCommand = new(Toggle);
            SwitchCommand = new(value =>
            {
                if (value is string name && Enum.TryParse<TextPageVariant>(name, out var variant) && Enum.IsDefined(variant))
                    SelectVariant(variant);
            });
            PreviousSection = new(() => SelectSection(_sectionIndex - 1), () => _sectionIndex > 0);
            NextSection = new(() => SelectSection(_sectionIndex + 1), () => _sectionIndex < _document?.SectionBreaks.Length);
            AlignHeaderCommand = new(() => Align(header: true), () => !HeaderReadOnly);
            AlignFooterCommand = new(() => Align(header: false), () => !FooterReadOnly);
            InsertHeaderFieldCommand = new(value => InsertField(header: true, value), _ => !HeaderReadOnly);
            InsertFieldCommand = new(value => InsertField(header: false, value), _ => !FooterReadOnly);
            ApplyCommand = new(() => Commit(), () => IsEditable && Changed);
            DiscardCommand = new(() =>
            {
                if (_owner.Session?.Snapshot.Document is TextDocument document)
                    LoadDocument(document, _anchor);
            }, () => Changed);
        }

        public WorksCommand ToggleCommand { get; }
        public WorksCommand SwitchCommand { get; }
        public WorksCommand PreviousSection { get; }
        public WorksCommand NextSection { get; }
        public WorksCommand AlignHeaderCommand { get; }
        public WorksCommand AlignFooterCommand { get; }
        public WorksCommand InsertHeaderFieldCommand { get; }
        public WorksCommand InsertFieldCommand { get; }
        public WorksCommand ApplyCommand { get; }
        public WorksCommand DiscardCommand { get; }

        internal bool Changed => _draft != _loaded;
        public bool IsReadOnly => !_owner.CanEdit;
        public bool IsEditable => !IsReadOnly;
        public bool HeaderReadOnly => IsReadOnly || InheritHeader;
        public bool FooterReadOnly => IsReadOnly || InheritFooter;
        public Visibility SectionOptions => UiState.Visible(_anchor is not null);
        public Visibility FirstSectionOptions => UiState.Visible(_anchor is null);
        public Visibility SectionNavigation => UiState.Visible(_document?.SectionBreaks.IsEmpty == false);
        public string SectionPosition => $"第 {_sectionIndex + 1} / {(_document?.SectionBreaks.Length ?? 0) + 1} 节";
        public bool IsOpen
        {
            get => _isOpen;
            private set { if (Set(ref _isOpen, value)) Notify(nameof(Visibility)); }
        }
        public Visibility Visibility => UiState.Visible(IsOpen);
        public bool RegularActive => _variant == TextPageVariant.Regular;
        public bool FirstActive => _variant == TextPageVariant.First;
        public bool EvenActive => _variant == TextPageVariant.Even;
        public bool DifferentFirst
        {
            get => _draft.DifferentFirstPage;
            set
            {
                if (!IsEditable || value == DifferentFirst) return;
                UpdateDraft(_draft with { DifferentFirstPage = value });
                Notify();
            }
        }
        public bool DifferentEven
        {
            get => _draft.DifferentEvenPages;
            set
            {
                if (!IsEditable || _anchor is not null || value == DifferentEven) return;
                UpdateDraft(_draft with { DifferentEvenPages = value });
                Notify();
            }
        }
        public bool InheritHeader { get => IsLinked(header: true); set => SetLink(header: true, value); }
        public bool InheritFooter { get => IsLinked(header: false); set => SetLink(header: false, value); }
        public string HeaderLinkLabel => LinkLabel(header: true);
        public string FooterLinkLabel => LinkLabel(header: false);
        public string Header { get => DisplayBand(header: true)?.Template ?? ""; set => SetText(header: true, value); }
        public string Footer { get => DisplayBand(header: false)?.Template ?? ""; set => SetText(header: false, value); }
        public string HeaderAlignment => Caption(Alignment(header: true));
        public string FooterAlignment => Caption(Alignment(header: false));

        private bool IsLinked(bool header) => _anchor is not null && _draft.GetBand(header, _variant) is null;

        private WordPageBandState PreviousBand(bool header) => _document is { } document && _sectionIndex > 0
            ? WordSdk.DescribePageBand(document, _sectionIndex - 1, header, _variant)
            : default;

        private RunningPageText? DisplayBand(bool header) =>
            _draft.GetBand(header, _variant) ?? PreviousBand(header).Content;

        private ParagraphAlignment Alignment(bool header) => DisplayBand(header)?.Alignment ?? WordSdk.DefaultPageBandAlignment(header);

        private string LinkLabel(bool header) => IsLinked(header) && PreviousBand(header).SourceSectionNumber is { } source
            ? $"链接到前一节 · 来自第 {source} 节" : "链接到前一节";

        private void SetLink(bool header, bool linked)
        {
            if (!IsEditable || _anchor is null || _document is not { } document || IsLinked(header) == linked) return;
            UpdateDraft(WordSdk.ChangePageBandLink(document, _sectionIndex, _draft, header, _variant, linked));
            NotifyBand(header);
            RefreshCommands();
        }

        private void SetText(bool header, string text)
        {
            if (!IsEditable || IsLinked(header)) return;
            var normalized = text.ReplaceLineEndings("\n");
            if (normalized == (DisplayBand(header)?.Template ?? "") || normalized.Length > RunningPageText.MaximumLength) return;
            SetLocal(header, normalized, Alignment(header));
        }

        private void Align(bool header)
        {
            if (!IsEditable || IsLinked(header)) return;
            SetLocal(header, DisplayBand(header)?.Template ?? "", Next(Alignment(header)));
        }

        private void SetLocal(bool header, string text, ParagraphAlignment alignment)
        {
            UpdateDraft(_draft.WithBand(header, _variant, new RunningPageText(text, alignment)));
            NotifyBand(header);
        }

        private void InsertField(bool header, object? value)
        {
            if (!IsEditable || IsLinked(header)) return;
            var field = value switch { "Page" => "{PAGE}", "PageCount" => "{NUMPAGES}", _ => "" };
            var text = DisplayBand(header)?.Template ?? "";
            if (field.Length > 0 && text.Length + field.Length <= RunningPageText.MaximumLength)
                SetText(header, text + field);
        }

        private void Toggle()
        {
            if (IsOpen) Close();
            else Open(null, followCaret: true);
        }

        internal void Open(Guid? anchor) => Open(anchor, followCaret: false);

        private void Open(Guid? anchor, bool followCaret)
        {
            if (!_owner.TryCommitPendingInput() || !_canOpen() || _owner.Session?.Snapshot.Document is not TextDocument document) return;
            int index = followCaret ? _owner.CaretSectionIndex(document) : 0;
            if (index > 0)
                anchor = document.SectionBreaks[index - 1].AfterParagraphId;
            _variant = TextPageVariant.Regular;
            LoadDocument(document, anchor);
            IsOpen = true;
        }

        internal bool Close()
        {
            if (!Commit()) return false;
            IsOpen = false;
            return true;
        }

        internal void ChangeSession()
        {
            IsOpen = false;
            _document = null;
            _anchor = null;
            _sectionIndex = 0;
            _baseline = null;
            _draft = _loaded = new();
        }

        internal void Refresh(TextDocument document)
        {
            if (IsOpen && !Changed && !ReferenceEquals(_document, document))
                LoadDocument(document, _anchor);
        }

        private static TextSectionBreak? FindSection(TextDocument document, Guid? anchor) => anchor is { } id
            ? document.SectionBreaks.FirstOrDefault(section => section.AfterParagraphId == id) : null;

        private void LoadDocument(TextDocument document, Guid? anchor)
        {
            var section = FindSection(document, anchor);
            _document = document;
            _anchor = section?.AfterParagraphId;
            _sectionIndex = section is null ? 0 : document.SectionBreaks.IndexOf(section) + 1;
            _baseline = WordSdk.LocalPageBands(document, _sectionIndex);
            _draft = _loaded = WordSdk.CreatePageBandDraft(document, _sectionIndex);

            Notify(nameof(SectionOptions));
            Notify(nameof(FirstSectionOptions));
            Notify(nameof(SectionNavigation));
            Notify(nameof(SectionPosition));
            Notify(nameof(DifferentFirst));
            Notify(nameof(DifferentEven));
            NotifyVariant();
            RefreshCommands();
        }

        private void SelectSection(int index)
        {
            if (_document is not { } document || index < 0 || index > document.SectionBreaks.Length) return;
            Guid? anchor = index == 0 ? null : document.SectionBreaks[index - 1].AfterParagraphId;
            if (Commit() && _owner.Session?.Snapshot.Document is TextDocument current)
                LoadDocument(current, anchor);
        }

        private void SelectVariant(TextPageVariant variant)
        {
            if (_variant == variant) return;
            _variant = variant;
            NotifyVariant();
            RefreshCommands();
        }

        private void NotifyVariant()
        {
            Notify(nameof(RegularActive));
            Notify(nameof(FirstActive));
            Notify(nameof(EvenActive));
            NotifyBand(header: true);
            NotifyBand(header: false);
        }

        private void NotifyBand(bool header)
        {
            Notify(header ? nameof(Header) : nameof(Footer));
            Notify(header ? nameof(InheritHeader) : nameof(InheritFooter));
            Notify(header ? nameof(HeaderAlignment) : nameof(FooterAlignment));
            Notify(header ? nameof(HeaderReadOnly) : nameof(FooterReadOnly));
            Notify(header ? nameof(HeaderLinkLabel) : nameof(FooterLinkLabel));
        }

        internal bool Commit()
        {
            if (!Changed) return true;
            if (!IsEditable || _owner.Session is not { IsReadOnly: false } session) return false;
            var snapshot = session.Snapshot;
            if (snapshot.Document is not TextDocument document) return false;
            var section = FindSection(document, _anchor);
            if (_anchor is not null && section is null || (section is null ? document.HeaderFooter : section.HeaderFooter) != _baseline)
            {
                _owner.Report?.Invoke("页眉或页脚已经变化。请放弃草稿以重新载入，然后再编辑。");
                return false;
            }
            try
            {
                var draft = _draft;
                if (section is not null && _baseline is null)
                {
                    var current = WordSdk.CreatePageBandDraft(document, document.SectionBreaks.IndexOf(section) + 1);
                    draft = draft with { HeaderDistance = current.HeaderDistance, FooterDistance = current.FooterDistance };
                }
                var edit = _owner.AttributeSectionEdit(section is null
                    ? new SetPageHeaderFooter(draft) : new SetTextSectionBreak(section with { HeaderFooter = draft }));
                session.Execute(EditCommand.Create(snapshot, edit, "Desktop"));
                if (session.Snapshot.Document is TextDocument updated) LoadDocument(updated, _anchor);
                return true;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                _owner.Report?.Invoke(error.Message);
                return false;
            }
        }

        private void UpdateDraft(PageHeaderFooter draft)
        {
            bool wasChanged = Changed;
            _draft = draft;
            if (wasChanged == Changed) return;
            ApplyCommand.Requery();
            DiscardCommand.Requery();
        }

        internal void RefreshCommands()
        {
            Notify(nameof(IsReadOnly));
            Notify(nameof(IsEditable));
            Notify(nameof(HeaderReadOnly));
            Notify(nameof(FooterReadOnly));
            PreviousSection.Requery();
            NextSection.Requery();
            AlignHeaderCommand.Requery();
            AlignFooterCommand.Requery();
            InsertHeaderFieldCommand.Requery();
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
