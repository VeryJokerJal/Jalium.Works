using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal readonly record struct PresentationCommentKey(uint Author, uint Index);

internal static class PresentationReviewIdentity
{
    internal const string OrderPrefix = "ppt-review-order:";

    internal static string Key(Guid slide, PresentationCommentKey comment, bool thread) =>
        FormattableString.Invariant($"ppt-review-native:{slide:N}:{comment.Author}:{comment.Index}:{(thread ? "thread" : "message")}");
    internal static string ModernKey(Guid slide, Guid comment, string field) => $"ppt-review-modern:{slide:N}:{comment:N}:{field}";
}

internal sealed record PresentationCommentAuthor(uint Id, string Name, string Initials, uint LastIndex);

internal sealed record PresentationCommentBinding(PresentationCommentKey Key, Guid Thread, bool CanDelete, bool CanMove, bool CanResolve);

internal sealed record PresentationReviewPageSource(string? Part, bool CanEdit, bool CanDelete, string? Dependency,
    ImmutableDictionary<Guid, PresentationCommentBinding> Messages);

internal sealed record PresentationReviewSource(string? AuthorsPart, bool CanWriteAuthors,
    ImmutableDictionary<uint, PresentationCommentAuthor> Authors, ImmutableDictionary<uint, uint> UsedIndices,
    ImmutableDictionary<Guid, PresentationReviewPageSource> Pages, PresentationModernReviewSource Modern);

internal sealed record PresentationReviewMessageEdit(PresentationCommentKey Key, SlideCommentThread Thread,
    SlideCommentMessage Message, PresentationCommentKey? Parent, SlideCommentPosition Position);

internal sealed record PresentationExistingCommentEdit(Guid Id, Guid Thread, SlideCommentPosition? Position, bool? Resolved);

internal sealed record PresentationReviewPageEdit(Guid SlideId, string SlidePart, PresentationReviewPageSource Source, ImmutableArray<Guid> Deleted,
    ImmutableArray<PresentationExistingCommentEdit> Updated, ImmutableArray<PresentationReviewMessageEdit> Added);

internal sealed record PresentationReviewEdit(ImmutableArray<PresentationReviewPageEdit> Pages,
    ImmutableArray<PresentationCommentAuthor> Authors, ImmutableArray<Guid> ThreadOrder, PresentationModernReviewEdit? Modern)
{
    internal static PresentationReviewEdit? Create(PresentationDocument before, PresentationDocument after, PresentationPackageLayout layout,
        PresentationSlideInsertion? insertion, out CompatibilityNotice? blocked)
    {
        blocked = null;
        var source = layout.Review;
        if (before.CommentThreads.IsEmpty && after.CommentThreads.IsEmpty && source.Modern.Pages.IsEmpty) return null;
        var modernThreads = source.Modern.ThreadIds(before, after);
        if (insertion is not null)
            foreach (var page in insertion.ModernPages.Values) modernThreads.UnionWith(page.Threads.Keys);
        var modern = PresentationModernReviewEdit.Create(before, after, layout, modernThreads, insertion, out blocked);
        if (blocked is not null) return null;
        var originalSlides = before.Slides.ToDictionary(slide => slide.Id);
        var surviving = after.Slides.Select(slide => slide.Id).ToHashSet();
        var original = before.CommentThreads.Where(thread => !modernThreads.Contains(thread.Id)).ToLookup(thread => thread.Anchor.SlideId);
        var revised = after.CommentThreads.Where(thread => !modernThreads.Contains(thread.Id)).ToLookup(thread => thread.Anchor.SlideId);
        var authors = source.Authors.ToDictionary();
        var used = source.UsedIndices.ToDictionary();
        var pages = ImmutableArray.CreateBuilder<PresentationReviewPageEdit>();
        var changedAuthors = new HashSet<uint>();

        foreach (var slide in after.Slides)
        {
            if (!layout.Slides.TryGetValue(slide.Id, out var native)) continue;
            var prior = originalSlides[slide.Id];
            var originalThreads = original[slide.Id].ToDictionary(thread => thread.Id);
            var threads = revised[slide.Id].ToDictionary(thread => thread.Id);
            if (originalThreads.Count == 0 && threads.Count == 0) continue;
            if (!source.Pages.TryGetValue(slide.Id, out var page)) return Fail(native.Part, slide.Id, out blocked);

            var deleted = ImmutableArray.CreateBuilder<Guid>();
            var updated = ImmutableArray.CreateBuilder<PresentationExistingCommentEdit>();
            var added = ImmutableArray.CreateBuilder<PresentationReviewMessageEdit>();
            var oldShapes = Anchors(before, prior, originalThreads.Values);
            var newShapes = Anchors(after, slide, threads.Values);
            foreach (var previous in originalThreads.Values)
            {
                if (!threads.TryGetValue(previous.Id, out var thread))
                {
                    if (!page.CanDelete || previous.Messages.Any(message =>
                        !page.Messages.TryGetValue(message.Id, out var binding) || !binding.CanDelete))
                        return Fail(page.Dependency ?? page.Part ?? native.Part, slide.Id, out blocked);
                    deleted.AddRange(previous.Messages.Select(message => message.Id));
                    continue;
                }
                if (previous.Anchor != thread.Anchor || thread.Messages.Length < previous.Messages.Length ||
                    !previous.Messages.AsSpan().SequenceEqual(thread.Messages.AsSpan()[..previous.Messages.Length]))
                    return Fail(page.Dependency ?? page.Part ?? native.Part, slide.Id, out blocked);
                SlideCommentPosition? position = oldShapes[thread.Id] == newShapes[thread.Id] ? null : newShapes[thread.Id];
                bool? resolved = previous.Resolved == thread.Resolved ? null : thread.Resolved;
                foreach (var (message, index) in previous.Messages.Select((message, index) => (message, index)))
                    if (position is not null || index == 0 && resolved.HasValue)
                    {
                        if (!page.Messages.TryGetValue(message.Id, out var binding) || position is not null && !binding.CanMove ||
                            index == 0 && resolved.HasValue && !binding.CanResolve) return Fail(page.Part ?? native.Part, slide.Id, out blocked);
                        updated.Add(new(message.Id, thread.Id, position, index == 0 ? resolved : null));
                    }
            }
            foreach (var thread in threads.Values)
            {
                int previous = originalThreads.TryGetValue(thread.Id, out var existing) ? existing.Messages.Length : 0;
                if (previous == thread.Messages.Length) continue;
                if (!source.CanWriteAuthors) return Fail(source.AuthorsPart ?? layout.MainPart, slide.Id, out blocked);
                var keys = new Dictionary<Guid, PresentationCommentKey>();
                for (int index = 0; index < previous; index++)
                {
                    var message = thread.Messages[index];
                    if (!page.Messages.TryGetValue(message.Id, out var binding)) return Fail(page.Part ?? native.Part, slide.Id, out blocked);
                    keys.Add(message.Id, binding.Key);
                }
                for (int index = previous; index < thread.Messages.Length; index++)
                {
                    var message = thread.Messages[index];
                    PresentationCommentKey? parent = null;
                    if (message.ReplyTo is { } reply)
                    {
                        if (!keys.TryGetValue(reply, out var parentKey)) return Fail(page.Part ?? native.Part, slide.Id, out blocked);
                        parent = parentKey;
                    }
                    var key = Reserve(message);
                    keys.Add(message.Id, key);
                    added.Add(new(key, thread, message, parent, newShapes[thread.Id]));
                }
            }
            if (deleted.Count == 0 && updated.Count == 0 && added.Count == 0) continue;
            if (!page.CanEdit) return Fail(page.Dependency ?? page.Part ?? native.Part, slide.Id, out blocked);
            pages.Add(new(slide.Id, native.Part, page, deleted.ToImmutable(), updated.ToImmutable(), added.ToImmutable()));
        }
        foreach (var thread in after.CommentThreads)
            if (!surviving.Contains(thread.Anchor.SlideId) && !original[thread.Anchor.SlideId].Contains(thread))
                return Fail(layout.MainPart, thread.Anchor.SlideId, out blocked);
        return pages.Count == 0 && modern is null && before.CommentThreads.SequenceEqual(after.CommentThreads) ? null :
            new(pages.ToImmutable(), [.. changedAuthors.Order().Select(id => authors[id])],
            [.. after.CommentThreads.Where(thread => surviving.Contains(thread.Anchor.SlideId)).Select(thread => thread.Id)], modern);

        PresentationCommentKey Reserve(SlideCommentMessage message)
        {
            var existing = authors.Values.Where(author => author.Name == message.Author && author.Initials == message.Initials &&
                Math.Max(author.LastIndex, used.GetValueOrDefault(author.Id)) < uint.MaxValue).MinBy(author => author.Id);
            if (existing is null)
            {
                uint id = 0;
                while (authors.ContainsKey(id) || used.ContainsKey(id)) id++;
                existing = new(id, message.Author, message.Initials, 0);
            }
            uint index = Math.Max(existing.LastIndex, used.GetValueOrDefault(existing.Id)) + 1;
            authors[existing.Id] = existing with { LastIndex = index };
            used[existing.Id] = index;
            changedAuthors.Add(existing.Id);
            return new(existing.Id, index);
        }
    }

    private static Dictionary<Guid, SlideCommentPosition> Anchors(PresentationDocument deck, Slide slide,
        IEnumerable<SlideCommentThread> threads)
    {
        var shapes = SlideObjectTree.Project(slide.Objects, includeGroups: true).ToDictionary(item => item.Id);
        return threads.ToDictionary(thread => thread.Id, thread => thread.Anchor.ObjectId is { } shapeId &&
            shapes.TryGetValue(shapeId, out var shape) ? SlideComments.Position(deck, shape) : thread.Anchor.OriginalPosition);
    }

    internal static CompatibilityNotice Dependency(string part, Guid slide) => new("PPT-PACKAGE-COMMENTS", part, CompatibilityImpact.PotentialLoss,
        "源批注的作者、关系或扩展无法安全更新。请另存兼容副本。") { Targets = [new(slide)] };

    private static PresentationReviewEdit? Fail(string part, Guid slide, out CompatibilityNotice? blocked)
    {
        blocked = Dependency(part, slide);
        return null;
    }
}
