using System.Collections.Immutable;
using System.Globalization;

namespace Jalium.Works.Engine;

internal sealed record PresentationSlideOrderSource(bool CanPatch, PresentationSectionListSource? Sections,
    ImmutableDictionary<string, Guid> Identities, ImmutableArray<PresentationNumberedLinkSource> NumberedLinks,
    ImmutableArray<PresentationSlideRangeSource> Ranges, ImmutableArray<PresentationSectionZoomSource> SectionZooms,
    ImmutableArray<PresentationSlideZoomReference> SlideZooms, PresentationSlideRemovalSource Removal)
{
    internal ImmutableHashSet<uint> UnresolvedSlideZooms { get; init; } = ImmutableHashSet<uint>.Empty;
}

internal sealed record PresentationSectionListSource(bool HasAdditionalData, ImmutableHashSet<Guid> SectionsWithAdditionalData);

internal readonly record struct PresentationSlideRangeSource(string Part, string Container, int First, int Last);

internal readonly record struct PresentationSectionZoomSource(string Part, Guid? SlideId, Guid SectionId);

internal readonly record struct PresentationNumberedLinkSource(string Part, int Index, bool CanRemove);

internal readonly record struct PresentationSlideZoomReference(string Part, Guid Target);

internal readonly record struct PresentationSlideRangeEdit(PresentationSlideRangeSource Before, PresentationSlideRangeSource After);

internal sealed record PresentationSlideOrderEdit(ImmutableArray<Guid> Before, ImmutableArray<Guid> After,
    ImmutableArray<int> Destinations, bool OrderChanged, ImmutableArray<PresentationSection> OriginalSections,
    ImmutableArray<PresentationSection> RevisedSections, bool SectionsChanged, ImmutableArray<PresentationSlideRangeEdit> Ranges)
{
    internal static PresentationSlideOrderEdit? Create(PresentationDocument before, PresentationDocument after,
        PresentationPackageLayout layout, bool defaultShowChanged, PresentationSlideRemoval? removal, out CompatibilityNotice? blocked)
    {
        blocked = null;
        ImmutableArray<Guid> oldOrder = [.. before.Slides.Select(slide => slide.Id)];
        ImmutableArray<Guid> newOrder = [.. after.Slides.Select(slide => slide.Id)];
        bool orderChanged = !oldOrder.AsSpan().SequenceEqual(newOrder.AsSpan());
        bool sectionsChanged = !PresentationSections.Equal(before.Sections, after.Sections);
        if (!orderChanged && !sectionsChanged) return null;

        var source = layout.SlideOrder;
        if (!source.CanPatch || source.Sections is not { } sectionSource)
        {
            blocked = Dependency(layout.MainPart, "源文稿含有无法识别的幻灯片标识或分节关系。请另存兼容副本。");
            return null;
        }
        if (sectionsChanged)
        {
            var revisedSections = after.Sections.ToDictionary(section => section.Id);
            bool removesSection = before.Sections.Any(section => !revisedSections.ContainsKey(section.Id));
            bool changesPreservedSection = before.Sections.Any(section => sectionSource.SectionsWithAdditionalData.Contains(section.Id) &&
                (!revisedSections.TryGetValue(section.Id, out var revised) ||
                    !section.SlideIds.AsSpan().SequenceEqual(revised.SlideIds.AsSpan())));
            if (changesPreservedSection || removesSection && sectionSource.HasAdditionalData)
            {
                blocked = Dependency(layout.MainPart, "这次分节编辑会影响源文件的扩展数据。请另存兼容副本。");
                return null;
            }
        }
        if (!source.SectionZooms.IsEmpty)
        {
            var revisedSections = after.Sections.Select(section => section.Id).ToHashSet();
            var originalSections = before.Sections.Select(section => section.Id).ToHashSet();
            var originalStarts = PresentationZooms.SectionStarts(before);
            var revisedStarts = PresentationZooms.SectionStarts(after);
            foreach (var reference in source.SectionZooms)
            {
                if (removal?.Parts.Contains(reference.Part) == true || !originalSections.Contains(reference.SectionId) ||
                    revisedSections.Contains(reference.SectionId) &&
                    originalStarts.GetValueOrDefault(reference.SectionId) == revisedStarts.GetValueOrDefault(reference.SectionId)) continue;
                blocked = Dependency(reference.Part, "这次分节或排序编辑会改变节缩放的原始目标。请另存兼容副本。") with
                {
                    Targets = reference.SlideId is { } slide ? [new(slide)] : []
                };
                return null;
            }
        }

        var indices = newOrder.Select((id, index) => (id, index)).ToDictionary(item => item.id, item => item.index);
        ImmutableArray<int> destinations = [.. oldOrder.Select(id => indices.GetValueOrDefault(id, -1))];
        foreach (var link in source.NumberedLinks)
            if (link.Index >= oldOrder.Length && link.Index < newOrder.Length && removal?.Parts.Contains(link.Part) != true)
            {
                blocked = Dependency(link.Part, "新增页面会使源文件中原已失效的页码跳转生效。请另存兼容副本。");
                return null;
            }
        if (removal is not null)
        {
            foreach (var reference in source.SlideZooms)
                if (!indices.ContainsKey(reference.Target) && !removal.Parts.Contains(reference.Part))
                {
                    blocked = PresentationSlideRemoval.Dependency(reference.Part, reference.Target);
                    return null;
                }
            foreach (var link in source.NumberedLinks)
                if (link.Index < destinations.Length && destinations[link.Index] < 0 && !link.CanRemove &&
                    !removal.Parts.Contains(link.Part))
                {
                    blocked = PresentationSlideRemoval.Dependency(link.Part, oldOrder[link.Index]);
                    return null;
                }
        }

        var ranges = ImmutableArray.CreateBuilder<PresentationSlideRangeEdit>();
        if (orderChanged)
        {
            foreach (var range in source.Ranges)
            {
                if (defaultShowChanged && range.Container == "showPr") continue;
                if (range.First < 0 || !TryRemapRange(range, destinations, out var revised))
                {
                    blocked = Dependency(range.Part, "原文件的放映或发布范围无法按新顺序表示。请另存兼容副本。");
                    return null;
                }
                if (range != revised) ranges.Add(new(range, revised));
            }
        }
        return new(oldOrder, newOrder, destinations, orderChanged, before.Sections, after.Sections, sectionsChanged,
            ranges.ToImmutable());
    }

    private static bool TryRemapRange(PresentationSlideRangeSource range, ImmutableArray<int> order,
        out PresentationSlideRangeSource revised)
    {
        int first = int.MaxValue, last = -1, count = 0;
        for (int index = range.First; index <= range.Last; index++)
        {
            int target = order[index];
            if (target < 0) continue;
            first = Math.Min(first, target);
            last = Math.Max(last, target);
            count++;
        }
        revised = range with { First = first, Last = last };
        return count > 0 && last - first == count - 1;
    }

    internal static bool IsSlideIdentity(string key) => TryOrdinal(key, out _, out _);

    internal string? ReindexIdentity(string key)
    {
        if (!TryOrdinal(key, out int end, out int index)) return key;
        if (index >= Destinations.Length) return index < After.Length ? null : key;
        if (Destinations[index] == index) return key;
        int destination = Destinations[index];
        return destination < 0 ? null : string.Concat("slide:", destination.ToString(CultureInfo.InvariantCulture), key.AsSpan(end));
    }

    private static bool TryOrdinal(string key, out int end, out int index)
    {
        const string prefix = "slide:";
        end = key.Length;
        index = -1;
        if (!key.StartsWith(prefix, StringComparison.Ordinal)) return false;
        int delimiter = key.IndexOf(':', prefix.Length);
        if (delimiter >= 0) end = delimiter;
        var ordinal = key.AsSpan(prefix.Length, end - prefix.Length);
        return (ordinal.Length <= 1 || ordinal[0] != '0') &&
            int.TryParse(ordinal, NumberStyles.None, CultureInfo.InvariantCulture, out index) && index >= 0;
    }

    private static CompatibilityNotice Dependency(string part, string message) =>
        new("PPT-PACKAGE-SLIDE-ORDER", part, CompatibilityImpact.PotentialLoss, message);
}
