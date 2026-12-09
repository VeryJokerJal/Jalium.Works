using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentText
{
    private readonly record struct BlockPlacement(bool Body, bool ConsumesBreak, bool? PageBreak, bool Carrier);

    private sealed partial class Reader
    {
        private readonly Dictionary<string, XElement> _masterDefinitions = new(StringComparer.Ordinal);
        private readonly Dictionary<string, XElement> _layoutDefinitions = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Name, bool First), NativePage> _nativePages = [];
        private readonly List<NativeSection> _sections = [];
        private Dictionary<string, SectionMark> _sectionMarks = new(StringComparer.Ordinal);
        private XElement? _defaultPageLayout;
        private XElement? _sectionScope, _lastScope, _scopeColumns;
        private NativePage? _nativePage;
        private string? _breakAfter;
        private bool _afterTable;

        private void ReadMasterCatalog(XElement? metadata)
        {
            _sectionMarks = ReadSectionMarks(metadata);
            _defaultPageLayout = styles?.Element(Office + "styles")?.Element(Style + "default-page-layout");
            foreach (var root in new[] { styles, content })
            {
                foreach (var item in root?.Element(Office + "master-styles")?.Elements(Style + "master-page") ?? [])
                    if (Attr(item, Style + "name") is { Length: > 0 } name) _masterDefinitions.TryAdd(name, item);
                foreach (var item in root?.Element(Office + "automatic-styles")?.Elements(Style + "page-layout") ?? [])
                    if (Attr(item, Style + "name") is { Length: > 0 } name) _layoutDefinitions.TryAdd(name, item);
            }
        }

        private void ReadSectionScope(XElement block, ImmutableArray<TextParagraph>.Builder paragraphs, Guid? cell, int depth)
        {
            var previousScope = _sectionScope;
            var previousColumns = _scopeColumns;
            string? style = Attr(block, Text + "style-name");
            var properties = _styles.Get("section", style);
            if (_styles.Inheritance("section", style).Any(item =>
                item.Element(Style + "section-properties")?.Element(Text + "notes-configuration") is not null))
                Loss("ODT-NOTE-SECTION", "脚注与尾注", "分区独立的注释位置和编号使用文档级注释设置。");
            if (cell is not null || block.Element(Text + "section-source") is not null ||
                Attr(block, Text + "condition") is not null || Attr(block, Text + "display") is "none" or "condition" ||
                True(Attr(block, Text + "protected")) || Length(properties[Fo + "margin-left"], 0) != 0 ||
                Length(properties[Fo + "margin-right"], 0) != 0 || Color(properties[Fo + "background-color"]) is not null ||
                properties[Style + "writing-mode"] is not (null or "lr-tb"))
                Loss("ODT-SECTION", "分区", "分区的条件、保护、边距或其他高级属性随原件保留。");
            if (cell is null)
            {
                _sectionScope = block;
                for (int index = 0; index < 64 && style is not null; index++)
                {
                    var definition = _styles.Definition("section", style);
                    if (definition?.Element(Style + "section-properties")?.Element(Style + "columns") is { } columns)
                    {
                        _scopeColumns = columns;
                        break;
                    }
                    style = Attr(definition, Style + "parent-style-name");
                }
            }
            ReadBlocks(block, paragraphs, cell, depth);
            _sectionScope = previousScope;
            _scopeColumns = previousColumns;
        }

        private BlockPlacement BeginBlock(XElement block, ImmutableArray<TextParagraph>.Builder paragraphs, bool table)
        {
            string family = table ? "table" : "paragraph";
            string? style = Attr(block, (table ? Table : Text) + "style-name");
            string? master = MasterName(family, style);
            var properties = _styles.Get(family, style);
            string? before = properties[Fo + "break-before"];
            string? xmlId = Attr(block, XNamespace.Xml + "id");
            var mark = xmlId is not null ? _sectionMarks.GetValueOrDefault(xmlId) : null;
            if (mark is not null && (mark.BlockStyle != (style ?? "") || mark.Master != (master ?? "") ||
                mark.NativeBreak.Length != 0 && mark.NativeBreak != before ||
                mark.NativeBreak.Length == 0 && before == "column")) mark = null;
            bool isFirst = _sections.Count == 0;
            int? number = master is not null || before == "page" ? ReadPageNumber(properties[Style + "page-number"]) : null;
            if (master is not null || _nativePage is null)
                _nativePage = ReadMaster(master, mark is not null && (mark.Flags & LocalFirstPage) != 0);
            var page = _nativePage;
            _page = page.Page;
            var columns = _scopeColumns is null ? page.Columns : ReadColumns(_scopeColumns, page.Page);
            bool newScope = _sectionScope != _lastScope &&
                (_sectionScope is not null || !SameColumns(_sections[^1].Columns, columns));
            bool pageBreak = master is not null || number is not null || _breakAfter == "page" || table && before == "page";
            bool columnBreak = before == "column" || _breakAfter == "column";
            bool sectionBreak = isFirst || pageBreak || columnBreak || newScope || mark is not null;
            if (sectionBreak)
            {
                if (_sections.Count > TextSections.MaximumBreaks) throw new InvalidDataException("ODT 超出分节数量。");
                Guid? anchor = null;
                if (!isFirst)
                {
                    if (_afterTable || paragraphs.Count == 0 || paragraphs[^1].Id == _sections[^1].Anchor)
                        paragraphs.Add(EmptyParagraph($"section-end:{_sections.Count}"));
                    anchor = paragraphs[^1].Id;
                }
                var start = mark?.Start ?? (pageBreak ? master is null ? TextSectionStart.NextPage : page.Usage switch
                {
                    "left" => TextSectionStart.EvenPage, "right" => TextSectionStart.OddPage, _ => TextSectionStart.NextPage
                } : columnBreak ? TextSectionStart.NextColumn : TextSectionStart.Continuous);
                var bands = page.Bands;
                if (!isFirst && master is null && bands?.DifferentFirstPage == true &&
                    (mark is null || (mark.Flags & LocalFirstPage) == 0))
                    bands = bands with { DifferentFirstPage = false };
                _sections.Add(new(anchor, start, page, bands, columns, number ?? (isFirst ? page.FirstNumber : null), mark));
            }

            _lastScope = _sectionScope;
            _afterTable = table;
            _breakAfter = properties[Fo + "break-after"];
            bool? original = mark is null ? null : (mark.Flags & PageBreakBefore) != 0 ? true :
                (mark.Flags & NoPageBreakBefore) != 0 ? false : null;
            bool carrier = mark is not null && (mark.Flags & TerminalCarrier) != 0 && !block.HasElements && block.Value.Length == 0;
            return new(true, master is not null || number is not null || before == "column" || pageBreak && before == "page", original, carrier);
        }

        private string? MasterName(string family, string? style)
        {
            for (int index = 0; index < 64 && style is not null; index++)
            {
                var declaration = _styles.Definition(family, style);
                if (Attr(declaration, Style + "master-page-name") is { } master)
                    return master.Length == 0 ? null : master;
                style = Attr(declaration, Style + "parent-style-name");
            }
            return null;
        }

        private int? ReadPageNumber(string? raw)
        {
            if (raw is null or "auto" or "continue") return null;
            if (Integer(raw, -1) is >= 0 and <= 32767 and var number) return number;
            Loss("ODT-PAGE-NUMBER", "页码", "原件的页码起始值超出编辑范围。");
            return null;
        }

        private NativePage ReadMaster(string? requested, bool preferFirst = false)
        {
            string name = requested ?? _masterDefinitions.Keys.FirstOrDefault() ?? "";
            if (_nativePages.TryGetValue((name, preferFirst), out var known)) return known;
            var master = _masterDefinitions.GetValueOrDefault(name);
            if (master is null && requested is not null)
                Loss("ODT-PAGE-STYLE", "版面", "找不到正文章节引用的页样式，使用文档默认纸张。");
            var layout = PageLayoutFor(master);
            var bands = ReadMasterBands(master);
            var page = ReadGeometry(layout, bands);
            if (Attr(master, Style + "next-style-name") is { Length: > 0 } nextName && nextName != name)
            {
                var next = _masterDefinitions.GetValueOrDefault(nextName);
                var nextLayout = PageLayoutFor(next);
                var following = ReadMasterBands(next);
                var combined = following with
                {
                    FirstHeader = bands.Header, FirstFooter = bands.Footer, DifferentFirstPage = true
                };
                var flow = ReadGeometry(nextLayout, combined);
                var open = ReadGeometry(layout, combined);
                bool sameLayout = ReferenceEquals(layout, nextLayout) ||
                    (open.Page == flow.Page || page.Usage == "left" && flow.Binding == TextPageBinding.Mirrored &&
                        open.Page == flow.Page.ResolveMargins(TextPageBinding.Mirrored, 2)) && SameColumns(open.Columns, flow.Columns);
                if (next is not null && sameLayout && Attr(next, Style + "next-style-name") is var nextNext &&
                    (nextNext is null || nextNext == nextName))
                {
                    _differentNoteSeparators |= page.ShowNoteSeparator != flow.ShowNoteSeparator;
                    bool first = preferFirst || !SameBand(bands.Header, following.Header) || !SameBand(bands.Footer, following.Footer) ||
                        bands.DifferentFirstPage;
                    bands = following with
                    {
                        DifferentFirstPage = first,
                        FirstHeader = first ? bands.DifferentFirstPage ? bands.FirstHeader : bands.Header : null,
                        FirstFooter = first ? bands.DifferentFirstPage ? bands.FirstFooter : bands.Footer : null
                    };
                    page = ReadGeometry(nextLayout, bands) with { Usage = page.Usage, FirstNumber = page.FirstNumber };
                }
                else Loss("ODT-PAGE-CHAIN", "版面", "自动切换到不同纸张或多级后续页样式时，使用正文明确引用的页样式。");
            }
            else if (page.Usage is "left" or "right")
                Loss("ODT-PAGE-PARITY", "版面", "持续只排左页或右页的页样式映射为节起始的奇偶页。");
            _nativePages[(name, preferFirst)] = page;
            return page;
        }

        private XElement? PageLayoutFor(XElement? master)
        {
            string? name = Attr(master, Style + "page-layout-name");
            return (name is null ? null : _layoutDefinitions.GetValueOrDefault(name)) ??
                _defaultPageLayout ?? _layoutDefinitions.Values.FirstOrDefault();
        }

        private PageHeaderFooter ReadMasterBands(XElement? master)
        {
            var header = ReadBand(master?.Element(Style + "header"));
            var footer = ReadBand(master?.Element(Style + "footer"));
            var firstHeader = master?.Element(Style + "header-first");
            var firstFooter = master?.Element(Style + "footer-first");
            var evenHeader = master?.Element(Style + "header-left");
            var evenFooter = master?.Element(Style + "footer-left");
            bool differentFirst = firstHeader is not null || firstFooter is not null;
            bool differentEven = evenHeader is not null || evenFooter is not null;
            return new(header, footer,
                differentFirst ? firstHeader is null ? header : ReadBand(firstHeader) : null,
                differentFirst ? firstFooter is null ? footer : ReadBand(firstFooter) : null,
                differentEven ? evenHeader is null ? header : ReadBand(evenHeader) : null,
                differentEven ? evenFooter is null ? footer : ReadBand(evenFooter) : null, differentFirst, differentEven);
        }

        private NativePage ReadGeometry(XElement? layout, PageHeaderFooter bands)
        {
            var props = layout?.Element(Style + "page-layout-properties");
            var fallback = new PageSetup();
            string? common = Attr(props, Fo + "margin");
            double Margin(string side, double value) => Length(Attr(props, Fo + ("margin-" + side)) ?? common, value);
            double top = Margin("top", fallback.Top), bottom = Margin("bottom", fallback.Bottom);
            var page = new PageSetup(Length(Attr(props, Fo + "page-width"), fallback.Width), Length(Attr(props, Fo + "page-height"), fallback.Height),
                Margin("left", fallback.Left), top + BandHeight("header", "margin-bottom", bands.Header, bands.FirstHeader, bands.EvenHeader),
                Margin("right", fallback.Right), bottom + BandHeight("footer", "margin-top", bands.Footer, bands.FirstFooter, bands.EvenFooter));
            DocumentValidation.Page(page);
            if (Attr(props, Style + "layout-grid-mode") is not (null or "none") ||
                props?.Attributes().Any(attribute => attribute.Name.Namespace == Fo && attribute.Name.LocalName.StartsWith("border", StringComparison.Ordinal) &&
                    attribute.Value != "none") == true)
                Loss("ODT-PAGE-APPEARANCE", "版面", "原件的页面网格和装饰随原文件保留。");
            var usage = Attr(layout, Style + "page-usage");
            var effective = bands.Bands().Any() || bands.DifferentFirstPage || bands.DifferentEvenPages
                ? bands with { HeaderDistance = top, FooterDistance = bottom } : null;
            var separator = props?.Element(Style + "footnote-sep");
            bool showNoteSeparator = Attr(separator, Style + "line-style") != "none" &&
                Length(Attr(separator, Style + "width"), .5) > 0 && (Ratio(Attr(separator, Style + "rel-width")) ?? 1) > 0;
            return new(page, effective, ReadColumns(props?.Element(Style + "columns"), page),
                usage == "mirrored" ? TextPageBinding.Mirrored : TextPageBinding.Standard,
                Color(Attr(props, Fo + "background-color")), usage, ReadPageNumber(Attr(props, Style + "first-page-number")), showNoteSeparator);

            double BandHeight(string name, string spacing, RunningPageText? regular, RunningPageText? first, RunningPageText? even)
            {
                if (regular is null && first is null && even is null) return 0;
                var properties = layout?.Element(Style + (name + "-style"))?.Element(Style + "header-footer-properties");
                return Math.Max(0, Length(Attr(properties, Svg + "height") ?? Attr(properties, Fo + "min-height"), 0)) +
                    Math.Max(0, Length(Attr(properties, Fo + spacing), 0));
            }
        }

        private TextColumnLayout ReadColumns(XElement? columns, PageSetup page)
        {
            if (columns is null) return new();
            int count = Integer(Attr(columns, Fo + "column-count"), 1);
            double gap = Length(Attr(columns, Fo + "column-gap"), 36);
            var separator = columns.Element(Style + "column-sep");
            var equal = new TextColumnLayout(count, gap, separator is not null && Attr(separator, Style + "style") != "none");
            try
            {
                if (count is < 1 or > TextColumnLayout.MaximumCount) throw new InvalidDataException();
                var parts = columns.Elements(Style + "column").Take(TextColumnLayout.MaximumCount + 1).ToArray();
                if (parts.Length == 0 || count == 1)
                {
                    _ = equal.GetColumns(page);
                    return equal;
                }
                if (parts.Length != count) throw new InvalidDataException();
                var weights = parts.Select(item => Real(Attr(item, Style + "rel-width")?.TrimEnd('*'))).ToArray();
                if (weights.Any(value => value <= 0)) throw new InvalidDataException();
                var leading = parts.Select(item => Length(Attr(item, Fo + "start-indent"), 0)).ToArray();
                var trailing = parts.Select(item => Length(Attr(item, Fo + "end-indent"), 0)).ToArray();
                double available = page.Width - page.Left - page.Right, total = weights.Sum();
                var explicitColumns = equal with
                {
                    CustomColumns = Enumerable.Range(0, count).Select(index => new TextColumn(
                        Math.Round(weights[index] / total * available - leading[index] - trailing[index], 6),
                        index + 1 == count ? 0 : trailing[index] + leading[index + 1])).ToImmutableArray()
                };
                _ = explicitColumns.GetColumns(page);
                if (leading[0] > .001) Loss("ODT-COLUMN-INDENT", "分栏", "首栏外侧缩进随原件保留。");
                return explicitColumns;
            }
            catch (InvalidDataException)
            {
                Loss("ODT-COLUMNS", "分栏", "无法映射到当前页幅的分栏按单栏打开。");
                return new();
            }
        }

        private (TextSectionBreak First, ImmutableArray<TextSectionBreak> Breaks, TextPageBinding Binding, string? Background) FinishSections()
        {
            if (_sections.Count == 0)
            {
                var page = ReadMaster(null);
                _sections.Add(new(null, TextSectionStart.NextPage, page, page.Bands, page.Columns, page.FirstNumber, null));
            }
            var first = _sections[0];
            bool even = _sections.Any(section => section.Bands?.DifferentEvenPages == true);
            var breaks = ImmutableArray.CreateBuilder<TextSectionBreak>(_sections.Count - 1);
            var priorBands = Normalize(first.Bands);
            var firstSection = new TextSectionBreak(Guid.Empty, Page: first.Page.Page, HeaderFooter: priorBands, PageNumberStart: first.PageNumber)
            {
                Columns = first.Columns == new TextColumnLayout() && (first.Mark is null || (first.Mark.Flags & LocalColumns) == 0)
                    ? null : first.Columns
            };
            for (int index = 1; index < _sections.Count; index++)
            {
                var prior = _sections[index - 1];
                var section = _sections[index];
                if (section.Page.Binding != first.Page.Binding || section.Page.Background != first.Page.Background)
                    Loss("ODT-PAGE-BINDING", "版面", "各节镜像边距模式或页面底色不同时，以首节设置为准。");
                var bands = Normalize(section.Bands);
                var local = bands is null ? new PageHeaderFooter() : bands with { DifferentEvenPages = false };
                var effective = bands ?? new PageHeaderFooter();
                for (int slotIndex = 0; slotIndex < BandSlots.Length; slotIndex++)
                {
                    var slot = BandSlots[slotIndex];
                    var inherited = priorBands?.GetBand(slot.Header, slot.Variant);
                    var value = bands?.GetBand(slot.Header, slot.Variant);
                    bool linked = section.Mark is { } marker ? (marker.Flags & (1 << slotIndex)) == 0 :
                        ReferenceEquals(section.Page, prior.Page);
                    bool inactive = slot.Variant == TextPageVariant.First && !local.DifferentFirstPage;
                    var own = inactive && value is null || linked && SameBand(value, inherited) ? null :
                        value ?? (inherited is null ? null : new RunningPageText(""));
                    local = local.WithBand(slot.Header, slot.Variant, own);
                    effective = effective.WithBand(slot.Header, slot.Variant, own ?? inherited);
                }
                bool localBands = local.DifferentFirstPage || local.Bands().Any() ||
                    local.HeaderDistance != (priorBands?.HeaderDistance ?? 24) || local.FooterDistance != (priorBands?.FooterDistance ?? 24) ||
                    (section.Mark is { } mark && (mark.Flags & LocalBands) != 0);
                var rawPage = section.Page.Page != prior.Page.Page || section.Mark is { } pageMark && (pageMark.Flags & LocalPage) != 0
                    ? section.Page.Page : null;
                var rawColumns = !SameColumns(section.Columns, prior.Columns) || section.Mark is { } colMark && (colMark.Flags & LocalColumns) != 0
                    ? section.Columns : null;
                breaks.Add(new(section.Anchor!.Value, section.Start, rawPage, localBands ? local : null, section.PageNumber)
                { Columns = rawColumns });
                priorBands = effective;
            }
            return (firstSection, breaks.MoveToImmutable(), first.Page.Binding, first.Page.Background);

            PageHeaderFooter? Normalize(PageHeaderFooter? bands) => !even ? bands :
                (bands ?? new PageHeaderFooter()) with
                {
                    DifferentEvenPages = true,
                    EvenHeader = bands?.DifferentEvenPages == true ? bands.EvenHeader : bands?.Header,
                    EvenFooter = bands?.DifferentEvenPages == true ? bands.EvenFooter : bands?.Footer
                };
        }

        private sealed record NativePage(PageSetup Page, PageHeaderFooter? Bands, TextColumnLayout Columns, TextPageBinding Binding,
            string? Background, string? Usage, int? FirstNumber, bool ShowNoteSeparator);

        private sealed record NativeSection(Guid? Anchor, TextSectionStart Start, NativePage Page, PageHeaderFooter? Bands,
            TextColumnLayout Columns, int? PageNumber, SectionMark? Mark);
    }
}
