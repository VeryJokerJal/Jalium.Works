using System.Collections.Immutable;
using System.Globalization;

namespace Jalium.Works.Engine;

internal enum PresentationCopyRelationship
{
    Owned, Shared, Media, Slide, Comment, ModernComment
}

internal sealed record PresentationNativeSlideCopy(string Source, string? Notes, ImmutableArray<string> Parts,
    ImmutableArray<KeyValuePair<string, Guid>> Identities, PresentationTextEdit? NotesEdit, bool? Hidden,
    ImmutableArray<PresentationShapeEdit> Shapes);

internal sealed class PresentationNativeSlideCopyPlanner(PresentationPackageLayout layout, ImmutableHashSet<Guid> removed,
    PresentationSlideRemoval? removal, ImmutableArray<Guid> originalOrder, int revisedCount)
{
    private readonly ILookup<string, PackageLocalRelationship> _outgoing =
        layout.SlideOrder.Removal.Relationships.ToLookup(edge => edge.Owner, StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Guid> _slides =
        layout.Slides.ToDictionary(item => item.Value.Part, item => item.Key, StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _global = layout.SlideOrder.Removal.Relationships
        .Where(edge => edge.Owner.Length == 0 || string.Equals(edge.Owner, layout.MainPart, StringComparison.OrdinalIgnoreCase))
        .Select(edge => edge.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);

    internal PresentationNativeSlideCopy? Plan(PresentationSourceSlide source, Slide original, int originIndex, Slide copy, int copyIndex,
        PresentationCopyPath path,
        out CompatibilityNotice? blocked, out bool canRegenerate)
    {
        blocked = null;
        canRegenerate = true;
        if (source.ShapeAppendIndex is null || source.LayoutPart is null || !source.NativeNotesReadable)
        {
            blocked = Dependency(source.NativeNotesReadable ? source.Part : source.NotesPart ?? source.Part, original.Id,
                "源页的原生结构无法安全复制。");
            return null;
        }

        var expected = path.CopySlide(original, out var objectIds);
        if (!SameStructure(expected, copy))
        {
            blocked = Dependency(source.Part, original.Id, "同一次编辑更改了副本的版式、动画或阅读顺序。");
            return null;
        }
        PresentationTextEdit? notes = null;
        if (expected.Notes != copy.Notes && (source.Notes is null ||
            !source.Notes.TryEdit(PresentationTextEdit.Paragraphs(expected.Notes), PresentationTextEdit.Paragraphs(copy.Notes), out notes)))
        {
            blocked = Dependency(source.NotesPart ?? source.Part, original.Id, "副本的备注修改无法定位到源页的原生段落。");
            return null;
        }
        var shapes = ImmutableArray.CreateBuilder<PresentationShapeEdit>();
        var bindings = source.Shapes.Where(item => objectIds.ContainsKey(item.Key))
            .ToImmutableDictionary(item => objectIds[item.Key], item => item.Value);
        if (!PresentationPackageEdit.PlanShapes(copy.Id, expected.Objects, copy.Objects, source with { Shapes = bindings },
            removed, shapes, out blocked)) return null;
        canRegenerate = false;
        var parts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>();
        pending.Enqueue(source.Part);
        var commentParts = new HashSet<PresentationCopyRelationship>();
        while (pending.TryDequeue(out var part))
        {
            if (!parts.Add(part)) continue;
            if (layout.SlideOrder.Removal.UnresolvedRelationshipOwners.Contains(part))
            {
                blocked = Dependency(part, original.Id, "源部件含有缺失或无法定位的包内关系。");
                return null;
            }
            if (layout.SlideOrder.Removal.UntypedParts.Contains(part))
            {
                blocked = Dependency(part, original.Id, "源部件缺少有效的内容类型。");
                return null;
            }
            foreach (var edge in _outgoing[part])
            {
                var kind = OpenXmlFormat.CopyRelationshipKind(edge.Type);
                if (kind is PresentationCopyRelationship.Comment or PresentationCopyRelationship.ModernComment)
                {
                    if (source.CopyableComments && part == source.Part && commentParts.Add(kind) && !_outgoing[edge.Target].Any() &&
                        (kind == PresentationCopyRelationship.Comment ||
                         layout.Review.Modern.Pages.TryGetValue(original.Id, out var modern) && modern.CanPrune && modern.Part == edge.Target))
                        continue;
                    blocked = Dependency(edge.Target, original.Id, "源批注部件含有无法独立复制的扩展。");
                    return null;
                }
                if (_slides.TryGetValue(edge.Target, out var slide))
                {
                    if (kind == PresentationCopyRelationship.Slide && (part == source.NotesPart && slide == original.Id ||
                        !removed.Contains(slide))) continue;
                    blocked = Dependency(part, original.Id, "源部件含有无法随副本保留的幻灯片引用。");
                    return null;
                }
                if (kind is PresentationCopyRelationship.Shared or PresentationCopyRelationship.Slide)
                {
                    if (removal?.Parts.Contains(edge.Target) == true)
                    {
                        blocked = Dependency(part, original.Id, "源部件仍引用本次删除的资源。");
                        return null;
                    }
                    continue;
                }
                if (kind == PresentationCopyRelationship.Media && removal?.Parts.Contains(edge.Target) != true) continue;
                if (_global.Contains(edge.Target))
                {
                    blocked = Dependency(part, original.Id, "源扩展引用了需要在演示级别登记的部件。");
                    return null;
                }
                pending.Enqueue(edge.Target);
            }
        }

        var order = layout.SlideOrder;
        foreach (var link in order.NumberedLinks.Where(link => parts.Contains(link.Part)))
            if (link.Index >= originalOrder.Length && link.Index < revisedCount ||
                link.Index < originalOrder.Length && removed.Contains(originalOrder[link.Index]) && !link.CanRemove)
            {
                blocked = Dependency(link.Part, original.Id, "副本含有无法随页序变更安全保留的页码跳转。");
                return null;
            }
        var identities = ImmutableArray.CreateBuilder<KeyValuePair<string, Guid>>();
        string prefix = "slide:" + originIndex.ToString(CultureInfo.InvariantCulture) + ":";
        string destination = "slide:" + copyIndex.ToString(CultureInfo.InvariantCulture);
        identities.Add(KeyValuePair.Create(destination, copy.Id));
        foreach (var (key, id) in order.Identities)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var suffix = key.AsSpan(prefix.Length);
            if (suffix.StartsWith("shape:", StringComparison.Ordinal))
                identities.Add(KeyValuePair.Create(string.Concat(destination, ":", suffix), path.ObjectId(id)));
            else if (suffix.StartsWith("animation:", StringComparison.Ordinal))
                identities.Add(KeyValuePair.Create(string.Concat(destination, ":", suffix), path.AnimationId(id)));
        }
        return new(source.Part, source.NotesPart, [.. parts], identities.ToImmutable(), notes,
            expected.Hidden == copy.Hidden ? null : copy.Hidden, shapes.ToImmutable());
    }

    private static bool SameStructure(Slide expected, Slide copy) =>
        expected == copy with
        {
            Objects = expected.Objects,
            InheritedArtwork = expected.InheritedArtwork,
            DuplicateSources = expected.DuplicateSources,
            Animations = expected.Animations,
            ReadingOrder = expected.ReadingOrder,
            Rehearsal = expected.Rehearsal,
            Notes = expected.Notes,
            Hidden = expected.Hidden
        } && expected.Animations.AsSpan().SequenceEqual(copy.Animations.AsSpan()) &&
        expected.ReadingOrder.AsSpan().SequenceEqual(copy.ReadingOrder.AsSpan()) && SameRehearsal(expected.Rehearsal, copy.Rehearsal);

    private static bool SameRehearsal(SlideRehearsal? before, SlideRehearsal? after) =>
        ReferenceEquals(before, after) || before is not null && after is not null &&
        before.DurationMilliseconds == after.DurationMilliseconds &&
        before.AnimationClicks.AsSpan().SequenceEqual(after.AnimationClicks.AsSpan()) &&
        before.ObjectClicks.AsSpan().SequenceEqual(after.ObjectClicks.AsSpan());

    private static CompatibilityNotice Dependency(string part, Guid slide, string message) =>
        new("PPT-PACKAGE-SLIDE-ORDER", part, CompatibilityImpact.PotentialLoss, message + "请另存兼容副本。") { Targets = [new(slide)] };
}
