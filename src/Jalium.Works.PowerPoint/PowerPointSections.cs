using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public static partial class PowerPointSdk
{
    /// <summary>Creates a section before a slide, or appends an empty section when the slide is omitted.</summary>
    public static EditResult AddSection(WorksSession session, Guid sectionId, string name, Guid? beforeSlideId = null,
        long? expectedRevision = null)
        => ApplySectionEdit(session, expectedRevision, deck => PlanAddSection(deck, sectionId, name, beforeSlideId));

    public static EditResult RenameSection(WorksSession session, Guid sectionId, string name, long? expectedRevision = null)
        => ApplySectionEdit(session, expectedRevision, deck => PlanRenameSection(deck, sectionId, name));

    /// <summary>Removes a section break while preserving its slides.</summary>
    public static EditResult RemoveSection(WorksSession session, Guid sectionId, long? expectedRevision = null)
        => ApplySectionEdit(session, expectedRevision, deck => PlanRemoveSection(deck, sectionId));

    /// <summary>Moves a section and its slides to the given zero-based position.</summary>
    public static EditResult MoveSection(WorksSession session, Guid sectionId, int destination, long? expectedRevision = null)
        => ApplySectionEdit(session, expectedRevision, deck => PlanMoveSection(deck, sectionId, destination));

    /// <summary>Moves a slide to a zero-based position in the presentation.</summary>
    public static EditResult MoveSlide(WorksSession session, Guid slideId, int destination, long? expectedRevision = null)
        => ApplySectionEdit(session, expectedRevision, deck => PlanMoveSlide(deck, slideId, destination));

    /// <summary>Moves a slide to the end of a section, including an empty section.</summary>
    public static EditResult MoveSlideToSection(WorksSession session, Guid slideId, Guid sectionId, long? expectedRevision = null)
        => ApplySectionEdit(session, expectedRevision, deck => PlanMoveSlideToSection(deck, slideId, sectionId));

    /// <summary>Inserts an editable slide at a zero-based position, including the position after the last slide.</summary>
    public static EditResult InsertSlide(WorksSession session, int position, Slide slide, long? expectedRevision = null)
        => ApplySectionEdit(session, expectedRevision, deck => PlanInsertSlide(deck, position, slide));

    /// <summary>Duplicates a slide, including its content and animations, into a new independent identity.</summary>
    public static EditResult DuplicateSlide(WorksSession session, Guid slideId, Guid copyId, long? expectedRevision = null)
        => ApplySectionEdit(session, expectedRevision, _ => new DuplicatePresentationSlide(slideId, copyId));

    private static EditResult ApplySectionEdit(WorksSession session, long? expectedRevision, Func<PresentationDocument, DocumentEdit> prepare)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not PresentationDocument deck)
            throw new ArgumentException("当前文档不是演示文稿。", nameof(session));
        return session.ApplyCommands(new(deck.Id, snapshot.Revision, Guid.NewGuid(), "powerpoint.slides", [prepare(deck)]));
    }

    internal static SetPresentationSections PlanAddSection(PresentationDocument deck, Guid id, string name, Guid? beforeSlideId)
    {
        if (id == Guid.Empty || deck.Sections.Any(section => section.Id == id))
            throw new ArgumentException("节的标识无效。", nameof(id));
        var added = new PresentationSection(id, PresentationSections.EditName(name), []);
        var sections = deck.Sections;
        if (sections.IsEmpty)
        {
            ImmutableArray<Guid> slides = [.. deck.Slides.Select(slide => slide.Id)];
            if (beforeSlideId == slides[0]) return new([added with { SlideIds = slides }]);
            sections = [new(StableIds.From(id.ToString("N"), "default-section"), "默认节", slides)];
        }
        if (beforeSlideId is not { } slideId) return new(sections.Add(added));

        int index = SectionContaining(sections, slideId);
        var original = sections[index];
        int offset = original.SlideIds.IndexOf(slideId);
        return new(sections.SetItem(index, original with { SlideIds = original.SlideIds[..offset] })
            .Insert(index + 1, added with { SlideIds = original.SlideIds[offset..] }));
    }

    internal static SetPresentationSections PlanRenameSection(PresentationDocument deck, Guid id, string name)
    {
        var sections = deck.Sections;
        int index = FindSection(sections, id);
        return new(sections.SetItem(index, sections[index] with { Name = PresentationSections.EditName(name) }));
    }

    internal static SetPresentationSections PlanRemoveSection(PresentationDocument deck, Guid id)
    {
        var sections = deck.Sections;
        int index = FindSection(sections, id);
        if (sections.Length == 1) return new([]);
        var removed = sections[index];
        int neighbor = index > 0 ? index - 1 : 1;
        var target = sections[neighbor];
        var slides = index > 0 ? target.SlideIds.AddRange(removed.SlideIds) : removed.SlideIds.AddRange(target.SlideIds);
        return new(sections.SetItem(neighbor, target with { SlideIds = slides }).RemoveAt(index));
    }

    internal static SetPresentationSections PlanMoveSection(PresentationDocument deck, Guid id, int destination)
    {
        var sections = deck.Sections;
        int from = FindSection(sections, id);
        if (destination < 0 || destination >= sections.Length) throw new ArgumentOutOfRangeException(nameof(destination));
        return new(sections.RemoveAt(from).Insert(destination, sections[from]));
    }

    internal static DocumentEdit PlanMoveSlide(PresentationDocument deck, Guid slideId, int destination)
    {
        int from = DocumentValidation.IndexOf(deck.Slides, slide => slide.Id == slideId);
        if (destination < 0 || destination >= deck.Slides.Length) throw new ArgumentOutOfRangeException(nameof(destination));
        if (destination == from) return new SetSlides(deck.Slides);
        var sections = deck.Sections;
        if (sections.IsEmpty) return new SetSlides(deck.Slides.RemoveAt(from).Insert(destination, deck.Slides[from]));
        int source = SectionContaining(sections, slideId);
        Guid anchor = deck.Slides[destination].Id;
        int target = SectionContaining(sections, anchor);
        var shifted = RemoveFromSection(sections, source, slideId);
        var targetSection = shifted[target];
        int slot = targetSection.SlideIds.IndexOf(anchor) + (from < destination ? 1 : 0);
        return new SetPresentationSections(shifted.SetItem(target, targetSection with { SlideIds = targetSection.SlideIds.Insert(slot, slideId) }));
    }

    internal static SetPresentationSections PlanMoveSlideToSection(PresentationDocument deck, Guid slideId, Guid sectionId)
    {
        var sections = deck.Sections;
        int source = SectionContaining(sections, slideId), target = FindSection(sections, sectionId);
        var changed = RemoveFromSection(sections, source, slideId);
        return new(changed.SetItem(target, changed[target] with { SlideIds = changed[target].SlideIds.Add(slideId) }));
    }

    internal static SetSlides PlanInsertSlide(PresentationDocument deck, int position, Slide slide)
    {
        ArgumentNullException.ThrowIfNull(slide);
        if (position < 0 || position > deck.Slides.Length) throw new ArgumentOutOfRangeException(nameof(position));
        return new(deck.Slides.Insert(position, slide));
    }

    private static ImmutableArray<PresentationSection> RemoveFromSection(ImmutableArray<PresentationSection> sections, int index, Guid slideId)
        => sections.SetItem(index, sections[index] with { SlideIds = sections[index].SlideIds.Remove(slideId) });

    private static int SectionContaining(ImmutableArray<PresentationSection> sections, Guid slideId)
        => DocumentValidation.IndexOf(sections, section => section.SlideIds.Contains(slideId));

    private static int FindSection(ImmutableArray<PresentationSection> sections, Guid id)
        => DocumentValidation.IndexOf(sections, section => section.Id == id);
}
