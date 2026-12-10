using System.Collections.Immutable;
using System.Globalization;
using static Jalium.Works.Engine.XlsbRecords;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static (Worksheet Sheet, XlsbWorksheetSource Source, bool HasFormulas) ReadXlsbWorksheet(
        PackageReader package, XlsbSheetEntry entry, Worksheet sheet, ImmutableArray<XlsbString> strings,
        ImmutableArray<CellStyle?> styles, int sheetIndex, WorksheetDrawingReadBudget drawingBudget,
        ImmutableArray<CompatibilityNotice>.Builder notices, Func<int, string?> sheets, Func<int, string?> names, ref int totalCells)
    {
        string part = entry.Part!;
        var data = package.ReadEmbeddedPart(part, XlsbPartLimit);
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        var editable = ImmutableHashSet.CreateBuilder<CellAddress>();
        var protectedRanges = new List<CellRange>();
        var merges = ImmutableArray.CreateBuilder<WorksheetMerge>();
        var widths = ImmutableDictionary.CreateBuilder<int, double>();
        var heights = ImmutableDictionary.CreateBuilder<int, double>();
        var automaticHeights = ImmutableDictionary.CreateBuilder<int, double>();
        var hiddenRows = ImmutableArray.CreateBuilder<int>();
        var hiddenColumns = new HashSet<int>();
        WorksheetProtection? protection = null;
        bool began = false, ended = false, body = false, bodySeen = false, containsFormulas = false;
        bool hasValidation = false, hasProtectedRanges = false, metadata = false, containsRichText = false;
        int row = -1, lastColumn = -1, lastColumnSpan = -1, unresolvedCount = 0;
        double? defaultHeight = null;
        string? drawingId = null;
        foreach (var record in XlsbRecords.Read(data, package.Cancellation))
        {
            if (ended || !began && record.Type != BeginSheet) throw Invalid("工作表记录顺序");
            var payload = record.Data.Span;
            if (body && record.Type is >= Blank and <= FormulaError or RichString)
            {
                var address = XlsbRecords.Address((uint)row, U32(payload, 0));
                if (address.Column <= lastColumn || ++totalCells > 1_000_000) throw Invalid("单元格顺序或数量");
                lastColumn = address.Column;
                uint packedStyle = U32(payload, 4);
                uint styleIndex = packedStyle & 0x00ffffff;
                if (styleIndex >= styles.Length && styleIndex != 0) throw Invalid("单元格样式索引");
                var style = styleIndex < styles.Length ? styles[(int)styleIndex] : null;
                var value = ReadXlsbCell(record, strings, style, out int tokenOffset, out bool rich);
                if (tokenOffset > 0)
                {
                    containsFormulas = true;
                    string? formula = BiffFormula.Read(XlsbFormulaTokens(record.Data, tokenOffset).Span, address, sheets, names, xlsb: true);
                    if (string.IsNullOrEmpty(formula) || formula.Length >= WorkbookNames.MaximumFormulaLength)
                    {
                        if (++unresolvedCount <= 8)
                            notices.Add(Loss("XLSB-FORMULA", $"{entry.Name}!{address}", "该二进制公式保留原记录。网格显示可用的导入缓存。"));
                        formula = "";
                    }
                    value = new Cell("=" + formula, Style: style, ImportedCache: value.Input)
                    {
                        ImportedCacheKind = value.ValueKind,
                        FormulaResultUnverified = formula.Length == 0
                    };
                }
                else if (!metadata && !rich && (packedStyle >> 24) == 0)
                    editable.Add(address);
                containsRichText |= rich;
                metadata = false;
                if (value.Input.Length > 0 || value.Style is not null || value.IsFormula) cells.Add(address, value);
                continue;
            }
            switch (record.Type)
            {
                case BeginSheet:
                    if (began) throw Invalid("工作表起始记录");
                    began = true;
                    break;
                case EndSheet:
                    if (body || !bodySeen) throw Invalid("工作表结束记录");
                    ended = true;
                    break;
                case BeginSheetData:
                    if (bodySeen) throw Invalid("重复的单元格表");
                    body = bodySeen = true;
                    break;
                case EndSheetData:
                    if (!body) throw Invalid("单元格表结束记录");
                    body = false;
                    break;
                case Dimension: _ = XlsbRecords.Range(payload); break;
                case Row when body:
                    int current = XlsbRecords.Address(U32(payload, 0), 0).Row;
                    if (current <= row) throw Invalid("工作表行顺序");
                    row = current;
                    lastColumn = -1;
                    metadata = false;
                    int rowFlags = At(payload, 11);
                    double points = U16(payload, 8) / 20d;
                    if (points is > 0 and <= 409.5 && (rowFlags & 0x20) != 0) heights.Add(row, points);
                    else if (points is > 0 and <= 409.5) automaticHeights.Add(row, points);
                    if ((rowFlags & 0x10) != 0) hiddenRows.Add(row);
                    uint spans = U32(payload, 13);
                    if (spans > 16 || payload.Length != 17 + spans * 8) throw Invalid("行区段");
                    break;
                case Column:
                    int left = XlsbRecords.Address(0, U32(payload, 0)).Column;
                    int right = XlsbRecords.Address(0, U32(payload, 4)).Column;
                    double width = U32(payload, 8) / 256d;
                    int columnFlags = U16(payload, 16);
                    if (left <= lastColumnSpan || right < left || width > 255) throw Invalid("列区段");
                    lastColumnSpan = right;
                    for (int column = left; column <= right; column++)
                    {
                        if (width > 0) widths[column] = width;
                        if ((columnFlags & 1) != 0 || width == 0) hiddenColumns.Add(column);
                    }
                    break;
                case DefaultDimensions:
                    double defaultPoints = U16(payload, 6) / 20d;
                    if (defaultPoints is > 0 and <= 409.5) defaultHeight = defaultPoints;
                    if ((U32(payload, 8) & 2) != 0)
                        notices.Add(Loss("XLSB-DEFAULT-HIDDEN-ROWS", entry.Name, "默认隐藏的空白行随 XLSB 原包保留。"));
                    break;
                case Merge:
                    if (merges.Count >= WorksheetMerges.MaximumMerges) throw Invalid("合并数量");
                    var range = XlsbRecords.Range(payload);
                    if (range.Count > 1)
                        merges.Add(new(package.Identity($"workbook:sheet:{entry.Number}:merge:{range.Start}"), range));
                    break;
                case CellMetadata or ValueMetadata when body:
                    metadata = true;
                    break;
                case ArrayFormula or SharedFormula or DataTable when body:
                    if (protectedRanges.Count >= 4096) throw Invalid("公式区域");
                    protectedRanges.Add(XlsbRecords.Range(payload));
                    break;
                case SheetProtection:
                    if (U32(payload, 2) != 0)
                        protection ??= new(XlsbProtectionKey(U16(payload, 0)));
                    break;
                case SheetProtectionIso:
                    protection = new();
                    hasProtectedRanges = true;
                    break;
                case RangeProtection: hasProtectedRanges = true; break;
                case BeginValidations or BeginValidations14: hasValidation = true; break;
                case Drawing:
                    int cursor = 0;
                    drawingId = ReadString(payload, ref cursor, 255, nullable: true);
                    break;
            }
        }
        if (!ended) throw Invalid("工作表记录");
        if (containsRichText) notices.Add(Loss("XLSB-RICH-TEXT", entry.Name, "富文本单元格显示文本内容，原生文字分段格式随 XLSB 保留。"));
        if (unresolvedCount > 8)
            notices.Add(Loss("XLSB-FORMULA-COUNT", entry.Name, $"{unresolvedCount} 个公式使用导入缓存。"));
        if (hasValidation)
            notices.Add(Loss("XLSB-VALIDATION", entry.Name, "数据验证由 Excel 继续执行。含二进制验证规则的工作表在 Works 中受保护。"));
        if (hasProtectedRanges)
            notices.Add(Loss("XLSB-RANGE-PROTECTION", entry.Name, "二进制编辑区域权限随 XLSB 保留。"));
        bool pivot = package.RelationshipTypes(part).Contains("pivotTable", StringComparer.Ordinal);
        if (pivot)
            notices.Add(Loss("XLSB-PIVOT", entry.Name, "透视定义及其缓存随 XLSB 原包保留。"));
        if (hasValidation || hasProtectedRanges || pivot) protection ??= new();
        var indexes = package.RelatedParts(part, XlsbIndexRelationship).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        bool patchable = protection is null && indexes.All(index =>
            package.ContentTypeOf(index) == XlsbIndexContentType && package.CanDetachPart(part, index, XlsbIndexRelationship));
        if (!patchable) editable.Clear();

        var drawing = ReadXlsbDrawing(package, part, sheetIndex, drawingBudget, notices, chartSheet: false, drawingId);
        return (sheet with
        {
            Cells = cells.ToImmutable(), ColumnWidths = widths.ToImmutable(), RowHeights = heights.ToImmutable(),
            AutomaticRowHeights = automaticHeights.Count == 0 ? null : automaticHeights.ToImmutable(),
            DefaultRowHeight = defaultHeight, ManuallyHiddenRows = hiddenRows.ToImmutable(),
            ManuallyHiddenColumns = [.. hiddenColumns.Order()], Merges = merges.ToImmutable(),
            Protection = protection, Charts = drawing.Charts, Drawings = drawing.Drawings, DrawingPassthrough = drawing.Passthrough
        }, new(part, editable.ToImmutable(), [.. protectedRanges], patchable), containsFormulas);
    }

    private static Cell ReadXlsbCell(XlsbRecord record, ImmutableArray<XlsbString> strings, CellStyle? style,
        out int tokenOffset, out bool rich)
    {
        var data = record.Data.Span;
        tokenOffset = 0;
        rich = false;
        Cell item;
        switch (record.Type)
        {
            case Blank: item = new(""); break;
            case Rk:
                uint bits = U32(data, 8);
                double rk = (bits & 2) != 0 ? unchecked((int)bits) >> 2
                    : BitConverter.Int64BitsToDouble((long)(bits & 0xfffffffcU) << 32);
                item = NumberValue((bits & 1) != 0 ? rk / 100 : rk);
                break;
            case CellBoolean or FormulaBoolean:
                item = new(At(data, 8) == 0 ? "FALSE" : "TRUE", CellValueKind.Boolean);
                if (record.Type == FormulaBoolean) tokenOffset = 11;
                break;
            case Error or FormulaError:
                item = new(Biff.Error(At(data, 8)) ?? "#VALUE!", CellValueKind.Error);
                if (record.Type == FormulaError) tokenOffset = 11;
                break;
            case Real or FormulaNumber:
                item = NumberValue(Double(data, 8));
                if (record.Type == FormulaNumber) tokenOffset = 18;
                break;
            case CellString or FormulaString:
                int cursor = 8;
                item = new(ReadString(data, ref cursor)!, CellValueKind.Text);
                if (record.Type == FormulaString) tokenOffset = cursor + 2;
                break;
            case SharedString:
                uint index = U32(data, 8);
                if (index >= strings.Length) throw Invalid("共享字符串索引");
                var shared = strings[(int)index];
                item = new(shared.Text, CellValueKind.Text);
                rich = shared.Rich;
                break;
            case RichString:
                item = new(ReadXlsbRichString(data, 8).Text, CellValueKind.Text);
                rich = true;
                break;
            default: throw Invalid("单元格记录类型");
        }
        return item with { Style = style };

        static Cell NumberValue(double number) => double.IsFinite(number)
            ? new(number.ToString("R", CultureInfo.InvariantCulture), CellValueKind.Number)
            : new("#NUM!", CellValueKind.Error);
    }

    private static ImmutableArray<XlsbString> ReadXlsbSharedStrings(PackageReader package, string workbook)
    {
        if (package.Related(workbook, "sharedStrings") is not { } part) return [];
        var result = ImmutableArray.CreateBuilder<XlsbString>();
        uint count = uint.MaxValue;
        bool ended = false;
        foreach (var record in XlsbRecords.Read(package.ReadEmbeddedPart(part, XlsbPartLimit), package.Cancellation))
        {
            if (record.Type == BeginSharedStrings)
            {
                if (count != uint.MaxValue || ended) throw Invalid("共享字符串表");
                count = U32(record.Data.Span, 4);
                if (count > 1_000_000) throw Invalid("共享字符串数量");
            }
            else if (record.Type == SharedStringItem)
            {
                if (ended || count == uint.MaxValue || result.Count >= count) throw Invalid("共享字符串记录顺序");
                result.Add(ReadXlsbRichString(record.Data.Span, 0));
            }
            else if (record.Type == EndSharedStrings) ended = result.Count == count;
        }
        if (!ended) throw Invalid("共享字符串表结束记录");
        return result.ToImmutable();
    }

    private static XlsbString ReadXlsbRichString(ReadOnlySpan<byte> data, int offset)
    {
        int cursor = offset + 1;
        int flags = At(data, offset);
        return new(ReadString(data, ref cursor)!, flags != 0);
    }

    private static ImmutableArray<CellStyle?> ReadXlsbStyles(PackageReader package, string workbook,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (package.Related(workbook, "styles") is not { } part) return [];
        var numbers = new Dictionary<int, string>();
        var fonts = new List<CellStyle>();
        var styles = ImmutableArray.CreateBuilder<CellStyle?>();
        bool readingCells = false, unmodeled = false;
        foreach (var record in XlsbRecords.Read(package.ReadEmbeddedPart(part, XlsbPartLimit), package.Cancellation))
        {
            var data = record.Data.Span;
            switch (record.Type)
            {
                case Format:
                    int formatCursor = 2;
                    var code = ReadString(data, ref formatCursor, 4096);
                    if (WorksheetNumberFormatting.IsStoredCode(code)) numbers[U16(data, 0)] = code!;
                    else unmodeled = true;
                    break;
                case Font:
                    if (fonts.Count >= 65_536) throw Invalid("字体数量");
                    int fontCursor = 21;
                    double points = U16(data, 0) / 20d;
                    var family = ReadString(data, ref fontCursor, 255);
                    fonts.Add(new CellStyle(Bold: U16(data, 4) >= 700, Italic: (U16(data, 2) & 2) != 0)
                    { FontFamily = string.IsNullOrWhiteSpace(family) ? null : family, PointSize = points is >= 1 and <= 409 ? points : null });
                    break;
                case BeginCellXfs: readingCells = true; break;
                case EndCellXfs: readingCells = false; break;
                case Xf when readingCells:
                    if (styles.Count >= 65_536) throw Invalid("单元格样式数量");
                    int id = U16(data, 2), font = U16(data, 4);
                    var style = (font < fonts.Count && font != 0 ? fonts[font] : new CellStyle()) with
                    {
                        NumberFormatCode = numbers.GetValueOrDefault(id),
                        BuiltInNumberFormatId = id is > 0 and < 164 && !numbers.ContainsKey(id) ? id : null,
                        NumberFormat = WorksheetNumberFormatting.Category(numbers.GetValueOrDefault(id) ?? WorksheetNumberFormatting.BuiltInCode(id))
                    };
                    styles.Add(style == new CellStyle() ? null : style);
                    unmodeled |= U16(data, 6) != 0 || U16(data, 8) != 0 || At(data, 10) != 0 || At(data, 11) != 0;
                    break;
            }
        }
        if (unmodeled) notices.Add(Loss("XLSB-STYLES", "单元格样式", "部分二进制样式属性随 XLSB 保留。"));
        return styles.ToImmutable();
    }

    private readonly record struct XlsbString(string Text, bool Rich);
}
