using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal sealed class ModelRelationshipScope(WorkbookModelSchema schema, ImmutableArray<WorkbookModelRelationship> relationships,
    ImmutableHashSet<Guid>? disabled = null)
{
    private readonly Dictionary<Guid, ImmutableArray<ExpandedModelTable>> _expanded = [];
    private readonly Dictionary<Guid, bool> _unknown = [];

    internal ImmutableArray<WorkbookModelRelationship> Relationships { get; } = relationships;
    internal bool Propagates(WorkbookModelRelationship relationship) =>
        relationship.Active && disabled?.Contains(relationship.Id) != true;

    internal ImmutableArray<ExpandedModelTable> Expanded(Guid table)
    {
        if (_expanded.TryGetValue(table, out var cached)) return cached;
        var tables = ImmutableArray.CreateBuilder<ExpandedModelTable>();
        foreach (Guid candidate in schema.Tables.Keys)
            if (WorkbookModelTopology.TryLookupPath(Relationships, table, candidate, false, out var path))
                tables.Add(new(candidate, path));
        cached = tables.ToImmutable();
        _expanded.Add(table, cached);
        return cached;
    }

    internal bool HasUnknownRow(WorkbookModelRuntime runtime, Guid table)
    {
        if (_unknown.TryGetValue(table, out bool cached)) return cached;
        bool result = Search(table, []);
        _unknown.Add(table, result);
        return result;

        bool Search(Guid target, HashSet<Guid> visited)
        {
            if (!visited.Add(target)) return false;
            foreach (var relation in Relationships)
            {
                if (!relation.Active) continue;
                bool fromUnique = relation.From.TableId == target && relation.Cardinality != WorkbookModelCardinality.ManyToOne;
                bool toUnique = relation.To.TableId == target && relation.Cardinality != WorkbookModelCardinality.OneToMany;
                if (!fromUnique && !toUnique) continue;
                var unique = fromUnique ? relation.From : relation.To;
                var foreign = fromUnique ? relation.To : relation.From;
                if (runtime.HasMissingKey(foreign, unique) ||
                    !runtime.Lookup(unique).ContainsKey(default) && Search(foreign.TableId, visited))
                    return true;
            }
            return false;
        }
    }

    internal bool IsDateKey(WorkbookModelField field) => schema.Fields[field].Type == WorkbookModelType.DateTime &&
        (schema.Fields[field].IsKey || Relationships.Any(relation => relation.Active &&
            (relation.From == field && relation.Cardinality != WorkbookModelCardinality.ManyToOne ||
             relation.To == field && relation.Cardinality != WorkbookModelCardinality.OneToMany)));

    internal ModelRelationshipScope Modify(ImmutableArray<ModelFilterArgument> filters)
    {
        var links = Relationships;
        var inactiveFilters = disabled ?? ImmutableHashSet<Guid>.Empty;
        foreach (var filter in filters)
        {
            if (filter is ModelUseRelationship use)
            {
                // An alternate key between these tables replaces the existing active path in this scope.
                links = [.. links.Select(link => link.Id == use.Relationship.Id ? link with { Active = true } :
                    link.Active && SameTablePair(link, use.Relationship) ? link with { Active = false } : link)];
            }
            else if (filter is ModelCrossFilter cross)
            {
                if (cross.Direction is { } direction)
                {
                    links = [.. links.Select(link => link.Id == cross.Relationship.Id ? link with { Direction = direction } : link)];
                    inactiveFilters = inactiveFilters.Remove(cross.Relationship.Id);
                }
                else inactiveFilters = inactiveFilters.Add(cross.Relationship.Id);
            }
        }
        if (links == Relationships && ReferenceEquals(inactiveFilters, disabled ?? ImmutableHashSet<Guid>.Empty)) return this;
        RequireUnambiguous(links);
        return new(schema, links, inactiveFilters);
    }

    private static bool SameTablePair(WorkbookModelRelationship first, WorkbookModelRelationship second) =>
        first.From.TableId == second.From.TableId && first.To.TableId == second.To.TableId ||
        first.From.TableId == second.To.TableId && first.To.TableId == second.From.TableId;

    private static void RequireUnambiguous(ImmutableArray<WorkbookModelRelationship> links)
    {
        var sets = new Dictionary<Guid, Guid>();
        foreach (var link in links)
        {
            if (!link.Active) continue;
            var from = Root(link.From.TableId);
            var to = Root(link.To.TableId);
            if (from == to)
                throw new WorkbookModelException(new(WorkbookModelIssueCode.AmbiguousRelationship,
                    $"当前计算启用 {link.Name} 后出现第二条活动关系路径。", link.Id));
            sets[from] = to;
        }

        Guid Root(Guid table)
        {
            while (sets.TryGetValue(table, out var parent)) table = parent;
            return table;
        }
    }
}

internal readonly record struct ExpandedModelTable(Guid Table, ImmutableArray<ModelLookupStep> Path);
