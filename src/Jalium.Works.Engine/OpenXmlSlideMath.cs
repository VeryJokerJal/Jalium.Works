using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly XNamespace Drawing2010 = "http://schemas.microsoft.com/office/drawing/2010/main";

    private static bool IsSlideMath(XElement element) => element.Name == Drawing2010 + "m";

    private static XElement? NativeMathShape(XElement element)
    {
        if (element.Name != MarkupCompatibility + "AlternateContent") return null;
        foreach (var choice in element.Elements(MarkupCompatibility + "Choice"))
        {
            var shapes = choice.Elements().Take(2).ToArray();
            if (shapes is [var shape] && shape.Name == P + "sp" &&
                shape.Element(P + "txBody")?.Elements(A + "p").SelectMany(paragraph => paragraph.Elements()).Any(IsSlideMath) == true &&
                Attr(choice, "Requires")?.Split(' ', StringSplitOptions.RemoveEmptyEntries) is { Length: 1 } required &&
                choice.GetNamespaceOfPrefix(required[0]) == Drawing2010)
                return shape;
        }
        return null;
    }

    private static XElement WrapSlideMath(XElement native, XElement fallback) => new(MarkupCompatibility + "AlternateContent",
        new XAttribute(XNamespace.Xmlns + "mc", MarkupCompatibility), new XAttribute(XNamespace.Xmlns + "a14", Drawing2010),
        new XElement(MarkupCompatibility + "Choice", new XAttribute("Requires", "a14"), native),
        new XElement(MarkupCompatibility + "Fallback", fallback));

    private static (TextEquation? Equation, XElement? Style) ReadSlideEquation(XElement run, string part,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var children = run.Elements().Take(2).ToArray();
        if (children.Length != 1 || !IsMathObject(children[0]))
        {
            notices.Add(Loss("PPT-MATH-UNSUPPORTED", part, "原生公式包装缺少可保留的数学结构。"));
            return default;
        }
        XElement source = children[0];
        var properties = source.Descendants(A + "rPr").ToArray();
        XElement? style = properties.FirstOrDefault();
        if (style is not null && style.Attributes().All(item => item.IsNamespaceDeclaration ||
                item.Name.Namespace == XNamespace.None && item.Name.LocalName is "sz" or "b" or "i" or "u") &&
            Attr(style, "u") is null or "none" or "sng" &&
            style.Elements().All(item => item.Name == A + "latin" || item.Name == A + "ea" || item.Name == A + "solidFill" &&
                item.Elements().All(color => (color.Name == A + "srgbClr" || color.Name == A + "schemeClr") &&
                    color.Elements().All(transform => transform.Name.LocalName is "tint" or "shade" or "lumMod" or "lumOff"))) &&
            properties.All(item => XNode.DeepEquals(style, item)) &&
            properties.Length == source.Descendants(Omml + "r").Count() && properties.All(item => item.Parent?.Name == Omml + "r"))
        {
            source = new XElement(source);
            source.Descendants(A + "rPr").Remove();
        }
        else style = null;
        return (ReadWordEquation(source, Guid.Empty, part, notices, slide: true), style);
    }

    private static XElement WriteSlideEquation(SlideTextRun run)
    {
        var math = WriteWordEquation(new TextEquation(Guid.Empty, run.Equation!, run.DisplayEquation));
        if (WriteRichRunProperties(run) is { } style)
            foreach (var node in math.Descendants(Omml + "r"))
                if (node.Element(A + "rPr") is null && node.Element(W + "rPr") is null)
                    node.Element(Omml + "t")?.AddBeforeSelf(new XElement(style));
        return new(Drawing2010 + "m", math);
    }
}
