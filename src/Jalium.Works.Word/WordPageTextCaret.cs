using System.Globalization;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public sealed partial class WordPageTextLayout
{
    /// <summary>Resolves a logical caret on this page using its preferred side of a wrap or direction boundary.</summary>
    public WordPageCaret? GetCaret(TextRangePoint position, WordCaretAffinity affinity = WordCaretAffinity.Downstream)
    {
        ArgumentNullException.ThrowIfNull(position);
        if (!Enum.IsDefined(affinity)) throw new ArgumentOutOfRangeException(nameof(affinity));
        if (!_paragraphIndices.TryGetValue(position.ParagraphId, out int ordinal)) return null;
        string source = _paragraphs[ordinal].Text;
        if ((uint)position.Offset > (uint)source.Length) throw new ArgumentOutOfRangeException(nameof(position));
        WordPageCaret? alternative = null;
        foreach (var line in _lines)
        {
            if (line.ParagraphId != position.ParagraphId) continue;
            foreach (var cluster in line.Clusters)
            {
                if (position.Offset == cluster.Start || position.Offset == cluster.End)
                {
                    if (cluster.Start == cluster.End)
                        return new(position, affinity, new(cluster.Left, line.Top, 0, line.Bottom - line.Top));
                    var candidate = Boundary(line, cluster, position.Offset == cluster.Start);
                    if (candidate.Affinity == affinity) return candidate;
                    alternative ??= candidate;
                }
                else if (position.Offset > cluster.Start && position.Offset < cluster.End &&
                    Array.BinarySearch(StringInfo.ParseCombiningCharacters(source), position.Offset) >= 0)
                {
                    // Shaping can place several graphemes in a glyph cluster. Keep their logical boundaries.
                    double fraction = (double)(position.Offset - cluster.Start) / (cluster.End - cluster.Start);
                    if (cluster.RightToLeft) fraction = 1 - fraction;
                    double x = cluster.Left + (cluster.Right - cluster.Left) * fraction;
                    return new(position, affinity, new(x, line.Top, 0, line.Bottom - line.Top));
                }
            }
        }
        return alternative;
    }

    internal WordPageCaret? PageEdge(bool trailing, double? x = null)
    {
        if (_lines.IsEmpty) return null;
        var line = trailing ? _lines[^1] : _lines[0];
        return x is { } desired ? NearestOnLine(line, desired) : Edge(line, trailing);
    }

    internal WordPageCaret? LineEdge(WordPageCaret from, bool trailing)
    {
        foreach (var line in _lines)
            if (SameLine(line, from)) return Edge(line, trailing);
        return null;
    }

    internal WordPageCaret? MoveHorizontal(WordPageCaret from, bool right)
    {
        WordPageCaret? nearest = null;
        double distance = double.PositiveInfinity;
        foreach (var line in _lines)
        {
            if (Math.Abs(line.Top - from.Bounds.Y) > .25 ||
                !line.Clusters.Any(cluster => from.Bounds.X >= cluster.Left - .25 && from.Bounds.X <= cluster.Right + .25))
                continue;
            foreach (var cluster in line.Clusters)
            {
                Check(Boundary(line, cluster, true));
                Check(Boundary(line, cluster, false));
            }
        }
        return nearest;

        void Check(WordPageCaret candidate)
        {
            double delta = candidate.Bounds.X - from.Bounds.X;
            if (!right) delta = -delta;
            if (candidate.Position == from.Position || delta <= .01 || delta >= distance) return;
            nearest = candidate;
            distance = delta;
        }
    }

    internal WordPageCaret? MoveVertical(WordPageCaret from, bool down, double x)
    {
        WordPageCaret? nearest = null;
        double distance = double.PositiveInfinity;
        foreach (var line in _lines)
        {
            double dy = line.Top - from.Bounds.Y;
            if (!down) dy = -dy;
            if (dy <= .5) continue;
            var candidate = NearestOnLine(line, x);
            double dx = Math.Abs(candidate.Bounds.X - x);
            double score = dy * dy + dx * dx;
            if (score >= distance) continue;
            distance = score;
            nearest = candidate;
        }
        return nearest;
    }

    private static bool SameLine(WordTextLineGeometry line, WordPageCaret caret) =>
        line.ParagraphId == caret.Position.ParagraphId && Math.Abs(line.Top - caret.Bounds.Y) <= .1 &&
        line.Clusters.Any(cluster => caret.Position.Offset >= cluster.Start && caret.Position.Offset <= cluster.End &&
            caret.Bounds.X >= cluster.Left - .25 && caret.Bounds.X <= cluster.Right + .25);

    private static WordPageCaret Edge(WordTextLineGeometry line, bool trailing)
    {
        var cluster = trailing ? line.Clusters[^1] : line.Clusters[0];
        return Boundary(line, cluster, cluster.RightToLeft == trailing);
    }

    private static WordPageCaret NearestOnLine(WordTextLineGeometry line, double x)
    {
        var best = Edge(line, trailing: false);
        foreach (var cluster in line.Clusters)
        {
            var candidate = Boundary(line, cluster, (x <= (cluster.Left + cluster.Right) / 2) != cluster.RightToLeft);
            if (Math.Abs(x - best.Bounds.X) > Math.Abs(x - candidate.Bounds.X)) best = candidate;
        }
        return best;
    }

    private static WordPageCaret Boundary(WordTextLineGeometry line, WordTextCluster cluster, bool leading)
    {
        double x = leading != cluster.RightToLeft ? cluster.Left : cluster.Right;
        return new(new(line.ParagraphId, leading ? cluster.Start : cluster.End),
            leading ? WordCaretAffinity.Downstream : WordCaretAffinity.Upstream,
            new(x, line.Top, 0, line.Bottom - line.Top));
    }
}
