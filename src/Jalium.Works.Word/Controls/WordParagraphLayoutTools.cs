using System.Collections.Immutable;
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
            _paragraphRuler.TabAddRequested -= ParagraphRulerTabAdded;
            _paragraphRuler.TabSelectRequested -= ParagraphRulerTabSelected;
            _paragraphRuler.TabRemoveRequested -= ParagraphRulerTabRemoved;
            _paragraphRuler.TabMoveRequested -= ParagraphRulerTabMoved;
        }
        _paragraphRuler = GetTemplateChild("PART_ParagraphRuler") as WordParagraphRuler;
        if (_paragraphRuler is not null)
        {
            _paragraphRuler.IndentDragStarted += ParagraphRulerStarted;
            _paragraphRuler.IndentDragged += ParagraphRulerChanged;
            _paragraphRuler.IndentDragCanceled += ParagraphRulerCanceled;
            _paragraphRuler.TabAddRequested += ParagraphRulerTabAdded;
            _paragraphRuler.TabSelectRequested += ParagraphRulerTabSelected;
            _paragraphRuler.TabRemoveRequested += ParagraphRulerTabRemoved;
            _paragraphRuler.TabMoveRequested += ParagraphRulerTabMoved;
            _tools.Sections.SetRuler();
            _tools.Sections.SetRulerTabs();
        }
    }

    private void ParagraphRulerStarted(object? sender, WordParagraphRulerHandle handle) => _tools.Sections.StartParagraphIndent(handle);
    private void ParagraphRulerChanged(object? sender, WordParagraphRulerChange change) => _tools.Sections.MoveParagraphIndent(change);
    private void ParagraphRulerCanceled(object? sender, WordParagraphRulerHandle handle) => _tools.Sections.CancelParagraphIndent(handle);
    private void ParagraphRulerTabAdded(object? sender, double position) => _tools.Sections.AddRulerTab(position);
    private void ParagraphRulerTabSelected(object? sender, double position) => _tools.Sections.SelectRulerTab(position);
    private void ParagraphRulerTabRemoved(object? sender, double position) => _tools.Sections.RemoveRulerTab(position);
    private void ParagraphRulerTabMoved(object? sender, WordParagraphRulerTabMove move) => _tools.Sections.MoveRulerTab(move);

    private sealed partial class SectionTools
    {
        private enum ParagraphFormatTab { Geometry, Tabs, EastAsian }

        private ParagraphFormatTab _formatTab;
        private bool _ignoreHangingIndentForNumberingTab;
        private bool? _formatDirection;
        private TextParagraph? _formatParagraph;
        private TextDocument? _formatDocument;
        private long? _formatRevision;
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
        public WorksCommand SelectParagraphDirection { get; }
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
        public Visibility FormatRulerVisibility => UiState.Visible(!FormatEastAsian);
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
        public bool InheritDirection => _formatDirection is null;
        public bool DirectionLeftToRight => _formatDirection == false;
        public bool DirectionRightToLeft => _formatDirection == true;
        private bool FromRight => (_formatDirection ?? _inheritedFormat.RightToLeft) == true;
        public string StartIndentLabel => FromRight ? "右缩进" : "左缩进";
        public string EndIndentLabel => FromRight ? "左缩进" : "右缩进";
        public string DirectionHint => _formatDirection switch
        {
            true => "从右侧量取缩进与制表位",
            false => "从左侧量取缩进与制表位",
            _ => _inheritedFormat.RightToLeft switch { true => "继承右至左", false => "继承左至右", null => "按文字自动判断" }
        };

        private void SetFormatDirection(object? choice)
        {
            if (!CanSetParagraphLayout || choice is not ("Inherit" or "LTR" or "RTL")) return;
            _formatDirection = choice switch { "RTL" => true, "LTR" => false, _ => null };
            NotifyFormatDirection();
            SetRuler();
        }

        private void NotifyFormatDirection()
        {
            Notify(nameof(InheritDirection));
            Notify(nameof(DirectionLeftToRight));
            Notify(nameof(DirectionRightToLeft));
            Notify(nameof(DirectionHint));
            Notify(nameof(StartIndentLabel));
            Notify(nameof(EndIndentLabel));
        }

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
                SetRulerSelection();
                RemoveParagraphTab.Requery();
                if (SelectedTab is { } tab) ReadTabFields(tab);
            }
        }

        private TextTabStop? SelectedTab => (uint)_tabIndex < (uint)_visibleTabStops.Length ? _visibleTabStops[_tabIndex] : null;

        private void ReadTabFields(TextTabStop tab)
        {
            TabPosition = Measure(tab.Position);
            TabAlignment = tab.Alignment == TextTabAlignment.Number ? 5 : (int)tab.Alignment;
            TabLeader = (int)tab.Leader;
        }

        internal void RefreshParagraphLayout(bool reload = false)
        {
            if (!ParagraphLayoutOpen) return;
            var snapshot = _owner.Session?.Snapshot;
            var document = snapshot?.Document as TextDocument;
            if (FormatEastAsian) RefreshEastAsianTypography(snapshot);
            var paragraph = document is not null && _owner.ReadNavigationRange(document) is { } range
                ? document.Paragraphs.FirstOrDefault(item => item.Id == range.ParagraphId) : null;
            if (!reload && ReferenceEquals(paragraph, _formatParagraph) && ReferenceEquals(document, _formatDocument) &&
                _formatRevision == snapshot?.Revision) return;
            var previousList = _formatParagraph?.Numbering;
            _formatParagraph = paragraph;
            _formatDocument = document;
            _formatRevision = snapshot?.Revision;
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
                _formatDirection = direct.RightToLeft;
                NotifyFormatDirection();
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
            else
            {
                _draftTabStops = [];
                _inheritedFormat = TextParagraphLayout.Empty;
                UpdateTabRows();
            }
            Notify(nameof(FormatTargetVisibility));
            Notify(nameof(FormatEmptyVisibility));
            Notify(nameof(CanSetParagraphLayout));
            SelectParagraphDirection.Requery();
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

        internal void SetRuler()
        {
            if (_owner._paragraphRuler is not { } ruler || _formatParagraph is null) return;
            ruler.BodyWidth = _formatWidth;
            ruler.RightToLeft = FromRight;
            ruler.LeftIndent = Shown(IndentLeft, _inheritedFormat.LeftIndent);
            ruler.FirstLineIndent = Shown(IndentFirst, _inheritedFormat.FirstLineIndent);
            ruler.RightIndent = Shown(IndentRight, _inheritedFormat.RightIndent);

            static double Shown(string value, double? inherited) =>
                TryMeasure(value, out double numeric) && TextParagraphLayout.ValidIndent(numeric) ? numeric : inherited ?? 0;
        }

        internal void SetRulerTabs()
        {
            if (_owner._paragraphRuler is not { } ruler) return;
            var directPositions = _draftTabStops.Select(stop => stop.Position).ToHashSet();
            ruler.TabStops = _visibleTabStops.Select(stop => new WordParagraphRulerTab(stop,
                !directPositions.Contains(stop.Position))).ToArray();
            SetRulerSelection();
        }

        private void SetRulerSelection()
        {
            if (_owner._paragraphRuler is { } ruler) ruler.SelectedTabPosition = SelectedTab?.Position;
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
            if (!FormatEastAsian) SetRuler();
            Notify(nameof(FormatGeometry));
            Notify(nameof(FormatTabs));
            Notify(nameof(FormatEastAsian));
            Notify(nameof(FormatGeometryVisibility));
            Notify(nameof(FormatTabsVisibility));
            Notify(nameof(FormatEastAsianVisibility));
            Notify(nameof(FormatRulerVisibility));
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

        private void UpdateTabRows(double? select = null)
        {
            FormatTabIndex = -1;
            _visibleTabStops = WordParagraphTabs.Visible(_draftTabStops, _inheritedFormat.Tabs);
            FormatTabRows = _visibleTabStops.Select(tab => $"{Measure(tab.Position)} 磅 · {TabName(tab.Alignment)}").ToArray();
            Notify(nameof(FormatTabRows));
            SetRulerTabs();
            if (select is { } position) SelectRulerTab(position);
            RemoveParagraphTab.Requery();
        }

        private void ChangeTab(bool remove)
        {
            if (!CanSetParagraphLayout) return;
            if (remove && SelectedTab is { } selected)
            {
                RemoveRulerTab(selected.Position);
                return;
            }
            if (!TryMeasure(TabPosition, out var position) || remove && !TextParagraphLayout.ValidIndent(position))
            {
                FormatError = "请输入有效的制表位置。";
                return;
            }
            if (remove) RemoveRulerTab(position);
            else SetTab(position, requireVacant: false);
        }

        internal void AddRulerTab(double position)
        {
            if (CanSetParagraphLayout) SetTab(position, requireVacant: true);
        }

        internal void SelectRulerTab(double position)
        {
            if (!CanSetParagraphLayout) return;
            int index = DocumentValidation.FindIndex(_visibleTabStops, stop => stop.Position == position);
            if (index < 0)
                index = DocumentValidation.FindIndex(_visibleTabStops,
                    stop => WordParagraphTabs.Round(stop.Position) == WordParagraphTabs.Round(position));
            if (index < 0) return;
            if (index == FormatTabIndex) ReadTabFields(_visibleTabStops[index]);
            else FormatTabIndex = index;
        }

        internal void RemoveRulerTab(double position)
        {
            if (!CanSetParagraphLayout) return;
            SetTabDraft(WordParagraphTabs.Remove(_draftTabStops, _inheritedFormat.Tabs, position, _formatScope == 1));
        }

        internal void MoveRulerTab(WordParagraphRulerTabMove move)
        {
            if (!CanSetParagraphLayout) return;
            SetTabDraft(WordParagraphTabs.Move(_draftTabStops, _inheritedFormat.Tabs, move.Position, move.Destination,
                _formatScope == 1), move.Destination);
        }

        private void SetTab(double position, bool requireVacant)
        {
            var alignment = TabAlignment == 5 ? TextTabAlignment.Number : (TextTabAlignment)TabAlignment;
            SetTabDraft(WordParagraphTabs.Set(_draftTabStops, _inheritedFormat.Tabs,
                new(position, alignment, (TextTabLeader)TabLeader), _formatScope == 1, requireVacant), position);
        }

        private void SetTabDraft(WordParagraphTabEdit edit, double? select = null)
        {
            FormatError = edit.Error switch
            {
                WordParagraphTabError.Invalid => "请输入有效的制表位置。",
                WordParagraphTabError.Limit => "制表位已达上限。",
                WordParagraphTabError.Occupied => "此位置已有制表位。",
                _ => ""
            };
            if (edit.Error != WordParagraphTabError.None) return;
            if (_draftTabStops != edit.Stops)
            {
                _draftTabStops = edit.Stops;
                UpdateTabRows(select);
            }
            else if (select is { } position) SelectRulerTab(position);
        }

        private void ApplyFormat(bool reset)
        {
            if (!CanSetParagraphLayout || _formatParagraph is not { } paragraph || _formatDocument is not { } basis ||
                _formatRevision is not { } revision || _owner.Session is not { } session) return;
            int scope = _formatScope;
            if (!_owner.TryCommitPendingInput()) return;
            var snapshot = session.Snapshot;
            if (!CanSetParagraphLayout || !ReferenceEquals(_owner.Session, session) || snapshot.Revision != revision ||
                !ReferenceEquals(snapshot.Document, basis) || !ReferenceEquals(_formatParagraph, paragraph) || _formatScope != scope)
            {
                RefreshParagraphLayout(reload: true);
                FormatError = "段落或文档版本已变化，请重新设置段落布局。";
                return;
            }
            var document = basis;
            var list = scope == 1 ? paragraph.Numbering : null;
            if (reset)
            {
                Commit(list is null ? ParagraphLayoutEdit(null, null) :
                    WordSdk.CreateListLevelLayoutEdit(document, list.ListId, list.Level, null, null, restoreStyle: true));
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
            var layout = new TextParagraphLayout(left, right, first, before, after, spacing)
                { Tabs = _draftTabStops, RightToLeft = _formatDirection };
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
            Commit(edit);

            void Commit(DocumentEdit command)
            {
                try { session.Execute(EditCommand.Create(snapshot, command, "Desktop")); }
                catch (EditConflictException)
                {
                    RefreshParagraphLayout(reload: true);
                    FormatError = "段落或文档版本已变化，请重新设置段落布局。";
                    return;
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    FormatError = error.Message;
                    return;
                }
                RefreshParagraphLayout(reload: true);
            }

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
