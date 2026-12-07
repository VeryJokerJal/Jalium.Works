using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public static partial class WorkbookPivots
{
    private sealed class PivotMissingAxis
    {
        private sealed class Branch
        {
            internal Dictionary<FormulaValue, Branch> Children { get; } = new(Members);
        }

        private readonly ImmutableArray<int> _fields;
        private readonly bool[] _showAll;
        private readonly ImmutableArray<FormulaValue>[] _members;
        private readonly HashSet<ImmutableArray<FormulaValue>>?[] _allowed;
        private readonly Branch _root = new();
        private int _filteredDepth;

        internal PivotMissingAxis(ImmutableArray<int> fields, ImmutableArray<int> showAll, WorkbookPivotCache cache,
            ImmutableArray<WorkbookPivotSourceRecord> records, Func<int, FormulaValue, bool> visible)
        {
            _fields = fields;
            _showAll = [.. fields.Select(showAll.Contains)];
            _members = [.. fields.Select(field => MembersFor(cache, field, includeMissing: true).Where(value => visible(field, value)).ToImmutableArray())];
            _allowed = new HashSet<ImmutableArray<FormulaValue>>?[fields.Length];
            foreach (var record in records)
            {
                var branch = _root;
                foreach (int field in _fields)
                {
                    var value = record.Values[field];
                    if (!branch.Children.TryGetValue(value, out var child)) branch.Children.Add(value, child = new());
                    branch = child;
                }
            }
        }

        // A value filter restricts prefixes, including parents of every surviving descendant.
        internal void Restrict(int depth, HashSet<ImmutableArray<FormulaValue>> accepted)
        {
            if (_filteredDepth > depth)
            {
                accepted = _allowed[_filteredDepth - 1]!.Where(key => accepted.Contains(key[..depth])).ToHashSet(Members);
                depth = _filteredDepth;
            }
            _filteredDepth = depth;
            _allowed[depth - 1] = accepted;
            for (int length = 1; length < depth; length++)
                _allowed[length - 1] = accepted.Select(key => key[..length]).ToHashSet(Members);
        }

        internal IEnumerable<ImmutableArray<FormulaValue>> Paths(int depth, Dictionary<int, HashSet<FormulaValue>>? collapsed = null)
        {
            int count = 0;
            int budget = collapsed is null ? MaximumWorkbookCacheCells : MaximumOutputCells;
            foreach (var key in Visit(_root, []))
            {
                if (++count > budget)
                    throw new WorksheetPivotException("显示无数据的项目会超出透视表的计算或输出预算。");
                yield return key;
            }

            IEnumerable<ImmutableArray<FormulaValue>> Visit(Branch? branch, ImmutableArray<FormulaValue> prefix)
            {
                int level = prefix.Length;
                IEnumerable<FormulaValue> choices = branch is null || _showAll[level] ? _members[level] : branch.Children.Keys;
                foreach (var value in choices)
                {
                    var key = prefix.Add(value);
                    if (_allowed[level] is { } allowed && !allowed.Contains(key)) continue;
                    if (level + 1 == depth ||
                        collapsed?.TryGetValue(_fields[level], out var closed) == true && closed.Contains(value))
                    {
                        yield return key;
                        continue;
                    }
                    // New parents do not have observed children. Their descendants use the field's visible domain.
                    foreach (var child in Visit(branch?.Children.GetValueOrDefault(value), key)) yield return child;
                }
            }
        }
    }
}
