using System.Collections.Immutable;
using System.Xml;

namespace Jalium.Works.Engine;

/// <summary>An alternate presentation order. Slide identities can occur more than once.</summary>
public sealed record PresentationCustomShow(Guid Id, string Name, ImmutableArray<Guid> SlideIds);

/// <summary>Updates the named shows and the default show together.</summary>
public sealed record SetPresentationCustomShows(ImmutableArray<PresentationCustomShow> Shows, Guid? DefaultShowId = null) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => Shows.IsDefaultOrEmpty ? [] :
        [.. Shows.SelectMany(show => show.SlideIds.Prepend(show.Id)).Distinct()];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not PresentationDocument deck) throw new InvalidOperationException("当前文档不是演示文稿。");
        PresentationCustomShows.Validate(Shows, DefaultShowId, deck.Slides);
        if (DefaultShowId == deck.DefaultCustomShowId && PresentationCustomShows.Equal(Shows, deck.CustomShows)) return deck;
        return deck with
        {
            CustomShows = Shows,
            DefaultCustomShowId = DefaultShowId,
            Slides = PresentationCustomShows.RemoveDeletedActions(deck.Slides, deck.CustomShows, Shows)
        };
    }
}

internal static class PresentationCustomShows
{
    internal const int MaximumShows = 512;
    internal const int MaximumEntries = 100_000;

    internal static bool ValidName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name.Any(char.IsControl)) return false;
        try { XmlConvert.VerifyXmlChars(name); return true; }
        catch (XmlException) { return false; }
    }

    internal static void Validate(ImmutableArray<PresentationCustomShow> shows, Guid? initial, ImmutableArray<Slide> slides)
    {
        if (shows.IsDefault || shows.Length > MaximumShows) throw InvalidShow();
        if (shows.IsEmpty && initial is null) return;
        var slideIds = slides.Select(slide => slide.Id).ToHashSet();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<Guid>();
        int entries = 0;
        foreach (var show in shows)
        {
            if (show is null || show.Id == Guid.Empty || !ids.Add(show.Id) || !ValidName(show.Name) || !names.Add(show.Name) ||
                show.SlideIds.IsDefaultOrEmpty || show.SlideIds.Length > MaximumEntries - entries || !show.SlideIds.All(slideIds.Contains))
                throw InvalidShow();
            entries += show.SlideIds.Length;
        }
        if (initial is { } id && !ids.Contains(id)) throw InvalidShow();
    }

    internal static bool Equal(ImmutableArray<PresentationCustomShow> a, ImmutableArray<PresentationCustomShow> b) =>
        a == b || a.Length == b.Length && a.Zip(b).All(pair => pair.First.Id == pair.Second.Id &&
            pair.First.Name == pair.Second.Name && pair.First.SlideIds.AsSpan().SequenceEqual(pair.Second.SlideIds.AsSpan()));

    internal static PresentationDocument AfterSlideEdits(PresentationDocument deck, ImmutableArray<Slide> previous)
    {
        if (deck.CustomShows.IsEmpty || deck.Slides.Length == previous.Length &&
            deck.Slides.Select(slide => slide.Id).SequenceEqual(previous.Select(slide => slide.Id))) return deck;
        var remaining = deck.Slides.Select(slide => slide.Id).ToHashSet();
        var shows = deck.CustomShows.Select(show => show.SlideIds.All(remaining.Contains)
            ? show : show with { SlideIds = [.. show.SlideIds.Where(remaining.Contains)] })
            .Where(show => !show.SlideIds.IsEmpty).ToImmutableArray();
        if (Equal(shows, deck.CustomShows)) return deck;
        return deck with
        {
            CustomShows = shows,
            DefaultCustomShowId = shows.Any(show => show.Id == deck.DefaultCustomShowId) ? deck.DefaultCustomShowId : null,
            Slides = RemoveDeletedActions(deck.Slides, deck.CustomShows, shows)
        };
    }

    internal static ImmutableArray<Slide> RemoveDeletedActions(ImmutableArray<Slide> slides,
        ImmutableArray<PresentationCustomShow> before, ImmutableArray<PresentationCustomShow> after)
    {
        var remaining = after.Select(show => show.Id).ToHashSet();
        var removed = before.Select(show => show.Id).Where(id => !remaining.Contains(id)).ToHashSet();
        if (removed.Count == 0) return slides;
        var result = slides.ToBuilder();
        for (int index = 0; index < slides.Length; index++)
        {
            var slide = slides[index];
            var objects = SlideObjectTree.Map(slide.Objects, item =>
                item.ClickAction?.TargetCustomShowId is { } id && removed.Contains(id) ? item with { ClickAction = null } : item);
            if (objects != slide.Objects) result[index] = slide with { Objects = objects };
        }
        return result.MoveToImmutable();
    }

    private static InvalidDataException InvalidShow() => new("自定义放映的名称、标识或页序无效。");
}
