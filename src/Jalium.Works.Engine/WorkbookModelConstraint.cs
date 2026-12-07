using System.Collections.Immutable;

namespace Jalium.Works.Engine;

// A multi-column filter is one set of tuples. Dropping a column projects the tuples onto
// the remaining lineage, so an OR condition never turns into unrelated column selections.
internal sealed class WorkbookModelConstraint
{
    private readonly HashSet<WorkbookModelValue>? _values;
    private readonly HashSet<WorkbookModelValue[]>? _tuples;

    internal WorkbookModelConstraint(WorkbookModelField field, IEnumerable<WorkbookModelValue> values)
    {
        Fields = [field];
        _values = values.ToHashSet(WorkbookModelValueComparer.Instance);
    }

    internal WorkbookModelConstraint(ImmutableArray<WorkbookModelField> fields, IEnumerable<WorkbookModelValue[]> rows)
    {
        Fields = fields;
        if (Fields.Length == 1) _values = rows.Select(row => row[0]).ToHashSet(WorkbookModelValueComparer.Instance);
        else _tuples = rows.ToHashSet(ModelTupleComparer.Instance);
    }

    internal ImmutableArray<WorkbookModelField> Fields { get; }
    internal Guid Table => Fields[0].TableId;

    internal WorkbookModelConstraint? Without(HashSet<WorkbookModelField> removed)
    {
        if (!Fields.Any(removed.Contains)) return this;
        var positions = Enumerable.Range(0, Fields.Length).Where(index => !removed.Contains(Fields[index])).ToArray();
        return positions.Length == 0 ? null : new([.. positions.Select(index => Fields[index])],
            _tuples!.Select(tuple => positions.Select(index => tuple[index]).ToArray()));
    }

    internal Func<int, bool> Matcher(WorkbookModelRuntime runtime)
    {
        if (_values is { } values)
        {
            var field = Fields[0];
            return row => values.Contains(runtime.Read(field, row));
        }
        var candidate = new WorkbookModelValue[Fields.Length];
        return row =>
        {
            for (int index = 0; index < Fields.Length; index++) candidate[index] = runtime.Read(Fields[index], row);
            return _tuples!.Contains(candidate);
        };
    }

    internal int[]? TrySeed(WorkbookModelRuntime runtime)
    {
        int count = _values?.Count ?? _tuples!.Count;
        if (count == 0) return [];
        if (count > 64) return null;
        for (int index = 0; index < Fields.Length; index++)
        {
            var field = Fields[index];
            if (!runtime.IsUnique(field)) continue;
            int position = index;
            var values = _values ?? _tuples!.Select(row => row[position]).ToHashSet(WorkbookModelValueComparer.Instance);
            return runtime.FindRows(field, values, unique: true);
        }
        return null;
    }
}

internal sealed class ModelTupleComparer : IEqualityComparer<WorkbookModelValue[]>
{
    internal static readonly ModelTupleComparer Instance = new();

    public bool Equals(WorkbookModelValue[]? left, WorkbookModelValue[]? right) =>
        left.AsSpan().SequenceEqual(right.AsSpan(), WorkbookModelValueComparer.Instance);

    public int GetHashCode(WorkbookModelValue[] values)
    {
        var hash = new HashCode();
        foreach (var value in values) hash.Add(value, WorkbookModelValueComparer.Instance);
        return hash.ToHashCode();
    }
}
