using System.Globalization;

namespace Jalium.Works.Engine;

internal static class WorkbookTransferStyle
{
    internal static Cell Materialize(WorkbookDocument source, WorkbookDocument destination, Cell cell)
    {
        var palette = source.CellPalette ?? WorkbookCellPalette.Default;
        var theme = source.FontTheme ?? WorkbookFontTheme.Default;
        var style = cell.Style;
        if (style?.NamedStyle is { } linked && WorksheetNamedStyles.Find(source, linked.Name) is { } named)
            style = WorksheetNamedStyles.Resolve(style, named);
        if (style is not null)
        {
            var font = style.FontDetails;
            var explicitFont = font is null ? null : font with { Theme = WorksheetThemeFontRole.None, ThemeScript = null, Color = Color(font.Color) };
            style = style with
            {
                NamedStyle = null, FontFamily = font is null ? style.FontFamily : theme.Resolve(font.Theme, font.ThemeScript) ?? style.FontFamily,
                FontDetails = explicitFont is { IsDefault: true } ? null : explicitFont,
                Color = explicitFont?.Color is { Source: WorksheetColorSource.Rgb } rgb ? palette.Resolve(rgb) : style.Color,
                PatternFill = style.PatternFill is { } fill ? fill with { Foreground = Color(fill.Foreground), Background = Color(fill.Background) } : null,
                Borders = style.Borders is { } borders ? borders with
                {
                    Top = Border(borders.Top), Bottom = Border(borders.Bottom), Left = Border(borders.Left),
                    Right = Border(borders.Right), Diagonal = Border(borders.Diagonal)
                } : null
            };
        }
        var rich = cell.RichText is { } text ? WorksheetRichText.Join(text.Runs.Select(run =>
        {
            if (run.Style is not { } format) return run;
            return run with { Style = format with
            {
                FontFamily = format.Theme is { } role ? theme.Resolve(role) ?? format.FontFamily : format.FontFamily,
                Theme = format.Theme is null ? null : WorksheetThemeFontRole.None, Color = Color(format.Color)
            } };
        })) : null;

        cell = cell with { Style = style, RichText = rich };
        if (!cell.IsFormula && source.DateSystem != destination.DateSystem &&
            style?.NumberFormat is CellNumberFormat.Date or CellNumberFormat.DateTime &&
            FormulaValue.FromCell(cell) is { Kind: FormulaValueKind.Number } value)
        {
            if (!WorkbookCalendar.TryConvertSerial(value.Number, source.DateSystem, destination.DateSystem, out double date))
                throw new InvalidOperationException("目标工作簿的日期系统无法表示被移动的日期。");
            cell = cell with { Input = date.ToString("G17", CultureInfo.InvariantCulture), ValueKind = CellValueKind.Number };
        }
        return cell;

        WorksheetCellColor? Color(WorksheetCellColor? color) => color is { Source: not WorksheetColorSource.Automatic }
            ? new(WorksheetColorSource.Rgb, palette.Resolve(color)) : color;
        WorksheetCellBorder? Border(WorksheetCellBorder? border) => border is null ? null : border with { Color = Color(border.Color) };
    }
}
