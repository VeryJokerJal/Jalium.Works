using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly string[] WordTableStyleRegions =
    [
        "wholeTable", "band1Horz", "band2Horz", "band1Vert", "band2Vert",
        "firstCol", "lastCol", "firstRow", "lastRow", "nwCell", "neCell", "swCell", "seCell"
    ];

    private static TextTableStyleSheet? ReadWordTableStyles(PackageReader package, XElement root, string path,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var definitions = new Dictionary<string, TextTableStyle>(StringComparer.Ordinal);
        string? defaultStyle = null;
        bool unsupported = false;
        foreach (var item in Items(root, "style").Where(style => Attr(style, "type") == "table"))
        {
            package.CheckCancellation();
            string? id = Attr(item, "styleId");
            if (definitions.Count == TextTableStyleResolver.MaximumStyles || !TextStyleResolver.ValidId(id) || definitions.ContainsKey(id!))
            {
                unsupported = true;
                continue;
            }
            string? name = Attr(Child(item, "name"), "val");
            var properties = Child(item, "tblPr");
            var definition = new TextTableStyle(id!, TextStyleResolver.ValidName(name) ? name! : id!,
                Attr(Child(item, "basedOn"), "val"), ReadWordTableStyleFormat(item, conditional: false, ref unsupported),
                ReadWordTableBandSize(properties, "tblStyleRowBandSize", ref unsupported),
                ReadWordTableBandSize(properties, "tblStyleColBandSize", ref unsupported));
            var regions = ImmutableArray.CreateBuilder<TextTableStyleOverride>();
            var used = new HashSet<int>();
            foreach (var region in Items(item, "tblStylePr"))
            {
                int index = Array.IndexOf(WordTableStyleRegions, Attr(region, "type"));
                if (index < 0 || !used.Add(index))
                {
                    unsupported = true;
                    continue;
                }
                if (region.Elements().Any(child => child.Name.LocalName is not ("pPr" or "rPr" or "tblPr" or "trPr" or "tcPr")) ||
                    Child(region, "tblPr")?.Elements().Any(child => child.Name.LocalName is "tblStyleRowBandSize" or "tblStyleColBandSize") == true)
                    unsupported = true;
                if (ReadWordTableStyleFormat(region, conditional: index != 0, ref unsupported) is { } formatting)
                    regions.Add(new((TextTableStyleRegion)index, formatting));
            }
            unsupported |= item.Elements().Any(child => child.Name.LocalName is not
                ("name" or "basedOn" or "uiPriority" or "qFormat" or "semiHidden" or "unhideWhenUsed" or "pPr" or "rPr" or "tblPr" or "trPr" or "tcPr" or "tblStylePr"));
            definitions.Add(id!, definition with { Overrides = regions.ToImmutable() });
            if (Attr(item, "default") is "1" or "true" or "on") defaultStyle = id;
        }

        foreach (var style in definitions.Values.ToArray())
        {
            var chain = new HashSet<string>(StringComparer.Ordinal) { style.Id };
            for (string? next = style.BasedOn; next is not null;)
            {
                if (!chain.Add(next) || !definitions.TryGetValue(next, out var parent))
                {
                    definitions[style.Id] = style with { BasedOn = null };
                    unsupported = true;
                    break;
                }
                next = parent.BasedOn;
            }
            // Word disables banding when no width is specified anywhere in the style hierarchy.
            if (definitions[style.Id] is { BasedOn: null } rootStyle)
                definitions[style.Id] = rootStyle with
                {
                    RowBandSize = rootStyle.RowBandSize ?? 0,
                    ColumnBandSize = rootStyle.ColumnBandSize ?? 0
                };
        }
        if (unsupported)
            notices.Add(Loss("DOC-TABLE-STYLE", path, "部分表格样式的边框效果、主题色、底纹图案或其他属性在编辑副本中可能改变。"));
        return definitions.Count == 0 ? null : new([.. definitions.Values], defaultStyle);
    }

    private static TextTableStyleFormat? ReadWordTableStyleFormat(XElement node, bool conditional, ref bool unsupported)
    {
        var table = Child(node, "tblPr");
        var row = Child(node, "trPr");
        var cell = Child(node, "tcPr");
        unsupported |= table?.Elements().Any(child => child.Name.LocalName is not ("tblBorders" or "shd" or "tblStyleRowBandSize" or "tblStyleColBandSize")) == true ||
            row?.Elements().Any(child => child.Name.LocalName != "cantSplit") == true ||
            cell?.Elements().Any(child => child.Name.LocalName != "shd" && (!conditional || child.Name.LocalName != "tcBorders")) == true;
        var text = ReadWordStyleProperties(Child(node, "rPr"), Child(node, "pPr"), ref unsupported);
        if (text is not null)
        {
            if (text.OutlineLevel is not null || text.SpaceBefore is not null || text.SpaceAfter is not null)
            {
                unsupported = true;
                text = text with { OutlineLevel = null, SpaceBefore = null, SpaceAfter = null };
            }
            if (text == new TextStyleProperties()) text = null;
        }
        var format = new TextTableStyleFormat(
            ReadWordTableFill(Child(table, "shd"), ref unsupported),
            ReadWordTableFill(Child(cell, "shd"), ref unsupported), text,
            ReadWordTableBorders(Child(table, "tblBorders"), cell: false, ref unsupported),
            conditional ? ReadWordTableBorders(Child(cell, "tcBorders"), cell: true, ref unsupported) : null)
        {
            KeepRowTogether = Child(row, "cantSplit") is { } keep ? PageFlag(keep) : null
        };
        return format.IsEmpty ? null : format;
    }

    private static TextTableDesign ReadWordTableDesign(XElement? table, HashSet<string>? styleIds, ref bool unsupported)
    {
        string? style = Attr(Child(table, "tblStyle"), "val");
        if (style is not null && styleIds?.Contains(style) != true)
        {
            unsupported = true;
            style = null;
        }
        return new TextTableDesign(style, ReadWordTableLook(Child(table, "tblLook"), ref unsupported),
            ReadWordTableFill(Child(table, "shd"), ref unsupported),
            ReadWordTableBandSize(table, "tblStyleRowBandSize", ref unsupported),
            ReadWordTableBandSize(table, "tblStyleColBandSize", ref unsupported),
            ReadWordTableBorders(Child(table, "tblBorders"), cell: false, ref unsupported), UseDefaultGrid: false);
    }

    private static int? ReadWordTableBandSize(XElement? container, string name, ref bool unsupported)
    {
        if (Child(container, name) is not { } node) return null;
        if (OptionalInt(Attr(node, "val")) is { } value && TextTableStyleResolver.ValidBand(value)) return value;
        unsupported = true;
        return null;
    }

    private static string? ReadWordTableFill(XElement? shading, ref bool unsupported)
    {
        if (shading is null) return null;
        string? pattern = Attr(shading, "val");
        if (pattern == "nil") return TextTableStyleResolver.AutoFill;
        unsupported |= pattern is not (null or "clear" or "solid") ||
            shading.Attributes().Any(attribute => attribute.Name.LocalName.StartsWith("theme", StringComparison.OrdinalIgnoreCase));
        string? value = Attr(shading, pattern == "solid" ? "color" : "fill");
        if (value is null or "auto") return TextTableStyleResolver.AutoFill;
        if (HexColor(value) is { } color) return color;
        unsupported = true;
        return null;
    }

    private static TextTableLook? ReadWordTableLook(XElement? node, ref bool unsupported)
    {
        if (node is null) return null;
        bool hasFlags = node.Attributes().Any(attribute => attribute.Name.Namespace == W && attribute.Name.LocalName is
            "firstRow" or "lastRow" or "firstColumn" or "lastColumn" or "noHBand" or "noVBand");
        int? mask = null;
        if (!hasFlags && Attr(node, "val") is { } hex)
        {
            if (hex.Length <= 4 && ushort.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var parsed))
                mask = parsed;
            else unsupported = true;
        }

        TextTableLook look = TextTableLook.None;
        bool invalid = false;
        if (Flag("firstRow", 0x20)) look |= TextTableLook.FirstRow;
        if (Flag("lastRow", 0x40)) look |= TextTableLook.LastRow;
        if (Flag("firstColumn", 0x80)) look |= TextTableLook.FirstColumn;
        if (Flag("lastColumn", 0x100)) look |= TextTableLook.LastColumn;
        if (!Flag("noHBand", 0x200)) look |= TextTableLook.BandedRows;
        if (!Flag("noVBand", 0x400)) look |= TextTableLook.BandedColumns;
        unsupported |= invalid;
        return look;

        bool Flag(string name, int bit)
        {
            string? value = Attr(node, name);
            if (value is null) return mask is { } bits && (bits & bit) != 0;
            if (value is "1" or "true" or "on") return true;
            invalid |= value is not ("0" or "false" or "off");
            return false;
        }
    }

    private static IEnumerable<XElement> WriteWordTableStyles(TextTableStyleSheet? sheet)
    {
        if (sheet is null) yield break;
        foreach (var style in sheet.Styles)
        {
            // An explicit width keeps the Works default visible in Word. Derived styles still inherit.
            int? defaultBandSize = style.BasedOn is null ? TextTableStyleResolver.DefaultBandSize : null;
            yield return new XElement(W + "style", new XAttribute(W + "type", "table"), new XAttribute(W + "styleId", style.Id),
                sheet.DefaultStyleId == style.Id ? new XAttribute(W + "default", 1) : null,
                StyleProperty("name", style.Name), style.BasedOn is { } parent ? StyleProperty("basedOn", parent) : null,
                WriteWordTableStyleFormat(style.BaseFormat, style.RowBandSize ?? defaultBandSize, style.ColumnBandSize ?? defaultBandSize),
                style.Overrides.Where(region => region.Region != TextTableStyleRegion.WholeTable)
                    .Select(region => new XElement(W + "tblStylePr", new XAttribute(W + "type", WordTableStyleRegions[(int)region.Region]),
                        WriteWordTableStyleFormat(region.Format, null, null))));
        }
    }

    private static IEnumerable<XElement> WriteWordTableStyleFormat(TextTableStyleFormat? format, int? row, int? column)
    {
        if (WriteStyleParagraphFormat(format?.Text) is { } paragraph) yield return paragraph;
        if (WriteStyleRunFormat(format?.Text) is { } run && run.HasElements) yield return run;
        var table = new XElement(W + "tblPr", WriteWordBandSizes(row, column), WriteWordTableBorders("tblBorders", format?.TableBorders),
            WriteWordTableFill(format?.TableFill));
        if (table.HasElements) yield return table;
        if (WriteWordTableRowKeep(format?.KeepRowTogether) is { } keep)
            yield return new XElement(W + "trPr", keep);
        var cell = new XElement(W + "tcPr", WriteWordTableBorders("tcBorders", format?.CellBorders), WriteWordTableFill(format?.CellFill));
        if (cell.HasElements) yield return cell;
    }

    private static XElement? WriteWordTableRowKeep(bool? value) => value is { } keep
        ? new XElement(W + "cantSplit", keep ? null : new XAttribute(W + "val", "off")) : null;

    private static IEnumerable<XElement> WriteWordBandSizes(int? row, int? column)
    {
        if (row is { } count) yield return StyleProperty("tblStyleRowBandSize", count);
        if (column is { } width) yield return StyleProperty("tblStyleColBandSize", width);
    }

    private static XElement? WriteWordTableFill(string? fill) => fill switch
    {
        null => null,
        TextTableStyleResolver.AutoFill => StyleProperty("shd", "nil"),
        _ => new(W + "shd", new XAttribute(W + "val", "clear"), new XAttribute(W + "fill", ColorValue(fill)))
    };

    private static XElement? WriteWordTableLook(TextTableLook? value)
    {
        if (value is not { } look) return null;
        int mask = (look.HasFlag(TextTableLook.FirstRow) ? 0x20 : 0) |
            (look.HasFlag(TextTableLook.LastRow) ? 0x40 : 0) |
            (look.HasFlag(TextTableLook.FirstColumn) ? 0x80 : 0) |
            (look.HasFlag(TextTableLook.LastColumn) ? 0x100 : 0) |
            (look.HasFlag(TextTableLook.BandedRows) ? 0 : 0x200) |
            (look.HasFlag(TextTableLook.BandedColumns) ? 0 : 0x400);
        return StyleProperty("tblLook", mask.ToString("X4", CultureInfo.InvariantCulture));
    }
}
