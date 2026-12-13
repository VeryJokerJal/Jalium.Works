using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

/// <summary>Changes only the supplied font fields. An empty family uses the workbook's Normal font.</summary>
public readonly record struct ExcelCellFontChange(string? Family = null, double? Points = null, bool? Bold = null, bool? Italic = null,
    WorksheetUnderline? Underline = null, bool? StrikeThrough = null, WorksheetFontBaseline? Baseline = null,
    WorksheetThemeFontRole? Theme = null, string? ThemeScript = null, bool ChangeColor = false, WorksheetCellColor? Color = null)
{
    internal CellStyle Apply(CellStyle style, WorkbookDocument workbook)
    {
        var details = style.FontDetails ?? new();
        var role = Theme ?? (Family is null ? details.Theme : WorksheetThemeFontRole.None);
        string? script = role == WorksheetThemeFontRole.None ? null : ThemeScript ?? details.ThemeScript;
        string? family = Family is null ? style.FontFamily : Family.Length == 0 ? null : Family;
        if (Theme.HasValue || ThemeScript is not null)
            family = (workbook.FontTheme ?? WorkbookFontTheme.Default).Resolve(role, script) ?? family;
        var reference = ChangeColor ? Color ?? new(WorksheetColorSource.Automatic) : details.Color;
        string? color = !ChangeColor ? style.Color : reference is { Source: WorksheetColorSource.Automatic, Tint: 0 } ? null :
            (workbook.CellPalette ?? WorkbookCellPalette.Default).Resolve(reference);
        if (reference is { Source: WorksheetColorSource.Rgb, Tint: 0 }) reference = null;
        details = details with
        {
            Underline = Underline ?? details.Underline, StrikeThrough = StrikeThrough ?? details.StrikeThrough,
            Baseline = Baseline ?? details.Baseline, Theme = role, ThemeScript = script, Color = reference
        };
        return style with { FontFamily = family, PointSize = Points ?? style.PointSize, Bold = Bold ?? style.Bold,
            Italic = Italic ?? style.Italic, Color = color, FontDetails = details.IsDefault ? null : details };
    }
}

/// <summary>The fonts and measurements used to lay out a cell for fixed-page output.</summary>
public sealed record WorksheetCellFontReport(CellAddress Address, string? RequestedFamily, bool IsSample, float WidthPoints,
    float RequiredHeightPoints, ImmutableArray<FixedPageFontUse> Fonts, bool Complete);

public static partial class ExcelSdk
{
    public static EditResult SetCellFont(WorksSession session, Guid sheetId, CellRange range, ExcelCellFontChange change,
        long? expectedRevision = null) => FormatCells(session, sheetId, range, expectedRevision, "excel.cellFont",
            (book, sheet, selection) => PrepareCellFont(book, sheet, selection, change));

    public static EditResult ApplyNamedCellStyle(WorksSession session, Guid sheetId, CellRange range, string? name,
        long? expectedRevision = null) => FormatCells(session, sheetId, range, expectedRevision, "excel.applyNamedStyle",
            (book, sheet, selection) => PrepareNamedCellStyle(book, sheet, selection, name));

    public static EditResult ClearCellFormatOverrides(WorksSession session, Guid sheetId, CellRange range,
        WorksheetStyleParts parts = WorksheetStyleParts.All, long? expectedRevision = null) =>
        FormatCells(session, sheetId, range, expectedRevision, "excel.clearFormatOverrides",
            (book, sheet, selection) => PrepareClearCellFormat(book, sheet, selection, parts));

    public static EditResult SetNamedCellStyle(WorksSession session, WorksheetNamedStyle definition, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return FormatWorkbook(session, new SetWorksheetNamedStyle(definition.Name, definition), expectedRevision, "excel.namedStyle");
    }

    public static EditResult RemoveNamedCellStyle(WorksSession session, string name, long? expectedRevision = null) =>
        FormatWorkbook(session, new SetWorksheetNamedStyle(name, null), expectedRevision, "excel.removeNamedStyle");

    public static EditResult SetFontTheme(WorksSession session, WorkbookFontTheme? theme, long? expectedRevision = null) =>
        FormatWorkbook(session, new SetWorkbookFontTheme(theme), expectedRevision, "excel.fontTheme");

    public static WorksheetCellFontReport GetCellFontReport(WorksSession session, Guid sheetId, CellAddress address, long? revision = null)
    {
        var calculation = ReadCalculation(session, revision);
        var sheet = SheetForOutline(calculation.SourceWorkbook, sheetId);
        return GetCellFontReport(sheet, calculation, address);
    }

    internal static WorksheetCellFontReport GetCellFontReport(Worksheet sheet, WorkbookCalculation calculation, CellAddress address)
    {
        if (!address.IsValid) throw new ArgumentOutOfRangeException(nameof(address));
        var merge = sheet.MergeAt(address);
        var range = merge?.Range ?? new CellRange(address, address);
        var at = merge?.Anchor ?? address;
        var style = DocumentOutput.ResolveWorksheetFont(calculation.GetCellAppearance(sheet.Id, at).Style, calculation.GridFont);
        var value = calculation.Inspect(sheet.Id, at).DisplayValue;
        var display = value.Present(style, culture: null, calculation.DateSystem);
        bool sample = display.Text.Length == 0;
        if (sample) display = new("Aa 123");
        var geometry = DocumentOutput.CreateWorksheetGeometry(sheet, calculation,
            calculation.GetRowVisibility(sheet.Id), calculation.GetColumnVisibility(sheet.Id));
        const double point = WorksheetGridLayout.PointsPerPixel;
        float width = (float)((geometry.ColumnPosition(range.Right + 1) - geometry.ColumnPosition(range.Left)) * point);
        float height = (float)((geometry.RowPosition(range.Bottom + 1) - geometry.RowPosition(range.Top)) * point);
        var report = DocumentOutput.InspectWorksheetTypeface(display, sample ? FormulaValueKind.Text : value.Kind, style, width, height);
        return new(at, style?.FontFamily, sample, Math.Max(0, report.Plan.TextRight - report.Plan.TextLeft -
            2 * WorksheetCellTextLayout.HorizontalPadding), report.Plan.RequiredHeight, report.Fonts, report.Complete);
    }

    internal static SetCells PrepareCellFont(WorkbookDocument book, Worksheet sheet, WorksheetSelection selection, ExcelCellFontChange change)
    {
        if (change.Family is { Length: > 0 } family && !WorksheetThemeFontFamily.ValidFamily(family) ||
            change.Points is not (null or >= 1 and <= 409) || change.Color?.IsValid == false ||
            change.ThemeScript is { } script && !WorksheetThemeFontFamily.ValidScript(script) ||
            change.Underline is { } underline && !Enum.IsDefined(underline) ||
            change.Baseline is { } baseline && !Enum.IsDefined(baseline) ||
            change.Theme is { } role && !Enum.IsDefined(role))
            throw new ArgumentException("字体、字号、字形或颜色设置无效。", nameof(change));
        return PrepareFormatting(sheet, selection, style => change.Apply(style, book));
    }

    internal static SetCells PrepareNamedCellStyle(WorkbookDocument book, Worksheet sheet, WorksheetSelection selection, string? name)
    {
        if (name is null) return PrepareFormatting(sheet, selection, _ => new());
        var named = WorksheetNamedStyles.Find(book, name) ?? throw new ArgumentException("找不到这个单元格样式。", nameof(name));
        return PrepareFormatting(sheet, selection, style => WorksheetNamedStyles.Overlay(style, named.Format, named.Parts) with
        {
            NamedStyle = new(named.Name, named.Parts)
        });
    }

    internal static SetCells PrepareClearCellFormat(WorkbookDocument book, Worksheet sheet, WorksheetSelection selection, WorksheetStyleParts parts)
    {
        if (!WorksheetNamedStyles.ValidParts(parts)) throw new ArgumentOutOfRangeException(nameof(parts));
        var normal = new CellStyle();
        return PrepareFormatting(sheet, selection, style =>
        {
            var next = WorksheetNamedStyles.Overlay(style, normal, parts);
            if (style.NamedStyle is not { } link || WorksheetNamedStyles.Find(book, link.Name) is not { } named) return next;
            var inherited = parts & named.Parts;
            return WorksheetNamedStyles.Overlay(next, named.Format, inherited) with
            {
                NamedStyle = link with { Inherited = link.Inherited | inherited }
            };
        });
    }

    private static SetCells PrepareFormatting(Worksheet sheet, WorksheetSelection selection, Func<CellStyle, CellStyle> format)
    {
        if (!sheet.Merges.IsEmpty) selection = WorksheetSelection.Create(selection.Areas.Select(sheet.ExpandMergedSelection));
        if (selection.CellCount > MaximumFormattedCells)
            throw new ArgumentOutOfRangeException(nameof(selection), "一次最多可设置 20,000 个单元格的格式。");
        var normal = new CellStyle();
        var changes = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
        foreach (var address in selection.Addresses())
        {
            var existing = sheet.Cells.GetValueOrDefault(address);
            var before = existing?.Style ?? normal;
            var after = format(before);
            if (after == before) continue;
            CellStyle? saved = after == normal && sheet.Protection is null ? null : after;
            changes[address] = saved is null && existing is { Input.Length: 0, ValueKind: CellValueKind.Auto, ImportedCache: null }
                ? null : (existing ?? new Cell("")) with { Style = saved };
        }
        return new(sheet.Id, changes.ToImmutable());
    }

    private static EditResult FormatCells(WorksSession session, Guid sheetId, CellRange range, long? expectedRevision, string operation,
        Func<WorkbookDocument, Worksheet, WorksheetSelection, SetCells> prepare)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not WorkbookDocument book) throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        var edit = prepare(book, SheetForOutline(book, sheetId), WorksheetSelection.Single(range));
        return session.ApplyCommands(new(book.Id, snapshot.Revision, Guid.NewGuid(), operation, [edit]));
    }

    private static EditResult FormatWorkbook(WorksSession session, DocumentEdit edit, long? expectedRevision, string operation)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        return session.ApplyCommands(new(snapshot.Document.Id, snapshot.Revision, Guid.NewGuid(), operation, [edit]));
    }
}
