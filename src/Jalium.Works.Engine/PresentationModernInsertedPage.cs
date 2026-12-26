using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal sealed record PresentationModernThreadTemplate(string Part, Guid NativeId, int MessageCount);

internal sealed record PresentationModernInsertedPage(
    ImmutableDictionary<Guid, PresentationModernThreadTemplate?> Threads, ImmutableDictionary<Guid, uint> Drawings)
{
    internal static PresentationModernInsertedPage? Create(PresentationPackageLayout layout, Slide slide, PresentationCopyPath? path,
        PresentationNativeSlideCopy? copy, ILookup<Guid, SlideCommentThread> originals, IEnumerable<SlideCommentThread> threads,
        out CompatibilityNotice? blocked)
    {
        blocked = null;
        var modern = layout.Review.Modern;
        var source = path is null ? null : modern.Pages.GetValueOrDefault(path.Source);
        // A deck can use both schemas, even on one slide. Keep the original
        // schema of each copied thread and use the source page's default for new ones.
        if (source is null && (!modern.HasAuthors || path is not null && layout.Review.Pages.GetValueOrDefault(path.Source)?.Part is not null))
            return null;
        var copied = path is null ? null : originals[path.Source].ToDictionary(thread => path.ThreadId(thread.Id));
        var templates = ImmutableDictionary.CreateBuilder<Guid, PresentationModernThreadTemplate?>();
        var targets = new HashSet<Guid>();
        var editedText = copy?.Shapes.Where(edit => edit.Text is not null).Select(edit => edit.NativeId).ToHashSet();
        foreach (var thread in threads)
        {
            PresentationModernThreadTemplate? template = null;
            if (path is not null && copied!.TryGetValue(thread.Id, out var original))
            {
                if (source is null || !source.Threads.TryGetValue(original.Id, out var binding)) continue;
                var expected = path.CopyThread(original, original.Anchor.ObjectId is { } id ? path.ObjectId(id) : null);
                if (source.Part is null || !binding.CanUpdate || expected.Anchor != thread.Anchor ||
                    !thread.Messages.AsSpan().StartsWith(expected.Messages.AsSpan()))
                {
                    blocked = PresentationReviewEdit.Dependency(source.Part ?? layout.MainPart, slide.Id);
                    return null;
                }
                if (original.Anchor.TextRange is not null && (editedText is null || original.Anchor.ObjectId is not { } textTarget ||
                    !source.Drawings.TryGetValue(textTarget, out var drawing) || !drawing.CanAnchorText || editedText.Contains(drawing.Id)))
                {
                    blocked = PresentationReviewEdit.Dependency(source.Part, slide.Id) with
                    {
                        Message = "副本中的文字批注需要原来的文本内容和结构。请保留文字、移除相关批注或另存兼容副本。"
                    };
                    return null;
                }
                template = new(source.Part, binding.NativeId, expected.Messages.Length);
            }
            templates.Add(thread.Id, template);
            if (thread.Anchor.ObjectId is { } objectId) targets.Add(objectId);
        }
        if (templates.Count == 0) return null;
        var drawings = ImmutableDictionary.CreateBuilder<Guid, uint>();
        if (targets.Count != 0)
        {
            if (copy is not null && source is not null && path is not null)
            {
                foreach (var (id, drawing) in source.Drawings)
                {
                    var destination = path.ObjectId(id);
                    if (targets.Contains(destination)) drawings.Add(destination, drawing.Id);
                }
            }
            else
                foreach (var (id, number) in OpenXmlFormat.PresentationShapeNumbers(slide))
                    if (targets.Contains(id)) drawings.Add(id, (uint)number);
            if (drawings.Count != targets.Count)
            {
                blocked = PresentationReviewEdit.Dependency(source?.Part ?? layout.MainPart, slide.Id);
                return null;
            }
        }
        return new(templates.ToImmutable(), drawings.ToImmutable());
    }
}
