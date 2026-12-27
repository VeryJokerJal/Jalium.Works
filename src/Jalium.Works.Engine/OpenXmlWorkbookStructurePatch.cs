using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static void PatchWorkbookStructure(PackageReader package, string workbookPart, XElement workbook,
        WorkbookDocument original, WorkbookStructureSave edit, WorkbookPackageLayout source,
        Dictionary<string, XElement> parts)
    {
        var names = original.Sheets.ToDictionary(sheet => sheet.Id, sheet => sheet.Name);
        var calculation = edit.UpdateCaches ? new WorkbookCalculation(edit.Baseline) : null;
        var sheets = original.Sheets.Select(sheet =>
        {
            var layout = source.Worksheets[sheet.Id];
            var element = parts.GetValueOrDefault(layout.Part) ?? package.Xml(layout.Part);
            return new StructureWorksheet(sheet, layout, element,
                Child(element, "sheetData") ?? throw new InvalidDataException("源工作表缺少单元格数据。"));
        }).ToDictionary(sheet => sheet.Model.Id);
        foreach (var (id, shared) in edit.SharedFormulas)
        {
            if (shared.Expanded.IsEmpty) continue;
            var native = sheets[id];
            ExpandStructuralSharedFormulas(native.Data, native.Native.SharedFormulas, shared.Expanded, package.Cancellation);
            parts[native.Native.Part] = native.Element;
        }
        bool stringsDeleted = false;
        foreach (var operation in edit.Operations)
        {
            package.CheckCancellation();
            if (operation is WorkbookRegionEdit region)
            {
                PatchStructureRegion(package, sheets, original, region.Map, parts, ref stringsDeleted);
                continue;
            }
            var (owner, change) = (WorkbookAxisEdit)operation;
            var touched = sheets[owner];
            if (PatchStructureGrid(package, touched.Element, touched.Data, touched.Native.Structure, touched.Model, change,
                parts, ref stringsDeleted))
                parts[touched.Native.Part] = touched.Element;
            if (package.Related(touched.Native.Part, OutlineManualVisibilityRelationship) is { } visibility)
                PatchStructureVisibility(package, visibility, change, parts);
            foreach (var sheet in sheets.Values)
            {
                bool changed = PatchStructureCellFormulas(sheet.Data, sheet.Model.Name, names[owner], change, package.Cancellation);
                changed |= PatchStructureRules(sheet.Element, sheet.Model.Name, names[owner], change, owner == sheet.Model.Id);
                if (changed) parts[sheet.Native.Part] = sheet.Element;
            }
        }

        foreach (var sheet in edit.Baseline.Sheets)
        {
            var native = sheets[sheet.Id];
            if (native.Model.ScenarioSet != sheet.ScenarioSet)
            {
                PatchWorksheetScenarios(native.Element, sheet.ScenarioSet);
                parts[native.Native.Part] = native.Element;
            }
            if (edit.SharedFormulas.TryGetValue(sheet.Id, out var shared) && !shared.Anchors.IsEmpty)
            {
                PatchSharedAnchors(native.Data, shared.Anchors, package.Cancellation);
                parts[native.Native.Part] = native.Element;
            }
            var generated = MissingTableFormulas(native, sheet);
            if (!generated.IsEmpty)
            {
                stringsDeleted |= PatchSheetCells(native.Element, native.Data, sheet, sheet, generated, edit.Baseline,
                    styles: null, calculation, package.Cancellation);
                parts[native.Native.Part] = native.Element;
            }
            if ((source.FormulaCount > 0 || edit.Layout.FormulaCount > 0) && !source.ManualCalculation &&
                RefreshStructureCaches(native.Data, sheet.Id, calculation, package.Cancellation))
                parts[native.Native.Part] = native.Element;
            foreach (string chartPath in native.Native.Structure.ChartParts)
            {
                package.CheckCancellation();
                var chart = parts.GetValueOrDefault(chartPath) ?? package.Xml(chartPath);
                bool chartChanged = false;
                foreach (var formula in chart.Descendants(chart.Name.Namespace + "f"))
                {
                    string text = formula.Value;
                    foreach (var operation in edit.Operations)
                        text = RewriteOperationFormula(text, sheet.Name, operation, names);
                    if (text == formula.Value) continue;
                    formula.Value = text;
                    formula.Parent!.Elements().Where(element => element.Name.Namespace == chart.Name.Namespace &&
                        element.Name.LocalName is "numCache" or "strCache" or "multiLvlStrCache").Remove();
                    chartChanged = true;
                }
                if (chartChanged) parts[chartPath] = chart;
            }
        }

        bool namesChanged = PatchStructureNames(workbook, original, edit, names);
        bool calculate = (edit.Layout.FormulaCount > 0 || source.Worksheets.Values.Any(sheet => !sheet.Structure.ChartParts.IsEmpty)) &&
            !source.ManualCalculation && RequestWorkbookCalculation(workbook);
        if (namesChanged || calculate) parts[workbookPart] = workbook;
        if (stringsDeleted) RemoveSharedStringCounts(package, workbookPart, parts);
    }

    private sealed record StructureWorksheet(Worksheet Model, WorksheetPackageLayout Native, XElement Element, XElement Data);

    private static ImmutableArray<WorkbookCellPatch> MissingTableFormulas(StructureWorksheet native, Worksheet sheet)
    {
        if (sheet.Tables.All(table => table.Columns.All(column => column.CalculatedFormula is null))) return [];
        var nativeCells = StructureCellFormulas(native.Data)
            .Select(formula => NativeAddress(formula.Parent!)).ToHashSet();
        var result = ImmutableArray.CreateBuilder<WorkbookCellPatch>();
        foreach (var table in sheet.Tables)
            for (int col = 0; col < table.Columns.Length; col++)
            {
                if (table.Columns[col].CalculatedFormula is null) continue;
                for (int row = table.FirstDataRow; row <= table.LastDataRow; row++)
                {
                    var address = new CellAddress(row, table.Range.Left + col);
                    if (!nativeCells.Contains(address) && sheet.Cells.GetValueOrDefault(address)?.IsFormula == true)
                        result.Add(new(address, Content: true, Style: false));
                }
            }
        return result.ToImmutable();
    }

    private static string RewriteOperationFormula(string text, string? scope, WorkbookStructureOperation operation,
        IReadOnlyDictionary<Guid, string> names) => operation switch
    {
        WorkbookAxisEdit axis => RewriteNativeStructureFormula(text, scope, names[axis.Sheet], axis.Change),
        WorkbookRegionEdit region => RewriteNativeRegionFormula(text, region.Map, scope, scope),
        _ => text
    };

    private static bool PatchStructureGrid(PackageReader package, XElement sheet, XElement data, WorksheetStructureSource native,
        Worksheet model, WorksheetStructureChange change, Dictionary<string, XElement> parts, ref bool stringsDeleted)
    {
        var drawing = native.DrawingPart is { } path ? parts.GetValueOrDefault(path) ?? package.Xml(path) : null;
        var anchors = drawing?.Elements().SelectMany(NativeAnchors).ToArray() ?? [];
        bool measure = anchors.Any(anchor => TryReadChartAnchor(anchor, out var bounds) && bounds.To is not null &&
            (bounds.Behavior != WorksheetChartAnchorBehavior.MoveAndResize || !change.Insert || change.Reorder is not null));
        var before = measure ? ReadStructureGrid(sheet, data, model) : null;
        var visibility = before is not null ? ReadNativeGridVisibility(sheet, data, before) : null;
        var metrics = visibility is not null ? NativeDrawingColumnMetrics(sheet, anchors, before!, visibility.Columns) : default;

        XNamespace ns = data.Name.Namespace;
        var rows = data.Elements(ns + "row").ToArray();
        bool ofRows = change.Axis == WorksheetAxis.Row;
        bool changed = MoveNativeWorksheetBreaks(sheet, change);
        foreach (var row in rows)
        {
            package.CheckCancellation();
            int index = Integer(Attr(row, "r")) - 1;
            int? newRow = ofRows ? change.MoveCoordinate(index) : index;
            if (newRow is null)
            {
                if (change.Insert) throw new InvalidDataException("插入将原生行移出工作表。");
                stringsDeleted |= row.Elements(ns + "c").Any(cell => Attr(cell, "t") == "s");
                row.Remove();
                changed = true;
                continue;
            }
            if (newRow != index)
            {
                row.SetAttributeValue("r", newRow.Value + 1);
                changed = true;
            }
            if (row.Attribute("spans") is { } spans)
            {
                spans.Remove();
                changed = true;
            }
            if (ofRows && newRow == index) continue;
            var cells = row.Elements(ns + "c").ToArray();
            bool columnsChanged = false;
            foreach (var cell in cells)
            {
                var address = NativeAddress(cell);
                int? position = ofRows ? newRow : change.MoveCoordinate(address.Column);
                if (position is null)
                {
                    if (change.Insert) throw new InvalidDataException("插入将原生列移出工作表。");
                    stringsDeleted |= Attr(cell, "t") == "s";
                    cell.Remove();
                }
                else if (position != change.Coordinate(address))
                    cell.SetAttributeValue("r", change.At(address, position.Value).ToString());
                else continue;
                columnsChanged = true;
            }
            if (columnsChanged && !ofRows && change.Reorder is not null)
            {
                var remaining = cells.Where(cell => cell.Parent is not null).OrderBy(cell => NativeAddress(cell).Column).ToArray();
                foreach (var cell in remaining) cell.Remove();
                row.AddFirst(remaining);
            }
            changed |= columnsChanged;
        }
        if (changed && ofRows && change.Reorder is not null)
            data.ReplaceNodes(rows.Where(row => row.Parent is not null).OrderBy(row => Integer(Attr(row, "r"))).ToArray());

        if (!ofRows) changed |= PatchStructureColumns(sheet, change);
        changed |= PatchStructureMerges(sheet, change);
        changed |= UpdateStructureDimension(sheet, data, change);
        if (drawing is not null && PatchStructureDrawing(anchors, change, before, visibility, metrics, sheet, data, package.Cancellation))
            parts[native.DrawingPart!] = drawing;
        return changed;
    }

    private static bool PatchStructureColumns(XElement sheet, WorksheetStructureChange change)
    {
        var ns = sheet.Name.Namespace;
        var groups = sheet.Elements(ns + "cols").ToArray();
        var replacements = new List<XElement>();
        bool changed = false;
        foreach (var column in NativeWorksheetColumns(sheet))
        {
            int first = Integer(Attr(column, "min")) - 1, last = Integer(Attr(column, "max")) - 1;
            var ranges = MoveBand(first, last).ToArray();
            changed |= ranges is not [var only] || only != (first, last);
            foreach (var (low, high) in ranges)
            {
                var updated = new XElement(column);
                updated.SetAttributeValue("min", low + 1);
                updated.SetAttributeValue("max", high + 1);
                replacements.Add(updated);
            }
        }
        if (!changed) return false;
        foreach (var group in groups.Skip(1)) group.Remove();
        if (replacements.Count == 0) groups[0].Remove();
        else groups[0].ReplaceNodes(replacements.OrderBy(col => Integer(Attr(col, "min"))));
        return true;

        IEnumerable<(int First, int Last)> MoveBand(int first, int last)
        {
            if (change.Reorder is { } move)
            {
                foreach (var range in move.MapAreas(first, last)) yield return range;
            }
            else if (change.Insert && first < change.Index && last >= change.Index)
            {
                yield return (first, change.Index - 1);
                yield return (change.Index + change.Count, last + change.Count);
            }
            else if (change.MoveRange(first, last) is { } range) yield return range;
        }
    }

    private static bool PatchStructureMerges(XElement sheet, WorksheetStructureChange change)
    {
        if (Child(sheet, "mergeCells") is not { } group) return false;
        bool changed = false;
        int count = 0;
        foreach (var merge in Items(group, "mergeCell").ToArray())
        {
            if (!WorksheetPrintSettings.TryParseArea(Attr(merge, "ref") ?? "", out var original))
                throw new InvalidDataException("源合并区域无效。");
            if (change.MoveCellRange(original) is not { Count: > 1 } range)
            {
                merge.Remove();
                changed = true;
                continue;
            }
            if (range != original)
            {
                merge.SetAttributeValue("ref", range.ToString());
                changed = true;
            }
            count++;
        }
        if (!changed) return false;
        if (count == 0) group.Remove();
        else if (group.Attribute("count") is not null) group.SetAttributeValue("count", count);
        return true;
    }

    private static bool UpdateStructureDimension(XElement sheet, XElement data, WorksheetStructureChange change)
    {
        if (Child(sheet, "dimension") is not { } dimension) return false;
        if (!WorksheetPrintSettings.TryParseArea(Attr(dimension, "ref") ?? "", out var old))
            throw new InvalidDataException("源工作表的使用区域无效。");
        var areas = change.MoveAreas(old).ToArray();
        string reference = areas.Length == 0 ? "A1" :
            new CellRange(new(areas.Min(range => range.Top), areas.Min(range => range.Left)),
                new(areas.Max(range => range.Bottom), areas.Max(range => range.Right))).ToString();
        if (!data.HasElements) reference = "A1";
        if (reference == Attr(dimension, "ref")) return false;
        dimension.SetAttributeValue("ref", reference);
        return true;
    }

    private static void PatchStructureVisibility(PackageReader package, string path, WorksheetStructureChange change,
        Dictionary<string, XElement> parts)
    {
        var root = parts.GetValueOrDefault(path) ?? package.Xml(path);
        bool rows = change.Axis == WorksheetAxis.Row;
        string key = rows ? "r" : "c";
        bool changed = false;
        foreach (var element in root.Elements(OutlineVisibility + (rows ? "row" : "col")).ToArray())
        {
            int position = Integer(Attr(element, key)) - 1;
            int? next = change.MoveCoordinate(position);
            if (next == position) continue;
            if (next is { } coordinate) element.SetAttributeValue(key, coordinate + 1);
            else element.Remove();
            changed = true;
        }
        if (changed) parts[path] = root;
    }

    private static bool PatchStructureCellFormulas(XElement data, string sheet, string edited, WorksheetStructureChange change,
        CancellationToken token)
    {
        bool changed = false;
        foreach (var formula in StructureCellFormulas(data))
        {
            token.ThrowIfCancellationRequested();
            if (Attr(formula, "t") == "shared") continue;
            string text = RewriteNativeStructureFormula(formula.Value, sheet, edited, change);
            if (text == formula.Value) continue;
            formula.Value = text;
            changed = true;
        }
        return changed;
    }

    private static bool RefreshStructureCaches(XElement data, Guid sheet, WorkbookCalculation? calculation, CancellationToken token)
    {
        bool changed = false;
        var ns = data.Name.Namespace;
        foreach (var formula in StructureCellFormulas(data))
        {
            token.ThrowIfCancellationRequested();
            var cell = formula.Parent!;
            var value = calculation?.Value(sheet, NativeAddress(cell)) ?? FormulaValue.Blank;
            var cache = new XElement(ns + "c");
            WriteCellValue(cache, IsPortableCache(value) ? value : FormulaValue.Blank, formula: true);
            if (Attr(cache, "t") == Attr(cell, "t") && Child(cache, "v")?.Value == Child(cell, "v")?.Value) continue;
            Child(cell, "v")?.Remove();
            cell.SetAttributeValue("t", Attr(cache, "t"));
            if (Child(cache, "v") is { } stored) cell.Add(stored);
            changed = true;
        }
        return changed;
    }

    private static IEnumerable<XElement> StructureCellFormulas(XElement data)
    {
        var ns = data.Name.Namespace;
        return data.Elements(ns + "row").Elements(ns + "c").Elements(ns + "f");
    }

    private static bool PatchStructureNames(XElement workbook, WorkbookDocument original, WorkbookStructureSave edit,
        IReadOnlyDictionary<Guid, string> names)
    {
        bool changed = false;
        var group = Child(workbook, "definedNames");
        foreach (var name in Items(group, "definedName").ToArray())
        {
            var scope = Attr(name, "localSheetId") is { } index ? original.Sheets[Integer(index)] : null;
            string? text = name.Value;
            if (scope is not null && IsWorksheetPrintName(Attr(name, "name")) &&
                edit.Operations.OfType<WorkbookAxisEdit>().Any(axis => axis.Sheet == scope.Id))
            {
                int nativeIndex = Integer(Attr(name, "localSheetId"));
                var updated = edit.Baseline.Sheets[nativeIndex];
                if (scope.PrintSettings != updated.PrintSettings)
                    text = WriteWorksheetPrintNames(updated, nativeIndex)
                        .FirstOrDefault(entry => string.Equals(Attr(entry, "name"), Attr(name, "name"), StringComparison.OrdinalIgnoreCase))?.Value;
            }
            else if (!IsWorksheetPrintName(Attr(name, "name")))
                foreach (var operation in edit.Operations)
                    text = RewriteOperationFormula(text!, scope?.Name, operation, names);
            if (text == name.Value) continue;
            if (text is null) name.Remove();
            else name.Value = text;
            changed = true;
        }
        if (changed && group is { HasElements: false }) group.Remove();
        return changed;
    }

    private static bool PatchStructureRules(XElement sheet, string owner, string edited, WorksheetStructureChange change, bool local)
    {
        bool changed = false;
        var ns = sheet.Name.Namespace;
        foreach (var formatting in sheet.Elements(ns + "conditionalFormatting").ToArray())
        {
            if (!TryReadStructureAreas(Attr(formatting, "sqref"), out var original))
                throw new InvalidDataException("源条件格式区域无效。");
            var revised = local ? original.SelectMany(change.MoveAreas).ToArray() : original.ToArray();
            if (revised.Length == 0)
            {
                formatting.Remove();
                changed = true;
                continue;
            }
            if (!revised.SequenceEqual(original))
            {
                formatting.SetAttributeValue("sqref", string.Join(' ', revised.Select(range => range.ToString())));
                changed = true;
            }
            foreach (var rule in formatting.Elements(ns + "cfRule"))
            {
                int delta = local && change.Reorder is not null && Attr(rule, "type") == "expression"
                    ? change.FormulaAnchorDelta(original[0], revised[0]) : 0;
                changed |= PatchStructureRuleFormulas(rule, owner, edited, change, delta);
            }
        }

        if (Child(sheet, "dataValidations") is not { } rules) return changed;
        bool countChanged = false;
        foreach (var rule in rules.Elements().ToArray())
        {
            if (!TryReadStructureAreas(Attr(rule, "sqref"), out var original) || original.Length != 1)
                throw new InvalidDataException("源数据验证区域无效。");
            var revised = local ? change.MoveAreas(original[0]).ToArray() : [original[0]];
            if (revised is [var area] && area == original[0])
            {
                changed |= PatchStructureRuleFormulas(rule, owner, edited, change, 0);
                continue;
            }
            foreach (var areaPart in revised)
            {
                var copy = new XElement(rule);
                copy.SetAttributeValue("sqref", areaPart.ToString());
                PatchStructureRuleFormulas(copy, owner, edited, change, change.FormulaAnchorDelta(original[0], areaPart));
                rule.AddBeforeSelf(copy);
            }
            rule.Remove();
            countChanged |= revised.Length != 1;
            changed = true;
        }
        if (countChanged && !rules.HasElements) rules.Remove();
        else if (countChanged && rules.Attribute("count") is not null) rules.SetAttributeValue("count", rules.Elements().Count());
        return changed;
    }

    private static bool PatchStructureRuleFormulas(XElement rule, string sheet, string edited, WorksheetStructureChange change, int delta)
    {
        bool changed = false;
        foreach (var formula in CoordinateRuleFormulas(rule))
        {
            var attribute = formula.Name.LocalName == "cfvo" ? formula.Attribute("val") : null;
            string old = attribute?.Value ?? formula.Value;
            string text = RewriteNativeStructureFormula(old, sheet, edited, change, delta);
            if (text == old) continue;
            if (attribute is null) formula.Value = text;
            else attribute.Value = text;
            changed = true;
        }
        return changed;
    }

    private static string RewriteNativeStructureFormula(string text, string? sheet, string edited, WorksheetStructureChange change, int delta = 0)
    {
        bool hasEquals = text.StartsWith('=');
        string formula = hasEquals ? text : "=" + text;
        string revised = WorkbookReferences.RewriteStructure(change.RelocateAxis(formula, delta), sheet, edited, change);
        return hasEquals ? revised : revised[1..];
    }
}
