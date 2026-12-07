using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private sealed record PackageLocalRelationship(string Owner, string Id, string Type, string Target);

    private static ImmutableArray<WorksheetRemovalDependency> ReadWorksheetRemovalDependencies(PackageReader package,
        string workbookPart, XElement workbook, ImmutableDictionary<Guid, WorksheetCopySource> sources)
    {
        var roots = sources.ToLookup(entry => entry.Value.Root, entry => entry.Key, StringComparer.OrdinalIgnoreCase);
        var edges = package.LocalRelationships().ToLookup(edge => edge.Target, StringComparer.OrdinalIgnoreCase);
        var byName = Items(Child(workbook, "sheets"), "sheet").Where(sheet => Attr(sheet, "name") is not null)
            .ToLookup(sheet => Attr(sheet, "name")!, sheet => RelationshipId(sheet), StringComparer.OrdinalIgnoreCase);
        var tables = sources.SelectMany(owner => owner.Value.Parts
                .Where(part => part.Kind == WorksheetCopyPartKind.Table && part.NativeName is not null)
                .Select(part => (part.NativeName!, Id: owner.Key)))
            .ToLookup(item => item.Item1, item => item.Id, StringComparer.OrdinalIgnoreCase);
        bool hasSlicerCaches = package.RelationshipTypes(workbookPart).Any(type => type is "slicerCache" or "timelineCache");
        var dependencies = new HashSet<WorksheetRemovalDependency>();
        foreach (var root in roots)
            foreach (var edge in edges[root.Key].Where(edge => !edge.Owner.Equals(workbookPart, StringComparison.OrdinalIgnoreCase)))
            {
                var owners = Owners(edge.Owner);
                if (!hasSlicerCaches && owners.IsEmpty && WorksheetOfficeRelationshipName(edge.Type) == "worksheet" &&
                    edges[edge.Owner].Any() && edges[edge.Owner].All(incoming => incoming.Owner.Equals(workbookPart, StringComparison.OrdinalIgnoreCase) &&
                        WorksheetOfficeRelationshipName(incoming.Type) == "pivotCacheDefinition"))
                    continue;
                foreach (var target in root) Add(target, owners, edge.Owner);
            }
        foreach (var cache in package.RelatedParts(workbookPart, "pivotCacheDefinition").Distinct(StringComparer.OrdinalIgnoreCase))
        {
            package.CheckCancellation();
            var owners = Owners(cache);
            if (!hasSlicerCaches && owners.IsEmpty && edges[cache].All(edge => edge.Owner.Equals(workbookPart, StringComparison.OrdinalIgnoreCase)))
                continue;
            if (package.TryXml(cache) is not { } definition) continue;
            foreach (var node in definition.Descendants().Where(item => item.Name.LocalName is "worksheetSource" or "rangeSet"))
            {
                if (RelationshipId(node) is { } id && package.Related(cache, "worksheet", id) is null) continue;
                if (Attr(node, "sheet") is { } name)
                    foreach (var relation in byName[name])
                    {
                        if (relation is null || package.Related(workbookPart, "worksheet", relation) is not { } part) continue;
                        foreach (var target in roots[part]) Add(target, owners, cache);
                    }
                if (Attr(node, "name") is { } table)
                    foreach (var target in tables[table]) Add(target, owners, cache);
            }
        }
        return [.. dependencies.OrderBy(item => item.Part, StringComparer.Ordinal).ThenBy(item => item.Target).ThenBy(item => item.Owner)];

        void Add(Guid target, ImmutableArray<Guid> owners, string part)
        {
            if (owners.IsEmpty) dependencies.Add(new(target, null, part));
            else foreach (var owner in owners) dependencies.Add(new(target, owner, part));
        }

        ImmutableArray<Guid> Owners(string part)
        {
            var result = ImmutableHashSet.CreateBuilder<Guid>();
            var pending = new Queue<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { workbookPart, "" };
            pending.Enqueue(part);
            while (pending.TryDequeue(out var path))
            {
                if (!seen.Add(path)) continue;
                package.CheckCancellation();
                if (roots.Contains(path)) result.UnionWith(roots[path]);
                else foreach (var edge in edges[path]) pending.Enqueue(edge.Owner);
            }
            return [.. result];
        }
    }

    // Only remove the closure below the removed worksheet edges. A surviving owner also protects its descendants.
    private static HashSet<string> ExclusiveWorksheetParts(PackageReader package, string workbookPart,
        IReadOnlySet<string> sheetParts, IReadOnlySet<string> removedRelationships, ILookup<string, PackageLocalRelationship> outgoing,
        ILookup<string, PackageLocalRelationship> incoming, IReadOnlySet<string> protectedParts)
    {
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>(sheetParts);
        while (pending.TryDequeue(out var path))
        {
            package.CheckCancellation();
            if (protectedParts.Contains(path) || !candidates.Add(path)) continue;
            foreach (var edge in outgoing[path]) pending.Enqueue(edge.Target);
        }

        var retained = new Queue<string>(candidates.Where(path => incoming[path].Any(edge =>
            !candidates.Contains(edge.Owner) && !(edge.Owner.Equals(workbookPart, StringComparison.OrdinalIgnoreCase) &&
                (removedRelationships.Contains(edge.Id) || WorksheetOfficeRelationshipName(edge.Type) == "pivotCacheDefinition")))));
        while (retained.TryDequeue(out var path))
        {
            package.CheckCancellation();
            if (!candidates.Remove(path)) continue;
            foreach (var edge in outgoing[path]) retained.Enqueue(edge.Target);
        }
        return candidates;
    }
}
