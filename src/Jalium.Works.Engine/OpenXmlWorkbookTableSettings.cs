using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static void PatchWorkbookTableSettings(PackageReader package, string workbookPart, XElement workbook,
        WorkbookDocument document, WorkbookTablePackageEdit edit, WorkbookPackageLayout source, Dictionary<string, XElement> parts)
    {
        var calculation = new WorkbookCalculation(document);
        foreach (var change in edit.Tables)
        {
            package.CheckCancellation();
            var table = parts.GetValueOrDefault(change.Part) ?? package.Xml(change.Part);
            PatchTableCoordinates(table, change.Before, change.After, sameColumnPositions: true);
            PatchTableSettings(table, change, calculation);
            parts[change.Part] = table;
        }

        foreach (var group in edit.Tables.Where(change => change.UpdatesVisibility).GroupBy(change => change.Sheet))
        {
            var bands = group.SelectMany(change => new[] { change.Before.FilterRange, change.After.FilterRange });
            PatchTableRowVisibility(package, source.Worksheets[group.Key].Part, parts, bands, calculation.GetRowVisibility(group.Key));
        }
        if (!edit.References.IsEmpty)
            PatchTableReferenceFields(package, workbookPart, workbook, edit.References, source, parts);
    }

    private static void PatchTableSettings(XElement part, WorkbookNativeTableChange change, WorkbookCalculation calculation)
    {
        var (before, after) = (change.Before, change.After);
        var ns = part.Name.Namespace;
        if (before.Name != after.Name)
        {
            part.SetAttributeValue("name", after.Name);
            part.SetAttributeValue("displayName", after.Name);
        }
        if (before.HasTotalsRow != after.HasTotalsRow)
        {
            part.SetAttributeValue("totalsRowCount", after.HasTotalsRow ? 1 : null);
            part.SetAttributeValue("totalsRowShown", after.HasTotalsRow ? null : 0);
        }
        var columns = Child(part, "tableColumns")!;
        int index = 0;
        foreach (var raw in Items(columns, "tableColumn"))
        {
            var old = before.Columns[index];
            var current = after.Columns[index++];
            if (old.Title != current.Title) raw.SetAttributeValue("name", current.Title);
            if (old.TotalsLabel != current.TotalsLabel) raw.SetAttributeValue("totalsRowLabel", current.TotalsLabel);
            if (old.TotalsFunction != current.TotalsFunction)
                raw.SetAttributeValue("totalsRowFunction", current.TotalsFunction == WorkbookTableTotalsFunction.None
                    ? null : WriteTableTotalsFunction(current.TotalsFunction));
        }

        if (before.Style != after.Style)
        {
            var old = before.Style ?? new WorkbookTableStyle();
            var current = after.Style ?? new WorkbookTableStyle();
            var style = Child(part, "tableStyleInfo");
            if (style is null)
            {
                style = new XElement(ns + "tableStyleInfo", new XAttribute("showFirstColumn", current.HighlightFirst ? 1 : 0),
                    new XAttribute("showLastColumn", current.HighlightLast ? 1 : 0),
                    new XAttribute("showRowStripes", current.RowStripes ? 1 : 0),
                    new XAttribute("showColumnStripes", current.ColumnStripes ? 1 : 0));
                style.SetAttributeValue("name", current.Name);
                columns.AddAfterSelf(style);
            }
            else
            {
                if (old.Name != current.Name) style.SetAttributeValue("name", current.Name);
                SetFlag("showFirstColumn", old.HighlightFirst, current.HighlightFirst);
                SetFlag("showLastColumn", old.HighlightLast, current.HighlightLast);
                SetFlag("showRowStripes", old.RowStripes, current.RowStripes);
                SetFlag("showColumnStripes", old.ColumnStripes, current.ColumnStripes);
            }

            void SetFlag(string field, bool previous, bool value)
            {
                if (previous != value) style.SetAttributeValue(field, value ? 1 : 0);
            }
        }
        if (change.FiltersChanged || change.UpdatesVisibility)
            PatchTableFilterSettings(part, change, calculation);
    }

    private static void PatchTableFilterSettings(XElement part, WorkbookNativeTableChange change, WorkbookCalculation calculation)
    {
        var ns = part.Name.Namespace;
        var filter = Child(part, "autoFilter");
        if (!change.After.ShowFilterButtons)
        {
            if (filter is null) return;
            if (Child(filter, "sortState") is { } sort)
            {
                sort.Remove();
                filter.AddAfterSelf(sort);
            }
            filter.Remove();
            return;
        }
        if (filter is null)
        {
            filter = new XElement(ns + "autoFilter");
            part.AddFirst(filter);
        }
        UpdateTableReference(filter, change.After.FilterRange);

        var original = filter.Elements(ns + "filterColumn").ToDictionary(column => Integer(Attr(column, "colId")));
        foreach (var column in original.Values) column.Remove();
        var sortState = Child(filter, "sortState");
        foreach (var definition in change.After.FilterColumns.OrderBy(column => column.Column))
        {
            var criterion = original.GetValueOrDefault(definition.Column);
            bool dynamic = definition.Criteria is WorksheetRankFilter or WorksheetDynamicFilter;
            if (criterion is null || dynamic || !WorkbookTablePackageEdit.SameFilterColumn(change.Before, definition))
            {
                var bounds = dynamic ? calculation.GetFilterBounds(change.Sheet, change.After.FilterRange, definition.Column, definition.Criteria) : null;
                var rule = WriteFilterCriteria(definition.Criteria, bounds, ImmutableDictionary<WorksheetColorFilter, int>.Empty);
                if (ns != S)
                    foreach (var element in rule.DescendantsAndSelf().Where(element => element.Name.Namespace == S))
                        element.Name = ns + element.Name.LocalName;
                criterion ??= new XElement(ns + "filterColumn", new XAttribute("colId", definition.Column));
                criterion.ReplaceNodes(rule);
            }
            if (sortState is null) filter.Add(criterion);
            else sortState.AddBeforeSelf(criterion);
        }
        foreach (var (index, column) in original)
            if (!column.HasElements && change.After.FilterColumns.All(rule => rule.Column != index))
            {
                if (sortState is null) filter.Add(column);
                else sortState.AddBeforeSelf(column);
            }
    }

    private static void PatchTableReferenceFields(PackageReader package, string workbookPart, XElement workbook,
        WorkbookTableReferenceRewriter references, WorkbookPackageLayout source, Dictionary<string, XElement> parts)
    {
        foreach (var definition in Items(Child(workbook, "definedNames"), "definedName"))
        {
            string text = RewriteNativeTableReference(definition.Value, references);
            if (text == definition.Value) continue;
            definition.Value = text;
            parts[workbookPart] = workbook;
        }
        foreach (var (sheetId, native) in source.Worksheets)
        {
            package.CheckCancellation();
            var sheet = parts.GetValueOrDefault(native.Part) ?? package.Xml(native.Part);
            bool changed = false;
            foreach (var group in Items(sheet, "conditionalFormatting").Concat(Items(Child(sheet, "dataValidations"), "dataValidation")))
            {
                if (!TryReadStructureAreas(Attr(group, "sqref"), out var areas))
                    throw new InvalidDataException("源规则应用区域无效。");
                var first = new CellAddress(areas[0].Top, areas[0].Left);
                foreach (var formula in CoordinateRuleFormulas(group))
                {
                    var attribute = formula.Name.LocalName == "cfvo" ? formula.Attribute("val") : null;
                    string current = attribute?.Value ?? formula.Value;
                    string text = RewriteNativeTableReference(current, references, sheetId, first);
                    if (text == current) continue;
                    if (attribute is null) formula.Value = text;
                    else attribute.Value = text;
                    changed = true;
                }
            }
            if (changed) parts[native.Part] = sheet;
            foreach (string path in native.Structure.ChartParts)
            {
                var chart = parts.GetValueOrDefault(path) ?? package.Xml(path);
                foreach (var formula in chart.Descendants(chart.Name.Namespace + "f"))
                {
                    string text = RewriteNativeTableReference(formula.Value, references);
                    if (text == formula.Value) continue;
                    formula.Value = text;
                    parts[path] = chart;
                }
            }
        }
    }

    private static string RewriteNativeTableReference(string text, WorkbookTableReferenceRewriter references, Guid? sheet = null,
        CellAddress? address = null)
    {
        bool hasEquals = text.StartsWith('=');
        string original = hasEquals ? text : "=" + text;
        string revised = references.Rewrite(original, sheet, address);
        if (revised == original) return text;
        revised = WorkbookReferences.OpenXmlTableRows(revised);
        return hasEquals ? revised : revised[1..];
    }
}
