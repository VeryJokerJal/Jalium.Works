using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal sealed record PresentationModernCommentAuthor(Guid Id, string Name, string Initials, bool Local);
internal sealed record PresentationModernDrawingAnchor(uint Id, string Moniker, Guid? CreationId)
{
    internal bool CanAnchorText { get; init; }
}
internal sealed record PresentationModernTextAnchor(Guid? ThreadId, Guid? ObjectId);
internal sealed record PresentationModernCommentBinding(Guid NativeId, bool CanUpdate, bool CanDelete,
    ImmutableDictionary<Guid, Guid> Messages);

internal sealed record PresentationModernReviewPageSource(string? Part, string? Relationship, uint SlideNumber, uint? SlideCreationId,
    bool CanEdit, bool CanPrune, ImmutableDictionary<Guid, PresentationModernDrawingAnchor> Drawings,
    ImmutableDictionary<Guid, PresentationModernCommentBinding> Threads, ImmutableArray<PresentationModernTextAnchor> TextAnchors);

internal sealed record PresentationModernReviewSource(string? AuthorsPart, bool HasAuthors, bool CanWriteAuthors,
    ImmutableDictionary<Guid, PresentationModernCommentAuthor> Authors)
{
    internal ImmutableDictionary<Guid, PresentationModernReviewPageSource> Pages { get; init; } =
        ImmutableDictionary<Guid, PresentationModernReviewPageSource>.Empty;
    internal ImmutableHashSet<Guid> NativeIds { get; init; } = ImmutableHashSet<Guid>.Empty;

    internal HashSet<Guid> ThreadIds(PresentationDocument before, PresentationDocument after)
    {
        var ids = Pages.Values.SelectMany(page => page.Threads.Keys).ToHashSet();
        var original = before.CommentThreads.Select(thread => thread.Id).ToHashSet();
        foreach (var thread in after.CommentThreads)
            if (Pages.ContainsKey(thread.Anchor.SlideId) && !original.Contains(thread.Id)) ids.Add(thread.Id);
        return ids;
    }
}

internal sealed record PresentationModernMessageEdit(Guid NativeId, Guid? AuthorId, SlideCommentMessage Message, Guid? Parent);
internal sealed record PresentationModernThreadEdit(Guid ThreadId, Guid? NativeId, SlideCommentThread? Thread, bool? Resolved,
    ImmutableArray<PresentationModernMessageEdit> Added, PresentationModernThreadTemplate? Template = null);
internal sealed record PresentationModernReviewPageEdit(Guid SlideId, string Location, PresentationModernReviewPageSource? Source,
    ImmutableArray<PresentationModernThreadEdit> Changes);

internal sealed record PresentationModernReviewEdit(ImmutableArray<PresentationModernReviewPageEdit> Pages,
    ImmutableArray<PresentationModernCommentAuthor> Authors)
{
    internal static PresentationModernReviewEdit? Create(PresentationDocument before, PresentationDocument after, PresentationPackageLayout layout,
        HashSet<Guid> threadIds, PresentationSlideInsertion? insertion, out CompatibilityNotice? blocked)
    {
        blocked = null;
        var source = layout.Review.Modern;
        if (source.Pages.IsEmpty && insertion?.ModernPages.IsEmpty != false) return null;
        var original = before.CommentThreads.Where(thread => threadIds.Contains(thread.Id)).ToLookup(thread => thread.Anchor.SlideId);
        var revised = after.CommentThreads.Where(thread => threadIds.Contains(thread.Id)).ToLookup(thread => thread.Anchor.SlideId);
        var priorSlides = before.Slides.ToDictionary(slide => slide.Id);
        var pages = ImmutableArray.CreateBuilder<PresentationModernReviewPageEdit>();
        var addedAuthors = ImmutableArray.CreateBuilder<PresentationModernCommentAuthor>();
        var authors = source.Authors.Values.Where(author => author.Local).OrderBy(author => author.Id)
            .GroupBy(author => (author.Name, author.Initials)).ToDictionary(group => group.Key, group => group.First().Id);
        var nativeIds = source.NativeIds.ToHashSet();
        foreach (var slide in after.Slides)
        {
            var inserted = insertion?.ModernPages.GetValueOrDefault(slide.Id);
            var page = source.Pages.GetValueOrDefault(slide.Id);
            if (page is null && inserted is null) continue;
            string location = page?.Part ?? layout.Slides.GetValueOrDefault(slide.Id)?.Part ?? layout.MainPart;
            var nativeChanges = ImmutableArray.CreateBuilder<PresentationModernThreadEdit>();
            var active = revised[slide.Id].ToDictionary(thread => thread.Id);
            var previous = original[slide.Id].ToDictionary(thread => thread.Id);
            HashSet<Guid>? appendedObjects = null;
            Dictionary<Guid, SlideObject>? rangeTargets = null;
            if (page is not null && TextAnchorChanged(priorSlides[slide.Id], slide, page.TextAnchors, active.Keys.ToHashSet()))
            {
                blocked = PresentationReviewEdit.Dependency(location, slide.Id) with
                {
                    Message = "源现代批注锚定了受编辑的文本范围，无法安全更新该范围。请另存兼容副本。"
                };
                return null;
            }
            foreach (var old in previous.Values)
                if (!active.ContainsKey(old.Id))
                {
                    if (page is null || !page.Threads.TryGetValue(old.Id, out var binding) || !binding.CanDelete)
                        return Fail(location, slide.Id, out blocked);
                    nativeChanges.Add(new(old.Id, binding.NativeId, null, null, []));
                }

            foreach (var thread in active.Values)
            {
                previous.TryGetValue(thread.Id, out var old);
                if (thread == old) continue;
                var binding = page?.Threads.GetValueOrDefault(thread.Id);
                var template = inserted?.Threads.GetValueOrDefault(thread.Id);
                int retained = old?.Messages.Length ?? 0;
                if (old is not null && (binding is not { CanUpdate: true } || old.Anchor != thread.Anchor ||
                    thread.Messages.Length < retained || !old.Messages.AsSpan().SequenceEqual(thread.Messages.AsSpan()[..retained])))
                    return Fail(location, slide.Id, out blocked);
                if (old is null && thread.Anchor.TextRange is { } selection)
                {
                    rangeTargets ??= SlideObjectTree.All(slide.Objects).ToDictionary(item => item.Id);
                    if (thread.Anchor.ObjectId is not { } target || !rangeTargets.TryGetValue(target, out var shapeTarget) ||
                        !selection.Matches(shapeTarget) || page?.Drawings.GetValueOrDefault(target) is { CanAnchorText: false })
                        return Fail(location, slide.Id, out blocked);
                }
                if (old is null && page is not null)
                {
                    if (page.SlideNumber == 0) return Fail(location, slide.Id, out blocked);
                    if (thread.Anchor.ObjectId is { } shape && !page.Drawings.ContainsKey(shape))
                    {
                        if (layout.Slides[slide.Id].ShapeAppendIndex is null) return Fail(location, slide.Id, out blocked);
                        appendedObjects ??= SlideObjectTree.All([.. slide.Objects.Skip(priorSlides[slide.Id].Objects.Length)])
                            .Select(item => item.Id).ToHashSet();
                        if (!appendedObjects.Contains(shape)) return Fail(location, slide.Id, out blocked);
                    }
                }
                if (thread.Messages.Length > retained + (template?.MessageCount ?? 0) && !source.CanWriteAuthors)
                    return Fail(source.AuthorsPart ?? layout.MainPart, slide.Id, out blocked);
                bool? resolved = old?.Resolved == thread.Resolved ? null : thread.Resolved;
                var messages = binding?.Messages.ToDictionary() ?? [];
                var added = ImmutableArray.CreateBuilder<PresentationModernMessageEdit>();
                foreach (var message in thread.Messages.AsSpan()[retained..])
                {
                    Guid? parent = null;
                    if (message.ReplyTo is { } reply)
                    {
                        if (!messages.TryGetValue(reply, out var nativeParent)) return Fail(location, slide.Id, out blocked);
                        parent = nativeParent;
                    }
                    var id = message.Id;
                    while (!nativeIds.Add(id)) id = Guid.NewGuid();
                    messages.Add(message.Id, id);
                    if (template is not null && added.Count < template.MessageCount)
                    {
                        added.Add(new(id, null, message, parent));
                        continue;
                    }
                    var authorKey = (message.Author, message.Initials);
                    if (!authors.TryGetValue(authorKey, out var authorId))
                    {
                        authorId = Guid.NewGuid();
                        authors.Add(authorKey, authorId);
                        addedAuthors.Add(new(authorId, message.Author, message.Initials, true));
                    }
                    added.Add(new(id, authorId, message, parent));
                }
                if (resolved.HasValue || added.Count != 0)
                    nativeChanges.Add(new(thread.Id, binding?.NativeId, thread, resolved, added.ToImmutable(), template));
            }
            if (nativeChanges.Count == 0) continue;
            if (page is { CanEdit: false }) return Fail(location, slide.Id, out blocked);
            pages.Add(new(slide.Id, location, page, nativeChanges.ToImmutable()));
        }
        return pages.Count == 0 ? null : new(pages.ToImmutable(), addedAuthors.ToImmutable());
    }

    private static bool TextAnchorChanged(Slide previous, Slide current, ImmutableArray<PresentationModernTextAnchor> anchors,
        HashSet<Guid> survivingThreads)
    {
        if (previous.Objects == current.Objects || anchors.IsEmpty) return false;
        var targets = anchors.Where(anchor => anchor.ThreadId is not { } thread || survivingThreads.Contains(thread))
            .Select(anchor => anchor.ObjectId).ToHashSet();
        if (targets.Count == 0) return false;
        bool unknown = targets.Contains(null);
        var objects = SlideObjectTree.All(current.Objects).ToDictionary(item => item.Id);
        return SlideObjectTree.All(previous.Objects).Any(item => (unknown || targets.Contains(item.Id)) &&
            (!objects.TryGetValue(item.Id, out var edited) || item.Text != edited.Text || item.RichText != edited.RichText || item.Table != edited.Table));
    }

    private static PresentationModernReviewEdit? Fail(string part, Guid slide, out CompatibilityNotice? blocked)
    {
        blocked = PresentationReviewEdit.Dependency(part, slide);
        return null;
    }
}
