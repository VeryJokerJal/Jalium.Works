using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static ConditionalCellFormat?[] ReadDifferentialFormats(XElement? parent, WorkbookColors palette)
        => Items(parent, "dxf").Select(item =>
        {
            var font = Child(item, "font");
            var color = Child(font, "color");
            var pattern = Child(Child(item, "fill"), "patternFill");
            var foreground = Child(pattern, "fgColor");
            var background = Child(pattern, "bgColor");
            var fill = Attr(pattern, "patternType") == "solid" ? foreground ?? background : background ?? foreground;
            string? fontRgb = palette.Resolve(color), fillRgb = palette.Resolve(fill);
            if (item.Elements().Any(member => member.Name.LocalName is not ("font" or "fill")) ||
                font?.Elements().Any(member => member.Name.LocalName is not ("color" or "b" or "i")) == true ||
                Child(item, "fill") is not null && pattern is null || Attr(pattern, "patternType") is not (null or "solid") ||
                color is not null && fontRgb is null || fill is not null && fillRgb is null)
                return null;
            return new ConditionalCellFormat(fillRgb, fontRgb,
                FontToggle(Child(font, "b")), FontToggle(Child(font, "i")));
        }).ToArray();

    private static bool? FontToggle(XElement? element) => element is null ? null : Attr(element, "val") is not ("0" or "false" or "off");

    private static ImmutableArray<WorksheetConditionalFormat> ReadConditionalFormats(PackageReader package, IEnumerable<XElement> blocks,
        XElement? extended, IReadOnlyList<ConditionalCellFormat?> differential, WorkbookColors palette, int sheet, string location,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var rules = new List<(int Priority, WorksheetConditionalFormat Rule)>();
        bool loss = false;
        foreach (var (block, extension) in blocks.Select(block => (block, false)).Concat(
                     (extended?.Elements() ?? []).Select(block => (block, true))))
        {
            package.CheckCancellation();
            if (extension && (block.Name != SparklineXml + "conditionalFormatting" ||
                block.Elements(SpreadsheetFormulaXml + "sqref").Take(2).Count() != 1))
            {
                loss = true;
                continue;
            }
            string? reference = extension ? block.Element(SpreadsheetFormulaXml + "sqref")?.Value : Attr(block, "sqref");
            var addresses = (reference ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (addresses.Length is < 1 or > WorksheetConditionalFormats.MaximumAreas || Flag(block, "pivot"))
            {
                loss = true;
                continue;
            }
            var areas = ImmutableArray.CreateBuilder<CellRange>();
            foreach (string address in addresses)
                if (ParseCellRange(address, out var area)) areas.Add(area);
            if (areas.Count != addresses.Length)
            {
                loss = true;
                continue;
            }
            var ranges = areas.ToImmutable();
            foreach (var item in block.Elements())
            {
                if (extension && item.Name == SpreadsheetFormulaXml + "sqref") continue;
                package.CheckCancellation();
                if (rules.Count >= WorksheetConditionalFormats.MaximumRules)
                {
                    loss = true;
                    break;
                }
                int priority = Integer(Attr(item, "priority"), -1);
                string? styleId = Attr(item, "dxfId");
                int index = Integer(styleId, -1);
                var style = styleId is null ? new ConditionalCellFormat()
                    : index >= 0 && index < differential.Count ? differential[index] : null;
                var condition = extension ? ReadExtendedIconRule(item) : ReadSheetCondition(item, palette);
                if (item.Name != block.Name.Namespace + "cfRule" || priority < 1 || style is null || condition is null)
                {
                    loss = true;
                    continue;
                }
                var rule = new WorksheetConditionalFormat(package.Identity(ConditionalKey(sheet, rules.Count)), ranges, condition,
                    style, Flag(item, "stopIfTrue"));
                if (WorksheetConditionalFormats.IsValid(rule)) rules.Add((priority, rule));
                else loss = true;
            }
        }
        if (loss || rules.Select(item => item.Priority).Distinct().Count() != rules.Count)
            notices.Add(Loss("XLS-CONDITIONAL", location, "部分条件格式使用当前版本无法转换的样式、条件或范围。请保留原文件。"));
        return rules.OrderBy(item => item.Priority).Select((item, index) =>
            item.Rule with { Id = package.Identity(ConditionalKey(sheet, index)) }).ToImmutableArray();
    }

    private static WorksheetCondition? ReadSheetCondition(XElement item, WorkbookColors palette)
    {
        string? type = Attr(item, "type");
        if (type is "colorScale" or "dataBar" or "iconSet")
            return ReadConditionalVisual(item, type, palette);
        if (item.Elements().Any(child => child.Name != item.Name.Namespace + "formula") ||
            item.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration && attribute.Name.LocalName is not
                ("type" or "priority" or "dxfId" or "stopIfTrue" or "operator" or "text" or "rank" or "bottom" or "percent" or "aboveAverage" or "equalAverage" or "stdDev")))
            return null;
        var arguments = Items(item, "formula").Select(formula => formula.Value).ToArray();
        if (type == "cellIs")
        {
            if (arguments.Length is < 1 or > 2 || !double.TryParse(arguments[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double limit))
                return null;
            var comparison = ReadComparison(Attr(item, "operator"));
            if (comparison is null) return null;
            double? other = null;
            if (arguments.Length == 2)
            {
                if (!double.TryParse(arguments[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double second)) return null;
                other = second;
            }
            return new CellValueCondition(comparison.Value, limit, other);
        }
        if (type is "containsText" or "notContainsText" or "beginsWith" or "endsWith")
            return Attr(item, "text") is { } text ? new CellTextCondition(text, type switch
            {
                "notContainsText" => CellTextConditionMode.NotContains, "beginsWith" => CellTextConditionMode.BeginsWith,
                "endsWith" => CellTextConditionMode.EndsWith, _ => CellTextConditionMode.Contains
            }) : null;
        if (type == "expression" && arguments.Length == 1 && arguments[0].Length > 0)
            return new FormulaCondition("=" + WorkbookReferences.FutureFunctions(arguments[0].TrimStart('='), toOpenXml: false));
        if (arguments.Length != 0) return null;
        return type switch
        {
            "duplicateValues" => new DuplicateValueCondition(),
            "uniqueValues" => new DuplicateValueCondition(false),
            "top10" => new RankedValueCondition(Integer(Attr(item, "rank")), Flag(item, "bottom"), Flag(item, "percent")),
            "aboveAverage" when Attr(item, "stdDev") is null or "0" =>
                new AverageValueCondition(Attr(item, "aboveAverage") is "0" or "false", Flag(item, "equalAverage")),
            _ => null
        };
    }

    private static IEnumerable<XElement> WriteConditionalFormats(PackageWriter package, ImmutableArray<WorksheetConditionalFormat> rules,
        int sheet, IReadOnlyDictionary<ConditionalCellFormat, int> differential)
    {
        for (int index = 0; index < rules.Length; index++)
        {
            var rule = rules[index];
            package.Identity(ConditionalKey(sheet, index), rule.Id);
            if (IsExtendedIconRule(rule.Condition)) continue;
            var data = new XElement(S + "cfRule", NeedsDifferentialFormat(rule) ? new XAttribute("dxfId", differential[rule.Format]) : null,
                new XAttribute("priority", index + 1),
                rule.StopIfTrue ? new XAttribute("stopIfTrue", 1) : null);
            var origin = rule.Areas[0];
            WriteCondition(data, rule.Condition, new CellAddress(origin.Top, origin.Left));
            yield return new XElement(S + "conditionalFormatting", new XAttribute("sqref", string.Join(' ', rule.Areas)), data);
        }
    }

    private static bool NeedsDifferentialFormat(WorksheetConditionalFormat rule) =>
        rule.Condition is not (ColorScaleCondition or DataBarCondition or IconSetCondition) || rule.Format != new ConditionalCellFormat();

    private static void WriteCondition(XElement data, WorksheetCondition condition, CellAddress origin)
    {
        switch (condition)
        {
            case ColorScaleCondition or DataBarCondition or IconSetCondition:
                WriteConditionalVisual(data, condition);
                break;
            case CellValueCondition number:
                data.SetAttributeValue("type", "cellIs");
                data.SetAttributeValue("operator", ComparisonToken(number.Operator));
                data.Add(new XElement(S + "formula", number.First.ToString("R", CultureInfo.InvariantCulture)));
                if (number.Second is { } other) data.Add(new XElement(S + "formula", other.ToString("R", CultureInfo.InvariantCulture)));
                break;
            case CellTextCondition text:
                string type = text.Mode switch
                {
                    CellTextConditionMode.NotContains => "notContainsText", CellTextConditionMode.BeginsWith => "beginsWith",
                    CellTextConditionMode.EndsWith => "endsWith", _ => "containsText"
                };
                data.SetAttributeValue("type", type);
                data.SetAttributeValue("operator", type == "notContainsText" ? "notContains" : type);
                data.SetAttributeValue("text", text.Text);
                string literal = "\"" + text.Text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
                string search = literal.Replace("~", "~~", StringComparison.Ordinal).Replace("*", "~*", StringComparison.Ordinal)
                    .Replace("?", "~?", StringComparison.Ordinal);
                string expression = text.Mode switch
                {
                    CellTextConditionMode.BeginsWith => $"LEFT({origin},LEN({literal}))={literal}",
                    CellTextConditionMode.EndsWith => $"RIGHT({origin},LEN({literal}))={literal}",
                    CellTextConditionMode.NotContains => $"ISERROR(SEARCH({search},{origin}))",
                    _ => $"NOT(ISERROR(SEARCH({search},{origin})))"
                };
                data.Add(new XElement(S + "formula", expression));
                break;
            case FormulaCondition formula:
                data.SetAttributeValue("type", "expression");
                data.Add(new XElement(S + "formula", WorkbookReferences.FutureFunctions(formula.Formula[1..], toOpenXml: true)));
                break;
            case DuplicateValueCondition duplicate:
                data.SetAttributeValue("type", duplicate.Duplicates ? "duplicateValues" : "uniqueValues");
                break;
            case RankedValueCondition rank:
                data.SetAttributeValue("type", "top10");
                data.SetAttributeValue("rank", rank.Rank);
                if (rank.Bottom) data.SetAttributeValue("bottom", 1);
                if (rank.Percent) data.SetAttributeValue("percent", 1);
                break;
            case AverageValueCondition average:
                data.SetAttributeValue("type", "aboveAverage");
                if (average.Below) data.SetAttributeValue("aboveAverage", 0);
                if (average.Inclusive) data.SetAttributeValue("equalAverage", 1);
                break;
        }
    }

    private static XElement? WriteDifferentialFormats(IReadOnlyList<ConditionalCellFormat> formats, IReadOnlyList<WorksheetColorFilter> filterColors,
        IReadOnlyList<WorksheetColorFilter> sortColors)
    {
        int count = formats.Count + filterColors.Count + sortColors.Count;
        if (count == 0) return null;
        return new XElement(S + "dxfs", new XAttribute("count", count), formats.Select(format =>
        {
            var font = new XElement(S + "font", Toggle("b", format.Bold), Toggle("i", format.Italic),
                format.Color is { } text ? ColorElement("color", text) : null);
            return new XElement(S + "dxf", font.HasElements ? font : null,
                format.Fill is { } fill ? new XElement(S + "fill", new XElement(S + "patternFill", ColorElement("bgColor", fill))) : null);
        }), filterColors.Select(WriteColorFilterDifferential), sortColors.Select(WriteSortColorDifferential));

        static XElement? Toggle(string name, bool? flag) => flag is { } value
            ? new XElement(S + name, value ? null : new XAttribute("val", 0)) : null;
        static XElement ColorElement(string name, string value) => new(S + name, new XAttribute("rgb", "FF" + value[1..].ToUpperInvariant()));
    }

    private static bool Flag(XElement element, string attribute) => Attr(element, attribute) is "1" or "true";
    private static string ConditionalKey(int sheet, int index) => $"sheet:{sheet}:conditional:{index}";
}
