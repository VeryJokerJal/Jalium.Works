using System.Globalization;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private void ChangeDateSystem(string mode)
    {
        CommitPendingInput();
        if (CanEdit && Enum.TryParse<WorkbookDateSystem>(mode, out var dateSystem))
            Execute(new SetWorkbookDateSystem(dateSystem));
    }

    private Cell? CellFromText(Worksheet sheet, CellAddress address, Cell? previous, string text, CellValueKind kind)
    {
        var style = previous?.Style;
        if (text.Length == 0)
            return style is null ? null : new Cell("", Style: style);
        if (_workbook is not { } book || kind != CellValueKind.Auto)
            return new Cell(text, kind, style);

        var format = style?.NumberFormat ?? CellNumberFormat.General;
        var rule = sheet.Validations.FirstOrDefault(item => item.Range.Contains(address));
        if (rule is { Kind: WorksheetValidationKind.List } && (rule.Choices.Contains(text, StringComparer.OrdinalIgnoreCase) ||
            rule.FirstFormula is not null && _calculation?.GetValidationList(sheet.Id, address).Values.Any(choice =>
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
        return WorkbookCalendar.TryParseInput(text, dateFormat, book.DateSystem, CultureInfo.CurrentCulture, out double serial)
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
        if (formula.StartsWith("DATE(", StringComparison.OrdinalIgnoreCase) || formula.StartsWith("TODAY(", StringComparison.OrdinalIgnoreCase))
            return CellNumberFormat.Date;
        if (formula.StartsWith("TIME(", StringComparison.OrdinalIgnoreCase)) return CellNumberFormat.Time;
        if (formula.StartsWith("NOW(", StringComparison.OrdinalIgnoreCase)) return CellNumberFormat.DateTime;
        return null;
    }
}
