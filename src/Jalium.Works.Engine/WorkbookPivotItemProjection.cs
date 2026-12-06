using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public static partial class WorkbookPivots
{
    private static ImmutableArray<WorkbookPivotSourceRecord> ProjectCalculatedItemRecords(WorkbookPivotDefinition definition,
        WorkbookPivotCache cache, ImmutableArray<WorkbookPivotSourceRecord> records, ImmutableArray<PivotItemFormula> formulas,
        PivotCalculatedFields fields, WorkbookPivotNativeView? view, Func<int, FormulaValue, bool> visible)
    {
        var allFields = definition.RowFields.AddRange(definition.ColumnFields);
        var active = formulas.Where(formula => allFields.Contains(formula.Definition.Field)).GroupBy(item => item.Definition.Field)
            .ToDictionary(group => group.Key, group => group.ToDictionary(item => item.Value, Members));
        if (active.Count == 0) return [];

        bool IsItem(int field, FormulaValue value) => active.TryGetValue(field, out var items) && items.ContainsKey(value);
        bool HasVisibleItems(ImmutableArray<int> axis) => axis.Any(field => active.TryGetValue(field, out var items) &&
            items.Keys.Any(value => visible(field, value)));

        bool rowItems = HasVisibleItems(definition.RowFields), columnItems = HasVisibleItems(definition.ColumnFields);
        if (!rowItems && !columnItems) return [];
        var domain = allFields.ToDictionary(field => field, VisibleDomain);
        var rows = Paths(definition.RowFields, columnItems);
        var columns = Paths(definition.ColumnFields, rowItems);
        int rowCount = rows.Count(row => ContainsItem(row, definition.RowFields));
        int columnCount = columns.Count(column => ContainsItem(column, definition.ColumnFields));
        long calculatedCells = (long)rowCount * columns.Count + (long)(rows.Count - rowCount) * columnCount;
        if (calculatedCells > MaximumOutputCells || calculatedCells * cache.Fields.Length > MaximumWorkbookCacheCells)
            throw new WorksheetPivotException("计算项生成的交叉区域超出透视表的计算预算。");
        var inputs = fields.ItemInputs(definition.Measures);
        var indices = inputs.Select((input, index) => (input, index)).ToDictionary(item => item.input, item => item.index);
        var raw = new Dictionary<ImmutableArray<FormulaValue>, Summary[]>(Members);
        foreach (var record in records)
        {
            var key = PivotKey(record, allFields);
            if (!raw.TryGetValue(key, out var sums)) raw[key] = sums = new Summary[inputs.Length];
            var values = fields.RawValues(record);
            for (int index = 0; index < inputs.Length; index++) sums[index].Add(values[inputs[index].Field]);
        }

        var memo = new Dictionary<ImmutableArray<FormulaValue>, FormulaValue[]>(Members);
        var zeros = new FormulaValue[inputs.Length];
        Array.Fill(zeros, FormulaValue.Numeric(0));
        var ordinaryColumns = columns.Where(column => ContainsItem(column, definition.ColumnFields)).ToArray();
        var projected = ImmutableArray.CreateBuilder<WorkbookPivotSourceRecord>((int)calculatedCells);
        foreach (var row in rows)
        {
            IEnumerable<ImmutableArray<FormulaValue>> candidates = ContainsItem(row, definition.RowFields) ? columns : ordinaryColumns;
            foreach (var column in candidates)
            {
                var key = row.AddRange(column);
                var labels = new FormulaValue[cache.Fields.Length];
                for (int slot = 0; slot < allFields.Length; slot++) labels[allFields[slot]] = key[slot];
                projected.Add(new(-1, ImmutableArray.Create(labels)) { ItemValues = new(indices, At(key)) });
            }
        }
        return projected.MoveToImmutable();

        bool ContainsItem(ImmutableArray<FormulaValue> key, ImmutableArray<int> axis)
        {
            for (int slot = 0; slot < key.Length; slot++)
                if (IsItem(axis[slot], key[slot])) return true;
            return false;
        }

        ImmutableArray<FormulaValue> VisibleDomain(int field)
        {
            var rawMembers = records.Select(record => record.Values[field]).Distinct(Members);
            var values = rawMembers.Concat(active.TryGetValue(field, out var items) ? items.Keys : [])
                .Where(value => visible(field, value)).ToHashSet(Members);
            var saved = view is { FieldMembers.IsDefault: false } && field < view.FieldMembers.Length
                ? view.FieldMembers[field] : [];
            var ordered = new List<FormulaValue>(values.Count);
            foreach (var member in saved)
                if (values.Remove(member)) ordered.Add(member);
            ordered.AddRange(values);
            var sort = definition.AxisOptions?.Sorts.FirstOrDefault(rule => rule.Field == field && rule.Measure is null);
            if (sort is not null)
                ordered.Sort((left, right) =>
                {
                    if (left.Kind == FormulaValueKind.Blank || right.Kind == FormulaValueKind.Blank)
                        return (left.Kind == FormulaValueKind.Blank).CompareTo(right.Kind == FormulaValueKind.Blank);
                    int result = CompareMembers(left, right);
                    return sort.Direction == WorkbookPivotSortDirection.Descending ? -result : result;
                });
            return [.. ordered];
        }

        List<ImmutableArray<FormulaValue>> Paths(ImmutableArray<int> axis, bool expand)
        {
            if (axis.IsEmpty) return [[]];
            var keys = new List<ImmutableArray<FormulaValue>>();
            if (axis.Any(field => domain[field].IsEmpty)) return keys;
            var seen = new HashSet<ImmutableArray<FormulaValue>>(Members);
            if (expand)
            {
                Expand([]);
                return keys;
            }

            var prefixes = new HashSet<ImmutableArray<FormulaValue>>[axis.Length];
            for (int depth = 0; depth < prefixes.Length; depth++) prefixes[depth] = new(Members);
            prefixes[0].Add([]);
            foreach (var record in records)
            {
                var path = PivotKey(record, axis);
                int depth = 0;
                while (depth < axis.Length && visible(axis[depth], path[depth]))
                {
                    depth++;
                    if (depth < axis.Length) prefixes[depth].Add(path[..depth]);
                }
                if (depth == axis.Length) Add(path);
            }
            for (int depth = 0; depth < axis.Length; depth++)
                foreach (var item in domain[axis[depth]])
                {
                    if (!IsItem(axis[depth], item)) continue;
                    foreach (var prefix in prefixes[depth]) Expand(prefix.Add(item));
                }
            return keys;

            // Calculated members have a leaf for every visible descendant combination.
            // The opposite axis has the same expanded domain when a calculation can fill its empty intersections.
            void Expand(ImmutableArray<FormulaValue> prefix)
            {
                if (prefix.Length == axis.Length)
                {
                    Add(prefix);
                    return;
                }
                foreach (var member in domain[axis[prefix.Length]]) Expand(prefix.Add(member));
            }

            void Add(ImmutableArray<FormulaValue> path)
            {
                if (!seen.Add(path)) return;
                if (keys.Count >= MaximumOutputCells) throw new WorksheetPivotException("计算项区域超出透视表的项目预算。");
                keys.Add(path);
            }
        }

        FormulaValue[] At(ImmutableArray<FormulaValue> target)
        {
            if (memo.TryGetValue(target, out var existing)) return existing;
            var stack = new Stack<PivotItemFrame>();
            var visiting = new HashSet<ImmutableArray<FormulaValue>>(Members);
            Resolve(target);
            while (stack.TryPeek(out var frame))
            {
                if (frame.Resolved < frame.References.Length)
                {
                    int next = frame.Resolved;
                    var operand = frame.References[next];
                    if (operand.Key.IsDefault || memo.ContainsKey(operand.Key))
                    {
                        frame.Resolved++;
                        continue;
                    }
                    if (visiting.Contains(operand.Key))
                    {
                        frame.References[next] = new(default, FormulaValue.Error("#REF!"));
                        frame.Resolved++;
                        continue;
                    }
                    Resolve(operand.Key);
                    continue;
                }
                var values = new FormulaValue[inputs.Length];
                for (int index = 0; index < inputs.Length; index++)
                {
                    int input = index;
                    values[input] = PivotNumericResult(frame.Formula.Evaluate(reference =>
                    {
                        var operand = frame.References[reference];
                        return operand.Key.IsDefault ? operand.Error : memo[operand.Key][input];
                    }));
                }
                memo.Add(frame.Key, values);
                visiting.Remove(frame.Key);
                stack.Pop();
            }
            return memo[target];

            void Resolve(ImmutableArray<FormulaValue> key)
            {
                // The last applicable formula replaces the earlier results at a calculated intersection.
                PivotItemFormula? chosen = null;
                int position = -1;
                for (int slot = 0; slot < key.Length; slot++)
                    if (active.TryGetValue(allFields[slot], out var lookup) && lookup.TryGetValue(key[slot], out var formula) &&
                        (chosen is null || formula.Order > chosen.Order))
                    {
                        chosen = formula;
                        position = slot;
                    }
                if ((long)(memo.Count + visiting.Count + 1) * Math.Max(1, inputs.Length) > MaximumWorkbookCacheCells)
                    throw new WorksheetPivotException("计算项的依赖展开超出透视表的计算预算。");
                if (chosen is null)
                {
                    if (!raw.TryGetValue(key, out var values)) memo.Add(key, zeros);
                    else memo.Add(key, values.Select((sum, index) => ZeroIfBlank(sum.Result(inputs[index].Aggregate))).ToArray());
                    return;
                }

                var references = new PivotItemCellReference[chosen.References.Length];
                for (int index = 0; index < references.Length; index++)
                {
                    var reference = chosen.References[index];
                    if (reference.Missing) { references[index] = new(default, FormulaValue.Error("#NAME?")); continue; }
                    var member = reference.Member;
                    if (reference.Position is { } offset)
                    {
                        var ordered = domain[chosen.Definition.Field];
                        int current = reference.Relative ? ordered.IndexOf(chosen.Value, 0, ordered.Length, Members) : -1;
                        long ordinal = (long)current + offset;
                        if (reference.Relative && current < 0 || ordinal < 0 || ordinal >= ordered.Length)
                        {
                            references[index] = new(default, FormulaValue.Error("#REF!"));
                            continue;
                        }
                        member = ordered[(int)ordinal];
                    }
                    references[index] = new(key.SetItem(position, member), FormulaValue.Blank);
                }
                visiting.Add(key);
                stack.Push(new(key, chosen, references));
            }
        }
    }

    private readonly record struct PivotItemCellReference(ImmutableArray<FormulaValue> Key, FormulaValue Error);
    private sealed record PivotItemFrame(ImmutableArray<FormulaValue> Key, PivotItemFormula Formula, PivotItemCellReference[] References)
    {
        internal int Resolved { get; set; }
    }

    private static FormulaValue ZeroIfBlank(FormulaValue value) => value.Kind == FormulaValueKind.Blank ? FormulaValue.Numeric(0) : value;
}
