using System.Globalization;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    internal static Cell? ConvertCellText(Worksheet sheet, CellAddress address, Cell? previous, string text, CellValueKind kind,
        WorkbookDateSystem calendar, WorkbookCalculation? calculation, CultureInfo culture)
    {
        if (previous?.RichValue is not null && text == previous.Input && kind is CellValueKind.Text or CellValueKind.Auto) return previous;
        var style = previous?.Style;
        if (text.Length == 0)
            return style is null ? null : new Cell("", Style: style);
        if (text != previous?.Input && (kind == CellValueKind.Text || kind == CellValueKind.Auto && !text.StartsWith('=')) &&
            text.AsSpan().IndexOfAny('\r', '\n') >= 0)
            style = (style ?? new CellStyle()) with { WrapText = true, ShrinkToFit = false };
        if (previous?.RichText is { } rich && (kind == CellValueKind.Text || kind == CellValueKind.Auto && !text.StartsWith('=')))
            return (previous with { Style = style }).WithRichText(rich.EditText(text));
        if (kind != CellValueKind.Auto)
            return new Cell(text, kind, style);

        var format = style?.NumberFormat ?? CellNumberFormat.General;
        var rule = sheet.Validations.FirstOrDefault(item => item.Range.Contains(address));
        if (rule is { Kind: WorksheetValidationKind.List } && (rule.Choices.Contains(text, StringComparer.OrdinalIgnoreCase) ||
            rule.FirstFormula is not null && calculation?.GetValidationList(sheet.Id, address).Values.Any(choice =>
                choice.Kind == FormulaValueKind.Text && string.Equals(choice.Text, text, StringComparison.OrdinalIgnoreCase)) == true))
            return new Cell(text, CellValueKind.Text, style);
        if (text.StartsWith('='))
        {
            if (format == CellNumberFormat.General && DateFormulaFormat(text) is { } inferred)
                style = (style ?? new CellStyle()) with { NumberFormat = inferred };
            return new Cell(text, kind, style);
        }
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            return new Cell(text, kind, style);

        var dateFormat = rule?.Kind switch
        {
            WorksheetValidationKind.Date => CellNumberFormat.Date,
            WorksheetValidationKind.Time => CellNumberFormat.Time,
            _ => format == CellNumberFormat.General ? DetectCalendarFormat(text) : format
        };
        return WorkbookCalendar.TryParseInput(text, dateFormat, calendar, culture, out double serial)
            ? new Cell(serial.ToString("R", CultureInfo.InvariantCulture), CellValueKind.Number,
                (style ?? new CellStyle()) with { NumberFormat = dateFormat })
            : new Cell(text, kind, style);
    }

    private static CellNumberFormat DetectCalendarFormat(string text)
    {
        var value = text.AsSpan().Trim();
        if (value.Length >= 10 && value[4] == '-' && value[7] == '-')
            return value.Length == 10 ? CellNumberFormat.Date : CellNumberFormat.DateTime;
        if (value.Length is >= 4 and <= 8 && value.IndexOf(':') is 1 or 2)
            return CellNumberFormat.Time;
        return CellNumberFormat.General;
    }

    private static CellNumberFormat? DateFormulaFormat(string text)
    {
        var formula = text.AsSpan(1).TrimStart();
        int opening = formula.IndexOf('(');
        if (opening < 0) return null;
        string name = formula[..opening].TrimEnd().ToString().ToUpperInvariant();
        return name switch
        {
            "DATE" or "TODAY" or "DATEVALUE" or "EDATE" or "EOMONTH" or "WORKDAY" or "WORKDAY.INTL" => CellNumberFormat.Date,
            "TIME" or "TIMEVALUE" => CellNumberFormat.Time,
            "NOW" => CellNumberFormat.DateTime,
            _ => null
        };
    }
}
