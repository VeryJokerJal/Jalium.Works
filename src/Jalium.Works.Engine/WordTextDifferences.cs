using System.Collections.Immutable;
using System.Text;

namespace Jalium.Works.Engine;

internal static class WordTextDifferences
{
    // Limit the shortest edit search. A larger unmatched middle can still be
    // represented as a single exact replacement.
    private const int MaximumDistance = 128;
    private const int MaximumSearchCharacters = 200_000;

    internal static ImmutableArray<TextRangeReplacement> Find(Guid id, string before, string after)
    {
        if (before == after) return [];
        int prefix = before.AsSpan().CommonPrefixLength(after);
        if (!TextNavigation.Boundary(before, prefix) || !TextNavigation.Boundary(after, prefix)) prefix--;
        int suffix = 0;
        int maximum = Math.Min(before.Length, after.Length) - prefix;
        while (suffix < maximum && before[^(suffix + 1)] == after[^(suffix + 1)]) suffix++;
        if (!TextNavigation.Boundary(before, before.Length - suffix) ||
            !TextNavigation.Boundary(after, after.Length - suffix)) suffix--;

        var removed = before.AsSpan(prefix, before.Length - prefix - suffix);
        var added = after.AsSpan(prefix, after.Length - prefix - suffix);
        if (removed.IsEmpty || added.IsEmpty || removed.Length + added.Length > MaximumSearchCharacters)
            return [new(id, prefix, removed.ToString(), added.ToString())];

        var source = new RunePositions(removed);
        var target = new RunePositions(added);
        var steps = ShortestPath(source.Runes, target.Runes);
        if (steps is null) return [new(id, prefix, removed.ToString(), added.ToString())];
        var changes = ImmutableArray.CreateBuilder<TextRangeReplacement>();
        for (int i = 0; i < steps.Count;)
        {
            var start = steps[i];
            int oldEnd = start.Old, newEnd = start.New;
            do
            {
                if (steps[i++].Delete) oldEnd++;
                else newEnd++;
            } while (i < steps.Count && steps[i].Old == oldEnd && steps[i].New == newEnd);
            var removedRange = removed[source.Offset[start.Old]..source.Offset[oldEnd]];
            var addedRange = added[target.Offset[start.New]..target.Offset[newEnd]];
            changes.Add(new(id, prefix + source.Offset[start.Old], removedRange.ToString(), addedRange.ToString()));
        }
        return changes.ToImmutable();
    }

    // Myers shortest edit path. Matching runs are represented by the gap between steps.
    private static List<Step>? ShortestPath(Rune[] before, Rune[] after)
    {
        const int offset = MaximumDistance + 1;
        var frontier = new int[2 * offset + 1];
        var layers = new int[MaximumDistance][];
        for (int distance = 0; distance <= MaximumDistance; distance++)
        {
            for (int diagonal = -distance; diagonal <= distance; diagonal += 2)
            {
                int previous = PriorDiagonal(frontier, offset, distance, diagonal);
                int x = frontier[offset + previous] + (previous < diagonal ? 1 : 0);
                int y = x - diagonal;
                while (x < before.Length && y < after.Length && before[x] == after[y])
                {
                    x++;
                    y++;
                }
                if (x >= before.Length && y >= after.Length)
                    return Trace(layers, offset, distance, before.Length, after.Length);
                frontier[offset + diagonal] = x;
            }
            if (distance < MaximumDistance)
                layers[distance] = (int[])frontier.Clone();
        }
        return null;
    }

    private static List<Step> Trace(int[][] layers, int offset, int distance, int x, int y)
    {
        var steps = new List<Step>(distance);
        for (int layer = distance; layer > 0; layer--)
        {
            int diagonal = x - y;
            var previous = layers[layer - 1];
            int previousDiagonal = PriorDiagonal(previous, offset, layer, diagonal);
            x = previous[offset + previousDiagonal];
            y = x - previousDiagonal;
            steps.Add(new(x, y, previousDiagonal < diagonal));
        }
        steps.Reverse();
        return steps;
    }

    private static int PriorDiagonal(int[] frontier, int offset, int distance, int diagonal) =>
        diagonal == -distance || diagonal != distance && frontier[offset + diagonal - 1] < frontier[offset + diagonal + 1]
            ? diagonal + 1 : diagonal - 1;

    private readonly record struct Step(int Old, int New, bool Delete);

    private sealed class RunePositions
    {
        internal Rune[] Runes { get; }
        internal int[] Offset { get; }

        internal RunePositions(ReadOnlySpan<char> value)
        {
            var runes = new List<Rune>();
            var positions = new List<int> { 0 };
            int consumed = 0;
            foreach (var rune in value.EnumerateRunes())
            {
                runes.Add(rune);
                consumed += rune.Utf16SequenceLength;
                positions.Add(consumed);
            }
            Runes = runes.ToArray();
            Offset = positions.ToArray();
        }
    }
}
