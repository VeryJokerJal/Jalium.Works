using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string ValidationExtensionUri = "{CCE6A557-97BC-4b89-ADB6-D9C93CAAB3DF}";

    private static bool IsValidationExtension(XElement element) =>
        string.Equals(Attr(element, "uri"), ValidationExtensionUri, StringComparison.OrdinalIgnoreCase) &&
        element.Elements().Take(2).ToArray() is [var rules] && rules.Name == SparklineXml + "dataValidations";

    private static ImmutableArray<WorksheetValidation> ReadValidations(PackageReader package, XElement? parent, XElement? extension,
        int sheetIndex, string location, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var rules = ImmutableArray.CreateBuilder<WorksheetValidation>();
        bool loss = false;
        Read(parent, extended: false);
        Read(extension, extended: true);
        if (loss)
            notices.Add(Loss("XLS-VALIDATION", location, "部分数据验证使用当前版本无法转换的条件或范围。请保留原文件。"));
        return rules.ToImmutable();

        void Read(XElement? group, bool extended)
        {
            if (group is null) return;
            if (group.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration && attribute.Name != "count") ||
                group.Elements().Any(element => element.Name != group.Name.Namespace + "dataValidation")) loss = true;
            foreach (var element in group.Elements(group.Name.Namespace + "dataValidation"))
            {
                package.CheckCancellation();
                string? addresses = extended ? element.Element(SpreadsheetFormulaXml + "sqref")?.Value : Attr(element, "sqref");
                var ranges = (addresses ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                var prototype = ReadValidation(element, extended);
                if (prototype is null || ranges.Length == 0 || !ParseCellRange(ranges[0], out var origin))
                {
                    loss = true;
                    continue;
                }
                foreach (var text in ranges)
                {
                    if (rules.Count >= WorksheetValidationRules.MaximumRules) { loss = true; return; }
                    if (!ParseCellRange(text, out var range) || rules.Any(prior => prior.Range.Intersects(range)))
                    {
                        loss = true;
                        continue;
                    }
                    var rule = WorksheetValidationRules.Rewrite(prototype,
                        formula => WorkbookReferences.Relocate(formula, range.Top - origin.Top, range.Left - origin.Left))
                        with { Id = package.Identity(ValidationKey(sheetIndex, rules.Count)), Range = range };
                    if (WorksheetValidationRules.Valid(rule)) rules.Add(rule);
                    else loss = true;
                }
            }
        }
    }

    private static WorksheetValidation? ReadValidation(XElement element, bool extended)
    {
        var kind = Attr(element, "type") switch
        {
            "whole" => WorksheetValidationKind.Whole,
            "decimal" => WorksheetValidationKind.Decimal,
            "textLength" => WorksheetValidationKind.TextLength,
            "list" => WorksheetValidationKind.List,
            "date" => WorksheetValidationKind.Date,
            "time" => WorksheetValidationKind.Time,
            "custom" => WorksheetValidationKind.Custom,
            null or "none" => WorksheetValidationKind.Any,
            _ => (WorksheetValidationKind?)null
        };
        var comparison = ReadComparison(Attr(element, "operator"));
        var alert = Attr(element, "errorStyle") switch
        {
            null or "stop" => WorksheetValidationAlert.Stop,
            "warning" => WorksheetValidationAlert.Warning,
            "information" => WorksheetValidationAlert.Information,
            _ => (WorksheetValidationAlert?)null
        };
        bool compares = kind is not (WorksheetValidationKind.List or WorksheetValidationKind.Custom or WorksheetValidationKind.Any);
        if (kind is null || alert is null || compares && comparison is null ||
            Attr(element, "imeMode") is not (null or "noControl") ||
            element.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration && !IsValidationAttribute(attribute)) ||
            element.Elements().Any(child => !IsValidationChild(child, element.Name.Namespace, extended)) ||
            element.Elements().GroupBy(child => child.Name).Any(group => group.Count() > 1))
            return null;
        string? first = ReadFormula("formula1"), second = ReadFormula("formula2");
        var choices = ImmutableArray<string>.Empty;
        double? low = null, high = null;
        string? firstFormula = null, secondFormula = null;
        if (kind == WorksheetValidationKind.List)
        {
            if (first is { Length: >= 2 } && first[0] == '"' && first[^1] == '"')
                choices = first[1..^1].Split(',').ToImmutableArray();
            else firstFormula = NormalizeFormula(first);
            if (second is not null) return null;
        }
        else if (compares)
        {
            if (double.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out double minimum)) low = minimum;
            else firstFormula = NormalizeFormula(first);
            if (double.TryParse(second, NumberStyles.Float, CultureInfo.InvariantCulture, out double maximum)) high = maximum;
            else secondFormula = NormalizeFormula(second);
        }
        else
        {
            if (kind == WorksheetValidationKind.Any && first is not null || second is not null) return null;
            firstFormula = NormalizeFormula(first);
        }
        return new WorksheetValidation(Guid.Empty, default, kind.Value,
            compares ? comparison!.Value : WorksheetValidationOperator.Between, low, high)
        {
            Choices = choices,
            FirstFormula = firstFormula, SecondFormula = secondFormula,
            AllowBlank = Enabled("allowBlank"),
            Alert = alert.Value,
            ShowError = Enabled("showErrorMessage"),
            ShowPrompt = Enabled("showInputMessage"),
            ShowDropDown = !Enabled("showDropDown"),
            PromptTitle = Attr(element, "promptTitle"), Prompt = Attr(element, "prompt"),
            ErrorTitle = Attr(element, "errorTitle"), Error = Attr(element, "error")
        };

        bool Enabled(string name) => Attr(element, name) is "1" or "true";
        string? ReadFormula(string name) => element.Element(element.Name.Namespace + name)?.Value.Trim();
    }

    private static string? NormalizeFormula(string? value) => string.IsNullOrWhiteSpace(value) ? null :
        "=" + WorkbookReferences.FutureFunctions(value.TrimStart('='), toOpenXml: false);

    private static bool IsValidationChild(XElement child, XNamespace ns, bool extended)
    {
        if (extended && child.Name == SpreadsheetFormulaXml + "sqref") return !child.HasElements;
        if (child.Name.Namespace != ns || child.Name.LocalName is not ("formula1" or "formula2")) return false;
        return extended
            ? child.Elements().Take(2).ToArray() is [var formula] && formula.Name == SpreadsheetFormulaXml + "f" && !formula.HasElements
            : !child.HasElements;
    }

    private static bool IsValidationAttribute(XAttribute attribute)
        => attribute.Name == XName.Get("uid", "http://schemas.microsoft.com/office/spreadsheetml/2014/revision") ||
           attribute.Name.Namespace == XNamespace.None && attribute.Name.LocalName is
               "type" or "sqref" or "operator" or "allowBlank" or "showErrorMessage" or "showInputMessage" or "showDropDown" or
               "errorStyle" or "promptTitle" or "prompt" or "errorTitle" or "error" or "imeMode";

    private static bool ParseCellRange(string text, out CellRange range)
    {
        range = default;
        var address = text.AsSpan();
        int colon = address.IndexOf(':');
        if (colon < 0)
        {
            if (!CellAddress.TryParse(address, out var target)) return false;
            range = new CellRange(target, target);
            return true;
        }
        if (!CellAddress.TryParse(address[..colon], out var start) || !CellAddress.TryParse(address[(colon + 1)..], out var end))
            return false;
        range = new CellRange(start, end);
        return true;
    }

    private static XElement? WriteValidations(PackageWriter package, ImmutableArray<WorksheetValidation> rules, int sheetIndex, bool extended = false)
    {
        if (rules.IsDefaultOrEmpty) return null;
        var selected = rules.Where(rule => NeedsExtendedValidation(rule) == extended).ToArray();
        if (selected.Length == 0) return null;
        XNamespace ns = extended ? SparklineXml : S;
        int offset = extended ? rules.Length - selected.Length : 0;
        return new XElement(ns + "dataValidations", new XAttribute("count", selected.Length),
            extended ? new XAttribute(XNamespace.Xmlns + "xm", SpreadsheetFormulaXml) : null, selected.Select((rule, index) =>
        {
            package.Identity(ValidationKey(sheetIndex, index + offset), rule.Id);
            var definition = new XElement(ns + "dataValidation",
                new XAttribute("type", rule.Kind switch
                {
                    WorksheetValidationKind.Whole => "whole",
                    WorksheetValidationKind.Decimal => "decimal",
                    WorksheetValidationKind.TextLength => "textLength",
                    WorksheetValidationKind.Date => "date",
                    WorksheetValidationKind.Time => "time",
                    WorksheetValidationKind.Custom => "custom",
                    WorksheetValidationKind.Any => "none",
                    _ => "list"
                }),
                extended ? null : new XAttribute("sqref", rule.Range.ToString()),
                new XAttribute("allowBlank", rule.AllowBlank ? 1 : 0),
                new XAttribute("showErrorMessage", rule.ShowError ? 1 : 0),
                new XAttribute("showInputMessage", rule.ShowPrompt ? 1 : 0),
                rule.ShowDropDown ? null : new XAttribute("showDropDown", 1),
                new XAttribute("errorStyle", rule.Alert switch
                {
                    WorksheetValidationAlert.Warning => "warning", WorksheetValidationAlert.Information => "information", _ => "stop"
                }),
                rule.PromptTitle is { } promptTitle ? new XAttribute("promptTitle", promptTitle) : null,
                rule.Prompt is { } prompt ? new XAttribute("prompt", prompt) : null,
                rule.ErrorTitle is { } errorTitle ? new XAttribute("errorTitle", errorTitle) : null,
                rule.Error is { } error ? new XAttribute("error", error) : null);
            if (rule.Kind is not (WorksheetValidationKind.List or WorksheetValidationKind.Custom or WorksheetValidationKind.Any))
                definition.SetAttributeValue("operator", ComparisonToken(rule.Operator));
            string? first = rule.Kind == WorksheetValidationKind.List && rule.FirstFormula is null
                ? "\"" + string.Join(',', rule.Choices) + "\"" : OutputFormula(rule.FirstFormula, rule.First);
            WriteFormula("formula1", first);
            WriteFormula("formula2", OutputFormula(rule.SecondFormula, rule.Second));
            if (extended) definition.Add(new XElement(SpreadsheetFormulaXml + "sqref", rule.Range.ToString()));
            return definition;

            void WriteFormula(string name, string? value)
            {
                if (value is not null) definition.Add(new XElement(ns + name,
                    extended ? new XElement(SpreadsheetFormulaXml + "f", value) : value));
            }
        }));
    }

    private static string? OutputFormula(string? formula, double? literal) => formula is not null
        ? WorkbookReferences.FutureFunctions(formula[1..], toOpenXml: true) : literal?.ToString("R", CultureInfo.InvariantCulture);

    private static bool NeedsExtendedValidation(WorksheetValidation rule) =>
        WorkbookReferences.HasSheetQualifier(rule.FirstFormula) || WorkbookReferences.HasSheetQualifier(rule.SecondFormula);

    private static XElement? WriteWorksheetExtensions(PackageWriter package, Worksheet sheet, IReadOnlyDictionary<Guid, string> sourceNames,
        int sheetIndex)
    {
        var extensions = WriteSparklines(package, sheet, sourceNames, sheetIndex);
        if (WriteValidations(package, sheet.Validations, sheetIndex, extended: true) is { } group)
        {
            extensions ??= new XElement(S + "extLst");
            extensions.Add(new XElement(S + "ext", new XAttribute("uri", ValidationExtensionUri),
                new XAttribute(XNamespace.Xmlns + "x14", SparklineXml), group));
        }
        if (WriteExtendedConditionalFormats(sheet.ConditionalFormats) is { } conditions)
        {
            extensions ??= new XElement(S + "extLst");
            extensions.Add(conditions);
        }
        if (WriteWorksheetPaperExtension(sheet.PrintSettings, S) is { } paper)
        {
            extensions ??= new XElement(S + "extLst");
            extensions.Add(paper);
        }
        return extensions;
    }

    private static string ValidationKey(int sheet, int index) => $"sheet:{sheet}:validation:{index}";

    private static WorksheetValidationOperator? ReadComparison(string? comparison) => comparison switch
    {
        null or "between" => WorksheetValidationOperator.Between,
        "notBetween" => WorksheetValidationOperator.NotBetween,
        "equal" => WorksheetValidationOperator.Equal,
        "notEqual" => WorksheetValidationOperator.NotEqual,
        "greaterThan" => WorksheetValidationOperator.Greater,
        "greaterThanOrEqual" => WorksheetValidationOperator.GreaterOrEqual,
        "lessThan" => WorksheetValidationOperator.Less,
        "lessThanOrEqual" => WorksheetValidationOperator.LessOrEqual,
        _ => null
    };

    private static string ComparisonToken(WorksheetValidationOperator comparison) => comparison switch
    {
        WorksheetValidationOperator.NotBetween => "notBetween",
        WorksheetValidationOperator.Equal => "equal",
        WorksheetValidationOperator.NotEqual => "notEqual",
        WorksheetValidationOperator.Greater => "greaterThan",
        WorksheetValidationOperator.GreaterOrEqual => "greaterThanOrEqual",
        WorksheetValidationOperator.Less => "lessThan",
        WorksheetValidationOperator.LessOrEqual => "lessThanOrEqual",
        _ => "between"
    };
}
