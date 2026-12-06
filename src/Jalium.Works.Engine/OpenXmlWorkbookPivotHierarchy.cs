using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    // Excel uses this item index for a skipped category before the measure on a collapsed column.
    private const int MissingPivotItemIndex = 1_048_832;

    private static readonly XNamespace PivotLabels2010 = "http://schemas.microsoft.com/office/spreadsheetml/2009/9/main";
    private const string PivotLabelsTableExtension = "{962EF5D1-5CA2-4c93-8EF4-DBF5C05439D2}";
    private const string PivotLabelsFieldExtension = "{2946ED86-A175-432a-8AC1-64E0C546D7DE}";
    private const string PivotDefaultLayoutExtension = "{747A6164-185A-40DC-8AA5-F01512510D54}";

    private static bool IsPivotLayoutExtension(XElement element) => element.Name == S + "extLst" &&
        element.Elements().All(extension => Attr(extension, "uri") switch
        {
            PivotLabelsTableExtension => ValidExtensionLeaf(extension, PivotLabels2010 + "pivotTableDefinition", "fillDownLabelsDefault", "hideValuesRow"),
            PivotDefaultLayoutExtension => ValidExtensionLeaf(extension, XName.Get("pivotTableDefinition16",
                "http://schemas.microsoft.com/office/spreadsheetml/2016/pivotdefaultlayout")),
            _ => false
        });

    private static bool ValidExtensionLeaf(XElement extension, XName name, params string[] allowed) =>
        extension.Elements().Count() == 1 && extension.Element(name) is { HasElements: false } item &&
        item.Attributes().All(attribute => attribute.IsNamespaceDeclaration ||
            attribute.Name.NamespaceName.Length == 0 && allowed.Contains(attribute.Name.LocalName));

    private static bool PivotFlag(string? value) => value is "1" or "true";

    private static bool PivotDefaultOn(string? value) => value is null || PivotFlag(value);

    private static WorkbookPivotReportLayout? ReadPivotReportLayout(XElement table, ImmutableArray<int> rows, XElement[] metadata)
    {
        bool compact = PivotDefaultOn(Attr(table, "compact"));
        var form = compact ? WorkbookPivotReportForm.Compact :
            PivotFlag(Attr(table, "outline")) ? WorkbookPivotReportForm.Outline : WorkbookPivotReportForm.Tabular;
        bool repeatDefault = PivotFlag(Attr(Child(table, "extLst")?.Descendants(PivotLabels2010 + "pivotTableDefinition")
            .FirstOrDefault(), "fillDownLabelsDefault"));
        var settings = ImmutableArray.CreateBuilder<WorkbookPivotRowFieldLayout>();
        for (int depth = 0; depth < rows.Length; depth++)
        {
            int field = rows[depth];
            if ((uint)field >= (uint)metadata.Length) return null;
            var axis = metadata[field];
            if (Attr(axis, "compact") is { } compactField && PivotFlag(compactField) != compact ||
                !compact && Attr(axis, "outline") is { } outlineField &&
                    PivotFlag(outlineField) != (form == WorkbookPivotReportForm.Outline) ||
                PivotFlag(Attr(axis, "insertBlankRow")) ||
                axis.Attributes().Any(attribute => attribute.Name.LocalName.EndsWith("Subtotal", StringComparison.Ordinal) &&
                    attribute.Name.LocalName != "defaultSubtotal" && PivotFlag(attribute.Value)))
                return null;

            var ext = Child(axis, "extLst");
            if (ext is not null && ext.Elements().Any(extension => Attr(extension, "uri") != PivotLabelsFieldExtension ||
                !ValidExtensionLeaf(extension, PivotLabels2010 + "pivotField", "fillDownLabels"))) return null;

            string? repeat = Attr(ext?.Descendants(PivotLabels2010 + "pivotField").FirstOrDefault(), "fillDownLabels");
            bool labels = repeat is null ? repeatDefault : PivotFlag(repeat);
            var subtotal = WorkbookPivotSubtotalPosition.None;
            if (depth + 1 < rows.Length && PivotDefaultOn(Attr(axis, "defaultSubtotal")))
                subtotal = form != WorkbookPivotReportForm.Tabular && PivotDefaultOn(Attr(axis, "subtotalTop"))
                    ? WorkbookPivotSubtotalPosition.Top : WorkbookPivotSubtotalPosition.Bottom;
            if (labels || subtotal != WorkbookPivotSubtotalPosition.None) settings.Add(new(field, labels, subtotal));
        }
        return new(form) { RowFields = settings.ToImmutable() };
    }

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

    private sealed record NativeRow(ImmutableArray<FormulaValue> Key, WorkbookPivots.PivotRowKind Kind);
    private sealed record NativeAxis(ImmutableArray<ImmutableArray<FormulaValue>> Keys, ImmutableArray<NativeRow> Lines);
    private sealed record NativePivotView(WorkbookPivotNativeView View, ImmutableArray<NativeRow> Rows);

    private static NativePivotView? ReadPivotNativeView(XElement xml, WorkbookPivotDefinition definition,
        XElement[] metadata, FormulaValue[][] members)
    {
        var location = Child(xml, "location");
        int first = Integer(Attr(location, "firstHeaderRow"), 0);
        int height = Integer(Attr(location, "firstDataRow"), -1);
        if (first < 0 || height is < 1 or > WorkbookPivots.MaximumLayoutFields + 2 ||
            first > height - definition.ColumnFields.Length) return null;
        var items = new Dictionary<int, FormulaValue?[]>();
        foreach (int field in definition.RowFields.Concat(definition.ColumnFields).Concat(definition.Filters.Select(filter => filter.Field)))
        {
            if ((uint)field >= (uint)metadata.Length || items.ContainsKey(field)) return null;
            var calculated = definition.CalculatedItems.Where(item => item.Field == field)
                .Select(item => FormulaValue.String(item.Name)).ToHashSet();
            var index = new List<FormulaValue?>();
            foreach (var item in Items(Child(metadata[field], "items"), "item"))
            {
                if (index.Count >= WorkbookPivots.MaximumCacheCells) return null;
                int shared = Integer(Attr(item, "x"), -1);
                if (Attr(item, "t") is not (null or "data")) index.Add(null);
                else if ((uint)shared >= (uint)members[field].Length ||
                    PivotFlag(Attr(item, "f")) && !calculated.Contains(members[field][shared])) return null;
                else index.Add(members[field][shared]);
            }
            items.Add(field, index.ToArray());
        }

        var collapsed = WorkbookPivots.CollapsedByField(definition.CollapsedMembers);
        var rows = ReadAxis("rowItems", definition.RowFields, definition.ColumnTotals, 1, rowAxis: true);
        var columns = ReadAxis("colItems", definition.ColumnFields, definition.RowTotals, definition.Measures.Length, rowAxis: false);
        if (rows is null || columns is null) return null;
        var order = ImmutableArray.CreateBuilder<ImmutableArray<FormulaValue>>(metadata.Length);
        for (int field = 0; field < metadata.Length; field++)
            order.Add(items.TryGetValue(field, out var fieldItems)
                ? [.. fieldItems.Where(item => item.HasValue).Select(item => item!.Value).Distinct()]
                : []);
        return new(new(first, height, rows.Keys, columns.Keys) { FieldMembers = order.MoveToImmutable() }, rows.Lines);

        NativeAxis? ReadAxis(string name, ImmutableArray<int> fields, bool totals, int measures, bool rowAxis)
        {
            if (fields.IsEmpty) return new([[]], rowAxis ? [new([], WorkbookPivots.PivotRowKind.Detail)] : []);
            if (Child(xml, name) is not { } axis) return null;
            var leaves = ImmutableArray.CreateBuilder<ImmutableArray<FormulaValue>>();
            var lines = ImmutableArray.CreateBuilder<NativeRow>();
            ImmutableArray<FormulaValue> previous = [];
            int data = 0, grand = 0;
            foreach (var line in Items(axis, "i"))
            {
                if (data + grand >= WorkbookPivots.MaximumOutputCells) return null;
                int measure = Integer(Attr(line, "i"), 0);
                var type = Attr(line, "t");
                if (type == "grand")
                {
                    if (!totals || measure != grand || ++grand > measures) return null;
                    continue;
                }
                bool subtotal = rowAxis && type == "default";
                if (grand > 0 || !subtotal && type is not (null or "data") || measure != data++ % measures) return null;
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
                if (labels.Count == 0) return null;
                bool parent = labels.Count < fields.Length;
                bool folded = parent && IsCollapsed(fields[labels.Count - 1], labels[^1]);
                var kind = subtotal ? WorkbookPivots.PivotRowKind.Subtotal : parent && !folded
                    ? WorkbookPivots.PivotRowKind.Heading : WorkbookPivots.PivotRowKind.Detail;
                if (kind != WorkbookPivots.PivotRowKind.Detail && (!rowAxis || !parent || folded ||
                    definition.ReportLayout is null ||
                    kind == WorkbookPivots.PivotRowKind.Heading && definition.ReportLayout.Form == WorkbookPivotReportForm.Tabular))
                    return null;

                previous = labels.ToImmutable();
                if (rowAxis) lines.Add(new(previous, kind));
                if (kind == WorkbookPivots.PivotRowKind.Detail) leaves.Add(previous);
            }
            return data % measures == 0 && grand == (totals ? measures : 0) ? new(leaves.ToImmutable(), lines.ToImmutable()) : null;
        }

        bool IsCollapsed(int field, FormulaValue member) => collapsed.TryGetValue(field, out var values) && values.Contains(member);
    }

    private static bool PivotRowsMatch(WorkbookPivots.ProjectionState state, ImmutableArray<NativeRow> native)
    {
        if (state.RowLines.Length != native.Length) return false;
        var comparer = new WorkbookPivots.MemberComparer();
        for (int row = 0; row < native.Length; row++)
            if (state.RowLines[row].Kind != native[row].Kind || !comparer.Equals(state.RowLines[row].Key, native[row].Key))
                return false;
        return true;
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
