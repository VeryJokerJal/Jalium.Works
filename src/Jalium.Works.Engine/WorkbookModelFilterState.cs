using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal sealed class WorkbookModelFilterState
{
    private readonly WorkbookModelRuntime _runtime;
    private readonly Dictionary<Guid, ModelRowMask> _masks = [];
    private bool _applied;
    private ImmutableArray<WorkbookModelConstraint> _direct;

    internal WorkbookModelFilterState(WorkbookModelRuntime runtime) : this(runtime, runtime.Relationships, []) { }

    private WorkbookModelFilterState(WorkbookModelRuntime runtime, ModelRelationshipScope relationships,
        ImmutableArray<WorkbookModelConstraint> direct)
    {
        _runtime = runtime;
        Relationships = relationships;
        _direct = direct;
    }

    internal ModelRelationshipScope Relationships { get; }
    internal ImmutableArray<WorkbookModelConstraint> Direct => _direct;

    internal IEnumerable<int> Rows(Guid table, bool includeUnknown = false)
    {
        EnsureApplied();
        foreach (int row in ActualRows(table)) yield return row;
        if (includeUnknown && (_masks.GetValueOrDefault(table)?.AllowUnknown ?? true) &&
            Relationships.HasUnknownRow(_runtime, table)) yield return -1;
    }

    internal void Apply(ImmutableArray<WorkbookModelFilter> filters)
    {
        var constraints = ImmutableArray.CreateBuilder<WorkbookModelConstraint>(filters.Length);
        foreach (var filter in filters)
        {
            if (!_runtime.Schema.Fields.TryGetValue(filter.Field, out var column) || filter.Values.IsDefault ||
                filter.Values.Any(value => !value.IsBlank && value.Type != column.Type))
                throw new WorkbookModelException(new(WorkbookModelIssueCode.InvalidReference, "模型筛选的字段或值类型无效。"));
            constraints.Add(new(filter.Field, filter.Values));
        }
        _direct = constraints.MoveToImmutable();
        _applied = false;
        _masks.Clear();
    }

    internal WorkbookModelFilterState Replace(ModelRelationshipScope relationships, IEnumerable<WorkbookModelConstraint> direct) =>
        new(_runtime, relationships, [.. direct]);

    internal bool IsFiltered(ModelRowSource source) =>
        _direct.Any(filter => filter.Fields.Any(source.Exposes));

    internal bool IsCrossFiltered(Guid table)
    {
        var tables = _direct.Select(filter => filter.Table).ToHashSet();
        var waiting = new Queue<Guid>(tables);
        while (waiting.TryDequeue(out Guid item))
        {
            if (item == table) return true;
            foreach (var edge in Outgoing(item))
                if (tables.Add(edge.Target.TableId)) waiting.Enqueue(edge.Target.TableId);
        }
        return false;
    }

    private IEnumerable<int> ActualRows(Guid table)
    {
        if (_masks.TryGetValue(table, out var mask))
        {
            for (int index = 0; index < mask.Rows.Length; index++)
            {
                _runtime.Check(index);
                yield return mask.Rows[index];
            }
            yield break;
        }
        int count = _runtime.Schema.Tables[table].RowCount;
        for (int row = 0; row < count; row++)
        {
            _runtime.Check(row);
            yield return row;
        }
    }

    private void EnsureApplied()
    {
        if (_applied) return;
        _runtime.Token.ThrowIfCancellationRequested();
        var changed = new HashSet<Guid>();
        foreach (var filter in _direct)
        {
            var match = filter.Matcher(_runtime);
            if (Intersect(filter.Table, match, match(-1), filter.TrySeed(_runtime))) changed.Add(filter.Table);
        }
        Propagate(changed);
        _applied = true;
    }

    private bool Intersect(Guid table, Func<int, bool> keep, bool keepUnknown, int[]? candidates = null)
    {
        _masks.TryGetValue(table, out var mask);
        int count = mask?.Rows.Length ?? _runtime.Schema.Tables[table].RowCount;
        bool allowUnknown = (mask?.AllowUnknown ?? true) && keepUnknown;
        // A key filter can seed this scan with just the indexed rows.
        var scan = candidates is not null && (mask is null || candidates.Length < count)
            ? mask is null ? candidates : candidates.Where(row => Array.BinarySearch(mask.Rows, row) >= 0)
            : ActualRows(table);
        var rows = new List<int>();
        int touched = 0;
        foreach (int row in scan)
        {
            _runtime.Check(touched++);
            if (keep(row)) rows.Add(row);
        }
        if (rows.Count == count && allowUnknown == (mask?.AllowUnknown ?? true)) return false;
        _masks[table] = new([.. rows], allowUnknown);
        return true;
    }

    private void Propagate(HashSet<Guid> changed)
    {
        var queue = new Queue<Guid>(changed);
        while (queue.TryDequeue(out Guid table))
        {
            changed.Remove(table);
            foreach (var edge in Outgoing(table))
                if (Transfer(edge) && changed.Add(edge.Target.TableId)) queue.Enqueue(edge.Target.TableId);
        }
    }

    private IEnumerable<RelationshipEdge> Outgoing(Guid table)
    {
        foreach (var relation in Relationships.Relationships)
        {
            if (!Relationships.Propagates(relation)) continue;
            if (relation.From.TableId == table && relation.Direction is WorkbookModelFilterDirection.FromTo or WorkbookModelFilterDirection.Both)
                yield return new(relation.From, relation.To, relation.Cardinality != WorkbookModelCardinality.ManyToOne,
                    relation.Cardinality != WorkbookModelCardinality.OneToMany);
            if (relation.To.TableId == table && relation.Direction is WorkbookModelFilterDirection.ToFrom or WorkbookModelFilterDirection.Both)
                yield return new(relation.To, relation.From, relation.Cardinality != WorkbookModelCardinality.OneToMany,
                    relation.Cardinality != WorkbookModelCardinality.ManyToOne);
        }
    }

    private bool Transfer(RelationshipEdge edge)
    {
        var source = _masks[edge.Source.TableId];
        var allowed = ActualRows(edge.Source.TableId).Select(row => _runtime.Read(edge.Source, row))
            .ToHashSet(WorkbookModelValueComparer.Instance);
        var sourceIndex = edge.SourceUnique && source.AllowUnknown ? _runtime.Lookup(edge.Source) : null;
        var targetIndex = edge.TargetUnique ? _runtime.Lookup(edge.Target) : null;
        bool unknown = source.AllowUnknown && Relationships.HasUnknownRow(_runtime, edge.Source.TableId);
        if (unknown) allowed.Add(default);
        bool targetUnknown = targetIndex is null
            ? allowed.Contains(default) || sourceIndex is not null && !sourceIndex.ContainsKey(default)
            : allowed.Any(key => !targetIndex.ContainsKey(key));
        int[]? candidates = sourceIndex is null && allowed.Count <= 64
            ? _runtime.FindRows(edge.Target, allowed, edge.TargetUnique) : null;
        return Intersect(edge.Target.TableId, row =>
        {
            var key = _runtime.Read(edge.Target, row);
            return allowed.Contains(key) || sourceIndex is not null && !sourceIndex.ContainsKey(key);
        }, targetUnknown, candidates);
    }

    private sealed record ModelRowMask(int[] Rows, bool AllowUnknown);

    private readonly record struct RelationshipEdge(WorkbookModelField Source, WorkbookModelField Target,
        bool SourceUnique, bool TargetUnique);
}
