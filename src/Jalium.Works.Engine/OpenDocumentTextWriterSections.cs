using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentText
{
    private sealed partial class Writer
    {
        private readonly List<XElement> _pageLayouts = [];
        private readonly List<XElement> _masterPages = [];
        private readonly List<string> _sectionMarks = [];
        private SectionPlacement? _pendingSection;

        private void WriteSections(XElement body)
        {
            var layouts = document.GetSectionLayouts();
            int start = 0;
            Guid? preceding = null;
            XElement? region = null;
            for (int index = 0; index < layouts.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var layout = layouts[index];
                var prior = index == 0 ? null : layouts[index - 1];
                bool page = prior is null || NeedsPageStyle(prior, layout);
                string? master = null;
                if (page)
                {
                    master = WriteMasterPages(layout, index);
                    region = null;
                }
                else if (layout.Start == TextSectionStart.Continuous &&
                    (region is null || !SameColumns(prior!.Columns, layout.Columns)))
                {
                    var name = "WorksSection" + index.ToString(CultureInfo.InvariantCulture);
                    var format = new XElement(Style + "section-properties",
                        Attribute(Text + "dont-balance-text-columns", "true"),
                        WriteColumns(layout.Columns, layout.ResolvePage()));
                    region = new XElement(Text + "section", Attribute(Text + "name", name),
                        Attribute(Text + "style-name", _bodyStyles.Register("section", null, format)));
                    body.Add(region);
                }

                var raw = TextSections.Raw(document, index);
                var nativeBreak = page ? "page" : layout.Start == TextSectionStart.NextColumn ? "column" : null;
                _pendingSection = new(master, nativeBreak, layout.PageNumberStart, raw.Start, SectionFlags(raw));
                var container = region ?? body;
                bool last = index == layouts.Length - 1;
                int end = start;
                if (last) end = document.Paragraphs.Length;
                else
                {
                    var anchor = document.SectionBreaks[index].AfterParagraphId;
                    while (document.Paragraphs[end++].Id != anchor) { }
                }
                foreach (var block in Flow(document.Paragraphs.Slice(start, end - start), null, preceding, endOfSection: !last))
                    container.Add(block);
                if (_pendingSection is { } empty)
                {
                    if (last && index != 0) _pendingSection = empty with { Flags = empty.Flags | TerminalCarrier };
                    container.Add(Paragraph(new TextParagraph(StableIds.From(document.Id.ToString("N"), $"odt-section:{index}"), [new TextRun("")])));
                }
                if (!last) preceding = document.Paragraphs[end - 1].Id;
                start = end;
            }
        }

        private string? RegisterBlock(string family, string? parent, Guid id, XElement? properties, bool? originalBreak = null)
        {
            var section = _pendingSection;
            if (section is null) return _bodyStyles.Register(family, parent, properties);
            _pendingSection = null;
            if (section.Break is not null || section.PageNumber is not null)
            {
                properties ??= new XElement(Style + (family + "-properties"));
                if (section.Break is not null) properties.SetAttributeValue(Fo + "break-before", section.Break);
                if (section.PageNumber is { } number) properties.SetAttributeValue(Style + "page-number", number);
            }
            string? style = _bodyStyles.RegisterWithMaster(family, parent, section.Master, properties);
            int flags = section.Flags | (originalBreak is true ? PageBreakBefore : originalBreak is false ? NoPageBreakBefore : 0);
            _sectionMarks.Add(string.Join('\t', IdentityPrefix + id.ToString("N"), style ?? "", section.Master ?? "", section.Break ?? "",
                ((int)section.Start).ToString(CultureInfo.InvariantCulture), flags.ToString(CultureInfo.InvariantCulture)));
            return style;
        }

        private string WriteMasterPages(TextSectionLayout section, int index)
        {
            string suffix = index.ToString(CultureInfo.InvariantCulture);
            string master = "WorksMasterPage" + suffix, layout = "WorksPageLayout" + suffix;
            string normalUsage = section.PageBinding == TextPageBinding.Mirrored ? "mirrored" : "all";
            _pageLayouts.Add(PageLayout(layout, section, normalUsage));
            var bands = section.HeaderFooter;
            bool differentFirst = bands?.DifferentFirstPage == true;
            string? startSide = section.Start switch
            {
                TextSectionStart.OddPage => "right", TextSectionStart.EvenPage => "left", _ => null
            };
            string entry = master;
            if (differentFirst || startSide is not null)
            {
                var firstLayout = layout;
                if (startSide is not null)
                {
                    firstLayout += "Entry";
                    _pageLayouts.Add(PageLayout(firstLayout, section, startSide));
                }
                entry += "Entry";
                _masterPages.Add(differentFirst
                    ? Master(entry, firstLayout, master, bands! with
                    {
                        Header = bands!.FirstHeader, Footer = bands.FirstFooter, DifferentEvenPages = false
                    })
                    : Master(entry, firstLayout, master, bands));
            }
            _masterPages.Add(Master(master, layout, null, bands));
            return entry;
        }

        private XElement Master(string name, string layout, string? following, PageHeaderFooter? bands) =>
            new(Style + "master-page", Attribute(Style + "name", name),
                Attribute(Style + "page-layout-name", layout), Attribute(Style + "next-style-name", following),
                Band("header", bands?.Header),
                bands?.DifferentEvenPages == true ? Band("header-left", bands.EvenHeader, separate: true) : null,
                Band("footer", bands?.Footer),
                bands?.DifferentEvenPages == true ? Band("footer-left", bands.EvenFooter, separate: true) : null);

        private static XElement WriteColumns(TextColumnLayout columns, PageSetup page)
        {
            var result = new XElement(Style + "columns", Attribute(Fo + "column-count", columns.Count),
                Attribute(Fo + "column-gap", Point(columns.Gap)));
            if (columns.Separator)
                result.Add(new XElement(Style + "column-sep", Attribute(Style + "style", "solid"),
                    Attribute(Style + "width", "0.5pt"), Attribute(Style + "height", "100%")));
            if (columns.CustomColumns.IsDefaultOrEmpty) return result;
            var sizes = columns.GetColumns(page);
            double remaining = Math.Max(0, page.Width - page.Left - page.Right - sizes.Sum(item => item.Width + item.GapAfter));
            for (int index = 0; index < sizes.Length; index++)
            {
                double start = index == 0 ? 0 : sizes[index - 1].GapAfter / 2;
                double end = index + 1 == sizes.Length ? remaining : sizes[index].GapAfter / 2;
                int weight = Math.Max(1, (int)Math.Round((sizes[index].Width + start + end) * 20));
                result.Add(new XElement(Style + "column", Attribute(Style + "rel-width", weight.ToString(CultureInfo.InvariantCulture) + "*"),
                    Attribute(Fo + "start-indent", Point(start)), Attribute(Fo + "end-indent", Point(end))));
            }
            return result;
        }

        private sealed record SectionPlacement(string? Master, string? Break, int? PageNumber, TextSectionStart Start, int Flags);
    }
}
