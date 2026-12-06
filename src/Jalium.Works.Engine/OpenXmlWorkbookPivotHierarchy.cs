using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    // Excel uses this item index for a skipped category before the measure on a collapsed column.
    private const int MissingPivotItemIndex = 1_048_832;

    private static bool IsPivotLayoutExtension(XElement element) => element.Name.LocalName == "extLst" &&
        element.Elements().All(extension => Attr(extension, "uri") == "{747A6164-185A-40DC-8AA5-F01512510D54}" &&
            extension.Elements().All(item => item.Name == XName.Get("pivotTableDefinition16",
                "http://schemas.microsoft.com/office/spreadsheetml/2016/pivotdefaultlayout") &&
                !item.HasElements && item.Attributes().All(attribute => attribute.IsNamespaceDeclaration)));

    private static ImmutableArray<WorkbookPivotMember>? ReadCollapsedPivotMembers(WorkbookPivotDefinition definition,
        XElement[] metadata, FormulaValue[][] members)
    {
        var collapsed = ImmutableArray.CreateBuilder<WorkbookPivotMember>();
        var comparer = new WorkbookPivots.MemberComparer();
        foreach (int field in WorkbookPivots.BranchFields(definition))
        {
            if ((uint)field >= (uint)metadata.Length) return null;
            var seen = new HashSet<FormulaValue>(comparer);
            foreach (var item in Items(Child(metadata[field], "items"), "item"))
            {
                if (Attr(item, "sd") is not ("0" or "false") || Attr(item, "t") is not (null or "data")) continue;
                int index = Integer(Attr(item, "x"), -1);
                if ((uint)index >= (uint)members[field].Length) return null;
                var member = members[field][index];
                if (seen.Add(member)) collapsed.Add(new(field, member));
            }
        }
        return collapsed.ToImmutable();
    }

    private static WorkbookPivotNativeView? ReadTabularPivotView(XElement xml, WorkbookPivotDefinition definition,
        XElement[] metadata, FormulaValue[][] members)
    {
        if (Attr(xml, "compact") is not ("0" or "false") || Attr(xml, "outline") is "1" or "true") return null;
        var location = Child(xml, "location");
        int first = Integer(Attr(location, "firstHeaderRow"), 0);
        int height = Integer(Attr(location, "firstDataRow"), -1);
        if (first < 0 || height is < 1 or > WorkbookPivots.MaximumFields + 2 ||
            first > height - Math.Max(1, definition.ColumnFields.Length)) return null;
        var items = new Dictionary<int, FormulaValue?[]>();
        foreach (int field in definition.RowFields.Concat(definition.ColumnFields))
        {
            if ((uint)field >= (uint)metadata.Length || items.ContainsKey(field)) return null;
            var source = metadata[field];
            if (Attr(source, "outline") is "1" or "true" || Attr(source, "compact") is "1" or "true") return null;
            var index = new List<FormulaValue?>();
            foreach (var item in Items(Child(source, "items"), "item"))
            {
                if (index.Count >= WorkbookPivots.MaximumCacheCells || Attr(item, "h") is "1" or "true" ||
                    Attr(item, "f") is "1" or "true") return null;
                int shared = Integer(Attr(item, "x"), -1);
                if (Attr(item, "t") is not (null or "data")) index.Add(null);
                else if ((uint)shared >= (uint)members[field].Length) return null;
                else index.Add(members[field][shared]);
            }
            items.Add(field, index.ToArray());
        }
        var collapsed = WorkbookPivots.CollapsedByField(definition.CollapsedMembers);
        var rows = ReadAxis("rowItems", definition.RowFields, definition.ColumnTotals, 1);
        var columns = ReadAxis("colItems", definition.ColumnFields, definition.RowTotals, definition.Measures.Length);
        return rows is { } r && columns is { } c ? new(first, height, r, c) : null;

        ImmutableArray<ImmutableArray<FormulaValue>>? ReadAxis(string name, ImmutableArray<int> fields, bool totals, int measures)
        {
            if (fields.IsEmpty) return [[]];
            if (Child(xml, name) is not { } axis) return null;
            var result = ImmutableArray.CreateBuilder<ImmutableArray<FormulaValue>>();
            ImmutableArray<FormulaValue> previous = [];
            int data = 0, grand = 0;
            foreach (var line in Items(axis, "i"))
            {
                if (data + grand >= WorkbookPivots.MaximumOutputCells) return null;
                int measure = Integer(Attr(line, "i"), 0);
                if (Attr(line, "t") == "grand")
                {
                    if (!totals || measure != grand || ++grand > measures) return null;
                    continue;
                }
                if (grand > 0 || Attr(line, "t") is not (null or "data") || measure != data++ % measures) return null;
                if (measure > 0) continue;
                int repeated = Integer(Attr(line, "r"), 0);
                if (repeated < 0 || repeated > previous.Length || repeated >= fields.Length) return null;
                var labels = ImmutableArray.CreateBuilder<FormulaValue>(fields.Length);
                labels.AddRange(previous.AsSpan()[..repeated]);
                foreach (var entry in Items(line, "x"))
                {
                    int depth = labels.Count;
                    if (depth == fields.Length || depth > 0 && IsCollapsed(fields[depth - 1], labels[depth - 1])) break;
                    int field = fields[depth], index = Integer(Attr(entry, "v"), 0);
                    if ((uint)index >= (uint)items[field].Length || items[field][index] is not { } value) return null;
                    labels.Add(value);
                }
                if (labels.Count == 0 || labels.Count < fields.Length && !IsCollapsed(fields[labels.Count - 1], labels[^1]))
                    return null;
                previous = labels.ToImmutable();
                result.Add(previous);
            }
            return data % measures == 0 && grand == (totals ? measures : 0) ? result.ToImmutable() : null;
        }

        bool IsCollapsed(int field, FormulaValue member) => collapsed.TryGetValue(field, out var values) && values.Contains(member);
    }

    private static bool PivotValuesMatch(Worksheet sheet, WorkbookPivots.ProjectionState state, bool nativeOrder)
    {
        var values = state.Projection;
        var addresses = nativeOrder ? state.Coordinates.Keys : WorkbookPivots.Addresses(values.Range);
        foreach (var address in addresses)
        {
            var cell = sheet.Cells.GetValueOrDefault(address);
            if (cell?.IsFormula == true) return false;
            var actual = cell is null ? FormulaValue.Blank : FormulaValue.FromCell(cell);
            var expected = values.ValueAt(address);
            if (actual == expected) continue;
            if (!nativeOrder || actual.Kind != FormulaValueKind.Number || expected.Kind != FormulaValueKind.Number ||
                Math.Abs(actual.Number - expected.Number) > Math.Max(Math.Abs(expected.Number), Math.Abs(actual.Number)) * 1e-13)
                return false;
        }
        return true;
    }
}
