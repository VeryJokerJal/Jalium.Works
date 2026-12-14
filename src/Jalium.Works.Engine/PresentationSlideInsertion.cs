using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal sealed record PresentationSlideInsertionSource(bool CanWritePages, ImmutableDictionary<Guid, string> Layouts,
    string? DefaultLayout, string? NotesMaster, bool CanWriteNotes, string? CommentAuthors, bool CanWriteComments);

internal sealed record PresentationSlideAddition(Guid Id, int Index, string Layout, PresentationNativeSlideCopy? Copy);

internal sealed record PresentationSlideInsertion(PresentationDocument Document, ImmutableArray<PresentationSlideAddition> Pages)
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
        var ids = added.Select(item => item.slide.Id).ToHashSet();
        if (!before.CommentThreads.SequenceEqual(after.CommentThreads.Where(thread => !ids.Contains(thread.Anchor.SlideId))))
        {
            blocked = Dependency(layout.MainPart, added[0].slide.Id, "同一修订还更改了源幻灯片的批注。");
            return null;
        }
        if (!source.CanWriteComments && after.CommentThreads.FirstOrDefault(thread => ids.Contains(thread.Anchor.SlideId)) is { } thread)
        {
            blocked = Dependency(source.CommentAuthors ?? layout.MainPart, thread.Anchor.SlideId, "源文稿的批注作者部件无法安全追加。");
            return null;
        }
        if (!source.CanWriteNotes && added.FirstOrDefault(item => item.slide.Notes.Length != 0).slide is { } notesSlide)
        {
            blocked = Dependency(source.NotesMaster ?? layout.MainPart, notesSlide.Id, "源文稿的讲者备注母版无法安全追加。");
            return null;
        }

        var pages = ImmutableArray.CreateBuilder<PresentationSlideAddition>(added.Length);
        PresentationNativeSlideCopyPlanner? copies = null;
        foreach (var (slide, index) in added)
        {
            string? copiedLayout = null;
            PresentationNativeSlideCopy? copy = null;
            Guid? origin = slide.DuplicateSourceId is { } direct && existing.ContainsKey(direct) ? direct : slide.DuplicateOriginId;
            if (origin is { } original && layout.Slides.TryGetValue(original, out var opened) && existing.TryGetValue(original, out var prior))
            {
                copies ??= new(layout, removed, removal, [.. before.Slides.Select(item => item.Id)], after.Slides.Length);
                copy = copies.Plan(opened, prior.Slide, prior.Index, slide, index, out var problem, out bool canRegenerate);
                if (copy is null && (!canRegenerate || opened.CopyDependency is not null))
                {
                    blocked = problem ?? Dependency(opened.CopyDependency ?? opened.Part, original, "源页包含无法复制为可编辑对象的原生扩展。");
                    return null;
                }
                copiedLayout = opened.LayoutPart;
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
        return new(after, pages.MoveToImmutable());
    }

    private static CompatibilityNotice Dependency(string part, Guid slide, string reason) =>
        new("PPT-PACKAGE-SLIDE-ORDER", part, CompatibilityImpact.PotentialLoss, reason + "请另存兼容副本。") { Targets = [new(slide)] };
}
