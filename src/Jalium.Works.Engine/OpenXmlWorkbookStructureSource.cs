using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly XNamespace StrictChartXml = "http://purl.oclc.org/ooxml/drawingml/chart";

    private static CompatibilityNotice? WorkbookStructureReferenceBlock(XElement workbook, string part)
    {
        var ns = workbook.Name.Namespace;
        if (workbook.Elements().Any(element => element.Name.Namespace == ns && element.Name.LocalName is
            "pivotCaches" or "customWorkbookViews" or "webPublishing" or "webPublishObjects") ||
            workbook.Elements(ns + "extLst").Elements().Elements().Any(element => element.Name.LocalName != "workbookPr"))
            return WorkbookStructureSave.BlockReference(part, "源工作簿包含需要更新坐标的工作簿扩展或数据透视缓存。");
        var sheets = Items(Child(workbook, "sheets"), "sheet").ToArray();
        var printNames = new HashSet<(int Scope, string Name)>();
        foreach (var entry in Items(Child(workbook, "definedNames"), "definedName"))
        {
            string? scope = Attr(entry, "localSheetId");
            int index = Integer(scope, -1);
            string? name = Attr(entry, "name");
            if (entry.HasElements || !WorkbookReferences.CanRemapNativeStructureFormula(entry.Value) ||
                scope is not null && (index < 0 || index >= sheets.Length) ||
                name is "_xlnm._FilterDatabase" or "_xlnm.Criteria" or "_xlnm.Extract")
                return WorkbookStructureSave.BlockReference(part, "源名称包含三维引用、筛选坐标或无法确定的作用域。");
            if (!IsWorksheetPrintName(name)) continue;
            if (index < 0 || Attr(sheets[index], "name") is not { } sheet ||
                !printNames.Add((index, name!.ToUpperInvariant())) || !TryPrintReferences(entry.Value, sheet, out var ranges))
                return WorkbookStructureSave.BlockReference(part, "源打印名称包含无法确定的区域或作用域。");
            if (string.Equals(name, PrintAreaName, StringComparison.OrdinalIgnoreCase)
                ? !WorksheetPrintSettings.TryParseAreas(ranges, out _)
                : ranges.Count > 2 || ranges.Count(range => WorksheetPrintSpan.TryParseRows(range, out _)) > 1 ||
                    ranges.Count(range => WorksheetPrintSpan.TryParseColumns(range, out _)) > 1 ||
                    ranges.Any(range => !WorksheetPrintSpan.TryParseRows(range, out _) && !WorksheetPrintSpan.TryParseColumns(range, out _)))
                return WorkbookStructureSave.BlockReference(part, "源打印名称包含无法映射的打印区域或重复标题。");
        }
        return null;
    }

    private static WorksheetStructureSource ReadWorksheetStructure(PackageReader package, string part, XElement sheet,
        ImmutableArray<WorkbookTable> tables, int lastRow, int lastColumn, IReadOnlyList<string> manualParts,
        bool modeledScenarios, IReadOnlySet<string> uniqueDrawings, ref CompatibilityNotice? referenceBlock)
    {
        var ns = sheet.Name.Namespace;
        CompatibilityNotice? gridBlock = null;
        if (sheet.Elements().FirstOrDefault(element => !(element.Name == ns + "extLst" && ContainsOnlyWorksheetPaperExtension(element)) &&
            !(modeledScenarios && element.Name == ns + "scenarios") &&
            (element.Name.Namespace != ns || element.Name.LocalName is not
            ("sheetPr" or "dimension" or "sheetViews" or "sheetFormatPr" or "cols" or "sheetData" or "sheetCalcPr" or
             "sheetProtection" or "mergeCells" or "dataValidations" or "conditionalFormatting" or "phoneticPr" or
             "printOptions" or "pageMargins" or "pageSetup" or "headerFooter" or "rowBreaks" or "colBreaks" or
             "drawing" or "legacyDrawingHF" or "picture" or "tableParts"))) is { } other)
        {
            gridBlock = WorkbookStructureSave.BlockGrid(part, $"源工作表中的 {other.Name.LocalName} 需要保留原始坐标。");
        }
        if (!CanPatchWorksheetBreaks(sheet, rows: true) || !CanPatchWorksheetBreaks(sheet, rows: false))
            gridBlock ??= WorkbookStructureSave.BlockGrid(part, "源分页符坐标无法安全更新。");
        var relationshipTypes = package.RelationshipTypes(part);
        if (relationshipTypes.Any(type => type is not ("drawing" or "printerSettings" or "image" or "hyperlink" or "vmlDrawing" or "table")
            && !OutlineManualVisibilityRelationship.EndsWith("/" + type, StringComparison.Ordinal)))
            gridBlock ??= WorkbookStructureSave.BlockGrid(part, "源工作表关联含有需要保留坐标的其它部件。");
        if (sheet.Elements().Any(element => !(element.Name == ns + "extLst" && ContainsOnlyWorksheetPaperExtension(element)) &&
            (element.Name.Namespace != ns || element.Name.LocalName is
            "extLst" or "dataConsolidate" or "customSheetViews" or "oleObjects" or "controls" ||
            !modeledScenarios && element.Name == ns + "scenarios")) ||
            relationshipTypes.Any(type => type is "pivotTable" or "queryTable" or "control" or "chartEx") ||
            Items(Child(sheet, "hyperlinks"), "hyperlink").Any(link => Attr(link, "location") is not null))
            referenceBlock ??= WorkbookStructureSave.BlockReference(part, "源工作表的扩展、表格或内部链接可能引用其它工作表。");

        if (sheet.Elements(ns + "cols").Any(group => !HasOnlyAttributes(group)) ||
            NativeWorksheetColumns(sheet).Any(col => col.HasElements || Attr(col, "outlineLevel") is not (null or "0") || Flag(col, "collapsed")) ||
            Items(Child(sheet, "sheetData"), "row").Any(row => Attr(row, "outlineLevel") is not (null or "0") || Flag(row, "collapsed")))
            gridBlock ??= WorkbookStructureSave.BlockGrid(part, "源工作表包含需要同步移动的分组或列记录扩展。");
        if (Items(Child(sheet, "mergeCells"), "mergeCell").Any(merge => merge.HasElements ||
            !WorksheetPrintSettings.TryParseArea(Attr(merge, "ref") ?? "", out _)))
            gridBlock ??= WorkbookStructureSave.BlockGrid(part, "源合并区域的坐标无法确定。");
        if (Child(sheet, "dimension") is { } dimension &&
            !WorksheetPrintSettings.TryParseArea(Attr(dimension, "ref") ?? "", out _))
            gridBlock ??= WorkbookStructureSave.BlockGrid(part, "源工作表的使用区域无法确定。");
        foreach (var rules in sheet.Elements().Where(node => node.Name == ns + "conditionalFormatting" || node.Name == ns + "dataValidations"))
        {
            if (!CanRemapWorksheetRules(rules))
                referenceBlock ??= WorkbookStructureSave.BlockReference(part, "源工作表含有无法映射坐标的条件格式或数据验证。");
        }
        foreach (var col in NativeWorksheetColumns(sheet))
            lastColumn = Math.Max(lastColumn, Integer(Attr(col, "max")) - 1);
        var nativeTables = ReadStructureTables(package, part, sheet, tables);
        if (nativeTables is null)
            referenceBlock ??= WorkbookStructureSave.BlockReference(part, "源表格含有无法映射的列、公式、筛选或关联元数据。");

        string? manualPart = manualParts.Count == 1 ? manualParts[0] : null;
        if (manualParts.Count > 1 || manualPart is { } key && (package.TryXml(key) is not { } visibility ||
            visibility.Name != OutlineVisibility + "manualVisibility" || visibility.Elements().Any(item =>
                item.Name != OutlineVisibility + "row" && item.Name != OutlineVisibility + "col" || item.HasElements)))
            gridBlock ??= WorkbookStructureSave.BlockGrid(part, "源工作表的手动隐藏记录无法映射。");

        int drawingRow = -1, drawingColumn = -1;
        string? drawingPart = null;
        ImmutableArray<string> charts = [];
        int? drawingAppendOrder = ns == S && Child(sheet, "drawing") is null && !relationshipTypes.Contains("drawing") ? 0 : null;
        if (Child(sheet, "drawing") is { } link)
        {
            string? relation = RelationshipId(link);
            drawingPart = relation is null ? null : package.Related(part, "drawing", relation);
            if (drawingPart is null || package.TryXml(drawingPart) is not { } drawing ||
                (drawing.Name != WorksheetDrawing + "wsDr" && drawing.Name != StrictWorksheetDrawing + "wsDr") ||
                package.RelatedParts(part, "drawing").Count() != 1)
                referenceBlock ??= WorkbookStructureSave.BlockReference(part, "源绘图部件或其关联无法安全更新。");
            else
            {
                if (ns == S && drawing.Name == WorksheetDrawing + "wsDr" &&
                    sheet.Elements(ns + "drawing").Count() == 1 && uniqueDrawings.Contains(drawingPart))
                    drawingAppendOrder = drawing.Elements().Count();
                if (Child(sheet, "sheetFormatPr") is { } format && Flag(format, "zeroHeight"))
                    gridBlock ??= WorkbookStructureSave.BlockGrid(part, "默认隐藏行中的绘图锚点需要另外保留。");
                foreach (var anchor in drawing.Elements().SelectMany(element => NativeAnchors(element).DefaultIfEmpty()))
                {
                    if (anchor is null || !TryReadChartAnchor(anchor, out var bounds) || !WorkbookCharts.ValidAnchor(bounds))
                    {
                        gridBlock ??= WorkbookStructureSave.BlockGrid(part, "源绘图含有无法确定的锚点。");
                        continue;
                    }
                    if (bounds.Absolute is not null || bounds.Behavior == WorksheetChartAnchorBehavior.Fixed) continue;
                    drawingRow = Math.Max(drawingRow, Math.Max(bounds.From.Cell.Row, bounds.To?.Cell.Row ?? -1));
                    drawingColumn = Math.Max(drawingColumn, Math.Max(bounds.From.Cell.Column, bounds.To?.Cell.Column ?? -1));
                }
                if (drawing.Descendants().Attributes().Any(attribute => attribute.Name.LocalName is "textlink" or "fmla" &&
                    !string.IsNullOrEmpty(attribute.Value)) ||
                    package.DrawingRelationships(drawingPart).Any(edge => edge.Type == WorksheetAdvancedCharts.Relationship
                        ? edge.External : edge.Type.Split('/')[^1] is not ("chart" or "image" or "hyperlink")))
                    referenceBlock ??= WorkbookStructureSave.BlockReference(drawingPart, "源绘图含有链接单元格或其它无法重写的关系。");
                charts = [.. package.RelatedParts(drawingPart, "chart")
                    .Concat(package.RelatedParts(drawingPart, WorksheetAdvancedCharts.Relationship)).Distinct(StringComparer.OrdinalIgnoreCase)];
                foreach (string chart in charts)
                {
                    if (package.TryXml(chart) is not { } chartXml || !CanRemapChartReferences(chartXml))
                        referenceBlock ??= WorkbookStructureSave.BlockReference(chart, "源图表含有无法映射的系列公式或扩展引用。");
                }
            }
        }
        return new(lastRow, lastColumn, drawingRow, drawingColumn, drawingPart, charts,
            nativeTables ?? ImmutableDictionary<Guid, string>.Empty, gridBlock) { DrawingAppendOrder = drawingAppendOrder };
    }

    private static ImmutableDictionary<Guid, string>? ReadStructureTables(PackageReader package, string part, XElement sheet,
        ImmutableArray<WorkbookTable> tables)
    {
        var group = Child(sheet, "tableParts");
        var entries = Items(group, "tablePart").ToArray();
        var relationPaths = package.RelatedParts(part, "table").ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (entries.Length != relationPaths.Count || entries.Length != tables.Length ||
            group is not null && (!HasOnlyAttributes(group, "count") || group.Elements().Count() != entries.Length)) return null;
        var ns = sheet.Name.Namespace;
        var paths = ImmutableDictionary.CreateBuilder<Guid, string>();
        for (int index = 0; index < entries.Length; index++)
        {
            if (entries[index].HasElements || RelationshipId(entries[index]) is not { } relation ||
                package.Related(part, "table", relation) is not { } path || !relationPaths.Remove(path) ||
                package.TryXml(path) is not { } node || node.Name != ns + "table" ||
                package.RelationshipTypes(path).Count != 0 ||
                Attr(node, "displayName") != tables[index].Name || Attr(node, "connectionId") is not null ||
                node.Elements().Any(child => child.Name.Namespace != ns ||
                    child.Name.LocalName is not ("autoFilter" or "sortState" or "tableColumns" or "tableStyleInfo")))
                return null;
            var model = tables[index];
            var columns = Items(Child(node, "tableColumns"), "tableColumn").ToArray();
            if (columns.Length != model.Columns.Length || !columns.Select(column => Attr(column, "name"))
                .SequenceEqual(model.Columns.Select(column => column.Title)) || columns.Any(column =>
                    column.Elements().Any(formula => formula.Name.Namespace != ns ||
                        formula.Name.LocalName is not ("calculatedColumnFormula" or "totalsRowFormula") ||
                        formula.HasElements || formula.HasAttributes || !WorkbookReferences.CanRemapNativeStructureFormula(formula.Value))))
                return null;
            var filter = Child(node, "autoFilter");
            if (filter is not null && (!TryTableRange(Attr(filter, "ref"), out var range) || range != model.FilterRange ||
                filter.Elements().Any(element => element.Name.Namespace != ns || element.Name.LocalName is not ("filterColumn" or "sortState")) ||
                filter.Elements(ns + "filterColumn").Any(column => Integer(Attr(column, "colId"), -1) < 0 ||
                    Integer(Attr(column, "colId"), -1) >= columns.Length ||
                    column.HasElements && !model.FilterColumns.Any(item => item.Column == Integer(Attr(column, "colId"))))))
                return null;
            var sort = Child(node, "sortState") ?? Child(filter, "sortState");
            if (sort is not null && (model.SortState is null || sort.Elements().Any(key =>
                    key.Name != ns + "sortCondition" || !TryTableRange(Attr(key, "ref"), out var field) || field.Left != field.Right)))
                return null;
            paths.Add(model.Id, path);
        }
        return paths.ToImmutable();
    }

    private static bool CanRemapChartReferences(XElement chart)
    {
        var ns = chart.Name.Namespace;
        if (chart.Name != ns + "chartSpace" || ns != ChartXml && ns != StrictChartXml && ns != WorksheetAdvancedCharts.Cx) return false;
        if (ns == WorksheetAdvancedCharts.Cx && chart.Descendants().Any(node => node.Name.LocalName is "nf" or "nfFormula" or "extLst")) return false;
        return !chart.Descendants().Any(node => node.Name.LocalName is "pivotSource" or "externalData" or "sqref" or "formulaRef" ||
            node.Name.LocalName == "f" && (node.Name.Namespace != ns || node.HasElements ||
                !WorkbookReferences.CanRemapNativeStructureFormula(node.Value)));
    }

    private static IEnumerable<XElement> CoordinateRuleFormulas(XElement rule) =>
        rule.Descendants().Where(node => node.Name.LocalName is "formula" or "formula1" or "formula2" ||
            node.Name.LocalName == "cfvo" && Attr(node, "type") == "formula");

    private static bool CanRemapWorksheetRules(XElement rules)
    {
        var ns = rules.Name.Namespace;
        bool validation = rules.Name == ns + "dataValidations";
        if (rules.Descendants().Any(node => node.Name.Namespace != ns || node.Name == ns + "extLst")) return false;
        var entries = validation ? rules.Elements() : [rules];
        return entries.All(entry => (!validation || entry.Name == ns + "dataValidation") &&
            TryReadStructureAreas(Attr(entry, "sqref"), out var areas) && (!validation || areas.Length == 1) &&
            CoordinateRuleFormulas(entry).All(formula =>
                WorkbookReferences.CanRemapNativeStructureFormula(Attr(formula, "val") ?? formula.Value)));
    }

    private static bool TryReadStructureAreas(string? source, out ImmutableArray<CellRange> areas)
    {
        areas = [];
        if (source is null) return false;
        var result = ImmutableArray.CreateBuilder<CellRange>();
        foreach (string reference in source.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!WorksheetPrintSettings.TryParseArea(reference, out var area) || result.Count >= 10_000) return false;
            result.Add(area);
        }
        areas = result.ToImmutable();
        return !areas.IsEmpty;
    }
}
