using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly XNamespace Omml = TextEquations.OmmlNamespace;

    private static string EquationKey(Guid paragraph, int index) => $"math:{paragraph:N}:{index}";

    private static bool IsMathObject(XElement element) => TextEquations.IsMathNamespace(element.Name.NamespaceName) &&
        element.Name.LocalName is "oMath" or "oMathPara";

    private static TextEquation? ReadWordEquation(XElement source, Guid id, string part, ImmutableArray<CompatibilityNotice>.Builder notices,
        bool slide = false)
    {
        int count = 0;
        bool retained = false;
        bool display = source.Name.LocalName == "oMathPara";
        try
        {
            var content = display ? MathItems(source, "oMath").Take(2).ToArray() : [source];
            bool regularDisplay = !display || MathChild(MathChild(source, "oMathParaPr"), "jc") is not { } alignment ||
                MathAttribute(alignment, "val") is "center" or "centerGroup";
            MathExpression expression = content.Length == 1 && regularDisplay ? ReadArgument(content[0], 0) : Keep(source);
            TextEquations.Validate(expression);
            if (retained) notices.Add(new(slide ? "PPT-MATH-PRESERVED" : "DOC-MATH-PRESERVED", part, CompatibilityImpact.Limited,
                slide ? "部分原生数学结构以占位符显示，并在 PPTX 和 JWORK 中保留。" :
                    "部分原生数学结构以占位符显示，并在 DOCX 和 JWORK 中保留。"));
            return new TextEquation(id, expression, display);
        }
        catch (InvalidDataException)
        {
            notices.Add(Loss(slide ? "PPT-MATH-UNSUPPORTED" : "DOC-MATH-UNSUPPORTED", part, "部分数学结构超出可保留的结构或容量范围。"));
            return null;
        }

        MathExpression ReadArgument(XElement? argument, int depth)
        {
            if (argument is null) throw new InvalidDataException("原生公式缺少必需的内容。");
            var items = argument.Elements().Where(item => item.Name.LocalName != "argPr").Select(item => ReadItem(item, depth)).ToImmutableArray();
            return items.Length == 1 ? items[0] : new MathGroup(items);
        }

        MathExpression ReadItem(XElement element, int depth)
        {
            if (++count > TextEquations.MaximumNodes || depth >= TextEquations.MaximumDepth)
                throw new InvalidDataException("原生公式结构超出容量。");
            if (!TextEquations.IsMathNamespace(element.Name.NamespaceName)) return Keep(element);
            var kind = element.Name.LocalName;
            var properties = MathChild(element, kind + "Pr");
            if (slide && MathChild(properties, "ctrlPr")?.HasElements == true) return Keep(element);
            if (kind != "r" && properties?.Elements().Any(child => child.Name.LocalName != "ctrlPr" &&
                !(kind == "rad" && child.Name.LocalName == "degHide") &&
                !(kind == "d" && child.Name.LocalName is "begChr" or "endChr" or "sepChr") &&
                !(kind == "d" && child.Name.LocalName == "grow" && MathAttribute(child, "val") is not ("off" or "0" or "false")) &&
                !(kind == "m" && IsDefaultMatrixProperty(child)) &&
                !(kind == "f" && child.Name.LocalName == "type" && MathAttribute(child, "val") == "bar")) == true)
                return Keep(element);

            MathExpression Argument(string name) => ReadArgument(MathChild(element, name), depth + 1);
            switch (kind)
            {
                case "r":
                    var token = MathChild(element, "t");
                    var style = MathAttribute(MathChild(properties, "sty"), "val");
                    if (token is null || element.Elements().Any(child => child.Name.LocalName is not ("rPr" or "t") ||
                            slide && !TextEquations.IsMathNamespace(child.Name.NamespaceName)) ||
                        properties?.Elements().Any(child => child.Name.LocalName is not ("sty" or "nor") &&
                            !(child.Name.LocalName == "scr" && MathAttribute(child, "val") == "roman")) == true ||
                        style is not (null or "p" or "i" or "b" or "bi")) return Keep(element);
                    return new MathAtom(token.Value, style switch
                    {
                        "p" => MathAtomStyle.Upright, "b" => MathAtomStyle.Bold, "bi" => MathAtomStyle.BoldItalic,
                        _ => MathChild(properties, "nor") is not null ? MathAtomStyle.Upright : MathAtomStyle.Mathematical
                    });
                case "f": return new MathFraction(Argument("num"), Argument("den"));
                case "rad":
                    var degree = MathChild(element, "deg");
                    bool hidden = MathChild(properties, "degHide") is { } hide && MathAttribute(hide, "val") is not ("off" or "0" or "false");
                    return new MathRadical(Argument("e"), hidden || degree?.HasElements != true ? null : Argument("deg"));
                case "sSub": return new MathScripts(Argument("e"), Argument("sub"));
                case "sSup": return new MathScripts(Argument("e"), Superscript: Argument("sup"));
                case "sSubSup": return new MathScripts(Argument("e"), Argument("sub"), Argument("sup"));
                case "m":
                    return new MathMatrix(MathItems(element, "mr").Select(row => new MathRow(MathItems(row, "e")
                        .Select(cell => ReadArgument(cell, depth + 1)).ToImmutableArray())).ToImmutableArray());
                case "d":
                    var bases = MathItems(element, "e").Take(2).ToArray();
                    string opening = MathAttribute(MathChild(properties, "begChr"), "val") ?? "(";
                    string closing = MathAttribute(MathChild(properties, "endChr"), "val") ?? ")";
                    return bases.Length == 1 && TextEquations.CanRenderDelimiter(opening) && TextEquations.CanRenderDelimiter(closing)
                        ? new MathFence(opening, closing, ReadArgument(bases[0], depth + 1)) : Keep(element);
                case "limLow": return new MathLimits(Argument("e"), Lower: Argument("lim"));
                case "limUpp":
                    var basis = Argument("e");
                    var upper = Argument("lim");
                    return basis is MathLimits { Upper: null } lower ? lower with { Upper = upper } : new MathLimits(basis, Upper: upper);
                default: return Keep(element);
            }
        }

        MathPreserved Keep(XElement node)
        {
            retained = true;
            string xml = node.ToString(System.Xml.Linq.SaveOptions.DisableFormatting);
            _ = TextEquations.ReadPreserved(xml);
            return new MathPreserved(xml);
        }
    }

    private static XElement WriteWordEquation(TextEquation equation)
    {
        if (equation.Expression is MathPreserved preserved && ParsePreservedMath(preserved) is { } raw && IsMathObject(raw)) return raw;
        var math = new XElement(Omml + "oMath", Parts(equation.Expression));
        return equation.Display ? new XElement(Omml + "oMathPara", math) : math;

        IEnumerable<XElement> Parts(MathExpression expression)
        {
            switch (expression)
            {
                case MathAtom atom:
                    yield return new XElement(Omml + "r", atom.Style == MathAtomStyle.Mathematical ? null :
                        new XElement(Omml + "rPr", new XElement(Omml + "sty", new XAttribute(Omml + "val", atom.Style switch
                        { MathAtomStyle.Bold => "b", MathAtomStyle.BoldItalic => "bi", _ => "p" }))), Literal(Omml + "t", atom.Text));
                    break;
                case MathGroup group:
                    foreach (var item in group.Items)
                        foreach (var element in Parts(item)) yield return element;
                    break;
                case MathFraction fraction:
                    yield return new XElement(Omml + "f", Argument("num", fraction.Numerator), Argument("den", fraction.Denominator));
                    break;
                case MathRadical radical:
                    yield return new XElement(Omml + "rad", radical.Degree is null ? new XElement(Omml + "radPr",
                        new XElement(Omml + "degHide", new XAttribute(Omml + "val", "1"))) : null,
                        Argument("deg", radical.Degree), Argument("e", radical.Radicand));
                    break;
                case MathScripts scripts:
                    string type = scripts.Subscript is null ? "sSup" : scripts.Superscript is null ? "sSub" : "sSubSup";
                    yield return new XElement(Omml + type, Argument("e", scripts.Base),
                        scripts.Subscript is { } sub ? Argument("sub", sub) : null, scripts.Superscript is { } sup ? Argument("sup", sup) : null);
                    break;
                case MathMatrix matrix:
                    yield return new XElement(Omml + "m", matrix.Rows.Select(row => new XElement(Omml + "mr",
                        row.Cells.Select(cell => Argument("e", cell)))));
                    break;
                case MathLimits limits:
                    var lower = limits.Lower is null ? null : new XElement(Omml + "limLow", Argument("e", limits.Base), Argument("lim", limits.Lower));
                    yield return limits.Upper is null ? lower! : new XElement(Omml + "limUpp",
                        lower is null ? Argument("e", limits.Base) : new XElement(Omml + "e", lower), Argument("lim", limits.Upper));
                    break;
                case MathFence fence:
                    yield return new XElement(Omml + "d", new XElement(Omml + "dPr",
                        new XElement(Omml + "begChr", new XAttribute(Omml + "val", fence.Opening)),
                        new XElement(Omml + "endChr", new XAttribute(Omml + "val", fence.Closing))), Argument("e", fence.Body));
                    break;
                case MathPreserved node: yield return ParsePreservedMath(node); break;
            }
        }

        XElement Argument(string name, MathExpression? expression) => new(Omml + name, expression is null ? null : Parts(expression));
    }

    private static XElement ParsePreservedMath(MathPreserved math)
    {
        var node = TextEquations.ReadPreserved(math.OfficeMathXml);
        foreach (var item in node.DescendantsAndSelf())
        {
            if (item.Name.NamespaceName == TextEquations.StrictOmmlNamespace) item.Name = Omml + item.Name.LocalName;
            if (item.Name.NamespaceName == TextEquations.StrictWordNamespace) item.Name = W + item.Name.LocalName;
            foreach (var attribute in item.Attributes().ToArray())
            {
                var target = attribute.Name.NamespaceName switch { TextEquations.StrictOmmlNamespace => Omml,
                    TextEquations.StrictWordNamespace => W, _ => null };
                if (target is null) continue;
                item.SetAttributeValue(target + attribute.Name.LocalName, attribute.Value);
                attribute.Remove();
            }
        }
        return node;
    }

    private static IEnumerable<XElement> MathItems(XElement? parent, string name) => parent?.Elements().Where(item =>
        item.Name.LocalName == name && TextEquations.IsMathNamespace(item.Name.NamespaceName)) ?? [];
    private static XElement? MathChild(XElement? parent, string name) => MathItems(parent, name).FirstOrDefault();
    private static string? MathAttribute(XElement? parent, string name) => parent?.Attributes().FirstOrDefault(item =>
        item.Name.LocalName == name && TextEquations.IsMathNamespace(item.Name.NamespaceName))?.Value;

    private static bool IsDefaultMatrixProperty(XElement child) => child.Name.LocalName == "baseJc" && MathAttribute(child, "val") == "center" ||
        child.Name.LocalName == "mcs" && child.Descendants().All(item => item.Name.LocalName is "mc" or "mcPr" or "count" ||
            item.Name.LocalName == "mcJc" && MathAttribute(item, "val") == "center");
}
