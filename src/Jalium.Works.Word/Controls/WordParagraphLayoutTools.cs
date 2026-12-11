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
        private enum ParagraphFormatTab { Geometry, Tabs, EastAsian }

        private ParagraphFormatTab _formatTab;
        private bool _ignoreHangingIndentForNumberingTab;
        private TextParagraph? _formatParagraph;
        private TextDocument? _formatDocument;
        private TextListLevel? _formatLevel;
        private TextParagraphLayout _inheritedFormat = TextParagraphLayout.Empty;
        private ImmutableArray<TextTabStop> _draftTabStops = [], _visibleTabStops = [];
        private double _formatWidth;
        private int _formatScope, _alignment, _leadingRule, _tabIndex = -1, _tabAlignment, _tabLeader;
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

        public Visibility ParagraphLayoutVisibility => UiState.Visible(ParagraphLayoutOpen);
        public bool FormatTabs => _formatTab == ParagraphFormatTab.Tabs;
        public bool FormatGeometry => _formatTab == ParagraphFormatTab.Geometry;
        public bool FormatEastAsian => _formatTab == ParagraphFormatTab.EastAsian;
        public Visibility FormatTabsVisibility => UiState.Visible(FormatTabs);
        public Visibility FormatGeometryVisibility => UiState.Visible(FormatGeometry);
        public Visibility FormatEastAsianVisibility => UiState.Visible(FormatEastAsian);
        private bool HasFormatTarget => FormatEastAsian ? _formatDocument is not null : _formatParagraph is not null;
        public Visibility FormatTargetVisibility => UiState.Visible(HasFormatTarget);
        public Visibility FormatEmptyVisibility => UiState.Visible(!HasFormatTarget);
        public Visibility FormatScopeVisibility => UiState.Visible(!FormatEastAsian && _formatLevel is not null);
        public Visibility FormatResetVisibility => UiState.Visible(!FormatEastAsian);
        public string FormatListLevelLabel => _formatLevel is { } level ? $"列表第 {level.Level + 1} 级" : "";
        public string FormatResetLabel => _formatScope == 1 ? "恢复列表样式" : "恢复样式";
        public string FormatTabListLabel => _formatScope == 1 ? "列表级别制表位" : "当前段落制表位";
        public bool CanSetListTab => _formatLevel is not null;
        public int FormatScope
        {
            get => _formatScope;
            set
            {
                if (value is not (0 or 1) || (value == 1 && _formatLevel is null) || !Set(ref _formatScope, value)) return;
                RefreshParagraphLayout(reload: true);
            }
        }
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
        public bool IgnoreHangingIndentForNumberingTab
        {
            get => _ignoreHangingIndentForNumberingTab;
            set => Set(ref _ignoreHangingIndentForNumberingTab, value);
        }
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
                TabAlignment = tab.Alignment == TextTabAlignment.Number ? 5 : (int)tab.Alignment;
                TabLeader = (int)tab.Leader;
            }
        }

        internal void RefreshParagraphLayout(bool reload = false)
        {
            if (!ParagraphLayoutOpen) return;
            var snapshot = _owner.Session?.Snapshot;
            var document = snapshot?.Document as TextDocument;
            if (FormatEastAsian) RefreshEastAsianTypography(snapshot);
            var paragraph = document is not null && _owner.ReadNavigationRange(document) is { } range
                ? document.Paragraphs.FirstOrDefault(item => item.Id == range.ParagraphId) : null;
            if (!reload && ReferenceEquals(paragraph, _formatParagraph) && ReferenceEquals(document, _formatDocument)) return;
            var previousList = _formatParagraph?.Numbering;
            _formatParagraph = paragraph;
            _formatDocument = document;
            var list = paragraph?.Numbering;
            _formatLevel = null;
            if (document is not null && list is not null)
            {
                var (_, style, instance) = WordSdk.ListLevel(document, list.ListId, list.Level);
                _formatLevel = instance?.Definition ?? style;
            }
            if (_formatLevel is null || previousList?.ListId != list?.ListId || previousList?.Level != list?.Level)
                Set(ref _formatScope, 0, nameof(FormatScope));
            var selectedLevel = _formatScope == 1 ? _formatLevel : null;
            FormatError = "";
            if (paragraph is not null && document is not null)
            {
                var styles = new TextStyleResolver(document.Styles);
                var model = paragraph with { Layout = null };
                var marker = TextNumbering.Resolve(document).GetValueOrDefault(paragraph.Id);
                _inheritedFormat = TextStyleResolver.Layout(model, styles.ForParagraph(model), selectedLevel is null ? marker : null);
                if (selectedLevel is not null)
                    _inheritedFormat = _inheritedFormat with { LeftIndent = _inheritedFormat.LeftIndent ?? TextNumbering.DefaultTextIndent(selectedLevel.Level),
                        FirstLineIndent = _inheritedFormat.FirstLineIndent ?? -18 };
                var layout = document.GetSectionLayouts()[IndexAtParagraph(document, paragraph.Id)];
                _formatWidth = layout.Columns.GetColumns(layout.ResolvePage())[0].Width;
                var direct = selectedLevel is not null ? TextNumbering.LevelLayout(selectedLevel) : paragraph.Layout ?? TextParagraphLayout.Empty;
                IndentLeft = Format(direct.LeftIndent);
                IndentFirst = Format(direct.FirstLineIndent);
                IndentRight = Format(direct.RightIndent);
                ParagraphSpaceBefore = Format(direct.SpaceBefore);
                ParagraphSpaceAfter = Format(direct.SpaceAfter);
                var alignment = selectedLevel is not null ? selectedLevel.ParagraphAlignment :
                    paragraph.ExplicitAlignment || paragraph.Alignment != ParagraphAlignment.Left ? paragraph.Alignment : (ParagraphAlignment?)null;
                FormatAlignment = alignment is { } value ? (int)value + 1 : 0;
                Leading = Format(direct.LineSpacing?.Value);
                LeadingRule = direct.LineSpacing is { } leading ? (int)leading.Rule + 1 : 0;
                DefaultTabWidth = Format(document.DefaultTabWidth);
                IgnoreHangingIndentForNumberingTab = document.IgnoreHangingIndentForNumberingTab;
                TabPosition = "";
                TabAlignment = TabLeader = 0;
                _draftTabStops = direct.Tabs;
                UpdateTabRows();
                SetRuler();
            }
            Notify(nameof(FormatTargetVisibility));
            Notify(nameof(FormatEmptyVisibility));
            Notify(nameof(CanSetParagraphLayout));
            Notify(nameof(FormatScopeVisibility));
            Notify(nameof(FormatListLevelLabel));
            Notify(nameof(FormatResetLabel));
            Notify(nameof(FormatTabListLabel));
            Notify(nameof(CanSetListTab));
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

        private void SelectFormatTab(object? value)
        {
            var tab = value switch
            {
                "Tabs" => ParagraphFormatTab.Tabs,
                "EastAsian" => ParagraphFormatTab.EastAsian,
                _ => ParagraphFormatTab.Geometry
            };
            if (_formatTab == tab) return;
            _formatTab = tab;
            FormatError = "";
            if (FormatEastAsian) RefreshEastAsianTypography(_owner.Session?.Snapshot);
            if (FormatGeometry) SetRuler();
            Notify(nameof(FormatGeometry));
            Notify(nameof(FormatTabs));
            Notify(nameof(FormatEastAsian));
            Notify(nameof(FormatGeometryVisibility));
            Notify(nameof(FormatTabsVisibility));
            Notify(nameof(FormatEastAsianVisibility));
            Notify(nameof(FormatTargetVisibility));
            Notify(nameof(FormatEmptyVisibility));
            Notify(nameof(FormatScopeVisibility));
            Notify(nameof(FormatResetVisibility));
            ApplyParagraphLayout.Requery();
        }

        private void ApplySelectedParagraphFormat()
        {
            if (FormatEastAsian) ApplyEastAsianTypography();
            else ApplyFormat(reset: false);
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
            if (!remove)
            {
                var alignment = TabAlignment == 5 ? TextTabAlignment.Number : (TextTabAlignment)TabAlignment;
                draft = draft.Add(new(position, alignment, (TextTabLeader)TabLeader));
            }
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
            var list = _formatScope == 1 ? paragraph.Numbering : null;
            if (reset)
            {
                _owner.Execute(list is null ? ParagraphLayoutEdit(null, null) :
                    WordSdk.CreateListLevelLayoutEdit(document, list.ListId, list.Level, null, null, restoreStyle: true));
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
            if (!(list is null ? layout.IsValid : layout.IsValidForNumberingLevel) ||
                interval is { } width && !TextParagraphLayout.ValidDefaultTab(width))
            {
                FormatError = "缩进、间距或行高超出可用范围。";
                return;
            }
            var alignment = FormatAlignment > 0 ? (ParagraphAlignment?)(FormatAlignment - 1) : null;
            DocumentEdit edit = list is null
                ? ParagraphLayoutEdit(layout, alignment)
                : WordSdk.CreateListLevelLayoutEdit(document, list.ListId, list.Level, layout, alignment, restoreStyle: false);
            if (interval != document.DefaultTabWidth || IgnoreHangingIndentForNumberingTab != document.IgnoreHangingIndentForNumberingTab)
                edit = new EditBatch([edit, new SetTextDefaultTabWidth(interval)
                    { IgnoreHangingIndentForNumberingTab = IgnoreHangingIndentForNumberingTab }]);
            _owner.Execute(edit);
            RefreshParagraphLayout(reload: true);

            SetTextParagraphLayout ParagraphLayoutEdit(TextParagraphLayout? direct, ParagraphAlignment? align) =>
                new(paragraph.Id, direct, align, InheritAlignment: align is null)
                {
                    RevisionAuthor = _owner.CurrentRevisionAuthor,
                    RevisionTime = DateTimeOffset.UtcNow
                };
        }

        private static string Format(double? value) => value is { } amount ? Measure(amount) : "";
        private static string TabName(TextTabAlignment alignment) => alignment switch
        {
            TextTabAlignment.Center => "居中", TextTabAlignment.Right => "右对齐", TextTabAlignment.Decimal => "小数点",
            TextTabAlignment.Bar => "竖线", TextTabAlignment.Number => "编号后", _ => "左对齐"
        };
    }
}
