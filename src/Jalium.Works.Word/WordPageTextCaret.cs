using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

/// <summary>A visual movement within a laid-out Word page.</summary>
public enum WordCaretMovement { Left, Right, Up, Down, LineStart, LineEnd }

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
            }
        }
        return alternative;
    }

    /// <summary>
    /// Moves a caret using the glyph positions on this page. Vertical moves can retain a preferred
    /// horizontal coordinate in points. Returns null when the source or destination is off the page
    /// or a horizontal move would leave the paragraph.
    /// </summary>
    public WordPageCaret? MoveCaret(WordPageCaret from, WordCaretMovement movement, double? preferredX = null)
    {
        ArgumentNullException.ThrowIfNull(from);
        if (!Enum.IsDefined(movement)) throw new ArgumentOutOfRangeException(nameof(movement));
        if (preferredX.HasValue && !double.IsFinite(preferredX.Value)) throw new ArgumentOutOfRangeException(nameof(preferredX));
        if (GetCaret(from.Position, from.Affinity) is not { } caret) return null;
        return movement switch
        {
            WordCaretMovement.Left or WordCaretMovement.Right => MoveHorizontal(caret, movement == WordCaretMovement.Right),
            WordCaretMovement.Up or WordCaretMovement.Down => MoveVertical(caret, movement == WordCaretMovement.Down, preferredX ?? caret.Bounds.X),
            _ => LineEdge(caret, movement == WordCaretMovement.LineEnd)
        };
    }

    internal WordPageCaret? PageEdge(bool trailing, double? x = null)
    {
        if (_lines.IsEmpty) return null;
        var line = trailing ? _lines[^1] : _lines[0];
        return x is { } desired ? NearestOnLine(line, desired) : ReadingEdge(line, trailing);
    }

    private WordPageCaret? LineEdge(WordPageCaret from, bool trailing)
    {
        foreach (var line in _lines)
            if (SameLine(line, from)) return ReadingEdge(line, trailing);
        return null;
    }

    internal WordPageCaret? SingleLineSelectionEdge(TextRangePoint start, TextRangePoint end, bool right)
    {
        if (start.ParagraphId != end.ParagraphId || start.Offset >= end.Offset) return null;
        foreach (var line in _lines)
        {
            if (line.ParagraphId != start.ParagraphId) continue;
            // A logical range may paint several disjoint spans. Collapse to the
            // outermost selected glyph and keep the affinity of its own run.
            WordTextCluster? edge = null;
            bool hasStart = false, hasEnd = false;
            foreach (var cluster in line.Clusters)
            {
                if (cluster.End <= start.Offset || cluster.Start >= end.Offset || cluster.Start == cluster.End) continue;
                hasStart |= cluster.Start == start.Offset;
                hasEnd |= cluster.End == end.Offset;
                if (edge is null || right) edge = cluster;
            }
            if (hasStart && hasEnd && edge is { } glyph)
                return Boundary(line, glyph, glyph.RightToLeft == right);
        }
        return null;
    }

    private WordPageCaret? MoveHorizontal(WordPageCaret from, bool right)
    {
        for (int index = 0; index < _lines.Length; index++)
        {
            var line = _lines[index];
            if (!SameLine(line, from)) continue;
            // Clusters are in paint order. At a direction boundary two source
            // positions can share an edge. Keep the side of the glyph crossed.
            for (int visual = 0; visual < line.Clusters.Length; visual++)
            {
                var cluster = line.Clusters[right ? visual : line.Clusters.Length - 1 - visual];
                if (right ? cluster.Right > from.Bounds.X + .01 : cluster.Left < from.Bounds.X - .01)
                    return Boundary(line, cluster, right == cluster.RightToLeft);
            }

            // A Latin run at either end of an RTL line can put the visual
            // edge inside the logical range. Use the paragraph's base level
            // to choose the next line, then enter it in its reading direction.
            bool forward = right != line.RightToLeft;
            int adjacent = index + (forward ? 1 : -1);
            if ((uint)adjacent >= (uint)_lines.Length || _lines[adjacent].ParagraphId != line.ParagraphId) return null;
            var neighbor = _lines[adjacent];
            int start = SourceEdge(forward ? line : neighbor, trailing: true);
            int end = SourceEdge(forward ? neighbor : line, trailing: false);
            if (start > end) return null;
            // Line wrapping can suppress whitespace or a manual line break.
            // Never skip hidden or clipped text to reach a painted neighbor.
            if (start < end && !_paragraphs[_paragraphIndices[line.ParagraphId]].Text.AsSpan(start, end - start).IsWhiteSpace())
                return null;
            return ReadingEdge(neighbor, trailing: !forward);
        }
        return null;
    }

    internal (TextRangePoint Position, bool Forward)? AdjacentLine(WordPageCaret from, bool right)
    {
        foreach (var line in _lines)
        {
            if (!SameLine(line, from)) continue;
            bool forward = right != line.RightToLeft;
            var boundary = new TextRangePoint(line.ParagraphId, SourceEdge(line, forward));
            var next = WordTextEditing.Adjacent((TextDocument)_snapshot.Document, boundary, forward);
            return next is null ? null : (next, forward);
        }
        return null;
    }

    internal WordPageCaret? EnterLine(TextRangePoint position, bool forward)
    {
        var caret = GetCaret(position, forward ? WordCaretAffinity.Downstream : WordCaretAffinity.Upstream);
        return caret is null ? null : LineEdge(caret, trailing: !forward);
    }

    private static int SourceEdge(WordTextLineGeometry line, bool trailing) =>
        trailing ? line.Clusters.Max(cluster => cluster.End) : line.Clusters.Min(cluster => cluster.Start);

    private static WordPageCaret ReadingEdge(WordTextLineGeometry line, bool trailing) =>
        Edge(line, trailing != line.RightToLeft);

    private WordPageCaret? MoveVertical(WordPageCaret from, bool down, double x)
    {
        WordPageCaret? nearest = null;
        double distance = double.PositiveInfinity, horizontal = double.PositiveInfinity;
        foreach (var line in _lines)
        {
            double dy = line.Top - from.Bounds.Y;
            if (!down) dy = -dy;
            if (dy <= .5 || dy > distance + .5) continue;
            var candidate = NearestOnLine(line, x);
            double dx = Math.Abs(candidate.Bounds.X - x);
            // The closest row wins even when it is much shorter. Horizontal
            // distance resolves ties between cells on that row.
            if (dy >= distance - .5 && dx >= horizontal) continue;
            distance = Math.Min(distance, dy);
            horizontal = dx;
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
