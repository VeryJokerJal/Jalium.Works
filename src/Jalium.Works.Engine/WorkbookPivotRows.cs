using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public static partial class WorkbookPivots
{
    internal enum PivotRowKind { Detail, Heading, Subtotal }

    internal sealed record PivotRow(ImmutableArray<FormulaValue> Key, PivotRowKind Kind, int? Summary)
    {
        internal bool IsSubtotal => Kind == PivotRowKind.Subtotal || Kind == PivotRowKind.Heading && Summary is not null;
    }

    private static int LabelColumnsFor(WorkbookPivotDefinition definition) =>
        definition.ReportLayout?.Form == WorkbookPivotReportForm.Compact ? 1 : Math.Max(1, definition.RowFields.Length);

    private static int FirstHeaderRowFor(WorkbookPivotDefinition definition) => definition.ReportLayout is null ? 0 : 1;

    private static int CommonPrefix(ImmutableArray<FormulaValue> left, ImmutableArray<FormulaValue> right)
    {
        int count = Math.Min(left.Length, right.Length);
        int index = 0;
        while (index < count && Members.Equals(left[index], right[index])) index++;
        return index;
    }

    private sealed class PivotRows(WorkbookPivotDefinition definition, GroupAxis axis)
    {
        private readonly WorkbookPivotReportLayout? _layout = definition.ReportLayout;
        private readonly Dictionary<int, WorkbookPivotRowFieldLayout> _options =
            definition.ReportLayout?.RowFields.ToDictionary(item => item.Field) ?? [];

        private WorkbookPivotRowFieldLayout? Options(int level) => _options.GetValueOrDefault(definition.RowFields[level]);
        private WorkbookPivotSubtotalPosition Subtotal(int level) => Options(level)?.Subtotal ?? WorkbookPivotSubtotalPosition.None;

        internal ImmutableArray<int> SubtotalDepths =>
            [.. Enumerable.Range(0, definition.RowFields.Length).Where(level => Subtotal(level) != WorkbookPivotSubtotalPosition.None)
                .Select(level => level + 1)];

        internal ImmutableArray<PivotRow> Build(int[] order)
        {
            var lines = ImmutableArray.CreateBuilder<PivotRow>(order.Length);
            if (_layout is null)
            {
                foreach (int index in order) lines.Add(new(axis.Groups[index].Key, PivotRowKind.Detail, index));
                return lines.MoveToImmutable();
            }

            ImmutableArray<FormulaValue> previous = [];
            int previousIndex = -1;
            foreach (int index in order)
            {
                var key = axis.Groups[index].Key;
                int prefix = CommonPrefix(previous, key);
                CloseGroups(prefix);
                if (_layout.Form != WorkbookPivotReportForm.Tabular)
                    for (int depth = prefix + 1; depth < key.Length; depth++)
                    {
                        var path = key[..depth];
                        int? summary = Subtotal(depth - 1) == WorkbookPivotSubtotalPosition.Top ? axis.SummaryAt(key, depth, index) : null;
                        lines.Add(new(path, PivotRowKind.Heading, summary));
                    }
                lines.Add(new(key, PivotRowKind.Detail, index));
                previous = key;
                previousIndex = index;
            }
            CloseGroups(0);
            return lines.ToImmutable();

            void CloseGroups(int kept)
            {
                for (int depth = previous.Length - 1; depth > kept; depth--)
                {
                    if (Subtotal(depth - 1) != WorkbookPivotSubtotalPosition.Bottom) continue;
                    var path = previous[..depth];
                    lines.Add(new(path, PivotRowKind.Subtotal, axis.SummaryAt(previous, depth, previousIndex)));
                }
            }
        }

        internal void Labels(PivotRow row, ImmutableArray<FormulaValue> previous, FormulaValue[] line)
        {
            var key = row.Key;
            if (key.IsEmpty) return;
            int last = key.Length - 1;
            if (_layout is null)
            {
                for (int level = 0; level < key.Length; level++) line[level] = Label(key[level]);
                return;
            }

            if (_layout.Form == WorkbookPivotReportForm.Compact)
            {
                line[0] = RowLabel(key[last], row.Kind);
                return;
            }

            int prefix = CommonPrefix(previous, key);
            if (_layout.Form == WorkbookPivotReportForm.Tabular && row.Kind == PivotRowKind.Detail)
            {
                for (int level = 0; level < key.Length; level++)
                    if (level >= prefix || Options(level)?.RepeatLabel == true)
                        line[level] = Label(key[level]);
                return;
            }

            for (int level = 0; level < last; level++)
                if (Options(level)?.RepeatLabel == true) line[level] = Label(key[level]);
            line[last] = RowLabel(key[last], row.Kind);
        }

        private static FormulaValue RowLabel(FormulaValue value, PivotRowKind kind) =>
            kind == PivotRowKind.Subtotal ? FormulaValue.String($"{Label(value).Display()} Total") : Label(value);
    }
}
