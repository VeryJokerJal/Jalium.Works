using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal static partial class RichTextFormat
{
    private sealed partial class Reader
    {
        private readonly ImmutableArray<TextSectionBreak>.Builder _sectionBreaks = ImmutableArray.CreateBuilder<TextSectionBreak>();
        private readonly Dictionary<string, RunningPageText> _sectionBands = new(StringComparer.Ordinal);
        private PageSetup _pageDefaults = Letter;
        private TextPageBinding _pageBinding;
        private SectionFormatting _section = new();
        private TextSectionLayout? _firstSection;
        private Guid? _sectionAnchor;
        private double _previousHeaderDistance = 36, _previousFooterDistance = 36;

        private void ReadPageDefaults()
        {
            _pageBinding = root.Has("margmirror") ? TextPageBinding.Mirrored :
                root.Has("gutterprl") ? TextPageBinding.Top : TextPageBinding.Standard;
            double width = Margin("paperw", Letter.Width), height = Margin("paperh", Letter.Height);
            if (root.Has("landscape") && width < height) (width, height) = (height, width);
            _pageDefaults = ValidateSectionPage(new PageSetup(width, height, Margin("margl", Letter.Left),
                Margin("margt", Letter.Top), Margin("margr", Letter.Right), Margin("margb", Letter.Bottom))
            {
                Gutter = Margin("gutter", 0), GutterOnRight = root.Has("rtlgutter")
            }, Letter);

            double Margin(string name, double fallback) => root.Value(name) is { } value ? Points(value) : fallback;
        }

        private State BreakSection(State state)
        {
            if (_current.HasContent && _last.Paragraph.Depth != 0)
                throw Invalid("表格内的分节符");
            CloseTables(0);
            if (state.Paragraph.Depth != 0) state = state with { Paragraph = new() };
            // A section mark terminates a body paragraph, including an empty paragraph after a table.
            CompleteParagraph(state, force: true);
            FinishSection();
            _sectionAnchor = _body[^1].Id;
            _sectionBands.Clear();
            _section.PageDeclared = _section.ColumnsDeclared = false;
            return state;
        }

        private void FinishSection()
        {
            double width = _section.Measure("pgwsxn", _pageDefaults.Width), height = _section.Measure("pghsxn", _pageDefaults.Height);
            if (_section.Enabled("lndscpsxn") && width < height) (width, height) = (height, width);
            else if (_section.Values.GetValueOrDefault("lndscpsxn") == 0 && width > height) (width, height) = (height, width);
            var page = ValidateSectionPage(_pageDefaults with
            {
                Width = width, Height = height, Left = _section.Measure("marglsxn", _pageDefaults.Left),
                Top = _section.Measure("margtsxn", _pageDefaults.Top), Right = _section.Measure("margrsxn", _pageDefaults.Right),
                Bottom = _section.Measure("margbsxn", _pageDefaults.Bottom), Gutter = _section.Measure("guttersxn", _pageDefaults.Gutter)
            }, _pageDefaults);
            var bands = SectionBands();
            var columns = SectionColumns(page.ResolveMargins(_pageBinding, 1));
            var lineNumbers = SectionLineNumbers();
            bool first = _sectionAnchor is null;
            int? number = _section.RestartPageNumbers switch
            {
                true => _section.Values.GetValueOrDefault("pgnstarts") ?? (first ? root.Value("pgnstart") : null) ?? 1,
                false => first ? root.Value("pgnstart") : null,
                _ => first ? _section.Values.GetValueOrDefault("pgnstarts") ?? root.Value("pgnstart") : null
            };
            if (number is < 0 or > 32767)
            {
                Loss("RTF-SECTION-NUMBER", "页码", "起始页码超出编辑范围，当前节延续页码。");
                number = null;
            }

            if (_sectionAnchor is not { } anchor)
            {
                _firstSection = new(TextSectionStart.NextPage, page, bands, number)
                {
                    PageBinding = _pageBinding, Columns = columns, LineNumbering = lineNumbers
                };
                return;
            }

            if (_sectionBreaks.Count >= TextSections.MaximumBreaks) throw Invalid("分节数量");
            _sectionBreaks.Add(new(anchor, _section.Start, _section.PageDeclared ? page : null, bands, number)
            {
                Columns = _section.ColumnsDeclared ? columns : null, LineNumbering = lineNumbers
            });
        }

        private PageSetup ValidateSectionPage(PageSetup page, PageSetup fallback)
        {
            try
            {
                DocumentValidation.TextPage(page, _pageBinding);
                return page;
            }
            catch (InvalidDataException)
            {
                Loss("RTF-PAGE", "版面", "超出编辑范围的页幅或页边距按文档默认页面读取。");
                return fallback;
            }
        }

        private PageHeaderFooter? SectionBands()
        {
            bool first = _section.Enabled("titlepg");
            bool even = _sectionAnchor is null && root.Has("facingp");
            double header = Math.Clamp(_section.Measure("headery", 36), 0, 1584);
            double footer = Math.Clamp(_section.Measure("footery", 36), 0, 1584);
            bool changedDistances = header != _previousHeaderDistance || footer != _previousFooterDistance;
            (_previousHeaderDistance, _previousFooterDistance) = (header, footer);
            if (_sectionBands.Count == 0 && !first && !even && !changedDistances) return null;
            return new(_sectionBands.GetValueOrDefault("header") ?? _sectionBands.GetValueOrDefault("headerr"),
                _sectionBands.GetValueOrDefault("footer") ?? _sectionBands.GetValueOrDefault("footerr"),
                _sectionBands.GetValueOrDefault("headerf"), _sectionBands.GetValueOrDefault("footerf"),
                _sectionBands.GetValueOrDefault("headerl"), _sectionBands.GetValueOrDefault("footerl"), first, even, header, footer);
        }

        private TextColumnLayout SectionColumns(PageSetup page)
        {
            int count = _section.Values.GetValueOrDefault("cols") ?? 1;
            double gap = _section.Measure("colsx", 36);
            var equal = new TextColumnLayout(count, gap, _section.Enabled("linebetcol"));
            try
            {
                if (count is < 1 or > TextColumnLayout.MaximumCount) throw Invalid("分栏数量");
                if (count == 1 || _section.Columns.Count == 0)
                {
                    _ = equal.GetColumns(page);
                    return equal;
                }
                var columns = ImmutableArray.CreateBuilder<TextColumn>(count);
                for (int index = 1; index <= count; index++)
                {
                    var (width, followingGap) = _section.Columns.GetValueOrDefault(index);
                    if (width is null) throw Invalid("自定义分栏宽度");
                    columns.Add(new(Points(width.Value), index == count ? 0 : followingGap is { } value ? Points(value) : gap));
                }
                var custom = columns.MoveToImmutable();
                var layout = equal with { CustomColumns = custom };
                _ = layout.GetColumns(page);
                return layout;
            }
            catch (InvalidDataException)
            {
                Loss("RTF-SECTION-COLUMNS", "分栏", "超出编辑范围的分栏使用单栏页面。");
                _section.ColumnsDeclared = true;
                return new();
            }
        }

        private TextLineNumbering? SectionLineNumbers()
        {
            if (_section.Values.GetValueOrDefault("linemod") is not int interval || interval <= 0) return null;
            var numbering = new TextLineNumbering(_section.Values.GetValueOrDefault("linestarts") ?? 1, interval,
                _section.Values.GetValueOrDefault("linex") is > 0 and var distance ? Points(distance) : null, _section.LineRestart);
            try
            {
                TextPageTypography.Validate(numbering, null);
                return numbering;
            }
            catch (InvalidDataException)
            {
                Loss("RTF-SECTION-LINES", "行号", "超出编辑范围的行号格式随原件保留。");
                return null;
            }
        }

        private bool SectionControl(Token item)
        {
            string word = item.Word!;
            switch (word)
            {
                case "sectd":
                    _section = new() { PageDeclared = true, ColumnsDeclared = true };
                    return true;
                case "sbknone" or "sbkcol" or "sbkpage" or "sbkodd" or "sbkeven":
                    _section.Start = word switch
                    {
                        "sbknone" => TextSectionStart.Continuous, "sbkcol" => TextSectionStart.NextColumn,
                        "sbkodd" => TextSectionStart.OddPage, "sbkeven" => TextSectionStart.EvenPage, _ => TextSectionStart.NextPage
                    };
                    return true;
                case "pgncont" or "pgnrestart":
                    _section.RestartPageNumbers = word == "pgnrestart" && Enabled(item);
                    return true;
                case "lineppage" or "linerestart" or "linecont":
                    _section.LineRestart = word switch
                    {
                        "linecont" => TextLineNumberRestart.Continuous, "linerestart" => TextLineNumberRestart.Section, _ => TextLineNumberRestart.Page
                    };
                    return true;
                case "pgwsxn" or "pghsxn" or "marglsxn" or "margtsxn" or "margrsxn" or "margbsxn" or "guttersxn" or "lndscpsxn":
                    _section.PageDeclared = true;
                    break;
                case "cols":
                    _section.ColumnIndex = 0;
                    _section.ColumnsDeclared = true;
                    break;
                case "colsx" or "linebetcol":
                    _section.ColumnsDeclared = true;
                    break;
                case "colno":
                    _section.ColumnIndex = item.Number is >= 1 and <= TextColumnLayout.MaximumCount and var index ? index : 0;
                    return true;
                case "colw" or "colsr":
                    if (_section.ColumnIndex == 0) return true;
                    var (width, gap) = _section.Columns.GetValueOrDefault(_section.ColumnIndex);
                    _section.Columns[_section.ColumnIndex] = word == "colw" ? (item.Number, gap) : (width, item.Number);
                    _section.ColumnsDeclared = true;
                    return true;
                case "titlepg" or "headery" or "footery" or "pgnstarts" or "linemod" or "linestarts" or "linex":
                    break;
                case "margmirsxn":
                    if (Enabled(item) && _pageBinding != TextPageBinding.Mirrored)
                        Loss("RTF-SECTION-MIRROR", "版面", "节内单独设置的镜像页边距随原件保留。");
                    return true;
                case "pgbrdrt" or "pgbrdrb" or "pgbrdrl" or "pgbrdrr" or "vertal" or "vertalb" or "vertalc" or "vertalj":
                    Loss("RTF-SECTION-APPEARANCE", "版面", "节页面边框及正文垂直对齐随原件保留。");
                    return true;
                case "sectlinegrid" or "sectspecifygen" or "sectspecifycl" or "sectspecifyl":
                    if (Enabled(item)) Loss("RTF-SECTION-GRID", "版面", "节文字网格随原件保留。");
                    return true;
                case "pgnucrm" or "pgnlcrm" or "pgnucltr" or "pgnlcltr" or "pgndbnum" or "pgndecd":
                    Loss("RTF-SECTION-PAGE-FORMAT", "页码", "非十进制页面编号方式随原件保留。");
                    return true;
                default:
                    return false;
            }
            _section.Values[word] = item.Number;
            return true;
        }

        private sealed class SectionFormatting
        {
            internal Dictionary<string, int?> Values { get; } = new(StringComparer.Ordinal);
            internal Dictionary<int, (int? Width, int? Gap)> Columns { get; } = [];
            internal TextSectionStart Start { get; set; } = TextSectionStart.NextPage;
            internal TextLineNumberRestart LineRestart { get; set; } = TextLineNumberRestart.Page;
            internal bool? RestartPageNumbers { get; set; }
            internal int ColumnIndex { get; set; }
            internal bool PageDeclared { get; set; }
            internal bool ColumnsDeclared { get; set; }

            internal double Measure(string word, double fallback) => Values.GetValueOrDefault(word) is { } value ? Points(value) : fallback;
            internal bool Enabled(string word) => Values.TryGetValue(word, out int? value) && value != 0;
        }
    }
}
