using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static bool IsWordPaginationProperty(string name) => name is "keepNext" or "keepLines" or "pageBreakBefore" or "widowControl";

    private static TextParagraphPagination? ReadWordPagination(XElement? properties)
    {
        if (properties is null) return null;
        var result = new TextParagraphPagination(Flag("widowControl"), Flag("keepNext"), Flag("keepLines"), Flag("pageBreakBefore"));
        return result == TextParagraphPagination.Empty ? null : result;

        bool? Flag(string name) => Child(properties, name) is { } flag ? PageFlag(flag) : null;
    }

    private static object?[] WriteWordPagination(TextParagraphPagination? pagination) => pagination is null ? [] :
    [
        Flag("keepNext", pagination.KeepWithNext), Flag("keepLines", pagination.KeepTogether),
        Flag("pageBreakBefore", pagination.PageBreakBefore), Flag("widowControl", pagination.WidowControl)
    ];

    private static XElement? Flag(string name, bool? enabled) => enabled is { } value
        ? new XElement(W + name, new XAttribute(W + "val", value ? "1" : "0")) : null;

    private static char ReadWordBreak(XElement item) => Attr(item, "type") switch
    {
        "column" => TextColumnLayout.Break,
        "page" => TextParagraphPagination.PageBreak,
        _ => '\n'
    };
}
