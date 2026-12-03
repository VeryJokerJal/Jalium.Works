using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentSpreadsheet
{
    internal const string MediaType = "application/vnd.oasis.opendocument.spreadsheet";
    private const int ExcelReferenceDigitWidth = 8;
    private const string Prefix = "urn:oasis:names:tc:opendocument:xmlns:";
    private const string IdentityName = "Jalium.Works.Ods.Identities";
    private const string IdPrefix = "works-";
    private static readonly XNamespace Office = Prefix + "office:1.0", Table = Prefix + "table:1.0",
        Style = Prefix + "style:1.0", Text = Prefix + "text:1.0", Number = Prefix + "datastyle:1.0",
        Fo = Prefix + "xsl-fo-compatible:1.0", Draw = Prefix + "drawing:1.0", Svg = Prefix + "svg-compatible:1.0",
        Of = Prefix + "of:1.2", Chart = Prefix + "chart:1.0", Meta = Prefix + "meta:1.0",
        Link = "http://www.w3.org/1999/xlink", Dc = "http://purl.org/dc/elements/1.1/";
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly HashSet<string> StandardErrors = new(StringComparer.Ordinal)
        { "#NULL!", "#DIV/0!", "#VALUE!", "#REF!", "#NAME?", "#NUM!", "#N/A", "#SPILL!", "#CALC!" };

    internal static (OfficeDocument, DocumentFormat, ImmutableArray<CompatibilityNotice>, bool)
        Read(OpenDocumentPackage package, string identity, CancellationToken token)
    {
        var content = package.Xml("content.xml");
        if (content?.Name != Office + "document-content" ||
            content.Element(Office + "body")?.Element(Office + "spreadsheet") is not { } body)
            throw new InvalidDataException("ODS 缺少有效的工作簿内容。");
        var reader = new Reader(package, identity, content, package.Xml("styles.xml"), token);
        var workbook = reader.Read(body);
        DocumentValidation.Validate(workbook);
        return (workbook, DocumentFormat.Ods, reader.Notices, true);
    }

    private static XAttribute? Attribute(XName name, object? value) => value is null ? null : new(name, value);
    private static string? Attr(XElement? element, XName name) => (string?)element?.Attribute(name);
    private static bool True(string? value) => value is "true" or "1";
    private static double Real(string? text, double fallback = double.NaN) =>
        double.TryParse(text, NumberStyles.Float, Invariant, out double value) && double.IsFinite(value) ? value : fallback;
    private static int Integer(string? text, int fallback = 0) =>
        int.TryParse(text, NumberStyles.Integer, Invariant, out int value) ? value : fallback;
    private static string Numeric(double value) => value.ToString("R", Invariant);
    private static string Point(double value) => value.ToString("0.######", Invariant) + "pt";
    private static string? Color(string? value) => SlideDesignProjection.IsRgb(value) ? value!.ToUpperInvariant() : null;

    private static double Length(string? value)
    {
        if (value is null) return double.NaN;
        value = value.Trim();
        if (value == "0") return 0;
        if (value.Length < 3) return double.NaN;
        double factor = value[^2..] switch
        {
            "pt" => 1, "in" => 72, "cm" => 72 / 2.54, "mm" => 72 / 25.4, "pc" => 12, "px" => .75, _ => double.NaN
        };
        return Real(value[..^2]) * factor;
    }

    private static int Repeat(XElement element, XName attribute, int remaining)
    {
        string? value = Attr(element, attribute);
        int count = value is null ? 1 : Integer(value);
        if (count <= 0 || count > remaining)
            throw new InvalidDataException("ODS 的重复行列或区域超出工作表容量。");
        return count;
    }

    private static IEnumerable<XElement> Axis(XElement table, string name, Action<string> unsupported, int depth = 0)
    {
        if (depth > 16) throw new InvalidDataException("ODS 的行列分组超出读取层级。");
        foreach (var child in table.Elements())
        {
            if (child.Name == Table + ("table-" + name))
                yield return child;
            else if (child.Name == Table + ("table-" + name + "s") || child.Name == Table + ("table-header-" + name + "s") ||
                child.Name == Table + ("table-" + name + "-group"))
            {
                if (child.Name.LocalName.EndsWith("-group", StringComparison.Ordinal)) unsupported(name);
                foreach (var entry in Axis(child, name, unsupported, depth + 1))
                    yield return entry;
            }
        }
    }

    private static XAttribute XmlId(Guid id) => new(XNamespace.Xml + "id", IdPrefix + id.ToString("N"));

    private static XElement Root(XName name, params object?[] content) => new(name,
        new XAttribute(XNamespace.Xmlns + "office", Office.NamespaceName), new XAttribute(XNamespace.Xmlns + "table", Table.NamespaceName),
        new XAttribute(XNamespace.Xmlns + "style", Style.NamespaceName), new XAttribute(XNamespace.Xmlns + "text", Text.NamespaceName),
        new XAttribute(XNamespace.Xmlns + "number", Number.NamespaceName), new XAttribute(XNamespace.Xmlns + "fo", Fo.NamespaceName),
        new XAttribute(XNamespace.Xmlns + "draw", Draw.NamespaceName), new XAttribute(XNamespace.Xmlns + "svg", Svg.NamespaceName),
        new XAttribute(XNamespace.Xmlns + "chart", Chart.NamespaceName), new XAttribute(XNamespace.Xmlns + "of", Of.NamespaceName),
        new XAttribute(XNamespace.Xmlns + "xlink", Link.NamespaceName), new XAttribute(XNamespace.Xmlns + "meta", Meta.NamespaceName),
        new XAttribute(XNamespace.Xmlns + "dc", Dc.NamespaceName),
        new XAttribute(Office + "version", OpenDocumentPackage.Version), content);

    private static string ReadText(XElement element, Action? unsupported = null)
    {
        var value = new StringBuilder();
        bool separator = false;
        foreach (var paragraph in element.Elements(Text + "p"))
        {
            if (separator) value.Append('\n');
            Append(paragraph, 0);
            separator = true;
        }
        return value.ToString();

        void Append(XElement current, int depth)
        {
            if (depth > 32) throw new InvalidDataException("ODS 的单元格文字超出嵌套层级。");
            foreach (var node in current.Nodes())
            {
                if (node is XText text) value.Append(text.Value);
                else if (node is XElement item)
                {
                    if (item.Name == Text + "s") value.Append(' ', Repeat(item, Text + "c", 32767 - value.Length));
                    else if (item.Name == Text + "tab") value.Append('\t');
                    else if (item.Name == Text + "line-break") value.Append('\n');
                    else
                    {
                        if (item.Name != Text + "span" || item.Attribute(Text + "style-name") is not null) unsupported?.Invoke();
                        Append(item, depth + 1);
                    }
                }
                if (value.Length > 32767) throw new InvalidDataException("ODS 的单元格文字超出容量。");
            }
        }
    }

    private static XElement Paragraph(string value) => new(Text + "p", TextNodes(value));

    private static IEnumerable<object> TextNodes(string value)
    {
        for (int index = 0; index < value.Length;)
        {
            int start = index;
            switch (value[index++])
            {
                case ' ':
                    while (index < value.Length && value[index] == ' ') index++;
                    yield return new XElement(Text + "s", index - start == 1 ? null : Attribute(Text + "c", index - start));
                    break;
                case '\t': yield return new XElement(Text + "tab"); break;
                case '\r':
                    if (index < value.Length && value[index] == '\n') index++;
                    yield return new XElement(Text + "line-break");
                    break;
                case '\n': yield return new XElement(Text + "line-break"); break;
                default:
                    while (index < value.Length && value[index] is not (' ' or '\t' or '\r' or '\n')) index++;
                    yield return value[start..index];
                    break;
            }
        }
    }
}
