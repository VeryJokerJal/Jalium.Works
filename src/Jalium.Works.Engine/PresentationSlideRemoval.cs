using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal sealed record PresentationSlideRemovalSource(ImmutableArray<PackageLocalRelationship> Relationships,
    ImmutableDictionary<Guid, string> DeckRelationships, ImmutableHashSet<string> OpaqueDeckReferences,
    ImmutableHashSet<(string Part, string Relationship)> DetachableLinks, bool OpaqueShows,
    ImmutableHashSet<string> UnresolvedRelationshipOwners, ImmutableHashSet<string> UntypedParts);

internal sealed record PresentationSlideRemoval(ImmutableHashSet<string> Parts,
    ImmutableArray<PackageLocalRelationship> Relationships, ImmutableArray<CompatibilityNotice> Notices)
{
    internal static PresentationSlideRemoval? Create(ImmutableHashSet<Guid> removed, PresentationPackageLayout layout,
        bool showsChanged, out CompatibilityNotice? blocked)
    {
        blocked = null;
        if (removed.IsEmpty) return null;
        var source = layout.SlideOrder.Removal;
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var primary = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slide in removed)
        {
            if (!layout.Slides.TryGetValue(slide, out var entry) ||
                !source.DeckRelationships.TryGetValue(slide, out var id) || source.OpaqueDeckReferences.Contains(id) ||
                showsChanged && source.OpaqueShows || !roots.Add(entry.Part) || !primary.Add(id))
            {
                blocked = Dependency(layout.MainPart, slide);
                return null;
            }
        }

        var outgoing = source.Relationships.ToLookup(edge => edge.Owner, StringComparer.OrdinalIgnoreCase);
        var incoming = source.Relationships.ToLookup(edge => edge.Target, StringComparer.OrdinalIgnoreCase);
        var protectedParts = layout.Slides.Values.Select(slide => slide.Part).Where(part => !roots.Contains(part))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        protectedParts.Add(layout.MainPart);
        var parts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>(roots);
        while (pending.TryDequeue(out var part))
        {
            if (protectedParts.Contains(part) || !parts.Add(part)) continue;
            foreach (var edge in outgoing[part].Where(edge => OpenXmlFormat.IsOwnedPresentationPart(edge.Type)))
                pending.Enqueue(edge.Target);
        }

        // A resource with a surviving owner keeps its own dependencies as well.
        var retained = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var affected = new Queue<(string Part, string Owner)>();
        foreach (var part in parts)
            foreach (var edge in incoming[part].Where(edge => !parts.Contains(edge.Owner) && !CanDetach(edge)))
                affected.Enqueue((part, edge.Owner));
        while (affected.TryDequeue(out var reference))
        {
            if (!parts.Remove(reference.Part)) continue;
            retained.Add(reference.Part, reference.Owner);
            foreach (var edge in outgoing[reference.Part].Where(edge => !CanDetach(edge)))
                affected.Enqueue((edge.Target, reference.Owner));
        }
        foreach (var id in removed)
        {
            string part = layout.Slides[id].Part;
            if (parts.Contains(part)) continue;
            string dependency = retained[part];
            blocked = Dependency(dependency.Length == 0 ? "_rels/.rels" : dependency, id);
            return null;
        }

        var notices = ImmutableArray.CreateBuilder<CompatibilityNotice>();
        foreach (var part in parts.SelectMany(part => outgoing[part]).Select(edge => edge.Target)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            if (parts.Contains(part) || incoming[part].Any(edge => !parts.Contains(edge.Owner) && !CanDetach(edge))) continue;
            notices.Add(new("PPT-PACKAGE-RETAINED-PART", part, CompatibilityImpact.Information,
                "删除幻灯片后此资源已无部件引用，仍保留在原演示包中。"));
        }
        return new(parts.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase),
            [.. roots.SelectMany(part => incoming[part]).Where(edge => !parts.Contains(edge.Owner) && CanDetach(edge))],
            notices.ToImmutable());

        bool CanDetach(PackageLocalRelationship edge) => roots.Contains(edge.Target) &&
            (string.Equals(edge.Owner, layout.MainPart, StringComparison.OrdinalIgnoreCase)
                ? primary.Contains(edge.Id) : source.DetachableLinks.Contains((edge.Owner, edge.Id)));
    }

    internal static CompatibilityNotice Dependency(string part, Guid slide) =>
        new("PPT-PACKAGE-SLIDE-ORDER", part, CompatibilityImpact.PotentialLoss,
            "源文件中的此部件仍引用所删幻灯片。请另存兼容副本。") { Targets = [new(slide)] };
}
