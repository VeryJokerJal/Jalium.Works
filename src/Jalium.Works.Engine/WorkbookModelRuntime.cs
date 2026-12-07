using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal sealed class WorkbookModelRuntime(WorkbookModelSchema schema, CancellationToken token, bool preparing = false)
{
    private readonly Dictionary<WorkbookModelField, Dictionary<WorkbookModelValue, int>> _keys = [];
    private readonly Dictionary<WorkbookModelField, Dictionary<WorkbookModelValue, List<int>>> _foreignKeys = [];
    private readonly Dictionary<(WorkbookModelField Foreign, WorkbookModelField Unique), bool> _missing = [];
    private readonly Dictionary<ModelRowSource, ImmutableArray<WorkbookModelField>> _scopeColumns = [];
    private readonly Dictionary<WorkbookModelField, ModelCalendarDay[]> _calendars = [];
    private readonly HashSet<WorkbookModelField> _pending = preparing
        ? schema.Fields.Where(entry => entry.Value.Expression is not null).Select(entry => entry.Key).ToHashSet()
        : [];
    private readonly HashSet<WorkbookModelField> _unique = schema.Fields.Where(entry => entry.Value.IsKey)
        .Select(entry => entry.Key).Concat(schema.Model.Relationships.SelectMany(UniqueFields)).ToHashSet();

    internal WorkbookModelSchema Schema { get; } = schema;
    internal CancellationToken Token { get; } = token;
    internal ModelRelationshipScope Relationships { get; } = new(schema, schema.Model.Relationships);
    internal Action<WorkbookModelField>? MaterializeColumn { private get; set; }

    internal bool IsPending(WorkbookModelField field) => _pending.Contains(field);

    internal WorkbookModelValue Read(WorkbookModelField field, int row) =>
        row < 0 ? default : ReadableColumn(field).GetValue(row);

    internal void SetCalculatedColumn(WorkbookModelField field, WorkbookModelColumn column)
    {
        Schema.Fields[field] = column;
        _pending.Remove(field);
    }

    internal ImmutableArray<WorkbookModelField> ScopeColumns(ModelRowSource source)
    {
        if (!source.WholeTable) return source.Columns;
        if (_scopeColumns.TryGetValue(source, out var fields)) return fields;
        // Materialization starts with stored row values. Explicit calculated-column references
        // are scheduled by the dependency graph and projections can include those values.
        fields = [.. Schema.Tables[source.Table].Columns.Where(column => !preparing || column.Expression is null)
            .Select(column => new WorkbookModelField(source.Table, column.Id))];
        _scopeColumns.Add(source, fields);
        return fields;
    }

    internal WorkbookModelValue ReadRelated(WorkbookModelField field, ImmutableArray<ModelLookupStep> path, int row) =>
        Read(field, LookupRow(path, row));

    internal int LookupRow(ImmutableArray<ModelLookupStep> path, int row)
    {
        foreach (var step in path)
        {
            if (row < 0) return -1;
            row = Lookup(step.Unique).GetValueOrDefault(Read(step.Foreign, row), -1);
        }
        return row;
    }

    internal bool IsUnique(WorkbookModelField field) => _unique.Contains(field);

    internal Dictionary<WorkbookModelValue, int> Lookup(WorkbookModelField field)
    {
        if (_keys.TryGetValue(field, out var index)) return index;
        index = new(WorkbookModelValueComparer.Instance);
        var column = ReadableColumn(field);
        for (int row = 0; row < column.Count; row++)
        {
            Check(row);
            if (!index.TryAdd(column.GetValue(row), row))
                throw new WorkbookModelException(new(WorkbookModelIssueCode.DuplicateKey,
                    $"键列 {Schema.Label(field)} 的第 {row + 1} 行含重复值。", column.Id, row + 1));
        }
        _keys.Add(field, index);
        return index;
    }

    internal int[] FindRows(WorkbookModelField field, HashSet<WorkbookModelValue> values, bool unique)
    {
        if (values.Count == 0) return [];
        if (unique)
        {
            var index = Lookup(field);
            return [.. values.Select(value => index.GetValueOrDefault(value, -1)).Where(row => row >= 0).Order()];
        }

        if (!_foreignKeys.TryGetValue(field, out var groups))
        {
            groups = new(WorkbookModelValueComparer.Instance);
            var column = ReadableColumn(field);
            for (int row = 0; row < column.Count; row++)
            {
                Check(row);
                var value = column.GetValue(row);
                if (!groups.TryGetValue(value, out var rows)) groups.Add(value, rows = []);
                rows.Add(row);
            }
            _foreignKeys.Add(field, groups);
        }
        return [.. values.SelectMany(value => groups.GetValueOrDefault(value) ?? Enumerable.Empty<int>()).Order()];
    }

    internal bool HasMissingKey(WorkbookModelField foreign, WorkbookModelField unique)
    {
        if (_missing.TryGetValue((foreign, unique), out bool missing)) return missing;
        var index = Lookup(unique);
        var column = ReadableColumn(foreign);
        for (int row = 0; row < column.Count; row++)
        {
            Check(row);
            if (index.ContainsKey(column.GetValue(row))) continue;
            missing = true;
            break;
        }
        _missing.Add((foreign, unique), missing);
        return missing;
    }

    internal ModelCalendarDay[] Calendar(WorkbookModelField field)
    {
        if (_calendars.TryGetValue(field, out var existing)) return existing;
        var column = ReadableColumn(field);
        var values = new Dictionary<DateTime, int>();
        for (int row = 0; row < column.Count; row++)
        {
            Check(row);
            var value = column.GetValue(row);
            if (!value.IsBlank) values.TryAdd(value.GetDateTime(), row);
        }
        var dates = values.OrderBy(entry => entry.Key).Select(entry => new ModelCalendarDay(entry.Key, entry.Value)).ToArray();
        _calendars.Add(field, dates);
        return dates;
    }

    internal void Check(int row)
    {
        if ((row & 4095) == 0) Token.ThrowIfCancellationRequested();
    }

    private WorkbookModelColumn ReadableColumn(WorkbookModelField field)
    {
        if (_pending.Contains(field)) MaterializeColumn!(field);
        return Schema.Fields[field];
    }

    private static IEnumerable<WorkbookModelField> UniqueFields(WorkbookModelRelationship relation)
    {
        if (relation.Cardinality != WorkbookModelCardinality.ManyToOne) yield return relation.From;
        if (relation.Cardinality != WorkbookModelCardinality.OneToMany) yield return relation.To;
    }
}

internal readonly record struct ModelCalendarDay(DateTime Date, int Row);
