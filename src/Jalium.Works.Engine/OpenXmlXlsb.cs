using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;
using static Jalium.Works.Engine.XlsbRecords;

namespace Jalium.Works.Engine;

internal sealed record XlsbWorksheetSource(string Part, ImmutableHashSet<CellAddress> Editable,
    ImmutableArray<CellRange> ProtectedRanges, bool CanPatch);

internal sealed record XlsbWorkbookSource(string Part, ImmutableDictionary<Guid, XlsbWorksheetSource> Worksheets,
    bool HasCalculationProperties, bool HasFormulas, bool ReservedForWriting);

internal static partial class OpenXmlFormat
{
    internal const string XlsbContentType = "application/vnd.ms-excel.sheet.binary.macroEnabled.main";
    private const string XlsbIndexRelationship = "http://schemas.microsoft.com/office/2006/relationships/xlBinaryIndex";
    private const string XlsbIndexContentType = "application/vnd.ms-excel.binIndexWs";
    private const int XlsbPartLimit = (int)PackageReader.MaximumPatchedPartBytes;

    private static WorkbookDocument ReadXlsbWorkbook(PackageReader package, string workbookPart,
        ImmutableArray<CompatibilityNotice>.Builder notices, out XlsbWorkbookSource source)
    {
        var data = package.ReadEmbeddedPart(workbookPart, XlsbPartLimit);
        var sheets = new List<XlsbSheetEntry>();
        var internalWorkbooks = new List<bool>();
        var externalSheets = new List<(uint Book, uint First, uint Last)>();
        var names = new List<XlsbName>();
        bool began = false, ended = false, reserved = false, hasCalculation = false, precision = false;
        var dateSystem = WorkbookDateSystem.Excel1900;
        var mode = WorkbookCalculationMode.Automatic;
        var reference = WorkbookReferenceStyle.A1;
        WorkbookProtection? protection = null;
        long calculationRevision = 0;
        foreach (var record in XlsbRecords.Read(data, package.Cancellation))
        {
            if (ended || !began && record.Type != BeginBook) throw Invalid("工作簿记录顺序");
            var payload = record.Data.Span;
            switch (record.Type)
            {
                case BeginBook:
                    if (began) throw Invalid("工作簿起始记录");
                    began = true;
                    break;
                case EndBook: ended = true; break;
                case BookProperties:
                    dateSystem = (U32(payload, 0) & 1) != 0 ? WorkbookDateSystem.Excel1904 : WorkbookDateSystem.Excel1900;
                    break;
                case FileSharing or FileSharingIso or BookProtectionIso:
                    reserved = true;
                    break;
                case BookProtection:
                    int settings = U16(payload, 4);
                    if ((settings & 3) != 0) protection = new(XlsbProtectionKey(U16(payload, 0)),
                        LockStructure: (settings & 1) != 0, LockWindows: (settings & 2) != 0);
                    break;
                case Calculation:
                    if (hasCalculation) throw Invalid("重复的计算属性");
                    hasCalculation = true;
                    mode = U32(payload, 4) switch
                    {
                        0 => WorkbookCalculationMode.Manual, 2 => WorkbookCalculationMode.AutomaticExceptDataTables,
                        _ => WorkbookCalculationMode.Automatic
                    };
                    int flags = U16(payload, 24);
                    reference = (flags & 2) != 0 ? WorkbookReferenceStyle.A1 : WorkbookReferenceStyle.R1C1;
                    precision = (flags & 8) == 0;
                    calculationRevision = mode == WorkbookCalculationMode.Manual && (flags & 17) != 0 ? 1 : 0;
                    break;
                case BundleSheet:
                    if (sheets.Count >= 256) throw Invalid("工作表数量");
                    int cursor = 8;
                    var relationship = ReadString(payload, ref cursor, 255, nullable: true) ?? throw Invalid("工作表关系");
                    var name = ReadString(payload, ref cursor, 31) ?? throw Invalid("工作表名称");
                    uint tab = U32(payload, 4);
                    var visibility = U32(payload, 0) switch
                    {
                        0 => WorksheetVisibility.Visible, 1 => WorksheetVisibility.Hidden, 2 => WorksheetVisibility.VeryHidden,
                        _ => throw Invalid("工作表可见性")
                    };
                    if (sheets.Any(sheet => sheet.Number == tab || sheet.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                        throw Invalid("重复的工作表");
                    string? grid = package.Related(workbookPart, "worksheet", relationship);
                    string? chart = package.Related(workbookPart, "chartsheet", relationship);
                    sheets.Add(new(package.Identity("workbook:sheet:" + tab.ToString(CultureInfo.InvariantCulture)),
                        tab, name, visibility, grid ?? chart, chart is not null));
                    break;
                case ExternalSelf: internalWorkbooks.Add(true); break;
                case ExternalSame or ExternalBook or ExternalAddIn: internalWorkbooks.Add(false); break;
                case ExternalSheets:
                    uint count = U32(payload, 0);
                    if (count > 65_536 || payload.Length != 4 + (long)count * 12) throw Invalid("跨表引用记录");
                    for (int index = 0; index < (int)count; index++)
                    {
                        int offset = 4 + index * 12;
                        externalSheets.Add((U32(payload, offset), U32(payload, offset + 4), U32(payload, offset + 8)));
                    }
                    break;
                case DefinedName:
                    if (names.Count >= WorkbookNames.MaximumNames) throw Invalid("定义名称数量");
                    int namePosition = 9;
                    var definedName = ReadString(payload, ref namePosition, 255) ?? throw Invalid("定义名称");
                    names.Add(new(definedName, U32(payload, 5), U32(payload, 0), XlsbFormulaTokens(record.Data, namePosition)));
                    break;
            }
        }
        if (!began || !ended || sheets.Count == 0 || !sheets.Any(sheet => sheet.Visibility == WorksheetVisibility.Visible))
            throw Invalid("工作簿或可见工作表");
        var nameModels = ImmutableArray.CreateBuilder<WorkbookDefinedName>();
        var decodedNames = new HashSet<(Guid?, string)>();
        foreach (var name in names)
        {
            Guid? scope = name.Sheet < sheets.Count ? sheets[(int)name.Sheet].Id : null;
            if (name.Sheet != uint.MaxValue && scope is null || !WorkbookNames.ValidName(name.Name) || (name.Flags & 0x0e) != 0)
                continue;
            string? formula = BiffFormula.Read(name.Tokens.Span, default, SheetReference, index => NameReference(index, name.Sheet),
                definedName: true, xlsb: true);
            if (formula is null) continue;
            if (!decodedNames.Add(WorkbookNames.Key(scope, name.Name))) continue;
            var id = package.Identity("workbook:name:" + scope + ":" + name.Name);
            nameModels.Add(new(id, name.Name, scope, "=" + formula, (name.Flags & 1) != 0));
        }
        if (nameModels.Count != names.Count)
            notices.Add(Loss("XLSB-NAMES", "定义名称", "部分二进制名称仅随 XLSB 原包保留。"));

        var strings = ReadXlsbSharedStrings(package, workbookPart);
        var styles = ReadXlsbStyles(package, workbookPart, notices);
        var models = ImmutableArray.CreateBuilder<Worksheet>(sheets.Count);
        var layouts = ImmutableDictionary.CreateBuilder<Guid, XlsbWorksheetSource>();
        var drawingBudget = new WorksheetDrawingReadBudget();
        bool hasFormulas = false;
        int totalCells = 0;
        for (int index = 0; index < sheets.Count; index++)
        {
            var entry = sheets[index];
            var sheetModel = new Worksheet(entry.Id, entry.Name, ImmutableDictionary<CellAddress, Cell>.Empty)
            { Visibility = entry.Visibility };
            if (entry.Part is not { } part)
            {
                notices.Add(Loss("XLSB-SHEET-KIND", entry.Name, "专用工作表随原包保留，当前视图显示空白占位。"));
                models.Add(sheetModel with { Protection = new() });
                continue;
            }
            if (entry.Chart)
            {
                var drawing = ReadXlsbDrawing(package, part, index, drawingBudget, notices, chartSheet: true);
                if (drawing.Charts.Length == 1)
                    models.Add(sheetModel with { Kind = WorksheetKind.ChartSheet, Charts = drawing.Charts });
                else
                {
                    notices.Add(Loss("XLSB-CHART-SHEET", entry.Name, "图表工作表随原包保留。"));
                    models.Add(sheetModel with { Protection = new() });
                }
                continue;
            }
            var (sheet, layout, sheetFormulas) = ReadXlsbWorksheet(package, entry, sheetModel, strings, styles, index,
                drawingBudget, notices, SheetReference, nameIndex => NameReference(nameIndex, (uint)index), ref totalCells);
            models.Add(sheet);
            layouts.Add(entry.Id, layout);
            hasFormulas |= sheetFormulas;
        }
        if (reserved)
            notices.Add(new("XLSB-WRITE-RESERVATION", "工作簿", CompatibilityImpact.Limited, "含二进制写入保留设置的工作簿以只读方式打开。"));
        notices.Add(new("XLSB-VALUE-EDIT", "工作簿", CompatibilityImpact.Limited, "可把受支持的现有单元格值写回 XLSB。结构、样式及公式修改可使用兼容的另存格式。"));
        notices.Add(Loss("XLSB-REBUILD", "XLSB 记录", "另存其他格式会转换已读取的内容。未建模的 BIFF12 样式、关系、二进制记录及视图仅随 XLSB 原包保留。"));
        if (package.Related(workbookPart, "vbaProject") is not null)
            notices.Add(Loss("XLSB-VBA", "VBA 项目", "VBA 字节随 XLSB 保留，另存其他格式将移除项目。"));
        if (package.HasUnmodeledExternalRelationships)
            notices.Add(Loss("XLSB-EXTERNAL", "外部关系", "打开时保留离线数据。外部关系随 XLSB 原包保留。"));
        source = new(workbookPart, layouts.ToImmutable(), hasCalculation, hasFormulas, reserved);
        return new WorkbookDocument(package.Identity("document"), models.MoveToImmutable())
        {
            DateSystem = dateSystem, CalculationMode = mode, CalculationRevision = calculationRevision,
            ReferenceStyle = reference, PrecisionAsDisplayed = precision, Protection = protection, DefinedNames = nameModels.ToImmutable()
        };

        string? SheetReference(int index)
        {
            if ((uint)index >= externalSheets.Count) return null;
            var item = externalSheets[index];
            if (item.Book >= internalWorkbooks.Count || !internalWorkbooks[(int)item.Book] ||
                item.First >= sheets.Count || item.Last >= sheets.Count || item.First > item.Last) return null;
            return item.First == item.Last ? sheets[(int)item.First].Name : sheets[(int)item.First].Name + ":" + sheets[(int)item.Last].Name;
        }

        string? NameReference(int index, uint sheet)
        {
            if (index < 1 || index > names.Count) return null;
            var item = names[index - 1];
            if (!WorkbookNames.ValidName(item.Name) || (item.Flags & 0x0e) != 0) return null;
            if (item.Sheet == uint.MaxValue || item.Sheet == sheet) return item.Name;
            return item.Sheet < sheets.Count ? BiffFormula.QuoteSheet(sheets[(int)item.Sheet].Name) + item.Name : null;
        }
    }

    private static ReadOnlyMemory<byte> XlsbFormulaTokens(ReadOnlyMemory<byte> data, int offset)
    {
        uint length = U32(data.Span, offset);
        if (length > int.MaxValue || length > data.Length - offset - 8) throw Invalid("公式标记长度");
        var tokens = data.Slice(offset + 4, (int)length);
        uint extra = U32(data.Span, offset + 4 + (int)length);
        if (extra > data.Length - offset - 8 - (int)length) throw Invalid("公式附加数据");
        return tokens;
    }

    private static SpreadsheetProtectionKey? XlsbProtectionKey(ushort value) =>
        value == 0 ? null : new(LegacyHash: value.ToString("X4", CultureInfo.InvariantCulture));

    private static WorksheetDrawingContent ReadXlsbDrawing(PackageReader package, string part, int index,
        WorksheetDrawingReadBudget budget, ImmutableArray<CompatibilityNotice>.Builder notices, bool chartSheet)
    {
        var data = package.ReadEmbeddedPart(part, XlsbPartLimit);
        foreach (var record in XlsbRecords.Read(data, package.Cancellation))
        {
            if (record.Type != Drawing) continue;
            int cursor = 0;
            return ReadXlsbDrawing(package, part, index, budget, notices, chartSheet,
                ReadString(record.Data.Span, ref cursor, 255, nullable: true));
        }
        return WorksheetDrawingContent.Empty;
    }

    private static WorksheetDrawingContent ReadXlsbDrawing(PackageReader package, string part, int index,
        WorksheetDrawingReadBudget budget, ImmutableArray<CompatibilityNotice>.Builder notices, bool chartSheet, string? relationship)
    {
        if (relationship is null) return WorksheetDrawingContent.Empty;
        var projected = new XElement(S + "worksheet", new XElement(S + "drawing", new XAttribute(R + "id", relationship)));
        return ReadWorksheetDrawing(package, projected, part, index, budget, notices, chartSheet);
    }

    private sealed record XlsbSheetEntry(Guid Id, uint Number, string Name, WorksheetVisibility Visibility, string? Part, bool Chart);
    private sealed record XlsbName(string Name, uint Sheet, uint Flags, ReadOnlyMemory<byte> Tokens);
}
