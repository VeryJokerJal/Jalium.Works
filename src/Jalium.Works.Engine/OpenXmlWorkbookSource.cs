using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal sealed record WorkbookPackageLayout(
    ImmutableDictionary<Guid, WorksheetPackageLayout> Worksheets,
    int FormulaCount, bool ManualCalculation, bool HostCalculation, bool CanChangeFormulas, bool CanPreserveIdentity,
    string? StylesPart, bool CanChangeStyles, bool UnmodeledStyles, CompatibilityNotice? StructureReferenceBlock,
    string WorkbookPart, ImmutableHashSet<string> ReservedWorksheetParts, bool CanAppendWorksheets,
    bool CanReorderWorksheets, ImmutableDictionary<string, Guid> WorksheetIdentities)
{
    internal bool IsTransitional { get; init; }
    internal ImmutableDictionary<Guid, WorksheetCopySource> CopySources { get; init; } =
        ImmutableDictionary<Guid, WorksheetCopySource>.Empty;
    internal ImmutableArray<WorksheetRemovalDependency> WorksheetRemovalDependencies { get; init; } = [];
}

internal sealed record WorksheetPackageLayout(string Part, bool OrderedCoordinates,
    ImmutableHashSet<CellAddress> ProtectedCells, ImmutableHashSet<CellAddress> RichTextCells, ImmutableHashSet<CellAddress> UnsupportedRichTextCells,
    ImmutableArray<CellRange> ProtectedRanges, ImmutableHashSet<CellAddress> ModeledDynamicFormulas,
    ImmutableHashSet<CellAddress> ModeledDataTables, bool UnmodeledCells,
    bool OrderedColumnRanges, bool UnmodeledRowFilters, bool NativeAdvancedFilter, bool DefaultRowsHidden, bool CanUpdateManualVisibility,
    WorksheetStructureSource Structure, WorksheetSharedFormulas SharedFormulas, bool CanPatchPrintAreas, bool CanPatchPrintMedia,
    bool CanPatchRowBreaks, bool CanPatchColumnBreaks, bool CanPatchScenarios);

internal static partial class OpenXmlFormat
{
    private sealed class WorkbookPackageInspector(PackageReader package, string workbookPart, XElement workbook)
    {
        private readonly ImmutableDictionary<Guid, WorksheetPackageLayout>.Builder _sheets =
            ImmutableDictionary.CreateBuilder<Guid, WorksheetPackageLayout>();
        private readonly ImmutableDictionary<Guid, WorksheetCopySource>.Builder _copySources =
            ImmutableDictionary.CreateBuilder<Guid, WorksheetCopySource>();
        private bool _nativeFormulaGroups;
        private int _formulaCount;
        private string? _stylesPart;
        private bool _canChangeStyles = true, _unmodeledStyles;
        private CompatibilityNotice? _structureReferenceBlock;
        private HashSet<string>? _uniqueDrawings;

        internal void ReadStyles(string? part, XElement? styles)
        {
            _stylesPart = part;
            if (part is null)
            {
                _canChangeStyles = !package.RelationshipTypes(workbookPart).Contains("styles", StringComparer.Ordinal);
                _unmodeledStyles = !_canChangeStyles;
                return;
            }
            _canChangeStyles = styles is not null && CanExtendWorkbookStyles(styles, workbook.Name.Namespace) &&
                package.RelatedParts(workbookPart, "styles").Count() == 1;
            _unmodeledStyles = !_canChangeStyles || styles!.DescendantsAndSelf().Any(element =>
                element.Name.Namespace != styles.Name.Namespace || element.Name.LocalName is "extLst" or "tableStyle" ||
                element.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration && attribute.Name.Namespace != XNamespace.None &&
                    attribute.Name.LocalName != "Ignorable"));
        }

        internal WorkbookPackageLayout Layout()
        {
            var calc = Child(workbook, "calcPr");
            bool manual = Attr(calc, "calcMode") == "manual";
            var chains = package.RelatedParts(workbookPart, "calcChain").Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
            bool canChangeFormulas = chains.Length == 0 || chains is [var chain] && package.CanDetachPart(workbookPart, chain, "calcChain");
            var sheets = _sheets.ToImmutable();
            var ownedParts = sheets.Values.SelectMany(sheet => sheet.Structure.ChartParts
                .Concat(sheet.Structure.DrawingPart is { } drawing ? [drawing] : [])
                .Concat(sheet.Structure.Tables.Values));
            if (ownedParts.GroupBy(part => part, StringComparer.OrdinalIgnoreCase).Any(parts => parts.Count() > 1))
                _structureReferenceBlock ??= WorkbookStructureSave.BlockReference(workbookPart, "多个工作表共享同一绘图、图表或表格部件。");
            var sheetIds = new HashSet<uint>();
            var definitions = Items(Child(workbook, "sheets"), "sheet").ToArray();
            bool canAppend = definitions.All(sheet =>
                uint.TryParse(Attr(sheet, "sheetId"), NumberStyles.None, CultureInfo.InvariantCulture, out uint id) &&
                id > 0 && sheetIds.Add(id));
            bool canReorder = canAppend && Items(Child(workbook, "definedNames"), "definedName").All(name =>
                Attr(name, "localSheetId") is not { } scope ||
                uint.TryParse(scope, NumberStyles.None, CultureInfo.InvariantCulture, out uint index) && index < definitions.Length);
            return new(sheets, _formulaCount, manual,
                _nativeFormulaGroups || Attr(calc, "iterate") is "1" or "true",
                canChangeFormulas, package.IdentityPart is null || package.IdentityIsReadable,
                _stylesPart, _canChangeStyles, _unmodeledStyles,
                _structureReferenceBlock ?? WorkbookStructureReferenceBlock(workbook, workbookPart),
                workbookPart, package.PartNames.Where(path => WorkbookWorksheetAppend.PartName(path).StartsWith(
                    WorkbookWorksheetAppend.PartPrefix, StringComparison.OrdinalIgnoreCase)).ToImmutableHashSet(StringComparer.OrdinalIgnoreCase), canAppend,
                canReorder, package.TrackedIdentities)
            {
                IsTransitional = workbook.Name.Namespace == S,
                CopySources = _copySources.ToImmutable(),
                WorksheetRemovalDependencies = ReadWorksheetRemovalDependencies(package, workbookPart, workbook, _copySources.ToImmutable())
            };
        }

        internal void ReadChartSheet(Guid id, string part) =>
            _copySources.Add(id, ReadWorksheetCopySource(package, part, chart: true, formulas: 0));

        internal void ReadSheet(Guid id, string part, XElement sheet, Worksheet modeled, IReadOnlySet<int> richStrings,
            ImmutableHashSet<CellAddress> unsupportedRichText, IReadOnlySet<CellAddress> readableDynamicFormulas,
            ImmutableArray<WorksheetDataTable> dataTables, bool canPatchScenarios, bool unmodeledRowFilters,
            WorksheetSharedFormulas sharedFormulas,
            bool canPatchPrintAreas)
        {
            var data = sheet.Elements(sheet.Name.Namespace + "sheetData").Take(2).ToArray();
            bool ordered = data.Length == 1 && sheet.Name == workbook.Name.Namespace + "worksheet";
            var protectedCells = ImmutableHashSet.CreateBuilder<CellAddress>();
            var richText = ImmutableHashSet.CreateBuilder<CellAddress>();
            var ranges = ImmutableArray.CreateBuilder<CellRange>();
            var modeledDynamic = ImmutableHashSet.CreateBuilder<CellAddress>();
            var readableDataTables = dataTables.Select(table => table.Output.Start).ToHashSet();
            var modeledDataTables = ImmutableHashSet.CreateBuilder<CellAddress>();
            bool unmodeledCells = false;
            int lastRow = -1, lastNativeColumn = -1;
            int beforeFormulas = _formulaCount;
            foreach (var row in data.SelectMany(item => item.Elements()))
            {
                package.CheckCancellation();
                int rowIndex = Integer(Attr(row, "r")) - 1;
                if (row.Name != sheet.Name.Namespace + "row" || rowIndex <= lastRow || rowIndex >= CellAddress.RowCount)
                    ordered = false;
                lastRow = rowIndex;
                int lastColumn = -1;
                foreach (var cell in Items(row, "c"))
                {
                    if (cell.Name.Namespace != sheet.Name.Namespace || !CellAddress.TryParse(Attr(cell, "r") ?? "", out var address) ||
                        address.Row != rowIndex || address.Column <= lastColumn)
                    {
                        ordered = false;
                        continue;
                    }
                    lastColumn = address.Column;
                    lastNativeColumn = Math.Max(lastNativeColumn, lastColumn);
                    string? type = Attr(cell, "t");
                    var formula = Child(cell, "f");
                    if (formula is not null) _formulaCount++;
                    bool shared = sharedFormulas.Members.TryGetValue(address, out uint group) && IsSharedFormulaCell(cell, group);
                    bool protectedCell = !shared && !IsSimplePackageCell(cell);
                    if (protectedCell) protectedCells.Add(address);
                    if (formula is not null && !shared && !IsSimpleFormula(formula))
                    {
                        if (readableDataTables.Contains(address) && IsNativeDataTableAnchor(cell, formula))
                            modeledDataTables.Add(address);
                        else _nativeFormulaGroups = true;
                        if (readableDynamicFormulas.Contains(address) && HasOnlyAttributes(cell, "r", "s", "t", "cm") &&
                            HasOnlyAttributes(formula, "t", "ref") && !formula.HasElements &&
                            cell.Elements().All(child => child == formula || child.Name == cell.Name.Namespace + "v" &&
                                !child.HasAttributes && !child.HasElements))
                            modeledDynamic.Add(address);
                        if (Attr(formula, "ref") is { } band && WorksheetPrintSettings.TryParseArea(band, out var range))
                        {
                            if (ranges.Count < 32_768) ranges.Add(range);
                            else ordered = false;
                        }
                    }
                    if (formula is not null && protectedCell && !modeledDataTables.Contains(address)) _nativeFormulaGroups = true;
                    if (_structureReferenceBlock is null && formula is not null &&
                        (protectedCell || (shared ? sharedFormulas.Groups[group].Anchor == address : true) &&
                            !WorkbookReferences.CanRemapNativeStructureFormula(formula.Value)))
                        _structureReferenceBlock = WorkbookStructureSave.BlockReference(part,
                            "源单元格包含无法解析的共享公式、数组公式、三维引用或其他需要保留坐标的公式。");
                    if (protectedCell && !modeledDynamic.Contains(address) && !modeledDataTables.Contains(address) &&
                        !(formula is null && modeled.Cells.GetValueOrDefault(address)?.RichValue is not null &&
                            HasOnlyAttributes(cell, "r", "s", "t", "vm") && cell.Elements().Count() <= 1 &&
                            cell.Elements().All(child => child.Name == cell.Name.Namespace + "v" && !child.HasAttributes && !child.HasElements)) &&
                        !(formula is not null && HasOnlyAttributes(cell, "r", "s", "t") && TryLegacyArray(cell, formula, address, out _)))
                        unmodeledCells = true;
                    if (type == "inlineStr" && Child(cell, "is") is { } text && HasRichString(text) ||
                        type == "s" && int.TryParse(Child(cell, "v")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int index) &&
                            richStrings.Contains(index))
                        richText.Add(address);
                }
            }
            _nativeFormulaGroups |= !ordered;
            if (!ordered)
                _structureReferenceBlock ??= WorkbookStructureSave.BlockReference(part, "源工作表的单元格坐标无法确定。");
            var manualParts = package.RelatedParts(part, OutlineManualVisibilityRelationship).Take(2).ToArray();
            var structure = ReadWorksheetStructure(package, part, sheet, modeled.Tables, lastRow, lastNativeColumn, manualParts,
                canPatchScenarios, _uniqueDrawings ??= package.UniqueRelatedParts("drawing"), ref _structureReferenceBlock);
            _sheets.Add(id, new(part, ordered, protectedCells.ToImmutable(), richText.ToImmutable(), unsupportedRichText, ranges.ToImmutable(),
                modeledDynamic.ToImmutable(), modeledDataTables.ToImmutable(), unmodeledCells, OrderedNativeColumnRanges(sheet), unmodeledRowFilters,
                Child(sheet, "autoFilter") is null && Child(sheet, "sheetPr") is { } properties && Flag(properties, "filterMode"),
                Child(sheet, "sheetFormatPr") is { } format && Flag(format, "zeroHeight"),
                manualParts.Length == 0 || manualParts is [var state] && package.TryXml(state)?.Name == OutlineVisibility + "manualVisibility",
                structure, sharedFormulas, canPatchPrintAreas, CanPatchWorksheetPaper(sheet),
                CanPatchWorksheetBreaks(sheet, rows: true), CanPatchWorksheetBreaks(sheet, rows: false), canPatchScenarios));
            _copySources.Add(id, ReadWorksheetCopySource(package, part, chart: false, _formulaCount - beforeFormulas));
        }
    }

    private static bool HasRichString(XElement value) =>
        value.Elements().Any(item => item.Name != value.Name.Namespace + "t");

    private static bool IsSimpleFormula(XElement formula) =>
        !formula.HasAttributes && !formula.HasElements && formula.Value.Length > 0;

    private static bool IsSimplePackageCell(XElement cell)
    {
        if (!HasOnlyAttributes(cell, "r", "s", "t") ||
            Attr(cell, "t") is not (null or "n" or "b" or "e" or "s" or "str" or "inlineStr" or "d"))
            return false;
        int count = 0;
        foreach (var child in cell.Elements())
        {
            if (++count > 2 || child.Name.Namespace != cell.Name.Namespace) return false;
            switch (child.Name.LocalName)
            {
                case "f" when IsSimpleFormula(child):
                case "v" when !child.HasAttributes && !child.HasElements:
                case "is":
                    break;
                default:
                    return false;
            }
        }
        // The cell store expects exactly one value representation, with an optional leading scalar formula.
        return count < 2 || cell.Elements().First().Name.LocalName == "f" && cell.Elements().Last().Name.LocalName == "v";
    }
}
