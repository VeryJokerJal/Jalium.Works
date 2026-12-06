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

    private sealed class PivotRows(WorkbookPivotDefinition definition)
    {
        private readonly WorkbookPivotReportLayout? _layout = definition.ReportLayout;
        private readonly Dictionary<int, WorkbookPivotRowFieldLayout> _options =
            definition.ReportLayout?.RowFields.ToDictionary(item => item.Field) ?? [];
        private readonly Dictionary<ImmutableArray<FormulaValue>, int> _subtotals = new(Members);
        private readonly Dictionary<int, int[]> _rollupsByLeaf = [];

        private WorkbookPivotRowFieldLayout? Options(int level) => _options.GetValueOrDefault(definition.RowFields[level]);
        private WorkbookPivotSubtotalPosition Subtotal(int level) => Options(level)?.Subtotal ?? WorkbookPivotSubtotalPosition.None;

        internal ReadOnlySpan<int> Rollups(int group, ImmutableArray<FormulaValue> key)
        {
            if (_options.Count == 0 || key.Length < 2) return [];
            if (_rollupsByLeaf.TryGetValue(group, out var found)) return found;
            var result = new List<int>();
            for (int level = 0; level < key.Length - 1; level++)
            {
                if (Subtotal(level) == WorkbookPivotSubtotalPosition.None) continue;
                var prefix = key[..(level + 1)];
                if (!_subtotals.TryGetValue(prefix, out int summary))
                {
                    // The grand total uses -1. Subtotals share the coordinate map with nonnegative leaf rows.
                    summary = -2 - _subtotals.Count;
                    _subtotals.Add(prefix, summary);
                }
                result.Add(summary);
            }
            var registered = result.ToArray();
            _rollupsByLeaf.Add(group, registered);
            return registered;
        }

        internal ImmutableArray<PivotRow> Build(List<Group> groups, int[] order)
        {
            var lines = ImmutableArray.CreateBuilder<PivotRow>(order.Length);
            if (_layout is null)
            {
                foreach (int index in order) lines.Add(new(groups[index].Key, PivotRowKind.Detail, index));
                return lines.MoveToImmutable();
            }

            ImmutableArray<FormulaValue> previous = [];
            foreach (int index in order)
            {
                var key = groups[index].Key;
                int prefix = CommonPrefix(previous, key);
                CloseGroups(prefix);
                if (_layout.Form != WorkbookPivotReportForm.Tabular)
                    for (int depth = prefix + 1; depth < key.Length; depth++)
                    {
                        var path = key[..depth];
                        int? summary = Subtotal(depth - 1) == WorkbookPivotSubtotalPosition.Top ? _subtotals[path] : null;
                        lines.Add(new(path, PivotRowKind.Heading, summary));
                    }
                lines.Add(new(key, PivotRowKind.Detail, index));
                previous = key;
            }
            CloseGroups(0);
            return lines.ToImmutable();

            void CloseGroups(int kept)
            {
                for (int depth = previous.Length - 1; depth > kept; depth--)
                {
                    if (Subtotal(depth - 1) != WorkbookPivotSubtotalPosition.Bottom) continue;
                    var path = previous[..depth];
                    lines.Add(new(path, PivotRowKind.Subtotal, _subtotals[path]));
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
