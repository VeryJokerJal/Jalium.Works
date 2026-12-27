using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string SheetMime = "application/vnd.openxmlformats-officedocument.spreadsheetml.";

    private static WorkbookDocument ReadWorkbook(PackageReader package, string part, XElement main,
        ImmutableArray<CompatibilityNotice>.Builder notices, DocumentFormat packageFormat = DocumentFormat.Xlsx,
        WorkbookPackageInspector? inspector = null)
    {
        if (inspector is not null) package.TrackIdentities(WorkbookWorksheetTabsEdit.IsWorksheetIdentity);
        var macroBytes = ReadWorkbookVba(package, part, packageFormat, notices);
        bool bindsVba = !macroBytes.IsEmpty;
        var vbaBindings = ImmutableDictionary.CreateBuilder<Guid, WorkbookVbaSheet>();
        if (main.Elements().Any(element => element.Name.LocalName is not ("sheets" or "definedNames" or "bookViews" or "fileVersion" or "workbookPr" or "workbookProtection" or "calcPr" or "pivotCaches" or "externalReferences") &&
            (element.Name.LocalName != "extLst" || element.Elements().Any(extension =>
                !IsLegacyFormulaExtension(extension) && !IsWorkbookDataConnectionExtension(extension) &&
                !IsWorkbookDelimitedImportExtension(extension) && !IsWorkbookSlicerExtension(extension) &&
                !IsSupplementalSlicerExtension(extension)))))
            notices.Add(Loss("XLS-METADATA", part, "外部数据、保护或其他高级工作簿属性仅随原文件保留。"));
        var dateSystem = Attr(Child(main, "workbookPr"), "date1904") is "1" or "true"
            ? WorkbookDateSystem.Excel1904 : WorkbookDateSystem.Excel1900;
        var (calculationMode, calculationRevision, precisionAsDisplayed) = ReadWorkbookCalculationProperties(main);
        var stylePart = package.Related(part, "styles");
        var styleDocument = stylePart is null ? null : package.TryXml(stylePart);
        inspector?.ReadStyles(stylePart, styleDocument);
        var themePart = package.Related(part, "theme");
        var theme = themePart is null ? null : package.TryXml(themePart);
        var palette = new WorkbookColors(theme, styleDocument);
        var fontTheme = ReadWorkbookFontTheme(theme);
        var gridFont = ReadWorkbookGridFont(styleDocument, fontTheme);
        var styles = ReadCellStyles(styleDocument, gridFont, fontTheme, palette, stylePart ?? part, notices, out var namedStyles, out var formatsById);
        if (styles.Length > 0 && styles[0]?.Locked == false)
            notices.Add(Loss("XLS-DEFAULT-PROTECTION", stylePart ?? part, "默认未锁定样式仅应用于显式单元格，空白位置在保护模式下保持锁定。"));
        var differentialFormats = Child(styleDocument, "dxfs");
        var differential = ReadDifferentialFormats(differentialFormats, palette);
        var filterContext = new FilterImportContext(palette, differentialFormats, dateSystem);
        var sharedPart = package.Related(part, "sharedStrings");
        var stringItems = sharedPart is not null && package.TryXml(sharedPart) is { } table ? Items(table, "si").ToArray() : [];
        var strings = new string[stringItems.Length];
        var sharedRichText = new Dictionary<int, WorksheetRichText>();
        var richStrings = new HashSet<int>();
        var unsupportedStrings = new HashSet<int>();
        for (int index = 0; index < stringItems.Length; index++)
        {
            package.CheckCancellation();
            var item = stringItems[index];
            if (HasRichString(item)) richStrings.Add(index);
            var rich = ReadWorksheetRichText(item, out bool limited);
            if (rich is not null) sharedRichText.Add(index, rich);
            if (limited) unsupportedStrings.Add(index);
            strings[index] = rich?.PlainText ?? SpreadsheetText(item);
        }
        var metadataPart = package.Related(part, "sheetMetadata");
        var metadata = metadataPart is null ? null : package.TryXml(metadataPart);
        var dynamicMetadata = ReadDynamicArrayMetadata(metadata);
        var richValues = new RichValueReader(package, part, metadata);
        var callableNames = WorkbookCalculation.PotentialCallableNames(
            Items(Child(main, "definedNames"), "definedName").Select(item => (Attr(item, "name") ?? "", item.Value)));
        if (package.RelationshipTypes(part).Any(type => type is not ("worksheet" or "chartsheet" or "styles" or "sharedStrings" or "theme" or "sheetMetadata" or "pivotCacheDefinition" or "externalLink" or "person" or "vbaProject"
            or "rdRichValue" or "rdRichValueStructure" or "rdRichValueTypes" or "richValueRel"))
            || dynamicMetadata.HasUnsupportedMetadata || metadataPart is not null && metadata is null)
            notices.Add(Loss("XLS-RELATIONS", part, "计算链、数据模型或其他扩展部件需要在源文件中保留。"));

        var sheets = ImmutableArray.CreateBuilder<Worksheet>();
        var sheetParts = new List<string>();
        var advancedFilterMarks = new List<(string Part, bool InPlace)>();
        var sparklineExtensions = new List<KeyValuePair<string, XElement>?>();
        var scopes = new List<Guid?>();
        var selectedTabs = ImmutableArray.CreateBuilder<Guid>();
        var workbookWindows = new WorkbookWindowsReader(package, main, part, notices);
        var printNames = Items(Child(main, "definedNames"), "definedName")
            .Where(name => IsWorksheetPrintName(Attr(name, "name"))).ToLookup(name => Integer(Attr(name, "localSheetId"), -1));
        var tableNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var explicitManualRows = new Dictionary<Guid, ImmutableArray<int>>();
        var noteBudget = new NoteReadBudget();
        var commentPeople = ReadWorkbookCommentPeople(package, part, notices);
        var commentBudget = new WorksheetCommentRules.Budget();
        var drawingBudget = new WorksheetDrawingReadBudget();
        var embeddedBudget = new EmbeddedBudget();
        var pivotCharts = new PivotChartImport();
        long sharedFormulaCharacters = PackageReader.MaximumPatchedPartBytes;
        int totalArrays = 0, totalArrayCells = 0;
        int totalDataTables = 0, totalDataTableCells = 0, totalScenarios = 0;
        foreach (var item in Items(Child(main, "sheets"), "sheet"))
        {
            package.CheckCancellation();
            int firstNotice = notices.Count;
            var id = RelationshipId(item);
            var chartSheetPart = id is null ? null : package.Related(part, "chartsheet", id);
            var sheetPart = chartSheetPart ?? (id is null ? null : package.Related(part, "worksheet", id));
            if (sheetPart is null)
            {
                notices.Add(Loss("XLS-SHEET-KIND", part, "存在当前编辑器无法显示的工作表类型。"));
                scopes.Add(null);
                continue;
            }
            var sheet = package.Xml(sheetPart);
            if (chartSheetPart is not null)
            {
                var chartSheet = ReadChartSheet(package, item, sheet, chartSheetPart, sheets.Count, drawingBudget, palette, notices, bindsVba, pivotCharts, out bool selected);
                sheets.Add(chartSheet);
                inspector?.ReadChartSheet(chartSheet.Id, sheetPart);
                if (bindsVba) vbaBindings.Add(chartSheet.Id, new(chartSheet.Kind, Attr(Child(sheet, "sheetPr"), "codeName")));
                workbookWindows.ReadWorksheet(sheet, chartSheet, sheetPart, notices);
                if (selected && chartSheet.IsVisible) selectedTabs.Add(chartSheet.Id);
                if (printNames[scopes.Count].Any())
                    notices.Add(Loss("XLS-CHARTSHEET-PRINT-NAME", chartSheetPart, "独立图表的打印区域或重复标题需要在源文件中保留。"));
                scopes.Add(chartSheet.Id);
                sheetParts.Add(chartSheetPart);
                advancedFilterMarks.Add((chartSheetPart, false));
                sparklineExtensions.Add(null);
                continue;
            }
            var extensions = Items(Child(sheet, "extLst"), "ext").ToArray();
            if (sheet.Elements().Any(el => el.Name.LocalName is not
                ("sheetPr" or "dimension" or "sheetViews" or "sheetFormatPr" or "cols" or "sheetData" or "sheetProtection" or "protectedRanges" or "printOptions" or "pageMargins" or "pageSetup" or "headerFooter" or "rowBreaks" or "colBreaks" or "dataValidations" or "mergeCells" or "conditionalFormatting" or "autoFilter" or "sortState" or "tableParts" or "drawing" or "legacyDrawing" or "legacyDrawingHF" or "extLst"))
                || extensions.Any(element => !IsSparklineExtension(element) && !IsValidationExtension(element) &&
                    !IsConditionalFormatExtension(element) && !IsWorksheetPaperExtension(element) && !IsSheetSlicerExtension(element)) ||
                extensions.Count(IsSparklineExtension) > 1 || extensions.Count(IsValidationExtension) > 1 ||
                extensions.Count(IsConditionalFormatExtension) > 1
                || Child(sheet, "sheetPr") is { } properties && (properties.Elements().Any(item => item.Name.LocalName is not ("pageSetUpPr" or "outlinePr" or "tabColor")) ||
                    !HasOnlyAttributes(properties, bindsVba ? ["filterMode", "codeName"] : ["filterMode"]))
                || Items(Child(sheet, "sheetData"), "row").Any(row => row.Attributes().Any(at => at.Name.LocalName is not ("r" or "spans" or "hidden" or "ht" or "customHeight" or "outlineLevel" or "collapsed")))
                || Child(sheet, "sheetFormatPr") is { } format && !HasOnlyAttributes(format, "defaultRowHeight", "baseColWidth", "customHeight", "dyDescent", "outlineLevelRow", "outlineLevelCol"))
                notices.Add(Loss("XLS-SHEET-DESIGN", sheetPart, "列宽、筛选、绘图或隐藏状态的高级设置需要在源文件中保留。"));
            var view = PrimarySheetView(sheet);
            var pane = ReadWorksheetPane(view, sheetPart, notices, out var splitView);
            var dynamicCaches = ReadDynamicArrayCaches(package, sheet, dynamicMetadata.CellIndexes, callableNames);
            var sharedFormulas = ReadSharedFormulas(package, sheet, callableNames, ref sharedFormulaCharacters);
            var sharedReaders = sharedFormulas.Groups.ToDictionary(item => item.Key, item =>
                WorkbookReferences.PrepareSharedFormula("=" + WorkbookReferences.FutureFunctions(item.Value.NativeFormula, toOpenXml: false)));
            var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
            Dictionary<CellAddress, FormulaValue>? projectedValues = calculationMode == WorkbookCalculationMode.Manual &&
                dynamicCaches.Anchors.Count > 0 ? [] : null;
            var unsupportedRichText = ImmutableHashSet.CreateBuilder<CellAddress>();
            var legacyRanges = new List<CellRange>();
            var dataTables = new List<WorksheetDataTable>();
            var hiddenRows = new SortedSet<int>();
            var rowHeights = ImmutableDictionary.CreateBuilder<int, double>();
            var automaticHeights = ImmutableDictionary.CreateBuilder<int, double>();
            double? defaultHeight = ReadRowHeight(Child(sheet, "sheetFormatPr"), "defaultRowHeight", sheetPart, notices);
            int nextRow = 0;
            foreach (var row in Items(Child(sheet, "sheetData"), "row"))
            {
                package.CheckCancellation();
                int rowIndex = Integer(Attr(row, "r"), nextRow + 1) - 1;
                nextRow = rowIndex + 1;
                if (rowIndex is >= 0 and < CellAddress.RowCount && Attr(row, "hidden") is "1" or "true")
                    hiddenRows.Add(rowIndex);
                if (rowIndex is >= 0 and < CellAddress.RowCount && ReadRowHeight(row, "ht", sheetPart, notices) is { } height)
                {
                    if (rowHeights.Count + automaticHeights.Count >= WorksheetGridLayout.MaximumRowHeights)
                        throw new InvalidDataException("工作表行高超出预算。");
                    if (Attr(row, "customHeight") is "1" or "true") rowHeights[rowIndex] = height;
                    else automaticHeights[rowIndex] = height;
                }
                int column = 0;
                foreach (var cell in Items(row, "c"))
                {
                    var address = Attr(cell, "r") is { } cellReference && CellAddress.TryParse(cellReference, out var parsed)
                        ? parsed : new CellAddress(rowIndex, column);
                    if (!address.IsValid || cells.Count >= DocumentValidation.MaximumCells)
                        throw new InvalidDataException("工作表超出单元格地址或数量预算。");
                    column = address.Column + 1;
                    int styleIndex = Integer(Attr(cell, "s"));
                    CellStyle? style = styleIndex >= 0 && styleIndex < styles.Length ? styles[styleIndex] : null;
                    string? value = Child(cell, "v")?.Value;
                    string? type = Attr(cell, "t");
                    var formula = Child(cell, "f");
                    Cell? data;
                    if (sharedFormulas.Members.TryGetValue(address, out uint shared) && IsSharedFormulaCell(cell, shared))
                    {
                        var anchor = sharedFormulas.Groups[shared].Anchor;
                        string expanded = sharedReaders[shared](address.Row - anchor.Row, address.Column - anchor.Column);
                        var (cachedValue, cachedKind) = ReadFormulaCache(value, type, strings);
                        data = new Cell(expanded, Style: style, ImportedCache: cachedValue) { ImportedCacheKind = cachedKind };
                    }
                    else if (formula is null && dynamicCaches.Destinations.Contains(address))
                    {
                        if (projectedValues is not null && ReadFormulaCache(value, type, strings) is ({ } projected, { } projectedKind))
                            projectedValues[address] = FormulaValue.FromCell(new(projected, projectedKind));
                        data = style is null ? null : new Cell("", Style: style);
                    }
                    else if (formula is not null && Attr(formula, "t") == "dataTable")
                    {
                        if (ReadDataTableDefinition(package, cell, formula, address, sheets.Count) is { } simulation &&
                            dataTables.Count < WorkbookLegacyArrays.MaximumArrays)
                            dataTables.Add(simulation);
                        else notices.Add(Loss("XLS-DATA-TABLE", sheetPart, "部分模拟运算表仅显示源文件缓存，原始范围与输入保留在源文件中。"));
                        var (cached, kind) = ReadFormulaCache(value, type, strings);
                        data = cached is not null ? new Cell(cached, kind ?? CellValueKind.Auto, style) :
                            style is not null ? new Cell("", Style: style) : null;
                    }
                    else if (formula is not null && formula.Value.Length != 0)
                    {
                        if (TryLegacyArray(cell, formula, address, out var fixedArea)) legacyRanges.Add(fixedArea);
                        else if (formula.HasAttributes && !dynamicCaches.Anchors.ContainsKey(address))
                            notices.Add(Loss("XLS-FORMULA-KIND", sheetPart, "数组、共享或数据表公式的特殊范围标记无法保留。"));
                        var (cachedValue, cachedKind) = ReadFormulaCache(value, type, strings);
                        data = new Cell("=" + WorkbookReferences.FutureFunctions(formula.Value, toOpenXml: false), Style: style, ImportedCache: cachedValue)
                            { ImportedCacheKind = cachedKind };
                    }
                    else
                    {
                        if (formula is not null)
                            notices.Add(Loss("XLS-SHARED-FORMULA", sheetPart, "部分共享公式仅显示源文件缓存值。"));
                        data = type switch
                        {
                            "s" when int.TryParse(value, out var index) && index >= 0 && index < strings.Length => SharedText(index),
                            "s" => throw new InvalidDataException("共享字符串索引无效。"),
                            "inlineStr" => InlineText(Child(cell, "is")),
                            "str" => new Cell(DecodeSpreadsheetString(value ?? ""), CellValueKind.Text, style),
                            "d" => new Cell(value ?? "", CellValueKind.Text, style),
                            "b" => new Cell(value == "1" ? "TRUE" : "FALSE", CellValueKind.Boolean, style),
                            "e" => new Cell(value ?? "#VALUE!", CellValueKind.Error, style),
                            _ when value is { Length: > 0 } => new Cell(value, CellValueKind.Number, style),
                            _ when style is not null => new Cell("", Style: style),
                            _ => null
                        };
                    }
                    if (Attr(cell, "vm") is { } vm)
                        data = richValues.Read(vm, data, style, formula is null && !dynamicCaches.Destinations.Contains(address));
                    if (data is not null && !cells.TryAdd(address, data))
                        throw new InvalidDataException("工作表包含重复的单元格地址。");

                    Cell SharedText(int index)
                    {
                        if (unsupportedStrings.Contains(index)) unsupportedRichText.Add(address);
                        return new(strings[index], CellValueKind.Text, style) { RichText = sharedRichText.GetValueOrDefault(index) };
                    }

                    Cell InlineText(XElement? contents)
                    {
                        var rich = ReadWorksheetRichText(contents, out bool limited);
                        if (limited) unsupportedRichText.Add(address);
                        return new(rich?.PlainText ?? SpreadsheetText(contents), CellValueKind.Text, style) { RichText = rich };
                    }
                }
            }
            if (projectedValues is not null)
                foreach (var (address, range) in dynamicCaches.Anchors)
                {
                    if (cells.GetValueOrDefault(address) is not { IsFormula: true } anchor) continue;
                    var cached = ImmutableArray.CreateBuilder<FormulaValue>(checked((int)range.Count));
                    cached.Add(anchor.ImportedCache is { } value
                        ? FormulaValue.FromCell(new(value, anchor.ImportedCacheKind ?? CellValueKind.Auto)) : FormulaValue.Blank);
                    for (int r = range.Top; r <= range.Bottom; r++)
                    for (int column = r == range.Top ? range.Left + 1 : range.Left; column <= range.Right; column++)
                        cached.Add(projectedValues.GetValueOrDefault(new(r, column)));
                    cells[address] = anchor with
                    {
                        ImportedArrayCache = new(range.Bottom - range.Top + 1, range.Right - range.Left + 1, cached.MoveToImmutable())
                    };
                }
            var sheetId = package.Identity($"sheet:{sheets.Count}");
            if (unsupportedRichText.Count > 0)
                notices.Add(Loss("XLS-RICH-TEXT-STYLE", sheetPart, "部分注音、罕用字符效果或扩展片段随源工作簿保留。"));
            var outline = ReadWorksheetOutline(package, sheet, sheetPart, hiddenRows, notices);
            if (!outline.VerifiedManualRows.IsEmpty) explicitManualRows[sheetId] = outline.VerifiedManualRows;
            var merges = ReadMerges(package, Child(sheet, "mergeCells"), sheets.Count, sheetPart, notices);
            var nativeTables = ReadTableParts(package, sheet, sheetPart, sheets.Count, merges, tableNames, filterContext, notices);
            var legacyArrays = ReadLegacyArrays(package, sheetPart, sheets.Count, cells, legacyRanges, merges, nativeTables,
                ref totalArrays, ref totalArrayCells, notices);
            var modeledDataTables = ReadDataTableResults(package, sheetPart, dataTables, cells, merges, nativeTables,
                legacyArrays, dynamicCaches.Anchors.Values, ref totalDataTables, ref totalDataTableCells, notices);
            string sheetName = Attr(item, "name") ?? $"Sheet{sheets.Count + 1}";
            var embedded = ReadEmbeddedObjects(package, sheet, sheetPart, sheetId, sheetName, embeddedBudget, notices);
            var worksheetDrawing = ReadWorksheetDrawing(package, sheet, sheetPart, sheets.Count, drawingBudget, notices,
                pivotCharts: pivotCharts, embedded: embedded);
            var nativeFilter = Child(sheet, "autoFilter");
            var modeledFilter = ReadWorksheetFilter(nativeFilter, filterContext, sheetPart, notices);
            var annotations = ReadWorksheetAnnotations(package, sheet, sheetPart, sheets.Count, commentPeople, noteBudget, commentBudget, notices);
            string? state = Attr(item, "state");
            var tab = Child(Child(sheet, "sheetPr"), "tabColor");
            string? tabColor = palette.Resolve(tab);
            if (state is not (null or "visible" or "hidden" or "veryHidden") ||
                tab is not null && tabColor is null && !WorkbookColors.IsAutomatic(tab))
                notices.Add(Loss("XLS-SHEET-TAB", sheetPart, "部分工作表标签颜色或可见状态无法读取。"));
            var scenarios = ReadWorksheetScenarios(package, sheet, sheets.Count, sheetPart, ref totalScenarios, notices, out bool canPatchScenarios);
            var modeledSheet = new Worksheet(sheetId, sheetName, cells.ToImmutable())
            {
                Visibility = state switch { "hidden" => WorksheetVisibility.Hidden, "veryHidden" => WorksheetVisibility.VeryHidden, _ => WorksheetVisibility.Visible },
                TabColor = tabColor,
                FrozenPane = pane,
                SplitView = splitView,
                Viewport = ReadSheetViewport(view, pane, splitView, chart: false),
                RightToLeft = view is not null && Flag(view, "rightToLeft"),
                Protection = ReadWorksheetProtection(Child(sheet, "sheetProtection"), sheetPart, notices),
                EditableRanges = ReadEditableRanges(Child(sheet, "protectedRanges"), sheetPart, notices),
                AutoFilter = modeledFilter,
                SortState = ReadWorksheetSort(Child(sheet, "sortState") ?? Child(nativeFilter, "sortState"), filterContext,
                    modeledFilter?.Range, sheetPart, notices),
                PrintSettings = ReadWorksheetPrinting(package, sheet, sheetName, printNames[scopes.Count], sheetPart, notices),
                ManuallyHiddenRows = outline.ManualRows,
                ManuallyHiddenColumns = outline.ManualColumns,
                Outline = outline.Outline,
                Validations = ReadValidations(package, Child(sheet, "dataValidations"),
                    extensions.FirstOrDefault(IsValidationExtension)?.Elements().FirstOrDefault(), sheets.Count, sheetPart, notices),
                Merges = merges,
                Tables = nativeTables,
                ArrayFormulas = legacyArrays,
                DataTables = modeledDataTables,
                ScenarioSet = scenarios,
                Charts = worksheetDrawing.Charts,
                Drawings = worksheetDrawing.Drawings,
                DrawingPassthrough = worksheetDrawing.Passthrough,
                EmbeddedObjects = embedded,
                Notes = annotations.Notes, CommentThreads = annotations.Threads,
                DefaultRowHeight = defaultHeight, RowHeights = rowHeights.ToImmutable(), ColumnWidths = outline.ColumnWidths,
                AutomaticRowHeights = automaticHeights.Count > 0 ? automaticHeights.ToImmutable() : null,
                ConditionalFormats = ReadConditionalFormats(package, Items(sheet, "conditionalFormatting"),
                    extensions.FirstOrDefault(IsConditionalFormatExtension)?.Elements().FirstOrDefault(),
                    differential, palette, sheets.Count, sheetPart, notices)
            };
            if (!WorksheetFilters.FitsBudget(modeledSheet))
            {
                notices.Add(Loss("XLS-AUTOFILTER", sheetPart, "表格和工作表筛选的合计范围超出计算预算。原文件保留筛选设置。"));
                modeledSheet = modeledSheet with { AutoFilter = null,
                    Tables = [.. nativeTables.Select(table => table with { FilterColumns = [] })] };
            }
            sheets.Add(modeledSheet);
            inspector?.ReadSheet(sheetId, sheetPart, sheet, modeledSheet, richStrings, unsupportedRichText.ToImmutable(), dynamicCaches.Anchors.Keys.ToHashSet(),
                modeledDataTables, canPatchScenarios,
                notices.Skip(firstNotice).Any(notice => notice.Code == "XLS-AUTOFILTER"), sharedFormulas,
                CanPatchWorksheetPrintAreas(main, printNames[scopes.Count], sheetName));
            if (bindsVba) vbaBindings.Add(sheetId, new(modeledSheet.Kind, Attr(Child(sheet, "sheetPr"), "codeName")));
            workbookWindows.ReadWorksheet(sheet, modeledSheet, sheetPart, notices);
            if (view is not null && Flag(view, "tabSelected") && modeledSheet.IsVisible) selectedTabs.Add(sheetId);
            scopes.Add(sheetId);
            sheetParts.Add(sheetPart);
            advancedFilterMarks.Add((sheetPart, Child(sheet, "autoFilter") is null && Child(sheet, "sheetPr") is { } propertiesWithFilter &&
                Flag(propertiesWithFilter, "filterMode")));
            sparklineExtensions.Add(extensions.FirstOrDefault(IsSparklineExtension)?.Elements().FirstOrDefault() is { } groups
                ? new KeyValuePair<string, XElement>(sheetPart, groups) : null);
        }
        if (sheets.Count == 0)
            throw new NotSupportedException("工作簿没有可读取的工作表。");
        if (richValues.HasUnsupported)
            notices.Add(Loss("XLS-RICHVALUE-PRESERVE", "丰富数据", "部分类型规则、嵌套值、图片或服务信息仅随原包保留。可用的本地字段及显示值仍可查看。"));
        var withSparklines = ReadSparklines(package, part, sheets.ToImmutable(), sparklineExtensions, notices);
        var slicers = ReadNativeSlicers(package, part, main, withSparklines, sheetParts, scopes, notices);
        var withPivots = ReadPivotTables(package, part, main, withSparklines, sheetParts, notices, formatsById, dateSystem, slicers, pivotCharts);
        WorkbookVbaProject? project = bindsVba
            ? new(macroBytes, Attr(Child(main, "workbookPr"), "codeName"), vbaBindings.ToImmutable()) : null;
        if (project is not null)
        {
            if (!project.HasValidBindings() || scopes.Any(scope => scope is null))
            {
                notices.Add(Loss("XLS-VBA-BINDINGS", part, "部分 VBA 文档模块所依赖的工作表无法映射。完整 VBA 项目随原件保留。"));
                project = null;
            }
            else
                notices.Add(new("XLS-VBA", part, CompatibilityImpact.Information, "VBA 项目以文件数据保留。宏执行需使用支持 VBA 的宿主。"));
        }
        var workbook = new WorkbookDocument(package.Identity("document"), withPivots)
        {
            VbaProject = project,
            CalculationMode = calculationMode,
            PrecisionAsDisplayed = precisionAsDisplayed,
            ReferenceStyle = Attr(Child(main, "calcPr"), "refMode") == "R1C1" ? WorkbookReferenceStyle.R1C1 : WorkbookReferenceStyle.A1,
            CalculationRevision = calculationRevision,
            GridFont = gridFont,
            CellPalette = palette.Palette,
            FontTheme = fontTheme,
            NamedCellStyles = namedStyles,
            CommentPeople = commentPeople,
            ExternalLinks = ReadExternalWorkbookLinks(package, part, main, notices),
            DateSystem = dateSystem,
            LegacyImplicitIntersection = ReadLegacyFormulaMode(main),
            Protection = ReadWorkbookProtection(Child(main, "workbookProtection"), part, notices)
        };
        var nativeNames = Child(main, "definedNames");
        var advancedNames = new HashSet<XElement>();
        workbook = ReadAdvancedFilters(package, workbook, nativeNames, scopes, advancedFilterMarks, explicitManualRows, advancedNames, notices);
        workbook = workbook with { DefinedNames = ReadDefinedNames(package, nativeNames, scopes, advancedNames, part, notices) };
        workbook = pivotCharts.Finish(slicers.Finish(workbook, part, notices), notices);
        workbook = SeparateFilteredRows(workbook with
        {
            DataConnections = ReadWorkbookDataConnections(workbook, main, part, notices),
            DataModel = ReadWorkbookDataModel(package, part, notices),
            DelimitedImports = ReadWorkbookDelimitedImports(main, part, notices)
        }, explicitManualRows, filterContext.DynamicBounds);
        if (workbook.Sheets.Any(sheet => sheet.IsVisible))
        {
            var bookView = Child(Child(main, "bookViews"), "workbookView");
            if (bookView is null && selectedTabs.Count == 0) return workbook;
            int activeTab = Integer(Attr(bookView, "activeTab"), 0);
            Guid activeId = activeTab >= 0 && activeTab < scopes.Count ? scopes[activeTab].GetValueOrDefault() : Guid.Empty;
            return workbookWindows.Apply(workbook with
            {
                TabSelection = WorksheetTabs.Normalize(workbook, new(activeId, selectedTabs.ToImmutable()), activeTab)
            }, scopes);
        }
        if (workbook.Sheets.Length >= WorksheetManagement.MaximumSheets)
            throw new NotSupportedException("工作簿没有可见工作表，且已达到工作表容量。");
        notices.Add(Loss("XLS-NO-VISIBLE-WORKSHEET", part, "可读取的工作表均已隐藏。已加入一张空表供预览，原文件保留原有工作表。"));
        var empty = Worksheet.Create(WorksheetManagement.UnusedSheetName(workbook.Sheets)) with { Id = package.Identity("compat:visible-sheet") };
        return workbook with { Sheets = workbook.Sheets.Add(empty) };
    }

    private static ImmutableArray<WorkbookDefinedName> ReadDefinedNames(PackageReader package, XElement? source,
        IReadOnlyList<Guid?> scopes, IReadOnlySet<XElement> advancedNames, string part, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var definitions = ImmutableArray.CreateBuilder<WorkbookDefinedName>();
        var keys = new HashSet<(Guid?, string)>();
        bool lost = false, unsupportedFormula = false;
        int index = 0;
        foreach (var item in Items(source, "definedName"))
        {
            package.CheckCancellation();
            int entry = index++;
            if (advancedNames.Contains(item) || string.Equals(Attr(item, "name"), FilterDatabaseName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (IsWorksheetPrintName(Attr(item, "name")))
            {
                int localScope = Integer(Attr(item, "localSheetId"), -1);
                if (localScope < 0 || localScope >= scopes.Count || scopes[localScope] is null) lost = true;
                continue;
            }
            if (definitions.Count >= WorkbookNames.MaximumNames)
            {
                lost = true;
                break;
            }
            Guid? scope = null;
            if (Attr(item, "localSheetId") is { } local)
            {
                if (!int.TryParse(local, NumberStyles.None, CultureInfo.InvariantCulture, out int position) ||
                    position < 0 || position >= scopes.Count || scopes[position] is not { } sheetId)
                {
                    lost = true;
                    continue;
                }
                scope = sheetId;
            }
            string formula = item.Value.Trim();
            if (!formula.StartsWith('=')) formula = "=" + formula;
            var definition = new WorkbookDefinedName(package.Identity($"definedName:{entry}"), Attr(item, "name") ?? "", scope,
                WorkbookReferences.FutureFunctions(formula, toOpenXml: false), Attr(item, "hidden") is "1" or "true", Attr(item, "comment"));
            if (!WorkbookNames.Valid(definition) || item.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration &&
                attribute.Name.LocalName is not ("name" or "localSheetId" or "hidden" or "comment")) ||
                !keys.Add(WorkbookNames.Key(scope, definition.Name)))
            {
                lost = true;
                continue;
            }
            unsupportedFormula |= !WorkbookCalculation.IsDefinedNameFormulaSyntaxValid(definition.Formula);
            definitions.Add(definition);
        }
        if (lost)
            notices.Add(Loss("XLS-DEFINED-NAME", part, "部分名称的作用域、属性或数量超出支持范围，可在原文件中保留。"));
        if (unsupportedFormula)
            notices.Add(new CompatibilityNotice("XLS-NAME-FORMULA", part, CompatibilityImpact.Limited,
                "部分名称的公式语法无法计算，XLSX 会保留原表达式。"));
        return definitions.ToImmutable();
    }

    private static (string? Value, CellValueKind? Kind) ReadFormulaCache(string? value, string? type, string[] strings)
    {
        if (value is null) return (null, null);
        return type switch
        {
            "s" when int.TryParse(value, out int index) && index >= 0 && index < strings.Length => (strings[index], CellValueKind.Text),
            "s" => (null, null),
            "str" => (DecodeSpreadsheetString(value), CellValueKind.Text),
            "d" => (value, CellValueKind.Text),
            "b" => (value == "1" ? "TRUE" : "FALSE", CellValueKind.Boolean),
            "e" => (value, CellValueKind.Error),
            _ => (value, CellValueKind.Number)
        };
    }

    private static FrozenWorksheetPane ReadWorksheetPane(XElement? view, string location, ImmutableArray<CompatibilityNotice>.Builder notices,
        out WorksheetSplitView? splitView)
    {
        splitView = null;
        var pane = Child(view, "pane");
        if (pane is null) return default;
        if (Attr(pane, "state") is "frozen" or "frozenSplit" &&
            TryPaneAxis(Attr(pane, "ySplit"), CellAddress.RowCount, out int rows) &&
            TryPaneAxis(Attr(pane, "xSplit"), CellAddress.ColumnCount, out int columns))
            return new FrozenWorksheetPane(rows, columns);
        if (ReadSplitView(view!, pane) is { } split)
            splitView = split;
        else
            notices.Add(Loss("XLS-VIEW-SPLIT", location, "无法识别的拆分位置或窗格选区随原文件保留。"));
        return default;

        static bool TryPaneAxis(string? text, int limit, out int units)
        {
            units = 0;
            if (text is null) return true;
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ||
                value < 0 || value >= limit || Math.Truncate(value) != value)
                return false;
            units = (int)value;
            return true;
        }
    }

    private static string SpreadsheetText(XElement? element)
        => string.Concat(element?.Elements().Select(node => node.Name.LocalName switch
        {
            "t" => DecodeSpreadsheetString(node.Value),
            "r" => DecodeSpreadsheetString(Child(node, "t")?.Value ?? ""), _ => ""
        }) ?? []);

    private static void WriteWorkbook(PackageWriter package, WorkbookDocument document, DocumentFormat format)
    {
        const string part = "xl/workbook.xml";
        var project = format.AllowsWorkbookVba() ? document.VbaProject : null;
        var windows = WorkbookWindowsForExport(document);
        bool writeViews = document.TabSelection is not null || windows.Length > 1 || document.PrimaryWindowBounds is not null ||
            document.PrimaryWindowVisibility != WorkbookWindowVisibility.Visible ||
            windows[0].Worksheets.Count != 0 || document.Sheets.Any(sheet => sheet.IsChartSheet || sheet.RightToLeft) ||
            document.Sheets[0].Id != windows[0].Tabs.ActiveSheetId;
        var styles = new List<CellStyle> { new() };
        var numberFormats = new Dictionary<string, int>(StringComparer.Ordinal);
        var indices = new Dictionary<CellStyle, int> { [styles[0]] = 0 };
        var differential = document.Sheets.SelectMany(sheet => sheet.ConditionalFormats)
            .Where(rule => !IsExtendedIconRule(rule.Condition) && NeedsDifferentialFormat(rule)).Select(rule => rule.Format)
            .Distinct().Select((format, index) => (format, index)).ToDictionary(item => item.format, item => item.index);
        var filterDifferential = document.Sheets.SelectMany(WorksheetFilters.Active).SelectMany(filter => filter.Columns)
            .Select(column => column.Criteria).OfType<WorksheetColorFilter>().Distinct()
            .Select((format, index) => (format, index: index + differential.Count)).ToDictionary(item => item.format, item => item.index);
        var sortDifferential = document.Sheets.SelectMany(sheet => sheet.Tables.Select(table => table.SortState).Prepend(sheet.SortState))
            .OfType<WorksheetSortState>().SelectMany(state => state.Keys).Select(key => key.Appearance).OfType<WorksheetColorFilter>().Distinct()
            .Select((format, index) => (format, index: index + differential.Count + filterDifferential.Count))
            .ToDictionary(item => item.format, item => item.index);
        var relationship = new List<(string Id, string Type, string Target)>();
        var externalReferences = WriteExternalWorkbookLinks(package, document, relationship);
        var cacheLinks = new List<XElement>();
        var slicerExport = new SlicerExport(document);
        var pivotCharts = new PivotChartExport(document, format);
        var sheetList = new XElement(S + "sheets");
        var calculation = new WorkbookCalculation(document);
        var sourceNames = document.Sheets.ToDictionary(sheet => sheet.Id, sheet => sheet.Name);
        bool writeDynamicMetadata = false;
        var richWriter = new RichValueWriter();
        int tableId = 0, chartId = 0;
        for (int i = 0; i < document.Sheets.Length; i++)
        {
            var sheet = document.Sheets[i];
            string? codeName = project?.SheetBindings.GetValueOrDefault(sheet.Id)?.CodeName;
            package.Identity($"sheet:{i}", sheet.Id);
            string kind = sheet.IsChartSheet ? "chartsheet" : "worksheet";
            string relationshipId = $"rId{i + 1}", filename = $"{kind}s/sheet{i + 1}.xml";
            relationship.Add((relationshipId, kind, filename));
            sheetList.Add(new XElement(S + "sheet", new XAttribute("name", sheet.Name), new XAttribute("sheetId", i + 1),
                sheet.Visibility switch
                {
                    WorksheetVisibility.Hidden => new XAttribute("state", "hidden"),
                    WorksheetVisibility.VeryHidden => new XAttribute("state", "veryHidden"),
                    _ => null
                }, new XAttribute(R + "id", relationshipId)));
            if (sheet.IsChartSheet)
            {
                WriteChartSheet(package, "xl/" + filename, sheet, i, calculation, windows, ref chartId, codeName, pivotCharts);
                continue;
            }
            var visibility = calculation.GetRowVisibility(sheet.Id);
            var columns = calculation.GetColumnVisibility(sheet.Id);
            var rowOutline = new OutlineAxisExport(sheet.Outline, WorksheetAxis.Row);
            var columnOutline = new OutlineAxisExport(sheet.Outline, WorksheetAxis.Column);
            if (!visibility.IsComplete)
                throw new InvalidDataException($"工作表「{sheet.Name}」的筛选超出计算预算。");
            var spills = calculation.Spills(sheet.Id).ToDictionary(spill => spill.Anchor);
            var spillDestinations = calculation.SpillDestinations(sheet.Id).ToHashSet();
            var legacyAnchors = sheet.ArrayFormulas.ToDictionary(array => array.Anchor);
            var legacyDestinations = calculation.LegacyArrayDestinations(sheet.Id).ToHashSet();
            foreach (var legacy in sheet.ArrayFormulas) package.Identity($"cse:{i}:{legacy.Anchor}", legacy.Id);
            var dataTableCells = DataTableOutputCells(sheet.DataTables);
            foreach (var table in sheet.DataTables) package.Identity($"dataTable:{i}:{table.Output.Start}", table.Id);
            if (sheet.ScenarioSet is { } scenarios)
                for (int index = 0; index < scenarios.Items.Length; index++)
                    package.Identity(ScenarioKey(i, index), scenarios.Items[index].Id);
            writeDynamicMetadata |= spills.Count > 0;
            var rows = WorksheetRowsForExport(sheet, visibility.HiddenRows, rowOutline,
                spillDestinations.Union(legacyDestinations).Union(dataTableCells.Keys).ToHashSet()).Select(row =>
                new XElement(S + "row", new XAttribute("r", row.Index + 1), row.Hidden ? new XAttribute("hidden", 1) : null,
                    rowOutline.Level(row.Index) is > 0 and var level ? new XAttribute("outlineLevel", level) : null,
                    rowOutline.IsSummary(row.Index) ? new XAttribute("collapsed", 1) : null,
                    sheet.RowHeights.TryGetValue(row.Index, out double height)
                        ? new object[] { new XAttribute("ht", height), new XAttribute("customHeight", 1) }
                        : sheet.AutomaticRowHeights?.TryGetValue(row.Index, out double automatic) == true ? new XAttribute("ht", automatic) : null,
                    row.Cells.Select(item =>
                {
                    var (address, cell) = item;
                    var value = legacyAnchors.ContainsKey(address) || legacyDestinations.Contains(address) ||
                        cell.IsFormula && !document.ExternalLinks.IsEmpty
                        ? calculation.Inspect(sheet.Id, address).DisplayValue : calculation.Value(sheet.Id, address);
                    var el = new XElement(S + "c", new XAttribute("r", address.ToString()));
                    if (cell.Style is { } style)
                    {
                        if (!indices.TryGetValue(style, out int index))
                        {
                            index = styles.Count;
                            styles.Add(style);
                            indices[style] = index;
                        }
                        if (index > 0)
                            el.Add(new XAttribute("s", index));
                    }
                    if (dataTableCells.TryGetValue(address, out var dataTable))
                        WriteDataTableCell(el, calculation.Inspect(sheet.Id, address), dataTable, address);
                    else if (cell.IsFormula)
                    {
                        bool cache = value.Text is not ("#PARSE!" or "#NAME?" or "#LIMIT!" or "#CYCLE!");
                        if (cache)
                            el.SetAttributeValue("t", value.Kind switch { FormulaValueKind.Text => "str", FormulaValueKind.Boolean => "b", FormulaValueKind.Error => "e", _ => null });
                        var source = WorkbookCalculation.CanonicalExternalSlots(document, cell.Input);
                        var formula = new XElement(S + "f", WorkbookReferences.FutureFunctions(source[1..], toOpenXml: true));
                        if (spills.TryGetValue(address, out var spill))
                        {
                            el.SetAttributeValue("cm", 1);
                            formula.Add(new XAttribute("t", "array"),
                                new XAttribute("ref", spill.IsBlocked ? address.ToString() : spill.Range?.ToString() ?? address.ToString()));
                        }
                        else if (legacyAnchors.TryGetValue(address, out var legacy))
                            formula.Add(new XAttribute("t", "array"), new XAttribute("ref", legacy.Range.ToString()));
                        el.Add(formula);
                        if (cache && value.Kind != FormulaValueKind.Blank)
                            el.Add(new XElement(S + "v", SpreadsheetValue(value)));
                    }
                    else if (spillDestinations.Contains(address) || legacyDestinations.Contains(address))
                    {
                        if (value.Kind != FormulaValueKind.Blank)
                        {
                            el.SetAttributeValue("t", value.Kind switch
                            {
                                FormulaValueKind.Text => "str", FormulaValueKind.Boolean => "b", FormulaValueKind.Error => "e", _ => null
                            });
                            el.Add(new XElement(S + "v", SpreadsheetValue(value)));
                        }
                    }
                    else if (cell.RichValue is { } richValue) richWriter.WriteCell(el, richValue);
                    else if (value.Kind == FormulaValueKind.Text)
                    {
                        el.SetAttributeValue("t", "inlineStr");
                        el.Add(WriteWorksheetInlineString(S, value.Text ?? "", cell.RichText));
                    }
                    else if (value.Kind != FormulaValueKind.Blank)
                    {
                        el.SetAttributeValue("t", value.Kind switch { FormulaValueKind.Boolean => "b", FormulaValueKind.Error => "e", _ => null });
                        el.Add(new XElement(S + "v", SpreadsheetValue(value)));
                    }
                    return el;
                })));
            string worksheetPart = "xl/" + filename;
            var sheetRelationships = new List<(string Id, string Type, string Target)>();
            WritePivotParts(package, document, sheet, i, sheetRelationships, relationship, cacheLinks, numberFormats, slicerExport, pivotCharts);
            WriteWorksheetManualVisibility(package, sheet, visibility, i, sheetRelationships);
            WriteAdvancedFilterSupplement(package, document, sheet, i, sheetRelationships);
            package.Add(worksheetPart, new XElement(S + "worksheet",
                WriteWorksheetProperties(sheet, sheet.AdvancedFilter is { IsActive: true } || !visibility.FilteredRows.IsEmpty, codeName),
                writeViews ? WriteWindowSheetViews(sheet, windows) : null,
                sheet.DefaultRowHeight is not null || !sheet.RowHeights.IsEmpty || !sheet.Charts.IsEmpty || !sheet.Drawings.IsEmpty ||
                    rowOutline.MaximumLevel > 0 || columnOutline.MaximumLevel > 0
                    ? new XElement(S + "sheetFormatPr", new XAttribute("defaultRowHeight",
                        sheet.DefaultRowHeight ?? WorksheetGridLayout.DefaultRowHeightPoints),
                        rowOutline.MaximumLevel > 0 ? new XAttribute("outlineLevelRow", rowOutline.MaximumLevel) : null,
                        columnOutline.MaximumLevel > 0 ? new XAttribute("outlineLevelCol", columnOutline.MaximumLevel) : null) : null,
                WriteWorksheetColumns(columns, columnOutline, sheet.ColumnWidths),
                new XElement(S + "sheetData", rows),
                WriteWorksheetProtection(sheet.Protection), WriteEditableRanges(sheet.EditableRanges),
                WriteWorksheetScenarios(S, sheet.ScenarioSet),
                WriteWorksheetFilter(sheet.AutoFilter, calculation, sheet.Id, filterDifferential),
                WriteWorksheetSort(sheet.SortState, sortDifferential), WriteMerges(package, sheet.Merges, i),
                WriteConditionalFormats(package, sheet.ConditionalFormats, i, differential), WriteValidations(package, sheet.Validations, i),
                WriteWorksheetPrinting(sheet.PrintSettings),
                WriteWorksheetPageBands(sheet.PrintSettings?.PageBands),
                CreateWorksheetBreakGroup(S, rows: true, sheet.PrintSettings?.ManualRowBreaks ?? []),
                CreateWorksheetBreakGroup(S, rows: false, sheet.PrintSettings?.ManualColumnBreaks ?? []),
                WriteWorksheetDrawing(package, sheet, i, calculation, sheetRelationships, ref chartId, slicerExport.Views(sheet.Id), pivotCharts),
                WriteWorksheetNotes(package, sheet, i, sheetRelationships),
                WriteWorksheetPageBandPictures(package, sheet.PrintSettings?.PageBands, i, sheetRelationships),
                WriteTableParts(package, document, sheet, calculation, filterDifferential, sortDifferential, i, sheetRelationships, ref tableId),
                slicerExport.WriteSheet(package, sheet, i, WriteWorksheetExtensions(package, sheet, sourceNames, i), sheetRelationships)),
                SheetMime + "worksheet+xml");
            WriteWorksheetThreads(package, sheet, i, sheetRelationships);
            if (sheetRelationships.Count != 0) package.Relationships(worksheetPart, sheetRelationships, []);
        }
        relationship.Add(("rIdStyles", "styles", "styles.xml"));
        if (document.CellPalette is not null || document.FontTheme is not null || document.GridFont?.Theme is WorksheetThemeFontRole.Major or WorksheetThemeFontRole.Minor ||
            styles.Concat(document.NamedCellStyles.Select(style => style.Format)).Any(style => style.PatternFill is not null || style.Borders is not null ||
                style.FontDetails?.Theme is WorksheetThemeFontRole.Major or WorksheetThemeFontRole.Minor || style.FontDetails?.Color?.Source == WorksheetColorSource.Theme))
        {
            package.Add("xl/theme/theme1.xml", WriteWorkbookCellTheme(document.CellPalette, document.FontTheme, document.GridFont), ThemeMime);
            relationship.Add(("rIdTheme", "theme", "theme/theme1.xml"));
        }
        WriteWorkbookCommentPeople(package, document, relationship);
        if (writeDynamicMetadata || richWriter.HasValues) richWriter.Write(package, relationship, writeDynamicMetadata);
        if (project is not null) WriteWorkbookVba(package, project, relationship);
        WriteWorkbookDataModel(package, document, relationship);
        package.Main(part, WorkbookPackageFormat.MainContentType(format), new XElement(S + "workbook", new XAttribute(XNamespace.Xmlns + "r", R),
            document.DateSystem == WorkbookDateSystem.Excel1904 || externalReferences is not null || project?.WorkbookCodeName is not null
                ? new XElement(S + "workbookPr", document.DateSystem == WorkbookDateSystem.Excel1904 ? new XAttribute("date1904", 1) : null,
                    externalReferences is null ? null : new XAttribute("updateLinks", "never"),
                    project?.WorkbookCodeName is { } name ? new XAttribute("codeName", name) : null) : null,
            WriteWorkbookProtection(document.Protection),
            writeViews ? new XElement(S + "bookViews", windows.Select(window =>
            {
                var view = new XElement(S + "workbookView");
                WriteWorkbookWindow(view, document, window);
                return view;
            })) : null, sheetList,
            externalReferences, WriteDefinedNames(package, document),
            WriteWorkbookCalculationProperties(document, calculation),
            cacheLinks.Count == 0 ? null : new XElement(S + "pivotCaches", cacheLinks),
            slicerExport.WriteWorkbook(package, WriteWorkbookExtensions(document), relationship)));
        package.Relationships(part, relationship.ToArray());
        package.Add("xl/styles.xml", WriteCellStyles(styles, document,
            differential.OrderBy(item => item.Value).Select(item => item.Key).ToArray(),
            filterDifferential.OrderBy(item => item.Value).Select(item => item.Key).ToArray(),
            sortDifferential.OrderBy(item => item.Value).Select(item => item.Key).ToArray(), numberFormats), SheetMime + "styles+xml");
    }

    private static double? ReadRowHeight(XElement? row, string attribute, string part,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (Attr(row, attribute) is not { } input) return null;
        if (double.TryParse(input, NumberStyles.Float, CultureInfo.InvariantCulture, out double height) && WorksheetGridLayout.ValidHeight(height))
            return height;
        if (!notices.Any(notice => notice.Code == "XLS-ROW-HEIGHT" && notice.Location == part))
            notices.Add(Loss("XLS-ROW-HEIGHT", part, "部分行高超出可编辑范围。"));
        return null;
    }

    private static XElement? WriteDefinedNames(PackageWriter package, WorkbookDocument document)
    {
        if (document.DefinedNames.IsDefaultOrEmpty && document.Sheets.All(sheet => sheet.AutoFilter is null && sheet.AdvancedFilter is null &&
                sheet.PrintSettings is null or { PrintAreas.IsEmpty: true, RepeatRows: null, RepeatColumns: null })) return null;
        var indices = document.Sheets.Select((sheet, index) => (sheet.Id, index)).ToDictionary(entry => entry.Id, entry => entry.index);
        var filterNames = NativeFilterNames(document).ToArray();
        var reserved = filterNames.Select(item => WorkbookNames.Key(item.Scope, item.Name)).ToHashSet();
        var names = document.DefinedNames.Where(definition => !reserved.Contains(WorkbookNames.Key(definition.WorksheetId, definition.Name)));
        return new XElement(S + "definedNames", names.Select((definition, index) =>
        {
            package.Identity($"definedName:{index}", definition.Id);
            return new XElement(S + "definedName", new XAttribute("name", definition.Name),
                definition.WorksheetId is { } sheet ? new XAttribute("localSheetId", indices[sheet]) : null,
                definition.Hidden ? new XAttribute("hidden", 1) : null,
                definition.Comment is { } comment ? new XAttribute("comment", comment) : null,
                WorkbookReferences.FutureFunctions(WorkbookCalculation.CanonicalExternalSlots(document, definition.Formula)[1..], toOpenXml: true));
        }), filterNames.Select(item => new XElement(S + "definedName", new XAttribute("name", item.Name),
            new XAttribute("localSheetId", indices[item.Scope]), item.Hidden ? new XAttribute("hidden", 1) : null,
            QualifiedRange(document, item.Address))), document.Sheets.SelectMany(WriteWorksheetPrintNames));
    }

    private static string SpreadsheetValue(FormulaValue value) => value.Kind switch
    {
        FormulaValueKind.Boolean => value.Number == 0 ? "0" : "1",
        FormulaValueKind.Number => value.Number.ToString("G17", CultureInfo.InvariantCulture),
        FormulaValueKind.Text => EncodeSpreadsheetString(value.Text ?? ""),
        _ => value.Text ?? ""
    };
}
