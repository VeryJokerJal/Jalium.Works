using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private WordParagraphRuler? _paragraphRuler;

    private void BindParagraphRuler()
    {
        if (_paragraphRuler is not null)
        {
            _paragraphRuler.IndentDragStarted -= ParagraphRulerStarted;
            _paragraphRuler.IndentDragged -= ParagraphRulerChanged;
            _paragraphRuler.IndentDragCanceled -= ParagraphRulerCanceled;
        }
        _paragraphRuler = GetTemplateChild("PART_ParagraphRuler") as WordParagraphRuler;
        if (_paragraphRuler is not null)
        {
            _paragraphRuler.IndentDragStarted += ParagraphRulerStarted;
            _paragraphRuler.IndentDragged += ParagraphRulerChanged;
            _paragraphRuler.IndentDragCanceled += ParagraphRulerCanceled;
        }
    }

    private void ParagraphRulerStarted(object? sender, WordParagraphRulerHandle handle) => _tools.Sections.StartParagraphIndent(handle);
    private void ParagraphRulerChanged(object? sender, WordParagraphRulerChange change) => _tools.Sections.MoveParagraphIndent(change);
    private void ParagraphRulerCanceled(object? sender, WordParagraphRulerHandle handle) => _tools.Sections.CancelParagraphIndent(handle);

    private sealed partial class SectionTools
    {
        private bool _paragraphMode, _formatTabs;
        private TextParagraph? _formatParagraph;
        private TextDocument? _formatDocument;
        private TextParagraphLayout _inheritedFormat = TextParagraphLayout.Empty;
        private ImmutableArray<TextTabStop> _draftTabStops = [], _visibleTabStops = [];
        private double _formatWidth;
        private int _alignment, _leadingRule, _tabIndex = -1, _tabAlignment, _tabLeader;
        private string _indentLeft = "", _indentFirst = "", _indentRight = "", _spaceBefore = "", _spaceAfter = "",
            _leading = "", _tabPosition = "", _defaultTabWidth = "", _formatError = "";
        private string _indentOnGrab = "";

        public WorksCommand ToggleParagraphLayout { get; }
        public WorksCommand ClosePane { get; }
        public WorksCommand SelectParagraphLayoutTab { get; }
        public WorksCommand ApplyParagraphLayout { get; }
        public WorksCommand ResetParagraphLayout { get; }
        public WorksCommand StoreParagraphTab { get; }
        public WorksCommand RemoveParagraphTab { get; }

        public bool ParagraphLayoutOpen => IsOpen && _paragraphMode;
        public bool SectionLayoutOpen => IsOpen && !_paragraphMode;
        public string PaneTitle => ParagraphLayoutOpen ? "段落格式" : "分节与分栏";
        public Visibility SectionLayoutVisibility => UiState.Visible(SectionLayoutOpen);
        public Visibility ParagraphLayoutVisibility => UiState.Visible(ParagraphLayoutOpen);
        public bool FormatTabs => _formatTabs;
        public bool FormatGeometry => !_formatTabs;
        public Visibility FormatTabsVisibility => UiState.Visible(_formatTabs);
        public Visibility FormatGeometryVisibility => UiState.Visible(!_formatTabs);
        public Visibility FormatTargetVisibility => UiState.Visible(_formatParagraph is not null);
        public Visibility FormatEmptyVisibility => UiState.Visible(_formatParagraph is null);
        public bool CanSetParagraphLayout => ParagraphLayoutOpen && _formatParagraph is not null && _owner.CanEdit &&
            _formatDocument?.EditingProtection?.IsActive != true;
        public string RulerWidth => $"{Measure(_formatWidth)} 磅";

        public string IndentLeft { get => _indentLeft; set { if (Set(ref _indentLeft, value)) SetRuler(); } }
        public string IndentFirst { get => _indentFirst; set { if (Set(ref _indentFirst, value)) SetRuler(); } }
        public string IndentRight { get => _indentRight; set { if (Set(ref _indentRight, value)) SetRuler(); } }
        public string ParagraphSpaceBefore { get => _spaceBefore; set => Set(ref _spaceBefore, value); }
        public string ParagraphSpaceAfter { get => _spaceAfter; set => Set(ref _spaceAfter, value); }
        public int FormatAlignment { get => _alignment; set => Set(ref _alignment, value); }
        public int LeadingRule
        {
            get => _leadingRule;
            set
            {
                if (!Set(ref _leadingRule, value)) return;
                Notify(nameof(LeadingVisibility));
                Notify(nameof(LeadingLabel));
            }
        }
        public string Leading { get => _leading; set => Set(ref _leading, value); }
        public string LeadingLabel => LeadingRule == 1 ? "倍数" : "行高（磅）";
        public Visibility LeadingVisibility => UiState.Visible(LeadingRule > 0);
        public string TabPosition { get => _tabPosition; set => Set(ref _tabPosition, value); }
        public int TabAlignment { get => _tabAlignment; set => Set(ref _tabAlignment, value); }
        public int TabLeader { get => _tabLeader; set => Set(ref _tabLeader, value); }
        public string DefaultTabWidth { get => _defaultTabWidth; set => Set(ref _defaultTabWidth, value); }
        public string FormatError
        {
            get => _formatError;
            private set { if (Set(ref _formatError, value)) Notify(nameof(FormatErrorVisibility)); }
        }
        public Visibility FormatErrorVisibility => UiState.Visible(FormatError.Length != 0);
        public string[] FormatTabRows { get; private set; } = [];
        public int FormatTabIndex
        {
            get => _tabIndex;
            set
            {
                if (!Set(ref _tabIndex, value)) return;
                RemoveParagraphTab.Requery();
                if (value < 0 || value >= _visibleTabStops.Length) return;
                var tab = _visibleTabStops[value];
                TabPosition = Measure(tab.Position);
                TabAlignment = tab.Alignment == TextTabAlignment.Number ? 0 : (int)tab.Alignment;
                TabLeader = (int)tab.Leader;
            }
        }

        internal void RefreshParagraphLayout(bool reload = false)
        {
            if (!ParagraphLayoutOpen) return;
            var document = _owner.Session?.Snapshot.Document as TextDocument;
            var paragraph = document is not null && _owner.ReadNavigationRange(document) is { } range
                ? document.Paragraphs.FirstOrDefault(item => item.Id == range.ParagraphId) : null;
            if (!reload && ReferenceEquals(paragraph, _formatParagraph) && ReferenceEquals(document, _formatDocument)) return;
            _formatParagraph = paragraph;
            _formatDocument = document;
            FormatError = "";
            if (paragraph is not null && document is not null)
            {
                var styles = new TextStyleResolver(document.Styles);
                var model = paragraph with { Layout = null };
                var marker = TextNumbering.Resolve(document).GetValueOrDefault(paragraph.Id);
                var inherited = TextStyleResolver.Layout(model, styles.ForParagraph(model));
                _inheritedFormat = inherited with { LeftIndent = inherited.LeftIndent ?? marker?.TextIndent,
                    FirstLineIndent = inherited.FirstLineIndent ?? -marker?.HangingIndent };
                var layout = document.GetSectionLayouts()[IndexAtParagraph(document, paragraph.Id)];
                _formatWidth = layout.Columns.GetColumns(layout.Page)[0].Width;
                var direct = paragraph.Layout ?? TextParagraphLayout.Empty;
                IndentLeft = Format(direct.LeftIndent);
                IndentFirst = Format(direct.FirstLineIndent);
                IndentRight = Format(direct.RightIndent);
                ParagraphSpaceBefore = Format(direct.SpaceBefore);
                ParagraphSpaceAfter = Format(direct.SpaceAfter);
                FormatAlignment = paragraph.ExplicitAlignment || paragraph.Alignment != ParagraphAlignment.Left ? (int)paragraph.Alignment + 1 : 0;
                Leading = Format(direct.LineSpacing?.Value);
                LeadingRule = direct.LineSpacing is { } leading ? (int)leading.Rule + 1 : 0;
                DefaultTabWidth = Format(document.DefaultTabWidth);
                TabPosition = "";
                TabAlignment = TabLeader = 0;
                _draftTabStops = direct.Tabs;
                UpdateTabRows();
                SetRuler();
            }
            Notify(nameof(FormatTargetVisibility));
            Notify(nameof(FormatEmptyVisibility));
            Notify(nameof(CanSetParagraphLayout));
            Notify(nameof(RulerWidth));
            ApplyParagraphLayout.Requery();
            ResetParagraphLayout.Requery();
            StoreParagraphTab.Requery();
            RemoveParagraphTab.Requery();
        }

        private static int IndexAtParagraph(TextDocument document, Guid paragraph)
        {
            int section = 0;
            foreach (var model in document.Paragraphs)
            {
                if (model.Id == paragraph) break;
                if (section < document.SectionBreaks.Length && document.SectionBreaks[section].AfterParagraphId == model.Id) section++;
            }
            return section;
        }

        private void SetRuler()
        {
            if (_owner._paragraphRuler is not { } ruler || _formatParagraph is null) return;
            ruler.BodyWidth = _formatWidth;
            ruler.LeftIndent = Shown(IndentLeft, _inheritedFormat.LeftIndent);
            ruler.FirstLineIndent = Shown(IndentFirst, _inheritedFormat.FirstLineIndent);
            ruler.RightIndent = Shown(IndentRight, _inheritedFormat.RightIndent);

            static double Shown(string value, double? inherited) =>
                TryMeasure(value, out double numeric) && TextParagraphLayout.ValidIndent(numeric) ? numeric : inherited ?? 0;
        }

        internal void StartParagraphIndent(WordParagraphRulerHandle handle) => _indentOnGrab = handle switch
        {
            WordParagraphRulerHandle.FirstLine => IndentFirst, WordParagraphRulerHandle.Right => IndentRight, _ => IndentLeft
        };

        internal void CancelParagraphIndent(WordParagraphRulerHandle handle) => SetIndent(handle, _indentOnGrab);

        internal void MoveParagraphIndent(WordParagraphRulerChange change) => SetIndent(change.Handle, Measure(change.Value));

        private void SetIndent(WordParagraphRulerHandle handle, string value)
        {
            if (!CanSetParagraphLayout) return;
            switch (handle)
            {
                case WordParagraphRulerHandle.Left: IndentLeft = value; break;
                case WordParagraphRulerHandle.FirstLine: IndentFirst = value; break;
                case WordParagraphRulerHandle.Right: IndentRight = value; break;
            }
        }

        private void SelectFormatTab(bool tabs)
        {
            if (!Set(ref _formatTabs, tabs, nameof(FormatTabs))) return;
            Notify(nameof(FormatGeometry));
            Notify(nameof(FormatGeometryVisibility));
            Notify(nameof(FormatTabsVisibility));
            if (!tabs) SetRuler();
        }

        private void UpdateTabRows()
        {
            _visibleTabStops = new TextParagraphLayout { Tabs = _draftTabStops }.Overlay(_inheritedFormat).Tabs
                .Where(tab => tab.Alignment != TextTabAlignment.Clear).OrderBy(tab => tab.Position).ToImmutableArray();
            FormatTabIndex = -1;
            FormatTabRows = _visibleTabStops.Select(tab => $"{Measure(tab.Position)} 磅 · {TabName(tab.Alignment)}").ToArray();
            Notify(nameof(FormatTabRows));
            RemoveParagraphTab.Requery();
        }

        private void ChangeTab(bool remove)
        {
            if (!CanSetParagraphLayout) return;
            double position;
            if (remove && FormatTabIndex >= 0 && FormatTabIndex < _visibleTabStops.Length)
                position = _visibleTabStops[FormatTabIndex].Position;
            else if (!TryMeasure(TabPosition, out position) || !TextParagraphLayout.ValidIndent(position))
            {
                FormatError = "请输入有效的制表位置。";
                return;
            }
            position = Math.Round(position * 20, MidpointRounding.AwayFromZero) / 20;
            var draft = _draftTabStops.RemoveAll(tab => tab.Position == position);
            if (!remove) draft = draft.Add(new(position, (TextTabAlignment)TabAlignment, (TextTabLeader)TabLeader));
            else if (_inheritedFormat.Tabs.Any(tab => tab.Position == position)) draft = draft.Add(new(position, TextTabAlignment.Clear));
            if (draft.Length > TextParagraphLayout.TabLimit)
            {
                FormatError = "此段的制表位已达上限。";
                return;
            }
            _draftTabStops = draft.Sort(static (left, right) => left.Position.CompareTo(right.Position));
            FormatError = "";
            UpdateTabRows();
        }

        private void ApplyFormat(bool reset)
        {
            if (!CanSetParagraphLayout || !_owner.TryCommitPendingInput() || _formatParagraph is not { } paragraph ||
                _owner.Session?.Snapshot.Document is not TextDocument document) return;
            if (reset)
            {
                _owner.Execute(new SetTextParagraphLayout(paragraph.Id, null, InheritAlignment: true));
                RefreshParagraphLayout(reload: true);
                return;
            }
            if (!TryOptionalMeasure(IndentLeft, out double? left) || !TryOptionalMeasure(IndentFirst, out double? first) ||
                !TryOptionalMeasure(IndentRight, out double? right) || !TryOptionalMeasure(ParagraphSpaceBefore, out double? before) ||
                !TryOptionalMeasure(ParagraphSpaceAfter, out double? after) || !TryOptionalMeasure(DefaultTabWidth, out double? interval) ||
                LeadingRule > 0 && !TryMeasure(Leading, out _))
            {
                FormatError = "请输入有效数值。留空的缩进和间距沿用样式。";
                return;
            }
            TextLineSpacing? spacing = LeadingRule > 0 && TryMeasure(Leading, out double height)
                ? new((TextLineSpacingRule)(LeadingRule - 1), height) : null;
            var layout = new TextParagraphLayout(left, right, first, before, after, spacing) { Tabs = _draftTabStops };
            if (!layout.IsValid || interval is { } width && !TextParagraphLayout.ValidDefaultTab(width))
            {
                FormatError = "缩进、间距或行高超出可用范围。";
                return;
            }
            var edit = new SetTextParagraphLayout(paragraph.Id, layout,
                FormatAlignment > 0 ? (ParagraphAlignment)(FormatAlignment - 1) : null, InheritAlignment: FormatAlignment == 0);
            _owner.Execute(interval == document.DefaultTabWidth ? edit : new EditBatch([edit, new SetTextDefaultTabWidth(interval)]));
            RefreshParagraphLayout(reload: true);
        }

        private static string Format(double? value) => value is { } amount ? Measure(amount) : "";
        private static string TabName(TextTabAlignment alignment) => alignment switch
        {
            TextTabAlignment.Center => "居中", TextTabAlignment.Right => "右对齐", TextTabAlignment.Decimal => "小数点",
            TextTabAlignment.Bar => "竖线", _ => "左对齐"
        };
    }
}
