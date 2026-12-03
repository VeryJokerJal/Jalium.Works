using System.Text;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

public static partial class WorksheetNumberFormatting
{
    private static readonly XNamespace OdfNumber = "urn:oasis:names:tc:opendocument:xmlns:datastyle:1.0";
    private static readonly XNamespace OdfStyle = "urn:oasis:names:tc:opendocument:xmlns:style:1.0";

    internal static XElement? ToOpenDocumentStyle(string code, string name)
    {
        var format = Compile(code);
        if (!format.Supported || format.Sections is not [var section] || section.Condition is not null ||
            section.Locale is not null || section.Color is not null) return null;
        XAttribute id = new(OdfStyle + "name", name);
        if (section is { Kind: SectionKind.General, Tokens: [{ Kind: TokenKind.General }] })
            return new(OdfNumber + "number-style", id, new XElement(OdfNumber + "number", new XAttribute(OdfNumber + "min-integer-digits", 1)));
        if (section.Kind == SectionKind.Calendar)
        {
            var date = new XElement(OdfNumber + (section.UsesDate ? "date-style" : "time-style"), id);
            for (int index = 0; index < section.Tokens.Length; index++)
            {
                var token = section.Tokens[index];
                string? local = token.Kind switch
                {
                    TokenKind.Year => "year", TokenKind.Month => "month", TokenKind.Day => token.Text.Length <= 2 ? "day" : "day-of-week",
                    TokenKind.Hour or TokenKind.ElapsedHour => "hours", TokenKind.Minute or TokenKind.ElapsedMinute => "minutes",
                    TokenKind.Second or TokenKind.ElapsedSecond => "seconds", TokenKind.AmPm => "am-pm", _ => null
                };
                if (local is null)
                {
                    if (token.Kind is not (TokenKind.Literal or TokenKind.Point or TokenKind.Slash or TokenKind.Comma)) return null;
                    date.Add(new XElement(OdfNumber + "text", token.Text));
                    continue;
                }
                var item = new XElement(OdfNumber + local);
                if (token.Kind is TokenKind.ElapsedHour or TokenKind.ElapsedMinute or TokenKind.ElapsedSecond)
                {
                    if (section.UsesDate) return null;
                    date.SetAttributeValue(OdfNumber + "truncate-on-overflow", "false");
                }
                if (local != "am-pm")
                    item.SetAttributeValue(OdfNumber + "style", token.Text.Length >= (local is "year" or "day-of-week" ? 4 : 2) &&
                        (local != "month" || token.Text.Length != 3) ? "long" : "short");
                if (local == "month" && token.Text.Length > 2)
                {
                    if (token.Text.Length > 4) return null;
                    item.SetAttributeValue(OdfNumber + "textual", "true");
                }
                if (local == "seconds" && index + 2 < section.Tokens.Length && section.Tokens[index + 1].Kind == TokenKind.Point &&
                    section.Tokens[index + 2] is { Kind: TokenKind.Digits, Text: var digits })
                {
                    if (digits.Any(character => character != '0') || digits.Length > 9) return null;
                    item.SetAttributeValue(OdfNumber + "decimal-places", digits.Length);
                    index += 2;
                }
                date.Add(item);
            }
            return date;
        }
        if (section.Kind == SectionKind.Text)
        {
            var text = new XElement(OdfNumber + "text-style", id);
            foreach (var token in section.Tokens)
                if (token.Kind == TokenKind.Text) text.Add(new XElement(OdfNumber + "text-content"));
                else if (token.Kind == TokenKind.Literal) text.Add(new XElement(OdfNumber + "text", token.Text));
                else return null;
            return text;
        }
        if (section.Kind is not (SectionKind.Decimal or SectionKind.Scientific)) return null;

        var items = section.Tokens;
        int first = Array.FindIndex(items, item => item.Kind is TokenKind.Digits or TokenKind.Point);
        int last = Array.FindLastIndex(items, item => item.Kind is TokenKind.Digits or TokenKind.Point);
        if (first < 0 || items[first..(last + 1)].Any(item => item.Kind is not
            (TokenKind.Digits or TokenKind.Point or TokenKind.Comma or TokenKind.Exponent))) return null;
        int dot = Array.FindIndex(items, first, last - first + 1, token => token.Kind == TokenKind.Point);
        int exponent = Array.FindIndex(items, first, last - first + 1, token => token.Kind == TokenKind.Exponent);
        int integerEnd = dot >= 0 ? dot : exponent >= 0 ? exponent : last + 1;
        string whole = string.Concat(items[first..integerEnd].Select(item => item.Text));
        string fraction = dot < 0 ? "" : string.Concat(items[(dot + 1)..(exponent >= 0 ? exponent : last + 1)].Select(item => item.Text));
        if (whole.EndsWith(',') || whole.Contains('?') || fraction.Any(character => character is not ('0' or '#')) ||
            whole.Count(character => character == ',') > 1 || whole.Length > 32 || fraction.Length > 15 ||
            section.Tokens.Count(item => item.Kind == TokenKind.Percent) > 1) return null;
        bool percent = items.Any(item => item.Kind == TokenKind.Percent);
        string? currency = items.Where(item => item.Kind == TokenKind.Literal).Select(item => item.Text)
            .FirstOrDefault(value => value is "$" or "€" or "¥" or "£");
        var style = new XElement(OdfNumber + (percent ? "percentage-style" : currency is not null ? "currency-style" : "number-style"), id);
        if (!Literals(items[..first])) return null;
        var number = new XElement(OdfNumber + (exponent < 0 ? "number" : "scientific-number"),
            new XAttribute(OdfNumber + "min-integer-digits", whole.Count(character => character == '0')),
            new XAttribute(OdfNumber + "decimal-places", fraction.Length),
            whole.Contains(',') ? new XAttribute(OdfNumber + "grouping", "true") : null);
        if (fraction.Contains('#'))
            number.SetAttributeValue(OdfNumber + "min-decimal-places", fraction.Count(character => character == '0'));
        if (exponent >= 0)
        {
            if (last != exponent + 1 || items[last].Text.Any(character => character != '0') || items[last].Text.Length > 6) return null;
            number.SetAttributeValue(OdfNumber + "min-exponent-digits", items[last].Text.Length);
            number.SetAttributeValue(OdfNumber + "forced-exponent-sign", items[exponent].Text.EndsWith('+') ? "true" : "false");
        }
        style.Add(number);
        return Literals(items[(last + 1)..]) ? style : null;

        bool Literals(Token[] tokens)
        {
            foreach (var token in tokens)
            {
                if (token.Kind is not (TokenKind.Literal or TokenKind.Percent or TokenKind.FixedDigit or TokenKind.Slash)) return false;
                style.Add(new XElement(OdfNumber + (currency is not null && token.Text == currency ? "currency-symbol" : "text"), token.Text));
            }
            return true;
        }
    }

    internal static (CellNumberFormat Category, string? Code, bool Exact) FromOpenDocumentStyle(XElement? style)
    {
        if (style is null) return (CellNumberFormat.General, null, true);
        bool exact = !style.Elements(OdfStyle + "map").Any();
        var code = new StringBuilder();
        string kind = style.Name.LocalName;
        bool elapsed = kind == "time-style" && (string?)style.Attribute(OdfNumber + "truncate-on-overflow") == "false";
        int numericParts = 0;
        foreach (var item in style.Elements())
        {
            if (item.Name.Namespace != OdfNumber)
            {
                if (item.Name != OdfStyle + "map") exact = false;
                continue;
            }
            bool longStyle = (string?)item.Attribute(OdfNumber + "style") == "long";
            switch (item.Name.LocalName)
            {
                case "number" or "scientific-number":
                    if (++numericParts > 1) exact = false;
                    int integer = Digits(item, "min-integer-digits", 1, 32);
                    int decimals = Digits(item, "decimal-places", 0, 15);
                    int minimum = Digits(item, "min-decimal-places", decimals, decimals);
                    bool group = (string?)item.Attribute(OdfNumber + "grouping") == "true";
                    if (integer == 1 && !group && item.Attribute(OdfNumber + "decimal-places") is null &&
                        kind == "number-style" && style.Elements().Count() == 1)
                        return (CellNumberFormat.General, null, exact);
                    code.Append(group ? "#,##" : "").Append(integer == 0 ? "#" : new('0', integer));
                    if (decimals > 0) code.Append('.').Append('0', minimum).Append('#', decimals - minimum);
                    if (item.Elements().Any() || item.Attribute(OdfNumber + "display-factor") is { Value: not "1" }) exact = false;
                    if (item.Name == OdfNumber + "scientific-number")
                        code.Append((string?)item.Attribute(OdfNumber + "forced-exponent-sign") == "false" ? "E-" : "E+")
                            .Append('0', Math.Max(1, Digits(item, "min-exponent-digits", 1, 6)));
                    break;
                case "text" or "currency-symbol":
                    if (kind == "percentage-style" && item.Value == "%") code.Append('%');
                    else if (item.Value.Length > 0)
                    {
                        if (item.Value.Contains('"'))
                            foreach (char character in item.Value) code.Append('\\').Append(character);
                        else code.Append('"').Append(item.Value).Append('"');
                    }
                    break;
                case "text-content": code.Append('@'); break;
                case "year": code.Append(longStyle ? "yyyy" : "yy"); break;
                case "month":
                    bool textual = (string?)item.Attribute(OdfNumber + "textual") == "true";
                    code.Append(textual ? longStyle ? "mmmm" : "mmm" : longStyle ? "mm" : "m");
                    break;
                case "day": code.Append(longStyle ? "dd" : "d"); break;
                case "day-of-week": code.Append(longStyle ? "dddd" : "ddd"); break;
                case "hours":
                    code.Append(elapsed ? longStyle ? "[hh]" : "[h]" : longStyle ? "hh" : "h");
                    break;
                case "minutes": code.Append(longStyle ? "mm" : "m"); break;
                case "seconds":
                    code.Append(longStyle ? "ss" : "s");
                    int precision = Digits(item, "decimal-places", 0, 9);
                    if (precision > 0) code.Append('.').Append('0', precision);
                    break;
                case "am-pm": code.Append("AM/PM"); break;
                case "boolean": break;
                default: exact = false; break;
            }
            if (code.Length > MaximumCodeLength) return (CellNumberFormat.General, null, false);
        }
        if (kind is "date-style" or "time-style" && (style.Attribute(OdfNumber + "calendar") is not null ||
            style.Descendants().Any(item => item.Attribute(OdfNumber + "calendar") is { Value: not "gregorian" })))
            exact = false;
        string? result = code.Length > 0 ? code.ToString() : null;
        var category = kind switch
        {
            "percentage-style" => CellNumberFormat.Percent, "currency-style" => CellNumberFormat.Currency,
            "date-style" or "time-style" => Category(result), _ => CellNumberFormat.General
        };
        if (result is null || SupportsCode(result)) return (category, result, exact);
        return (category, null, false);

        int Digits(XElement element, string local, int fallback, int maximum)
        {
            var value = (string?)element.Attribute(OdfNumber + local);
            if (value is null) return fallback;
            if (int.TryParse(value, System.Globalization.NumberStyles.Integer, Invariant, out int count) && count >= 0 && count <= maximum)
                return count;
            exact = false;
            return fallback;
        }
    }
}
