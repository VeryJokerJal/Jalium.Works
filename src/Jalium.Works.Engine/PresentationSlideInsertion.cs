using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal sealed record PresentationSlideInsertionSource(bool CanWritePages, ImmutableDictionary<Guid, string> Layouts,
    string? DefaultLayout, string? NotesMaster, bool CanWriteNotes, string? CommentAuthors, bool CanWriteComments);

internal sealed record PresentationSlideAddition(Guid Id, int Index, string Layout, PresentationNativeSlideCopy? Copy);

internal sealed record PresentationSlideInsertion(PresentationDocument Document, ImmutableArray<PresentationSlideAddition> Pages,
    ImmutableDictionary<Guid, PresentationModernInsertedPage> ModernPages)
{
    internal static PresentationSlideInsertion? Create(PresentationDocument before, PresentationDocument after,
        PresentationPackageLayout layout, ImmutableHashSet<Guid> removed, PresentationSlideRemoval? removal, out CompatibilityNotice? blocked)
    {
        blocked = null;
        var existing = before.Slides.Select((slide, index) => (Slide: slide, Index: index)).ToDictionary(item => item.Slide.Id);
        var added = after.Slides.Select((slide, index) => (slide, index)).Where(item => !existing.ContainsKey(item.slide.Id)).ToArray();
        if (added.Length == 0) return null;

        var source = layout.Insertion;
        if (!source.CanWritePages || !layout.SlideOrder.CanPatch)
        {
            blocked = Dependency(layout.MainPart, added[0].slide.Id, "源文稿的原生部件格式或页序无法安全接收新增幻灯片。");
            return null;
        }
        if (layout.SlideOrder.Removal.OpaqueShows && !PresentationCustomShows.Equal(before.CustomShows, after.CustomShows))
        {
            blocked = Dependency(layout.MainPart, added[0].slide.Id, "源文稿的自定义放映含有需要保留的扩展关系。");
            return null;
        }
        if (!source.CanWriteNotes && added.FirstOrDefault(item => item.slide.Notes.Length != 0).slide is { } notesSlide)
        {
            blocked = Dependency(source.NotesMaster ?? layout.MainPart, notesSlide.Id, "源文稿的讲者备注母版无法安全追加。");
            return null;
        }

        var pages = ImmutableArray.CreateBuilder<PresentationSlideAddition>(added.Length);
        var modern = ImmutableDictionary.CreateBuilder<Guid, PresentationModernInsertedPage>();
        var originalComments = before.CommentThreads.ToLookup(thread => thread.Anchor.SlideId);
        var comments = after.CommentThreads.ToLookup(thread => thread.Anchor.SlideId);
        PresentationNativeSlideCopyPlanner? copies = null;
        foreach (var (slide, index) in added)
        {
            string? copiedLayout = null;
            PresentationNativeSlideCopy? copy = null;
            var path = PresentationCopyPath.From(slide, layout);
            if (path is { Source: var original } && layout.Slides.TryGetValue(original, out var opened) && existing.TryGetValue(original, out var prior))
            {
                if (layout.Review.Modern.Pages.TryGetValue(original, out var priorReview) &&
                    (!priorReview.CanEdit || priorReview.Part is not null && (!opened.CopyableComments || !priorReview.CanPrune)))
                {
                    blocked = PresentationReviewEdit.Dependency(priorReview.Part ?? opened.Part, original);
                    return null;
                }
                copies ??= new(layout, removed, removal, [.. before.Slides.Select(item => item.Id)], after.Slides.Length);
                copy = copies.Plan(opened, prior.Slide, prior.Index, slide, index, path, out var problem, out bool canRegenerate);
                if (copy is null && (!canRegenerate || opened.CopyDependency is not null))
                {
                    blocked = problem ?? Dependency(opened.CopyDependency ?? opened.Part, original, "源页包含无法复制为可编辑对象的原生扩展。");
                    return null;
                }
                copiedLayout = opened.LayoutPart;
            }
            if (comments.Contains(slide.Id))
            {
                var review = PresentationModernInsertedPage.Create(layout, slide, path, copy, originalComments, comments[slide.Id], out blocked);
                if (blocked is not null) return null;
                if (review is not null) modern.Add(slide.Id, review);
                if (!source.CanWriteComments && comments[slide.Id].Any(thread => review?.Threads.ContainsKey(thread.Id) != true))
                {
                    blocked = Dependency(source.CommentAuthors ?? layout.MainPart, slide.Id, "源文稿的批注作者部件无法安全追加。");
                    return null;
                }
            }
            string? slideLayout = slide.Design is { } design
                ? source.Layouts.GetValueOrDefault(design.LayoutId)
                : copiedLayout ?? source.DefaultLayout;
            if (slideLayout is null)
            {
                blocked = Dependency(layout.MainPart, slide.Id, "新增页面找不到可对应的原生版式。");
                return null;
            }
            pages.Add(new(slide.Id, index, slideLayout, copy));
        }
        var donor = modern.Count == 0 ? after : after with
        {
            CommentThreads = [.. after.CommentThreads.Where(thread =>
                !modern.TryGetValue(thread.Anchor.SlideId, out var review) || !review.Threads.ContainsKey(thread.Id))]
        };
        return new(donor, pages.MoveToImmutable(), modern.ToImmutable());
    }

    private static CompatibilityNotice Dependency(string part, Guid slide, string reason) =>
        new("PPT-PACKAGE-SLIDE-ORDER", part, CompatibilityImpact.PotentialLoss, reason + "请另存兼容副本。") { Targets = [new(slide)] };
}
