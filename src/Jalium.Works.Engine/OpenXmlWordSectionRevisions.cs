using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly Guid InheritedColumns = new("819e7923-4d79-40e0-9973-6ff4e0efb11f");
    private static readonly Guid InheritedSectionProperty = new("383a11f0-a5c8-4bba-b46a-63073f594064");
    private static readonly Guid ExplicitSectionProperty = new("28f78cac-94f7-4131-b74c-6b02fab46af2");

    private static string InheritedColumnsKey(int section) => $"section:{section}:inheritedColumns";
    private static string InheritedPreviousSectionKey(string id, string property) => $"word:revision:{id}:section:{property}";

    private static bool IsSectionFormatElement(XElement element) =>
        element.Name.LocalName is "type" or "pgSz" or "pgMar" or "lnNumType" or "pgNumType" or "cols" or "titlePg" or "rtlGutter" or "docGrid";

    private static void ReadWordSectionRevision(PackageReader package, string part, XElement? section, TextDocument document,
        TextSectionLayout effective, int index, WordRevisionReader revisions, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (section is null || Child(section, "sectPrChange") is not { } change) return;
        if (Child(change, "sectPr") is not { } previous)
        {
            revisions.Loss();
            return;
        }
        if (previous.Elements().Any(item => !IsSectionFormatElement(item))) revisions.Loss();
        Guid? anchor = index == 0 ? null : document.SectionBreaks[index - 1].AfterParagraphId;
        var current = TextSectionFormatRevisions.Capture(document, index);
        var oldElements = previous.Elements().Where(IsSectionFormatElement).ToArray();
        // Word writes only the old groups it changed. Unmentioned groups keep their live values.
        var predecessor = new XElement(W + "sectPr",
            section.Elements().Where(item => IsSectionFormatElement(item) && !oldElements.Any(old => old.Name.LocalName == item.Name.LocalName)),
            oldElements);
        var geometry = ReadWordSectionGeometry(predecessor, effective.Page, document.PageBinding, part, notices);
        var margins = Child(previous, "pgMar");
        var bands = current.BandProperties;
        if (Child(previous, "titlePg") is not null || Attr(margins, "header") is not null || Attr(margins, "footer") is not null)
        {
            double header = Number(Attr(margins, "header"), (effective.HeaderFooter?.HeaderDistance ?? 24) * 20) / 20;
            double footer = Number(Attr(margins, "footer"), (effective.HeaderFooter?.FooterDistance ?? 24) * 20) / 20;
            if (!double.IsFinite(header) || header is < 0 or > 14_400 || !double.IsFinite(footer) || footer is < 0 or > 14_400)
            {
                revisions.Loss();
                header = effective.HeaderFooter?.HeaderDistance ?? 24;
                footer = effective.HeaderFooter?.FooterDistance ?? 24;
            }
            bands = new PageHeaderFooter(DifferentFirstPage: PageFlag(Child(predecessor, "titlePg")), HeaderDistance: header, FooterDistance: footer);
        }

        bool? inheritedPage = Inheritance("page");
        var page = inheritedPage == true ? null :
            inheritedPage == false || geometry.Page != effective.Page ? geometry.Page : current.Page;
        bool? inheritedColumns = Inheritance("columns");
        var columns = inheritedColumns == true ? null :
            inheritedColumns == false || Child(previous, "cols") is not null ? geometry.Columns : current.Columns;
        var format = new TextSectionFormat(page, index == 0 ? TextSectionStart.NextPage : geometry.Start, columns,
            geometry.PageNumberStart, geometry.LineNumbering, geometry.DocumentGrid)
        {
            BandProperties = Inheritance("bands") == true ? null : bands
        };
        if (!revisions.AddStructure(change, (id, author, at) => new TextSectionFormatRevision(id, author, at, anchor, format))) revisions.Loss();

        bool? Inheritance(string property)
        {
            if (Attr(change, "id") is not { } id) return null;
            var value = package.Identity(InheritedPreviousSectionKey(id, property));
            return value == InheritedSectionProperty ? true : value == ExplicitSectionProperty ? false : null;
        }
    }

    private static XElement WordPreviousSectionGeometry(TextSectionLayout current, TextSectionLayout previous,
        TextSectionFormat currentFormat, TextSectionFormat previousFormat)
    {
        previous = previous with
        {
            Page = currentFormat.Page == previousFormat.Page ? current.Page : previous.Page,
            Columns = TextSectionFormatRevisions.SameColumns(currentFormat.Columns, previousFormat.Columns) ? current.Columns : previous.Columns,
            HeaderFooter = currentFormat.BandProperties == previousFormat.BandProperties ? current.HeaderFooter : previous.HeaderFooter
        };
        var now = WriteWordSectionGeometry(current, explicitDefaults: true).OfType<XElement>().Where(IsSectionFormatElement)
            .ToDictionary(item => item.Name);
        return new XElement(W + "sectPr", WriteWordSectionGeometry(previous, explicitDefaults: true).OfType<XElement>()
            .Where(item => IsSectionFormatElement(item) && !XNode.DeepEquals(item, now[item.Name])));
    }

    private static IEnumerable<XElement?> WriteWordSectionGeometry(TextSectionLayout layout, bool explicitDefaults = false)
    {
        var page = layout.Page;
        if (explicitDefaults || layout.Start != TextSectionStart.NextPage)
            yield return new XElement(W + "type", new XAttribute(W + "val", layout.Start switch
            {
                TextSectionStart.Continuous => "continuous", TextSectionStart.OddPage => "oddPage", TextSectionStart.EvenPage => "evenPage",
                TextSectionStart.NextColumn => "nextColumn", _ => "nextPage"
            }));
        yield return new XElement(W + "pgSz", Measure("w", page.Width), Measure("h", page.Height),
            page.Width > page.Height ? new XAttribute(W + "orient", "landscape") :
                explicitDefaults ? new XAttribute(W + "orient", "portrait") : null);
        yield return new XElement(W + "pgMar", Measure("top", page.Top), Measure("right", page.Right), Measure("bottom", page.Bottom),
            Measure("left", page.Left), Measure("header", layout.HeaderFooter?.HeaderDistance ?? 24),
            Measure("footer", layout.HeaderFooter?.FooterDistance ?? 24), Measure("gutter", page.Gutter));
        if (!explicitDefaults) yield return WriteWordPageBorder(layout.Decorations?.Border);
        // A zero count in the previous layout restores disabled line numbering in Word.
        yield return WriteWordLineNumbering(layout.LineNumbering) ??
            (explicitDefaults ? new XElement(W + "lnNumType", new XAttribute(W + "countBy", 0)) : null);
        if (layout.PageNumberStart is { } number)
            yield return new XElement(W + "pgNumType", new XAttribute(W + "start", number));
        else if (explicitDefaults)
            yield return new XElement(W + "pgNumType", new XAttribute(W + "fmt", "decimal"));
        var columns = layout.Columns;
        if (explicitDefaults || columns != new TextColumnLayout())
        {
            bool custom = !columns.CustomColumns.IsDefaultOrEmpty;
            yield return new XElement(W + "cols", new XAttribute(W + "num", columns.Count), Measure("space", columns.Gap),
                columns.Separator ? new XAttribute(W + "sep", 1) : explicitDefaults ? new XAttribute(W + "sep", 0) : null,
                custom ? new XAttribute(W + "equalWidth", 0) : explicitDefaults ? new XAttribute(W + "equalWidth", 1) : null,
                custom ? columns.CustomColumns.Select((column, index) => new XElement(W + "col", Measure("w", column.Width),
                    index == columns.Count - 1 ? null : Measure("space", column.GapAfter))) : null);
        }
        if (layout.HeaderFooter?.DifferentFirstPage == true) yield return new XElement(W + "titlePg");
        else if (explicitDefaults) yield return new XElement(W + "titlePg", new XAttribute(W + "val", 0));
        if (page.GutterOnRight) yield return new XElement(W + "rtlGutter");
        else if (explicitDefaults) yield return new XElement(W + "rtlGutter", new XAttribute(W + "val", 0));
        yield return WriteWordDocumentGrid(layout.DocumentGrid) ??
            (explicitDefaults ? new XElement(W + "docGrid", new XAttribute(W + "type", "default")) : null);

        static XAttribute Measure(string name, double points) => new(W + name, (int)Math.Round(points * 20));
    }
}
