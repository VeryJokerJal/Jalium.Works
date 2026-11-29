using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string SheetMime = "application/vnd.openxmlformats-officedocument.spreadsheetml.";

    private static WorkbookDocument ReadWorkbook(PackageReader package, string part, XElement main,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (main.Elements().Any(element => element.Name.LocalName is not ("sheets" or "definedNames" or "bookViews" or "fileVersion" or "workbookPr" or "workbookProtection" or "calcPr" or "pivotCaches" or "externalReferences") &&
            (element.Name.LocalName != "extLst" || element.Elements().Any(extension =>
                !IsLegacyFormulaExtension(extension) && !IsWorkbookDataConnectionExtension(extension)))))
            notices.Add(Loss("XLS-METADATA", part, "外部数据、保护或其他高级工作簿属性仅随原文件保留。"));
        var dateSystem = Attr(Child(main, "workbookPr"), "date1904") is "1" or "true"
            ? WorkbookDateSystem.Excel1904 : WorkbookDateSystem.Excel1900;
        var stylePart = package.Related(part, "styles");
        var styleDocument = stylePart is null ? null : package.TryXml(stylePart);
        var gridFont = ReadWorkbookGridFont(styleDocument);
        var themePart = package.Related(part, "theme");
        var palette = new WorkbookColors(themePart is null ? null : package.TryXml(themePart), styleDocument);
        var styles = ReadCellStyles(styleDocument, gridFont, palette, stylePart ?? part, notices);
        if (styles.Length > 0 && styles[0]?.Locked == false)
            notices.Add(Loss("XLS-DEFAULT-PROTECTION", stylePart ?? part, "默认未锁定样式仅应用于显式单元格，空白位置在保护模式下保持锁定。"));
        var differentialFormats = Child(styleDocument, "dxfs");
        var differential = ReadDifferentialFormats(differentialFormats, palette);
        var filterContext = new FilterImportContext(palette, differentialFormats, dateSystem);
        var sharedPart = package.Related(part, "sharedStrings");
        string[] strings = sharedPart is not null && package.TryXml(sharedPart) is { } table
            ? Items(table, "si").Select(SpreadsheetText).ToArray() : [];
        var dynamicMetadata = ReadDynamicArrayMetadata(package, part);
        var callableNames = dynamicMetadata.CellIndexes.Count == 0 ? null : WorkbookCalculation.PotentialCallableNames(
            Items(Child(main, "definedNames"), "definedName").Select(item => (Attr(item, "name") ?? "", item.Value)));
        if (package.RelationshipTypes(part).Any(type => type is not ("worksheet" or "chartsheet" or "styles" or "sharedStrings" or "theme" or "sheetMetadata" or "pivotCacheDefinition" or "externalLink" or "person"))
            || dynamicMetadata.HasUnsupportedMetadata)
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
        int totalArrays = 0, totalArrayCells = 0;
        foreach (var item in Items(Child(main, "sheets"), "sheet"))
        {
            package.CheckCancellation();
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
                var chartSheet = ReadChartSheet(package, item, sheet, chartSheetPart, sheets.Count, drawingBudget, palette, notices, out bool selected);
                sheets.Add(chartSheet);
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
                ("sheetPr" or "dimension" or "sheetViews" or "sheetFormatPr" or "cols" or "sheetData" or "sheetProtection" or "protectedRanges" or "printOptions" or "pageMargins" or "pageSetup" or "headerFooter" or "dataValidations" or "mergeCells" or "conditionalFormatting" or "autoFilter" or "sortState" or "tableParts" or "drawing" or "legacyDrawing" or "legacyDrawingHF" or "extLst"))
                || extensions.Any(element => !IsSparklineExtension(element) && !IsValidationExtension(element) && !IsConditionalFormatExtension(element)) ||
                extensions.Count(IsSparklineExtension) > 1 || extensions.Count(IsValidationExtension) > 1 ||
                extensions.Count(IsConditionalFormatExtension) > 1
                || Child(sheet, "sheetPr") is { } properties && (properties.Elements().Any(item => item.Name.LocalName is not ("pageSetUpPr" or "outlinePr" or "tabColor")) || !HasOnlyAttributes(properties, "filterMode"))
                || Items(Child(sheet, "sheetData"), "row").Any(row => row.Attributes().Any(at => at.Name.LocalName is not ("r" or "spans" or "hidden" or "ht" or "customHeight" or "outlineLevel" or "collapsed")))
                || Child(sheet, "sheetFormatPr") is { } format && !HasOnlyAttributes(format, "defaultRowHeight", "baseColWidth", "customHeight", "dyDescent", "outlineLevelRow", "outlineLevelCol"))
                notices.Add(Loss("XLS-SHEET-DESIGN", sheetPart, "列宽、筛选、绘图或隐藏状态的高级设置需要在源文件中保留。"));
            var view = PrimarySheetView(sheet);
            var pane = ReadWorksheetPane(view, sheetPart, notices, out var splitView);
            var dynamicCaches = ReadDynamicArrayCaches(package, sheet, dynamicMetadata.CellIndexes, callableNames);
            var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
            var legacyRanges = new List<CellRange>();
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
                    if (formula is null && dynamicCaches.Destinations.Contains(address))
                        data = style is null ? null : new Cell("", Style: style);
                    else if (formula is not null && formula.Value.Length != 0)
                    {
                        if (TryLegacyArray(cell, formula, address, out var fixedArea)) legacyRanges.Add(fixedArea);
                        else if (formula.HasAttributes && !dynamicCaches.Anchors.Contains(address))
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
                            "s" when int.TryParse(value, out var index) && index >= 0 && index < strings.Length => new Cell(strings[index], CellValueKind.Text, style),
                            "s" => throw new InvalidDataException("共享字符串索引无效。"),
                            "inlineStr" => new Cell(SpreadsheetText(Child(cell, "is")), CellValueKind.Text, style),
                            "str" or "d" => new Cell(value ?? "", CellValueKind.Text, style),
                            "b" => new Cell(value == "1" ? "TRUE" : "FALSE", CellValueKind.Boolean, style),
                            "e" => new Cell(value ?? "#VALUE!", CellValueKind.Error, style),
                            _ when value is { Length: > 0 } => new Cell(value, CellValueKind.Number, style),
                            _ when style is not null => new Cell("", Style: style),
                            _ => null
                        };
                    }
                    if (data is not null && !cells.TryAdd(address, data))
                        throw new InvalidDataException("工作表包含重复的单元格地址。");
                }
            }
            var sheetId = package.Identity($"sheet:{sheets.Count}");
            var outline = ReadWorksheetOutline(package, sheet, sheetPart, hiddenRows, notices);
            if (!outline.VerifiedManualRows.IsEmpty) explicitManualRows[sheetId] = outline.VerifiedManualRows;
            var merges = ReadMerges(package, Child(sheet, "mergeCells"), sheets.Count, sheetPart, notices);
            var nativeTables = ReadTableParts(package, sheet, sheetPart, sheets.Count, merges, tableNames, filterContext, notices);
            var legacyArrays = ReadLegacyArrays(package, sheetPart, sheets.Count, cells, legacyRanges, merges, nativeTables,
                ref totalArrays, ref totalArrayCells, notices);
            string sheetName = Attr(item, "name") ?? $"Sheet{sheets.Count + 1}";
            var worksheetDrawing = ReadWorksheetDrawing(package, sheet, sheetPart, sheets.Count, drawingBudget, notices);
            var nativeFilter = Child(sheet, "autoFilter");
            var modeledFilter = ReadWorksheetFilter(nativeFilter, filterContext, sheetPart, notices);
            var annotations = ReadWorksheetAnnotations(package, sheet, sheetPart, sheets.Count, commentPeople, noteBudget, commentBudget, notices);
            string? state = Attr(item, "state");
            var tab = Child(Child(sheet, "sheetPr"), "tabColor");
            string? tabColor = palette.Resolve(tab);
            if (state is not (null or "visible" or "hidden" or "veryHidden") ||
                tab is not null && tabColor is null && !WorkbookColors.IsAutomatic(tab))
                notices.Add(Loss("XLS-SHEET-TAB", sheetPart, "部分工作表标签颜色或可见状态无法读取。"));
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
                Charts = worksheetDrawing.Charts,
                Drawings = worksheetDrawing.Drawings,
                DrawingPassthrough = worksheetDrawing.Passthrough,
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
        var withSparklines = ReadSparklines(package, part, sheets.ToImmutable(), sparklineExtensions, notices);
        var withPivots = ReadPivotTables(package, part, main, withSparklines, sheetParts, notices);
        var workbook = new WorkbookDocument(package.Identity("document"), withPivots)
        {
            GridFont = gridFont,
            CellPalette = palette.Palette,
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
        workbook = SeparateFilteredRows(workbook with { DataConnections = ReadWorkbookDataConnections(workbook, main, part, notices) },
            explicitManualRows, filterContext.DynamicBounds);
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
        bool lost = false, relative = false;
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
            relative |= WorkbookReferences.UsesRelativeAddresses(definition.Formula);
            definitions.Add(definition);
        }
        if (lost)
            notices.Add(Loss("XLS-DEFINED-NAME", part, "部分名称的作用域、属性或数量超出支持范围，可在原文件中保留。"));
        if (relative)
            notices.Add(new CompatibilityNotice("XLS-NAME-RELATIVE", part, CompatibilityImpact.Limited, "相对地址的命名公式会保留原表达式。当前计算支持绝对地址。"));
        return definitions.ToImmutable();
    }

    private static (string? Value, CellValueKind? Kind) ReadFormulaCache(string? value, string? type, string[] strings)
    {
        if (value is null) return (null, null);
        return type switch
        {
            "s" when int.TryParse(value, out int index) && index >= 0 && index < strings.Length => (strings[index], CellValueKind.Text),
            "s" => (null, null),
            "str" or "d" => (value, CellValueKind.Text),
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
            "t" => node.Value, "r" => Child(node, "t")?.Value ?? "", _ => ""
        }) ?? []);

    private static WorkbookGridFont? ReadWorkbookGridFont(XElement? styles)
    {
        var normal = Items(Child(styles, "cellStyles"), "cellStyle").FirstOrDefault(style => Attr(style, "builtinId") == "0");
        var format = Items(Child(styles, "cellStyleXfs"), "xf").ElementAtOrDefault(Math.Max(0, Integer(Attr(normal, "xfId"))));
        var font = Items(Child(styles, "fonts"), "font").ElementAtOrDefault(Math.Max(0, Integer(Attr(format, "fontId"))));
        string? family = Attr(Child(font, "name"), "val");
        double points = Number(Attr(Child(font, "sz"), "val"), 11);
        return family is { Length: > 0 and <= 255 } && !string.IsNullOrWhiteSpace(family) && points is >= 1 and <= 409 &&
            (family != "Aptos" || points != 11) ? new(family, points) : null;
    }

    private static CellStyle?[] ReadCellStyles(XElement? source, WorkbookGridFont? gridFont, WorkbookColors palette, string part,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (source is null)
            return [];
        var fonts = Items(Child(source, "fonts"), "font").ToArray();
        var defaultColor = Child(fonts.FirstOrDefault(), "color");
        var fills = Items(Child(source, "fills"), "fill").ToArray();
        var borders = Items(Child(source, "borders"), "border").ToArray();
        var inherited = Items(Child(source, "cellStyleXfs"), "xf").ToArray();
        var customFormats = new Dictionary<int, string>();
        bool lostNumberFormat = false, limitedNumberFormat = false, limitedDecorations = false;
        foreach (var element in Items(Child(source, "numFmts"), "numFmt"))
        {
            if (Attr(element, "formatCode") is { } code && WorksheetNumberFormatting.IsStoredCode(code))
                customFormats.TryAdd(Integer(Attr(element, "numFmtId"), -1), code);
            else lostNumberFormat = true;
        }
        var result = Items(Child(source, "cellXfs"), "xf").Select(xf =>
        {
            int fontIndex = Integer(Attr(xf, "fontId"));
            int baseIndex = Integer(Attr(xf, "xfId"), -1);
            var baseStyle = baseIndex >= 0 && baseIndex < inherited.Length ? inherited[baseIndex] : null;
            int fillIndex = Facet("fillId", "applyFill"), borderIndex = Facet("borderId", "applyBorder");
            int number = Facet("numFmtId", "applyNumberFormat");
            var font = fontIndex >= 0 && fontIndex < fonts.Length ? fonts[fontIndex] : null;
            var pattern = ReadWorksheetCellFill(fillIndex >= 0 && fillIndex < fills.Length ? fills[fillIndex] : null, ref limitedDecorations);
            var edges = ReadWorksheetCellBorders(borderIndex >= 0 && borderIndex < borders.Length ? borders[borderIndex] : null, ref limitedDecorations);
            var fontColor = Child(font, "color");
            bool automaticFont = fontColor is null || WorkbookColors.IsAutomatic(fontColor) ||
                Attr(fontColor, "theme") is not null && XNode.DeepEquals(fontColor, defaultColor);
            string? fontRgb = automaticFont ? null : palette.Resolve(fontColor);
            string? fillRgb = pattern?.BaseColor(palette.Palette ?? WorkbookCellPalette.Default);
            string? rawCode = customFormats.GetValueOrDefault(number);
            string? builtInCode = rawCode is null ? WorksheetNumberFormatting.BuiltInCode(number) : null;
            var numeric = (rawCode, number) switch
            {
                (null, 4) => CellNumberFormat.Decimal, (null, 10) => CellNumberFormat.Percent, (null, 7) => CellNumberFormat.Currency,
                _ => WorksheetNumberFormatting.Category(rawCode ?? builtInCode)
            };
            int? builtIn = rawCode is null && number is > 0 and < 164 and not (4 or 7 or 10) ? number : null;
            if (rawCode is not null && !WorksheetNumberFormatting.SupportsCode(rawCode) || builtIn is not null && builtInCode is null)
                limitedNumberFormat = true;
            if (number >= 164 && rawCode is null) lostNumberFormat = true;
            if (rawCode is "yyyy-mm-dd" or "hh:mm:ss" or "yyyy-mm-dd hh:mm:ss")
                rawCode = null;
            var alignment = Child(xf, "alignment");
            string? applyAlignment = Attr(xf, "applyAlignment");
            if (baseIndex >= 0 && baseIndex < inherited.Length &&
                (applyAlignment is "0" or "false" || alignment is null && applyAlignment is not ("1" or "true")))
                alignment = Child(inherited[baseIndex], "alignment");
            var layout = ReadWorkbookAlignment(alignment, part, notices);
            string? family = Attr(Child(font, "name"), "val");
            double points = Number(Attr(Child(font, "sz"), "val"), 11);
            limitedDecorations |= font?.Elements().Any(element => element.Name.LocalName is not ("name" or "sz" or "family" or "color" or "scheme" or "charset" or "b" or "i")) == true ||
                !automaticFont && fontRgb is null;
            var protection = ReadCellProtection(xf, inherited);
            var style = new CellStyle(Child(font, "b") is { } bold && Attr(bold, "val") is not ("0" or "false"),
                fontRgb, fillRgb,
                numeric, Child(font, "i") is { } italic && Attr(italic, "val") is not ("0" or "false"))
            {
                PatternFill = pattern is { Pattern: WorksheetFillPattern.Solid, Foreground: { Source: WorksheetColorSource.Rgb, Tint: 0 } }
                    ? null : pattern,
                Borders = edges,
                HorizontalAlignment = layout.HorizontalAlignment, VerticalAlignment = layout.VerticalAlignment,
                Indent = layout.Indent, WrapText = layout.WrapText, ShrinkToFit = layout.ShrinkToFit, TextRotation = layout.TextRotation,
                FontFamily = family is { Length: > 0 and <= 255 } && !string.IsNullOrWhiteSpace(family) &&
                    family != (gridFont?.Family ?? "Aptos") ? family : null,
                PointSize = points is >= 1 and <= 409 && points != (gridFont?.Points ?? 11) ? points : null,
                Locked = protection.Locked, HiddenFormula = protection.Hidden,
                NumberFormatCode = rawCode, BuiltInNumberFormatId = builtIn
            };
            return style == new CellStyle() ? null : style;

            int Facet(string id, string apply)
            {
                var local = Attr(xf, id);
                return Integer(baseStyle is not null && (local is null || Attr(xf, apply) is "0" or "false") ? Attr(baseStyle, id) : local);
            }
        }).ToArray();
        if (limitedDecorations)
            notices.Add(Loss("XLS-FORMATTING", part, "存在尚未支持的填充、边框或字体效果。"));
        if (limitedNumberFormat)
            notices.Add(new("XLS-NUMBER-FORMAT-DISPLAY", part, CompatibilityImpact.Limited, "部分数字格式以可读样式显示，格式代码或内置编号随 XLSX 保存。"));
        if (lostNumberFormat)
            notices.Add(Loss("XLS-NUMBER-FORMAT-INVALID", part, "缺失或超过格式代码长度限制的数字格式可能无法重写。"));
        return result;
    }

    private static void WriteWorkbook(PackageWriter package, WorkbookDocument document)
    {
        const string part = "xl/workbook.xml";
        var windows = WorkbookWindowsForExport(document);
        bool writeViews = document.TabSelection is not null || windows.Length > 1 || document.PrimaryWindowBounds is not null ||
            document.PrimaryWindowVisibility != WorkbookWindowVisibility.Visible ||
            windows[0].Worksheets.Count != 0 || document.Sheets.Any(sheet => sheet.IsChartSheet || sheet.RightToLeft) ||
            document.Sheets[0].Id != windows[0].Tabs.ActiveSheetId;
        var styles = new List<CellStyle> { new() };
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
        var sheetList = new XElement(S + "sheets");
        var calculation = new WorkbookCalculation(document);
        var sourceNames = document.Sheets.ToDictionary(sheet => sheet.Id, sheet => sheet.Name);
        bool writeDynamicMetadata = false;
        int tableId = 0, chartId = 0;
        for (int i = 0; i < document.Sheets.Length; i++)
        {
            var sheet = document.Sheets[i];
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
                WriteChartSheet(package, "xl/" + filename, sheet, i, calculation, windows, ref chartId);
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
            writeDynamicMetadata |= spills.Count > 0;
            var rows = WorksheetRowsForExport(sheet, visibility.HiddenRows, rowOutline, spillDestinations.Union(legacyDestinations).ToHashSet()).Select(row =>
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
                    if (cell.IsFormula)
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
                    else if (value.Kind == FormulaValueKind.Text)
                    {
                        el.SetAttributeValue("t", "inlineStr");
                        el.Add(new XElement(S + "is", Literal(S + "t", value.Text ?? "")));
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
            WritePivotParts(package, document, sheet, i, sheetRelationships, relationship, cacheLinks);
            WriteWorksheetManualVisibility(package, sheet, visibility, i, sheetRelationships);
            WriteAdvancedFilterSupplement(package, document, sheet, i, sheetRelationships);
            package.Add(worksheetPart, new XElement(S + "worksheet",
                WriteWorksheetProperties(sheet, sheet.AdvancedFilter is { IsActive: true } || !visibility.FilteredRows.IsEmpty),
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
                WriteWorksheetFilter(sheet.AutoFilter, calculation, sheet.Id, filterDifferential),
                WriteWorksheetSort(sheet.SortState, sortDifferential), WriteMerges(package, sheet.Merges, i),
                WriteConditionalFormats(package, sheet.ConditionalFormats, i, differential), WriteValidations(package, sheet.Validations, i),
                WriteWorksheetPrinting(sheet.PrintSettings),
                WriteWorksheetPageBands(sheet.PrintSettings?.PageBands),
                WriteWorksheetDrawing(package, sheet, i, calculation, sheetRelationships, ref chartId),
                WriteWorksheetNotes(package, sheet, i, sheetRelationships),
                WriteWorksheetPageBandPictures(package, sheet.PrintSettings?.PageBands, i, sheetRelationships),
                WriteTableParts(package, sheet, calculation, filterDifferential, sortDifferential, i, sheetRelationships, ref tableId),
                WriteWorksheetExtensions(package, sheet, sourceNames, i)),
                SheetMime + "worksheet+xml");
            WriteWorksheetThreads(package, sheet, i, sheetRelationships);
            if (sheetRelationships.Count != 0) package.Relationships(worksheetPart, sheetRelationships, []);
        }
        relationship.Add(("rIdStyles", "styles", "styles.xml"));
        if (document.CellPalette is not null || styles.Any(style => style.PatternFill is not null || style.Borders is not null))
        {
            package.Add("xl/theme/theme1.xml", WriteWorkbookCellTheme(document.CellPalette, document.GridFont), ThemeMime);
            relationship.Add(("rIdTheme", "theme", "theme/theme1.xml"));
        }
        WriteWorkbookCommentPeople(package, document, relationship);
        if (writeDynamicMetadata)
        {
            relationship.Add(("rIdMetadata", "sheetMetadata", "metadata.xml"));
            package.Add("xl/metadata.xml", WriteDynamicArrayMetadata(), SheetMime + "sheetMetadata+xml");
        }
        package.Main(part, SheetMime + "sheet.main+xml", new XElement(S + "workbook", new XAttribute(XNamespace.Xmlns + "r", R),
            document.DateSystem == WorkbookDateSystem.Excel1904 || externalReferences is not null
                ? new XElement(S + "workbookPr", document.DateSystem == WorkbookDateSystem.Excel1904 ? new XAttribute("date1904", 1) : null,
                    externalReferences is null ? null : new XAttribute("updateLinks", "never")) : null,
            WriteWorkbookProtection(document.Protection),
            writeViews ? new XElement(S + "bookViews", windows.Select(window =>
            {
                var view = new XElement(S + "workbookView");
                WriteWorkbookWindow(view, document, window);
                return view;
            })) : null, sheetList,
            externalReferences, WriteDefinedNames(package, document),
            new XElement(S + "calcPr", new XAttribute("calcId", 0), new XAttribute("fullCalcOnLoad", 1)),
            cacheLinks.Count == 0 ? null : new XElement(S + "pivotCaches", cacheLinks),
            WriteWorkbookExtensions(document)));
        package.Relationships(part, relationship.ToArray());
        package.Add("xl/styles.xml", WriteCellStyles(styles, document.GridFont, document.CellPalette,
            differential.OrderBy(item => item.Value).Select(item => item.Key).ToArray(),
            filterDifferential.OrderBy(item => item.Value).Select(item => item.Key).ToArray(),
            sortDifferential.OrderBy(item => item.Value).Select(item => item.Key).ToArray()), SheetMime + "styles+xml");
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
                sheet.PrintSettings is null or { PrintArea: null, RepeatRows: null, RepeatColumns: null })) return null;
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
        _ => value.Text ?? ""
    };

    private static XElement WriteCellStyles(IReadOnlyList<CellStyle> styles, WorkbookGridFont? gridFont, WorkbookCellPalette? palette,
        IReadOnlyList<ConditionalCellFormat> differential,
        IReadOnlyList<WorksheetColorFilter> filterDifferential, IReadOnlyList<WorksheetColorFilter> sortDifferential)
    {
        var codes = new Dictionary<string, int>(StringComparer.Ordinal);
        var numberFormats = new XElement(S + "numFmts");
        var fontIds = new Dictionary<(bool Bold, bool Italic, string Family, double Points, string? Color), int>();
        var fonts = new XElement(S + "fonts");
        var fillIds = new Dictionary<WorksheetPatternFill, int>
        {
            [new(WorksheetFillPattern.None)] = 0,
            [new(WorksheetFillPattern.Gray125)] = 1
        };
        var fills = new XElement(S + "fills", fillIds.Keys.Select(WriteWorksheetCellFill));
        var emptyBorder = new WorksheetCellBorders();
        var borderIds = new Dictionary<WorksheetCellBorders, int> { [emptyBorder] = 0 };
        var borders = new XElement(S + "borders", WriteWorksheetCellBorders(emptyBorder));
        var formats = new XElement(S + "cellXfs", new XAttribute("count", styles.Count));
        for (int index = 0; index < styles.Count; index++)
        {
            var style = styles[index];
            var font = (style.Bold, style.Italic, Family: style.FontFamily ?? gridFont?.Family ?? "Aptos",
                Points: style.PointSize ?? gridFont?.Points ?? 11, Color: HexColor(style.Color));
            if (!fontIds.TryGetValue(font, out int fontId))
            {
                fontId = fontIds.Count;
                fontIds.Add(font, fontId);
                fonts.Add(new XElement(S + "font", font.Bold ? new XElement(S + "b") : null,
                    font.Italic ? new XElement(S + "i") : null, new XElement(S + "sz", new XAttribute("val", font.Points)),
                    font.Color is { } color ? new XElement(S + "color", new XAttribute("rgb", "FF" + color[1..])) : null,
                    new XElement(S + "name", new XAttribute("val", font.Family))));
            }
            int fillId = 0;
            var fill = style.PatternFill ?? (HexColor(style.Fill) is { } colorValue
                ? new WorksheetPatternFill(WorksheetFillPattern.Solid, new(WorksheetColorSource.Rgb, colorValue),
                    new(WorksheetColorSource.Indexed, Index: 64)) : null);
            if (fill is not null && !fillIds.TryGetValue(fill, out fillId))
            {
                fillId = fillIds.Count;
                fillIds.Add(fill, fillId);
                fills.Add(WriteWorksheetCellFill(fill));
            }
            int borderId = 0;
            if (style.Borders is { IsEmpty: false } edge && !borderIds.TryGetValue(edge, out borderId))
            {
                borderId = borderIds.Count;
                borderIds.Add(edge, borderId);
                borders.Add(WriteWorksheetCellBorders(edge));
            }
            int number = NumberFormatId(style);
            var alignment = WriteWorkbookAlignment(style);
            formats.Add(new XElement(S + "xf", new XAttribute("numFmtId", number), new XAttribute("fontId", fontId),
                new XAttribute("fillId", fillId), new XAttribute("borderId", borderId), new XAttribute("xfId", 0),
                index > 0 ? new XAttribute("applyFont", 1) : null, fillId > 0 ? new XAttribute("applyFill", 1) : null,
                borderId > 0 ? new XAttribute("applyBorder", 1) : null,
                number > 0 ? new XAttribute("applyNumberFormat", 1) : null,
                alignment is null ? null : new XAttribute("applyAlignment", 1),
                style.Locked.HasValue || style.HiddenFormula ? new XAttribute("applyProtection", 1) : null,
                alignment,
                WriteCellProtection(style)));
        }
        fonts.SetAttributeValue("count", fontIds.Count);
        fills.SetAttributeValue("count", fillIds.Count);
        borders.SetAttributeValue("count", borderIds.Count);
        numberFormats.SetAttributeValue("count", codes.Count);
        return new XElement(S + "styleSheet", numberFormats.HasElements ? numberFormats : null, fonts, fills, borders,
            new XElement(S + "cellStyleXfs", new XAttribute("count", 1), new XElement(S + "xf", new XAttribute("numFmtId", 0),
                new XAttribute("fontId", 0), new XAttribute("fillId", 0), new XAttribute("borderId", 0))),
            formats, new XElement(S + "cellStyles", new XAttribute("count", 1), new XElement(S + "cellStyle",
                new XAttribute("name", "Normal"), new XAttribute("xfId", 0), new XAttribute("builtinId", 0))),
            WriteDifferentialFormats(differential, filterDifferential, sortDifferential), WriteWorkbookIndexedColors(palette));

        int NumberFormatId(CellStyle style)
        {
            if (style.BuiltInNumberFormatId is { } id) return id;
            string? code = style.NumberFormatCode;
            if (code is null)
            {
                if (style.NumberFormat is CellNumberFormat.General or CellNumberFormat.Decimal or CellNumberFormat.Percent or CellNumberFormat.Currency)
                    return style.NumberFormat switch
                    {
                        CellNumberFormat.Decimal => 4, CellNumberFormat.Percent => 10, CellNumberFormat.Currency => 7, _ => 0
                    };
                code = WorksheetNumberFormatting.PresetCode(style.NumberFormat);
            }
            if (codes.TryGetValue(code, out int existing)) return existing;
            int number = 164 + codes.Count;
            codes.Add(code, number);
            numberFormats.Add(new XElement(S + "numFmt", new XAttribute("numFmtId", number), new XAttribute("formatCode", code)));
            return number;
        }
    }
}
