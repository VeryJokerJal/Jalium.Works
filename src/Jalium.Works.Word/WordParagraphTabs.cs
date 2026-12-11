using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

internal enum WordParagraphTabError { None, Invalid, Limit, Occupied, Missing }

internal readonly record struct WordParagraphTabEdit(ImmutableArray<TextTabStop> Stops,
    WordParagraphTabError Error = WordParagraphTabError.None);

internal static class WordParagraphTabs
{
    internal static ImmutableArray<TextTabStop> Visible(ImmutableArray<TextTabStop> direct, ImmutableArray<TextTabStop> inherited) =>
        new TextParagraphLayout { Tabs = direct }.Overlay(new TextParagraphLayout { Tabs = inherited }).Tabs
            .Where(stop => stop.Alignment != TextTabAlignment.Clear).OrderBy(stop => stop.Position).ToImmutableArray();

    internal static WordParagraphTabEdit Set(ImmutableArray<TextTabStop> direct, ImmutableArray<TextTabStop> inherited,
        TextTabStop stop, bool forListLevel = false, bool requireVacant = false)
    {
        if (!ValidPosition(stop.Position, stop.Alignment, forListLevel) ||
            !Enum.IsDefined(stop.Alignment) || stop.Alignment == TextTabAlignment.Clear || !Enum.IsDefined(stop.Leader))
            return new(direct, WordParagraphTabError.Invalid);
        double at = Round(stop.Position);
        if (requireVacant && Find(Visible(direct, inherited), at) is not null)
            return new(direct, WordParagraphTabError.Occupied);
        return Finish(direct, Put(direct, inherited, stop with { Position = at }), forListLevel);
    }

    internal static WordParagraphTabEdit Remove(ImmutableArray<TextTabStop> direct, ImmutableArray<TextTabStop> inherited,
        double position, bool forListLevel = false)
    {
        if (!double.IsFinite(position)) return new(direct, WordParagraphTabError.Invalid);
        if (Find(Visible(direct, inherited), position) is not { } current) return new(direct, WordParagraphTabError.Missing);
        return Finish(direct, Suppress(direct, inherited, current.Position), forListLevel);
    }

    internal static WordParagraphTabEdit Move(ImmutableArray<TextTabStop> direct, ImmutableArray<TextTabStop> inherited,
        double position, double destination, bool forListLevel = false)
    {
        if (!double.IsFinite(position) || !double.IsFinite(destination))
            return new(direct, WordParagraphTabError.Invalid);
        var visible = Visible(direct, inherited);
        if (Find(visible, position) is not { } current) return new(direct, WordParagraphTabError.Missing);
        if (!ValidPosition(destination, current.Alignment, forListLevel)) return new(direct, WordParagraphTabError.Invalid);
        double at = Round(destination);
        if (at == Round(current.Position)) return new(direct);
        if (Find(visible, at) is not null) return new(direct, WordParagraphTabError.Occupied);
        var moved = Put(Suppress(direct, inherited, current.Position), inherited, current with { Position = at });
        return Finish(direct, moved, forListLevel);
    }

    internal static double Round(double position) => Math.Round(position * 20, MidpointRounding.AwayFromZero) / 20;

    private static bool ValidPosition(double position, TextTabAlignment alignment, bool forListLevel) =>
        forListLevel && alignment == TextTabAlignment.Number
            ? TextNumbering.ValidLevelIndent(position) : TextParagraphLayout.ValidIndent(position);

    private static TextTabStop? Find(ImmutableArray<TextTabStop> stops, double position) =>
        stops.FirstOrDefault(stop => stop.Position == position) ??
        stops.FirstOrDefault(stop => Round(stop.Position) == Round(position));

    private static ImmutableArray<TextTabStop> Suppress(ImmutableArray<TextTabStop> direct,
        ImmutableArray<TextTabStop> inherited, double position)
    {
        var next = direct.RemoveAll(stop => stop.Position == position);
        return inherited.Any(stop => stop.Position == position && stop.Alignment != TextTabAlignment.Clear)
            ? next.Add(new(position, TextTabAlignment.Clear)) : next;
    }

    private static ImmutableArray<TextTabStop> Put(ImmutableArray<TextTabStop> direct,
        ImmutableArray<TextTabStop> inherited, TextTabStop stop)
    {
        // Native positions are twips. Keep the exact stored position when replacing a stop
        // so a JWORK decimal and its inherited value still overlay in the document model.
        double at = Find(direct, stop.Position)?.Position ?? Find(inherited, stop.Position)?.Position ?? stop.Position;
        return direct.RemoveAll(previous => previous.Position == at).Add(stop with { Position = at });
    }

    private static WordParagraphTabEdit Finish(ImmutableArray<TextTabStop> direct, ImmutableArray<TextTabStop> candidate,
        bool forListLevel)
    {
        if (candidate.Length > TextParagraphLayout.TabLimit) return new(direct, WordParagraphTabError.Limit);
        var layout = new TextParagraphLayout { Tabs = candidate };
        if (!(forListLevel ? layout.IsValidForNumberingLevel : layout.IsValid))
            return new(direct, WordParagraphTabError.Invalid);
        var sorted = candidate.Sort(static (left, right) => left.Position.CompareTo(right.Position));
        return new(sorted.SequenceEqual(direct) ? direct : sorted);
    }
}
