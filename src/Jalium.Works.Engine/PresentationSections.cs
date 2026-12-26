using System.Collections.Immutable;
using System.Xml;

namespace Jalium.Works.Engine;

/// <summary>An ordered section of a presentation, including sections without slides.</summary>
public sealed record PresentationSection(Guid Id, string Name, ImmutableArray<Guid> SlideIds);

/// <summary>Sets the section partition and, when provided, the order of all slides in the presentation.</summary>
public sealed record SetPresentationSections(ImmutableArray<PresentationSection> Sections) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => Sections.IsDefaultOrEmpty ? [] :
        [.. Sections.SelectMany(section => section.SlideIds.Prepend(section.Id)).Distinct()];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not PresentationDocument deck) throw new InvalidOperationException("当前文档不是演示文稿。");
        PresentationSections.Validate(Sections, deck.Slides, requireOrder: false);
        if (PresentationSections.Equal(Sections, deck.Sections)) return deck;
        var order = Sections.SelectMany(section => section.SlideIds);
        var slides = deck.Slides;
        if (!Sections.IsEmpty && !order.SequenceEqual(slides.Select(slide => slide.Id)))
        {
            var lookup = slides.ToDictionary(slide => slide.Id);
            slides = [.. order.Select(id => lookup[id])];
        }
        return PresentationZooms.AfterStructureEdit(deck, deck with { Slides = slides, Sections = Sections });
    }
}

/// <summary>Inserts a copy directly after its source, using the supplied identity for the new slide.</summary>
public sealed record DuplicatePresentationSlide(Guid SourceSlideId, Guid CopyId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SourceSlideId, CopyId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not PresentationDocument deck) throw new InvalidOperationException("当前文档不是演示文稿。");
        int source = DocumentValidation.IndexOf(deck.Slides, slide => slide.Id == SourceSlideId);
        if (CopyId == Guid.Empty || deck.Slides.Any(slide => slide.Id == CopyId))
            throw new ArgumentException("复制页的标识无效。", nameof(CopyId));
        var slide = deck.Slides[source];
        var path = new PresentationCopyPath(slide.Id, [CopyId]);
        var copy = path.CopySlide(slide, out _);
        var updated = (PresentationDocument)new SetSlides(deck.Slides.Insert(source + 1, copy)).Apply(deck);
        var comments = deck.CommentThreads.Where(thread => thread.Anchor.SlideId == slide.Id).Select(path.CopyThread);
        var threads = updated.CommentThreads.AddRange(comments);
        return threads == updated.CommentThreads ? updated : SlideComments.With(updated, threads);
    }
}

// A copy may itself be copied or removed before the next save. Replay its identity
// mappings from the nearest slide actually present in the source package.
internal sealed record PresentationCopyPath(Guid Source, ImmutableArray<Guid> Destinations)
{
    internal static PresentationCopyPath? From(Slide slide, PresentationPackageLayout layout)
    {
        if (slide.DuplicateSources.IsEmpty) return null;
        var destinations = new List<Guid> { slide.Id };
        foreach (var source in slide.DuplicateSources)
        {
            if (layout.Slides.ContainsKey(source))
            {
                destinations.Reverse();
                return new(source, [.. destinations]);
            }
            destinations.Add(source);
        }
        return null;
    }

    internal Guid ObjectId(Guid id) => Map("shape", id);
    internal Guid AnimationId(Guid id) => Map("animation", id);
    internal Guid ThreadId(Guid id) => Map("comment", id);

    private Guid Map(string kind, Guid id)
    {
        foreach (Guid slide in Destinations)
            id = StableIds.From(slide.ToString("N"), $"{kind}:{id:N}");
        return id;
    }

    internal SlideCommentThread CopyThread(SlideCommentThread thread) => thread with
    {
        Id = ThreadId(thread.Id),
        // A missing object stays detached in the copy, with an independent ID and the original quote.
        Anchor = thread.Anchor with
        {
            SlideId = Destinations[^1], ObjectId = thread.Anchor.ObjectId is { } target ? ObjectId(target) : null
        },
        Messages = [.. thread.Messages.Select(message => message with
        {
            Id = Map("message", message.Id), ReplyTo = message.ReplyTo is { } reply ? Map("message", reply) : null
        })]
    };

    internal Slide CopySlide(Slide slide, out Dictionary<Guid, Guid> objectIds)
    {
        var ids = SlideObjectTree.All(slide.Objects).ToDictionary(item => item.Id, item => ObjectId(item.Id));
        objectIds = ids;
        return slide with
        {
            Id = Destinations[^1],
            DuplicateSources = slide.DuplicateSources.Push(slide.Id),
            Objects = SlideObjectTree.Map(slide.Objects, item => SlideConnectorGeometry.RemapAnchors(item, ids) with { Id = ids[item.Id] }),
            Animations = [.. slide.Animations.Select(effect => effect with
            {
                Id = AnimationId(effect.Id), ObjectId = ids[effect.ObjectId],
                TriggerObjectId = effect.TriggerObjectId is { } trigger ? ids[trigger] : null
            })],
            Rehearsal = slide.Rehearsal is { ObjectClicks.IsDefaultOrEmpty: false } take
                ? take with { ObjectClicks = [.. take.ObjectClicks.Select(click => click with { ObjectId = ids[click.ObjectId] })] }
                : slide.Rehearsal,
            ReadingOrder = [.. slide.ReadingOrder.Where(ids.ContainsKey).Select(id => ids[id])]
        };
    }

}

internal static class PresentationSections
{
    internal const int MaximumSections = 512;
    internal const int MaximumNameLength = 255;

    internal static void Validate(ImmutableArray<PresentationSection> sections, ImmutableArray<Slide> slides, bool requireOrder = true)
    {
        if (sections.IsDefault || sections.Length > MaximumSections)
            throw new InvalidDataException("节的数量超出支持范围。");
        if (sections.IsEmpty) return;
        var members = slides.Select(slide => slide.Id).ToHashSet();
        var ids = new HashSet<Guid>();
        int position = 0;
        foreach (var section in sections)
        {
            if (section is null || !ids.Add(section.Id) || section.Id == Guid.Empty || !ValidName(section.Name) || section.SlideIds.IsDefault)
                throw new InvalidDataException("节的名称、标识或幻灯片列表无效。");
            foreach (Guid slideId in section.SlideIds)
            {
                if (!members.Remove(slideId) || requireOrder && slides[position].Id != slideId)
                    throw new InvalidDataException("节必须按当前顺序包含可识别的幻灯片，且每张幻灯片只能出现一次。");
                position++;
            }
        }
        if (members.Count != 0) throw new InvalidDataException("每张幻灯片都需要属于一个节。");
    }

    internal static string EditName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        string trimmed = name.Trim();
        if (trimmed.Length == 0 || !ValidName(trimmed))
            throw new ArgumentException("请输入有效的节名称。", nameof(name));
        return trimmed;
    }

    private static bool ValidName(string? name)
    {
        if (name is null || name.Length > MaximumNameLength || name.Any(char.IsControl)) return false;
        try { XmlConvert.VerifyXmlChars(name); return true; }
        catch (XmlException) { return false; }
    }

    internal static bool Equal(ImmutableArray<PresentationSection> left, ImmutableArray<PresentationSection> right)
        => left == right || left.Length == right.Length && left.Zip(right).All(pair =>
            pair.First.Id == pair.Second.Id && pair.First.Name == pair.Second.Name &&
            pair.First.SlideIds.AsSpan().SequenceEqual(pair.Second.SlideIds.AsSpan()));

    internal static ImmutableArray<PresentationSection> Rebase(PresentationDocument deck, ImmutableArray<Slide> slides)
    {
        var sections = deck.Sections;
        if (sections.IsEmpty || deck.Slides.Select(slide => slide.Id).SequenceEqual(slides.Select(slide => slide.Id))) return sections;
        var owners = new Dictionary<Guid, int>();
        for (int index = 0; index < sections.Length; index++)
            foreach (Guid id in sections[index].SlideIds) owners.Add(id, index);

        // Flat slide edits carry the section breaks. Insertions take the previous slide's section.
        int active = slides.Select(slide => owners.GetValueOrDefault(slide.Id, -1)).FirstOrDefault(index => index >= 0, 0);
        var lengths = new int[sections.Length];
        foreach (var slide in slides)
        {
            if (owners.TryGetValue(slide.Id, out int owner)) active = owner;
            lengths[active]++;
        }
        int start = 0;
        var result = sections.ToBuilder();
        for (int index = 0; index < sections.Length; index++)
        {
            var span = slides.Slice(start, lengths[index]);
            result[index] = sections[index] with { SlideIds = [.. span.Select(slide => slide.Id)] };
            start += lengths[index];
        }
        return result.ToImmutable();
    }
}
