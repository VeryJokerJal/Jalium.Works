using System.Globalization;
using System.Collections.Immutable;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private Guid? CaretBodyParagraph() => _editor?.Selection.Start.Paragraph is { } current &&
        _paragraphMap.TryGetValue(current, out var info) ? info.Id : null;

    private int CaretSectionIndex(TextDocument document)
    {
        if (CaretBodyParagraph() is not { } caret) return 0;
        int index = 0;
        foreach (var paragraph in document.Paragraphs)
        {
            if (paragraph.Id == caret) return index;
            if (index < document.SectionBreaks.Length && document.SectionBreaks[index].AfterParagraphId == paragraph.Id) index++;
        }
        return 0;
    }

    private sealed partial class SectionTools : Bindable
    {
        private enum Pane { Sections, Paragraph, Page }

        private readonly WordEditor _owner;
        private TextDocument? _document;
        private Guid? _anchor;
        private int _index;
        private bool _isOpen;
        private Pane _pane;
        private string _pageNumber = "";
        private string _columnCount = "1", _columnGap = "36", _customWidths = "", _customGaps = "";
        private bool _columnSeparator, _customColumns;
        private TextSectionLayout? _layout;

        internal SectionTools(WordEditor owner)
        {
            _owner = owner;
            Toggle = new(() => TogglePane(Pane.Sections), () => _owner.Session is not null);
            ToggleParagraphLayout = new(() => TogglePane(Pane.Paragraph), () => _owner.Session is not null);
            TogglePageSetup = new(() => TogglePane(Pane.Page), () => _owner.Session is not null);
            ResizePageDraft = new(value => { if (value is string option) ResizeDraftPaper(option); }, _ => _owner.CanEdit);
            InheritPageSetup = new(InheritPageDraft, () => _owner.CanEdit && _anchor is not null);
            ApplyPageSetup = new(CommitPageSetup, () => _owner.CanEdit && PageSetupOpen && _layout is not null);
            ClosePane = new(Close, () => IsOpen);
            SelectParagraphLayoutTab = new(SelectFormatTab);
            SelectParagraphDirection = new(SetFormatDirection, _ => CanSetParagraphLayout);
            ApplyParagraphLayout = new(ApplySelectedParagraphFormat, () => FormatEastAsian ? CanApplyEastAsianTypography : CanSetParagraphLayout);
            ResetParagraphLayout = new(() => ApplyFormat(reset: true), () => CanSetParagraphLayout);
            StoreParagraphTab = new(() => ChangeTab(remove: false), () => CanSetParagraphLayout);
            RemoveParagraphTab = new(() => ChangeTab(remove: true), () => CanSetParagraphLayout && FormatTabIndex >= 0);
            Previous = new(() => Select(_index - 1), () => _index > 0);
            Next = new(() => Select(_index + 1), () => _index < _document?.SectionBreaks.Length);
            FollowCaret = new(SelectCaretSection, () => _document is not null);
            AddBreak = new(AddAtCaret, () => _owner.CanEdit);
            RemoveBreak = new(Remove, () => _owner.CanEdit && _anchor is not null);
            SetStart = new(value => { if (value is string name && Enum.TryParse<TextSectionStart>(name, out var start)) ChangeStart(start); },
                _ => _owner.CanEdit && _anchor is not null);
            Paper = new(value => { if (value is string name) ChangePaper(name); }, _ => _owner.CanEdit);
            SetPageNumber = new(ApplyPageNumber, () => _owner.CanEdit);
            EditBands = new(() => _owner._tools.PageBands.Open(_anchor), () => _document is not null);
            ColumnPreset = new(value => { if (value is string preset) ApplyColumnPreset(preset); }, _ => _owner.CanEdit);
            ApplyColumns = new(ApplyColumnSettings, () => _owner.CanEdit);
            InsertColumnBreak = new(() => _owner.InsertBreakAtCaret(TextColumnLayout.Break), () => _owner.CanEdit);
            InsertPageBreak = new(() => _owner.InsertBreakAtCaret(TextParagraphPagination.PageBreak), () => _owner.CanEdit);
            ChangePagination = new(value => { if (value is string option) ApplyPagination(option); }, _ => _canAdjustPagination);
            ResetPagination = new(() => ApplyPagination(null), () => _canResetPagination);
            PreviewColumns = new(_owner.OpenPageView, () => _owner._pageView is not null && _owner.Session is not null && !_owner.IsPageViewOpen);
            ApplyTypography = new(ApplyTypographySettings, () => _owner.CanEdit);
            ParagraphTypography = new(value => { if (value is string option) ApplyParagraphTypography(option); }, _ => _owner.CanEdit);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand Previous { get; }
        public WorksCommand Next { get; }
        public WorksCommand FollowCaret { get; }
        public WorksCommand AddBreak { get; }
        public WorksCommand RemoveBreak { get; }
        public WorksCommand SetStart { get; }
        public WorksCommand Paper { get; }
        public WorksCommand SetPageNumber { get; }
        public WorksCommand EditBands { get; }
        public WorksCommand ColumnPreset { get; }
        public WorksCommand ApplyColumns { get; }
        public WorksCommand InsertColumnBreak { get; }
        public WorksCommand PreviewColumns { get; }

        public bool IsOpen
        {
            get => _isOpen;
            private set
            {
                if (!Set(ref _isOpen, value)) return;
                Notify(nameof(Visibility));
                NotifyPaneMode();
            }
        }
        public Visibility Visibility => UiState.Visible(IsOpen);
        public bool ParagraphLayoutOpen => IsOpen && _pane == Pane.Paragraph;
        public bool SectionLayoutOpen => IsOpen && _pane == Pane.Sections;
        public bool PageSetupOpen => IsOpen && _pane == Pane.Page;
        public Visibility SectionLayoutVisibility => UiState.Visible(SectionLayoutOpen);
        public Visibility PageSetupVisibility => UiState.Visible(PageSetupOpen);
        public Visibility SectionNavigatorVisibility => UiState.Visible(IsOpen && _pane != Pane.Paragraph);
        public string PaneTitle => _pane switch
        {
            Pane.Paragraph => "段落格式",
            Pane.Page => "页面设置",
            _ => "分节与分栏"
        };
        public Visibility BreakVisibility => UiState.Visible(_anchor is not null);
        public bool IsReadOnly => !_owner.CanEdit;
        public bool IsEditable => _owner.CanEdit;
        public string Position => $"第 {_index + 1} / {(_document?.SectionBreaks.Length ?? 0) + 1} 节";
        public string PaperSize => _layout is { } layout
            ? $"{layout.Page.Width:0.##} × {layout.Page.Height:0.##} 磅"
            : "";
        public string PageNumber { get => _pageNumber; set => Set(ref _pageNumber, value); }
        public bool NextPageActive => _layout?.Start == TextSectionStart.NextPage;
        public bool ContinuousActive => _layout?.Start == TextSectionStart.Continuous;
        public bool OddPageActive => _layout?.Start == TextSectionStart.OddPage;
        public bool EvenPageActive => _layout?.Start == TextSectionStart.EvenPage;
        public bool NextColumnActive => _layout?.Start == TextSectionStart.NextColumn;
        public string ColumnCount { get => _columnCount; set => Set(ref _columnCount, value); }
        public string ColumnGap { get => _columnGap; set => Set(ref _columnGap, value); }
        public string CustomWidths { get => _customWidths; set => Set(ref _customWidths, value); }
        public string CustomGaps { get => _customGaps; set => Set(ref _customGaps, value); }
        public bool ColumnSeparator { get => _columnSeparator; set => Set(ref _columnSeparator, value); }
        public bool CustomColumns
        {
            get => _customColumns;
            set
            {
                if (!Set(ref _customColumns, value)) return;
                Notify(nameof(CustomColumnVisibility));
                Notify(nameof(EqualColumnVisibility));
            }
        }
        public Visibility CustomColumnVisibility => UiState.Visible(CustomColumns);
        public Visibility EqualColumnVisibility => UiState.Visible(!CustomColumns);
        public bool OneColumn => _layout?.Columns.Count == 1;
        public bool TwoColumns => _layout?.Columns is { Count: 2 } layout && layout.CustomColumns.IsDefaultOrEmpty;
        public bool ThreeColumns => _layout?.Columns is { Count: 3 } layout && layout.CustomColumns.IsDefaultOrEmpty;
        public string ColumnArea => _layout?.ResolvePage() is { } page ? $"正文宽 {page.Width - page.Left - page.Right:0.##} 磅" : "";

        internal void Close() => IsOpen = false;

        internal void ClearDocument()
        {
            Close();
            _document = null;
            _anchor = null;
            _layout = null;
            _index = 0;
            _formatDocument = null;
            _formatParagraph = null;
            _formatLevel = null;
            RefreshEastAsianTypography(null);
        }

        internal void Refresh(TextDocument document)
        {
            bool newDocument = _document?.Id != document.Id;
            _document = document;
            if (newDocument) _anchor = null;
            if (IsOpen) Select(IndexOf(document, _anchor), refresh: !newDocument);
        }

        internal void Requery()
        {
            Notify(nameof(IsReadOnly));
            Notify(nameof(IsEditable));
            Toggle.Requery();
            ToggleParagraphLayout.Requery();
            TogglePageSetup.Requery();
            ResizePageDraft.Requery();
            InheritPageSetup.Requery();
            ApplyPageSetup.Requery();
            ClosePane.Requery();
            Previous.Requery();
            Next.Requery();
            FollowCaret.Requery();
            AddBreak.Requery();
            RemoveBreak.Requery();
            SetStart.Requery();
            Paper.Requery();
            SetPageNumber.Requery();
            EditBands.Requery();
            ColumnPreset.Requery();
            ApplyColumns.Requery();
            InsertColumnBreak.Requery();
            InsertPageBreak.Requery();
            RefreshPagination();
            RefreshParagraphLayout();
            Notify(nameof(CanSetParagraphLayout));
            Notify(nameof(CanSetEastAsianTypography));
            ApplyParagraphLayout.Requery();
            ResetParagraphLayout.Requery();
            StoreParagraphTab.Requery();
            RemoveParagraphTab.Requery();
            PreviewColumns.Requery();
            ApplyTypography.Requery();
            ParagraphTypography.Requery();
        }

        private void TogglePane(Pane pane)
        {
            if (IsOpen && _pane == pane) { Close(); return; }
            var tools = _owner._tools;
            if (!tools.PageBands.Close() || !tools.Pictures.Close()) return;
            tools.TablesVisible = false;
            tools.Navigation.Close();
            tools.ContentControls.Close();
            tools.Protection.Close();
            tools.MailMerge.Close();
            tools.Mailing.Close();
            _owner.CloseReferences();
            _pane = pane;
            IsOpen = true;
            NotifyPaneMode();
            SelectCaretSection();
            RefreshParagraphLayout(reload: true);
        }

        private void NotifyPaneMode()
        {
            Notify(nameof(PaneTitle));
            Notify(nameof(ParagraphLayoutOpen));
            Notify(nameof(SectionLayoutOpen));
            Notify(nameof(PageSetupOpen));
            Notify(nameof(ParagraphLayoutVisibility));
            Notify(nameof(SectionLayoutVisibility));
            Notify(nameof(PageSetupVisibility));
            Notify(nameof(SectionNavigatorVisibility));
            ClosePane.Requery();
        }

        private void Select(int index, bool refresh = false)
        {
            if (_document is not { } document || index < 0 || index > document.SectionBreaks.Length) return;
            var next = document.GetSectionLayouts()[index];
            Guid? anchor = index == 0 ? null : document.SectionBreaks[index - 1].AfterParagraphId;
            bool inherits = index > 0 && document.SectionBreaks[index - 1].Page is null;
            bool reloadPage = !refresh || _anchor != anchor || _layout?.Page != next.Page ||
                _layout?.PageBinding != next.PageBinding || _sourcePageInherited != inherits;
            if (!refresh || _anchor != anchor || _layout?.PageNumberStart != next.PageNumberStart)
                PageNumber = next.PageNumberStart?.ToString(CultureInfo.CurrentCulture) ?? "";
            if (!refresh || _anchor != anchor || _layout?.Columns != next.Columns || _layout?.Page != next.Page ||
                _layout?.PageBinding != next.PageBinding)
                PopulateColumns(next);
            if (!refresh || _anchor != anchor || _layout?.LineNumbering != next.LineNumbering || _layout?.DocumentGrid != next.DocumentGrid)
                PopulateTypography(next);
            _anchor = anchor;
            _index = index;
            _layout = next;
            if (PageSetupOpen && reloadPage)
                LoadPageDraft(next.Page, next.PageBinding, inherits);
            Notify(nameof(Position));
            Notify(nameof(PaperSize));
            Notify(nameof(BreakVisibility));
            Notify(nameof(NextPageActive));
            Notify(nameof(ContinuousActive));
            Notify(nameof(OddPageActive));
            Notify(nameof(EvenPageActive));
            Notify(nameof(NextColumnActive));
            Notify(nameof(OneColumn));
            Notify(nameof(TwoColumns));
            Notify(nameof(ThreeColumns));
            Notify(nameof(ColumnArea));
            Requery();
        }

        private Guid? CaretParagraph() => _owner.CaretBodyParagraph();

        private void SelectCaretSection()
        {
            if (_document is { } document) Select(_owner.CaretSectionIndex(document));
        }

        private void AddAtCaret()
        {
            if (_document is not { } document || CaretParagraph() is not { } anchor || !document.Paragraphs.Any(paragraph => paragraph.Id == anchor))
            {
                _owner.Report?.Invoke("请将光标放在要分节的正文段落中。");
                return;
            }
            var paragraph = document.Paragraphs.First(item => item.Id == anchor);
            int offset = _owner.ReadNavigationRange(document) is { } range && range.ParagraphId == anchor
                ? range.Start + range.Length : paragraph.Text.Length;
            int existing = IndexOf(document, anchor);
            if (offset == paragraph.Text.Length && existing > 0) { Select(existing); return; }
            var edit = new InsertTextSectionBreak(anchor, offset, Guid.NewGuid())
                { RevisionAuthor = _owner.CurrentRevisionAuthor, RevisionTime = DateTimeOffset.UtcNow };
            if (_owner.Execute(edit) && _document is { } updated)
            {
                var old = document.SectionBreaks.Select(item => item.AfterParagraphId).ToHashSet();
                var added = updated.SectionBreaks.First(item => !old.Contains(item.AfterParagraphId));
                Select(IndexOf(updated, added.AfterParagraphId));
            }
        }

        private void Remove()
        {
            int previous = _index - 1;
            if (_anchor is { } anchor && _owner.Execute(new RemoveTextSectionBreak(anchor)
                { RevisionAuthor = _owner.CurrentRevisionAuthor, RevisionTime = DateTimeOffset.UtcNow })) Select(previous);
        }

        private void ChangeStart(TextSectionStart start)
        {
            if (ActiveBreak() is { } section) _owner.ExecuteSectionEdit(new SetTextSectionBreak(section with { Start = start }));
        }

        private void ChangePaper(string option)
        {
            if (_layout is not { } layout) return;
            var next = ResizePaper(layout.Page, option);
            if (next is not null || option == "Inherit" && _anchor is not null)
                _owner.ExecuteSectionEdit(new SetTextPageSetup(next, _anchor));
        }

        private void ApplyPageNumber()
        {
            int? start = null;
            if (!string.IsNullOrWhiteSpace(PageNumber))
            {
                if (!int.TryParse(PageNumber, NumberStyles.None, CultureInfo.CurrentCulture, out var number) || number is < 0 or > 32767)
                {
                    _owner.Report?.Invoke("请输入 0 到 32767 的起始页码，或留空使用连续编号。");
                    return;
                }
                start = number;
            }
            _owner.ExecuteSectionEdit(ActiveBreak() is { } section
                ? new SetTextSectionBreak(section with { PageNumberStart = start })
                : new SetFirstPageNumber(start));
        }

        private void PopulateColumns(TextSectionLayout layout)
        {
            var columns = layout.Columns;
            var geometry = columns.GetColumns(layout.ResolvePage());
            ColumnCount = columns.Count.ToString(CultureInfo.CurrentCulture);
            ColumnGap = Measure(columns.Gap);
            ColumnSeparator = columns.Separator;
            CustomColumns = !columns.CustomColumns.IsDefaultOrEmpty;
            CustomWidths = string.Join(" / ", geometry.Select(column => Measure(column.Width)));
            CustomGaps = string.Join(" / ", geometry.Take(geometry.Length - 1).Select(column => Measure(column.GapAfter)));
        }

        private void ApplyColumnPreset(string preset)
        {
            if (preset == "Inherit")
                _owner.ExecuteSectionEdit(new SetTextSectionColumns(null, _anchor));
            else if (int.TryParse(preset, CultureInfo.InvariantCulture, out int count))
                _owner.ExecuteSectionEdit(new SetTextSectionColumns(new(count, Separator: count > 1 && ColumnSeparator), _anchor));
        }

        private void ApplyColumnSettings()
        {
            if (CustomColumns)
            {
                var widths = CustomWidths.Split('/', StringSplitOptions.TrimEntries);
                var gaps = string.IsNullOrWhiteSpace(CustomGaps) ? [] : CustomGaps.Split('/', StringSplitOptions.TrimEntries);
                if (widths.Length is < 1 or > TextColumnLayout.MaximumCount || gaps.Length != widths.Length - 1)
                {
                    _owner.Report?.Invoke("请输入各栏宽度及相邻栏间距，以斜杠分隔。");
                    return;
                }
                var slots = ImmutableArray.CreateBuilder<TextColumn>(widths.Length);
                for (int index = 0; index < widths.Length; index++)
                {
                    double gapAfter = 0;
                    if (!TryMeasure(widths[index], out double width) || index < gaps.Length && !TryMeasure(gaps[index], out gapAfter))
                    {
                        _owner.Report?.Invoke("栏宽和间距使用磅，请输入数值。");
                        return;
                    }
                    slots.Add(new(width, gapAfter));
                }
                _owner.ExecuteSectionEdit(new SetTextSectionColumns(new(slots.Count, Separator: ColumnSeparator) { CustomColumns = slots.MoveToImmutable() }, _anchor));
            }
            else if (int.TryParse(ColumnCount, CultureInfo.CurrentCulture, out int count) && TryMeasure(ColumnGap, out var gap))
                _owner.ExecuteSectionEdit(new SetTextSectionColumns(new(count, gap, ColumnSeparator), _anchor));
            else _owner.Report?.Invoke("请输入栏数与以磅计量的栏间距。");
        }

        private static bool TryMeasure(string text, out double result) =>
            double.TryParse(text, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign | NumberStyles.AllowLeadingWhite |
                NumberStyles.AllowTrailingWhite, CultureInfo.CurrentCulture, out result);

        private static string Measure(double points) => points.ToString("0.##", CultureInfo.CurrentCulture);

        private TextSectionBreak? ActiveBreak() => _index > 0 && _document is { } document ? document.SectionBreaks[_index - 1] : null;

        private static int IndexOf(TextDocument document, Guid? anchor)
        {
            for (int index = 0; anchor is not null && index < document.SectionBreaks.Length; index++)
                if (document.SectionBreaks[index].AfterParagraphId == anchor) return index + 1;
            return 0;
        }
    }
}
