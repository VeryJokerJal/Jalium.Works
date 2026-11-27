using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static ImmutableArray<WorksheetValidation> ReadValidations(PackageReader package, XElement? parent,
        int sheetIndex, string location, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (parent is null) return [];
        var rules = ImmutableArray.CreateBuilder<WorksheetValidation>();
        bool loss = parent.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration && attribute.Name != "count") ||
            parent.Elements().Any(element => element.Name != parent.Name.Namespace + "dataValidation");
        foreach (var element in Items(parent, "dataValidation"))
        {
            package.CheckCancellation();
            var ranges = (Attr(element, "sqref") ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var prototype = ReadValidation(element);
            if (prototype is null || ranges.Length == 0)
            {
                loss = true;
                continue;
            }
            foreach (var text in ranges)
            {
                if (rules.Count >= WorksheetValidationRules.MaximumRules)
                {
                    loss = true;
                    break;
                }
                if (!ParseCellRange(text, out var range) || rules.Any(prior => prior.Range.Intersects(range)))
                {
                    loss = true;
                    continue;
                }
                var rule = prototype with { Id = package.Identity(ValidationKey(sheetIndex, rules.Count)), Range = range };
                if (WorksheetValidationRules.Valid(rule)) rules.Add(rule);
                else loss = true;
            }
        }
        if (loss)
            notices.Add(Loss("XLS-VALIDATION", location, "部分数据验证使用当前版本无法转换的条件或范围。请保留原文件。"));
        return rules.ToImmutable();
    }

    private static WorksheetValidation? ReadValidation(XElement element)
    {
        var kind = Attr(element, "type") switch
        {
            "whole" => WorksheetValidationKind.Whole,
            "decimal" => WorksheetValidationKind.Decimal,
            "textLength" => WorksheetValidationKind.TextLength,
            "list" => WorksheetValidationKind.List,
            "date" => WorksheetValidationKind.Date,
            "time" => WorksheetValidationKind.Time,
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
        if (kind is null || alert is null || (comparison is null && kind != WorksheetValidationKind.List) ||
            Attr(element, "imeMode") is not (null or "noControl") ||
            element.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration && !IsValidationAttribute(attribute)) ||
            element.Elements().Any(child => child.Name.Namespace != element.Name.Namespace ||
                child.Name.LocalName is not ("formula1" or "formula2")))
            return null;
        string? first = Child(element, "formula1")?.Value.Trim(), second = Child(element, "formula2")?.Value.Trim();
        var choices = ImmutableArray<string>.Empty;
        double? low = null, high = null;
        if (kind == WorksheetValidationKind.List)
        {
            if (first is not { Length: >= 3 and <= 257 } || first[0] != '"' || first[^1] != '"' || second is not null)
                return null;
            choices = first[1..^1].Split(',').ToImmutableArray();
        }
        else
        {
            if (!double.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out double minimum))
                return null;
            low = minimum;
            if (second is not null)
            {
                if (!double.TryParse(second, NumberStyles.Float, CultureInfo.InvariantCulture, out double maximum)) return null;
                high = maximum;
            }
        }
        return new WorksheetValidation(Guid.Empty, default, kind.Value,
            kind == WorksheetValidationKind.List ? WorksheetValidationOperator.Between : comparison!.Value, low, high)
        {
            Choices = choices,
            AllowBlank = Enabled("allowBlank"),
            Alert = alert.Value,
            ShowError = Enabled("showErrorMessage"),
            ShowPrompt = Enabled("showInputMessage"),
            ShowDropDown = !Enabled("showDropDown"),
            PromptTitle = Attr(element, "promptTitle"), Prompt = Attr(element, "prompt"),
            ErrorTitle = Attr(element, "errorTitle"), Error = Attr(element, "error")
        };

        bool Enabled(string name) => Attr(element, name) is "1" or "true";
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

    private static XElement? WriteValidations(PackageWriter package, ImmutableArray<WorksheetValidation> rules, int sheetIndex)
    {
        if (rules.IsDefaultOrEmpty) return null;
        return new XElement(S + "dataValidations", new XAttribute("count", rules.Length), rules.Select((rule, index) =>
        {
            package.Identity(ValidationKey(sheetIndex, index), rule.Id);
            var definition = new XElement(S + "dataValidation",
                new XAttribute("type", rule.Kind switch
                {
                    WorksheetValidationKind.Whole => "whole",
                    WorksheetValidationKind.Decimal => "decimal",
                    WorksheetValidationKind.TextLength => "textLength",
                    WorksheetValidationKind.Date => "date",
                    WorksheetValidationKind.Time => "time",
                    _ => "list"
                }),
                new XAttribute("sqref", rule.Range.ToString()),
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
            if (rule.Kind == WorksheetValidationKind.List)
            {
                definition.Add(new XElement(S + "formula1", "\"" + string.Join(',', rule.Choices) + "\""));
            }
            else
            {
                definition.SetAttributeValue("operator", ComparisonToken(rule.Operator));
                definition.Add(new XElement(S + "formula1", rule.First!.Value.ToString("R", CultureInfo.InvariantCulture)));
                if (rule.Second is { } upper)
                    definition.Add(new XElement(S + "formula2", upper.ToString("R", CultureInfo.InvariantCulture)));
            }
            return definition;
        }));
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
