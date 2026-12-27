using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

/// <summary>Distinguishes the two visual positions of a logical caret at a wrap or direction boundary.</summary>
public enum WordCaretAffinity { Upstream, Downstream }

public sealed record WordPageCaret(TextRangePoint Position, WordCaretAffinity Affinity, LayoutRect Bounds);

/// <summary>Selects body and table text in a fixed page of one immutable document revision. Coordinates are in points from the top left.</summary>
public sealed partial class WordPageTextLayout
{
    private readonly DocumentSnapshot _snapshot;
    private readonly TextParagraph[] _paragraphs;
    private readonly Dictionary<Guid, int> _paragraphIndices;
    private readonly ImmutableArray<WordTextLineGeometry> _lines;
    private readonly Dictionary<Guid, (int[] Elements, int Length)> _visibleGraphemes;

    internal WordPageTextLayout(DocumentSnapshot snapshot, int pageNumber, WordTextPageGeometry geometry, CancellationToken token,
        TextSource? textSource = null)
    {
        _snapshot = snapshot;
        DocumentId = snapshot.Document.Id;
        Revision = snapshot.Revision;
        PageNumber = pageNumber;
        InkAnchorParagraphId = geometry.InkAnchor;
        Ink = geometry.Ink;
        Bounds = new(0, 0, geometry.Width, geometry.Height);
        textSource ??= new((TextDocument)snapshot.Document, token);
        _paragraphs = textSource.Paragraphs;
        _paragraphIndices = textSource.Indices;

        _visibleGraphemes = new();
        var lines = ImmutableArray.CreateBuilder<WordTextLineGeometry>(geometry.Lines.Length);
        foreach (var line in geometry.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (!_paragraphIndices.TryGetValue(line.ParagraphId, out int ordinal)) continue;
            if (!_visibleGraphemes.TryGetValue(line.ParagraphId, out var source))
            {
                string text = _paragraphs[ordinal].Text;
                _visibleGraphemes[line.ParagraphId] = source = (StringInfo.ParseCombiningCharacters(text), text.Length);
            }
            var clusters = ImmutableArray.CreateBuilder<WordTextCluster>(line.Clusters.Length);
            foreach (var cluster in line.Clusters)
            {
                int start = cluster.Start < 0 ? source.Elements.Length : BoundaryIndex(cluster.Start, trailing: false);
                int end = cluster.Start == cluster.End ? start : BoundaryIndex(cluster.End, trailing: true);
                int count = end - start;
                if (count == 0)
                {
                    int position = Offset(start);
                    clusters.Add(cluster with { Start = position, End = position });
                    continue;
                }

                // Shaped ligatures share an advance. Divide it at grapheme boundaries for selection and hit testing.
                for (int visual = 0; visual < count; visual++)
                {
                    int logical = cluster.RightToLeft ? end - 1 - visual : start + visual;
                    float left = cluster.Left + (cluster.Right - cluster.Left) * visual / count;
                    float right = visual + 1 == count ? cluster.Right :
                        cluster.Left + (cluster.Right - cluster.Left) * (visual + 1) / count;
                    var segment = new WordTextCluster(Offset(logical), Offset(logical + 1), left, right, cluster.RightToLeft);
                    if (clusters.Count > 0 && clusters[^1] is var previous && previous.Start == segment.Start &&
                        previous.End == segment.End && previous.RightToLeft == segment.RightToLeft &&
                        segment.Left <= previous.Right + .01)
                        clusters[^1] = previous with { Right = Math.Max(previous.Right, segment.Right) };
                    else
                        clusters.Add(segment);
                }
            }
            lines.Add(line with { Clusters = clusters.ToImmutable() });

            int Offset(int index) => index == source.Elements.Length ? source.Length : source.Elements[index];

            int BoundaryIndex(int offset, bool trailing)
            {
                int position = Math.Clamp(offset, 0, source.Length);
                if (position == source.Length) return source.Elements.Length;
                int at = Array.BinarySearch(source.Elements, position);
                return at >= 0 ? at : trailing ? ~at : ~at - 1;
            }
        }
        _lines = lines.ToImmutable();
    }

    public Guid DocumentId { get; }
    public long Revision { get; }
    public int PageNumber { get; }

    /// <summary>First eligible paragraph starting on this page. A continuation alone cannot anchor page-relative ink.</summary>
    public Guid? InkAnchorParagraphId { get; }

    /// <summary>Editable ink actually placed by this page's layout, in points.</summary>
    public ImmutableArray<WordFigurePlacement> Ink { get; }
    public LayoutRect Bounds { get; }

    internal long EstimatedGeometryBytes => _lines.Sum(line => 64L + line.Clusters.Length * 24L);

    internal sealed class TextSource
    {
        internal TextSource(TextDocument document, CancellationToken token)
        {
            var paragraphs = new List<TextParagraph>();
            Indices = new();
            foreach (var paragraph in new TextTableHierarchy(document.Tables).BodyParagraphs(document.Paragraphs))
            {
                token.ThrowIfCancellationRequested();
                Indices.Add(paragraph.Id, paragraphs.Count);
                paragraphs.Add(paragraph);
            }
            Paragraphs = paragraphs.ToArray();
        }

        internal TextParagraph[] Paragraphs { get; }
        internal Dictionary<Guid, int> Indices { get; }
    }

    /// <summary>Returns the source caret nearest the point on the visible text, with optional snapping beyond the line.</summary>
    public WordPageCaret? HitTest(LayoutPoint point, bool snapToText = false)
    {
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y)) return null;
        WordTextLineGeometry closestLine = default;
        WordTextCluster closestCluster = default;
        double distance = double.PositiveInfinity;
        foreach (var line in _lines)
        {
            double dy = Distance(point.Y, line.Top, line.Bottom);
            if (!snapToText && dy > 2) continue;
            foreach (var cluster in line.Clusters)
            {
                double dx = Distance(point.X, cluster.Left, cluster.Right);
                if (!snapToText && dx > 6) continue;
                double score = dy * dy + dx * dx;
                if (score >= distance) continue;
                distance = score;
                closestLine = line;
                closestCluster = cluster;
            }
            if (distance == 0) break;
        }
        if (double.IsPositiveInfinity(distance)) return null;
        bool left = point.X <= (closestCluster.Left + closestCluster.Right) / 2;
        bool leading = left != closestCluster.RightToLeft;
        var bounds = new LayoutRect(left ? closestCluster.Left : closestCluster.Right,
            closestLine.Top, 0, closestLine.Bottom - closestLine.Top);
        return new(new(closestLine.ParagraphId, leading ? closestCluster.Start : closestCluster.End),
            leading ? WordCaretAffinity.Downstream : WordCaretAffinity.Upstream, bounds);

        static double Distance(double value, float lower, float upper) => Math.Max(0, Math.Max(lower - value, value - upper));
    }

    /// <summary>Returns the visible rectangles on this page for a logical range that may span pages.</summary>
    public ImmutableArray<LayoutRect> GetSelectionBounds(TextRangePoint anchor, TextRangePoint focus)
    {
        var range = Order(anchor, focus);
        return range.First == range.Last && range.Start == range.End ? [] : ProjectSelection([range]);
    }

    private ImmutableArray<LayoutRect> ProjectSelection(ReadOnlySpan<(int First, int Start, int Last, int End)> ranges)
    {
        var bounds = ImmutableArray.CreateBuilder<LayoutRect>();
        foreach (var line in _lines)
        {
            int index = _paragraphIndices[line.ParagraphId];
            if (index < ranges[0].First || index > ranges[^1].Last) continue;
            int lineStart = bounds.Count;
            foreach (var cluster in line.Clusters)
            {
                if (cluster.Right <= cluster.Left || !Overlaps(ranges, index, cluster.Start, cluster.End)) continue;
                if (bounds.Count > lineStart && cluster.Left <= bounds[^1].Right + .01)
                {
                    var previous = bounds[^1];
                    bounds[^1] = previous with { Width = Math.Max(previous.Right, cluster.Right) - previous.X };
                }
                else bounds.Add(new(cluster.Left, line.Top, cluster.Right - cluster.Left, line.Bottom - line.Top));
            }
        }
        return bounds.ToImmutable();
    }

    private static bool Overlaps(ReadOnlySpan<(int First, int Start, int Last, int End)> ranges, int paragraph, int start, int end)
    {
        int low = 0, high = ranges.Length - 1;
        while (low <= high)
        {
            int mid = low + (high - low) / 2;
            var range = ranges[mid];
            if ((paragraph, start).CompareTo((range.Last, range.End)) >= 0) low = mid + 1;
            else if ((paragraph, end).CompareTo((range.First, range.Start)) <= 0) high = mid - 1;
            else return true;
        }
        return false;
    }

    /// <summary>Reads the selected source text in document order, without visual line wrapping.</summary>
    public string GetSelectionText(TextRangePoint anchor, TextRangePoint focus)
    {
        var (first, start, last, end) = Order(anchor, focus);
        var selected = new StringBuilder();
        for (int index = first; index <= last; index++)
        {
            if (index > first) selected.AppendLine();
            string text = _paragraphs[index].Text;
            int from = index == first ? start : 0;
            int to = index == last ? end : text.Length;
            selected.Append(text, from, to - from);
        }
        return selected.ToString().Replace(TextColumnLayout.Break, '\n').Replace(TextParagraphPagination.PageBreak, '\n')
            .ReplaceLineEndings(Environment.NewLine);
    }

    internal (TextRangePoint Start, TextRangePoint End) InDocumentOrder(TextRangePoint anchor, TextRangePoint focus)
        => BeforeOrEqual(anchor, focus) ? (anchor, focus) : (focus, anchor);

    internal int ParagraphCount(TextRangePoint start, TextRangePoint end)
        => _paragraphIndices[end.ParagraphId] - _paragraphIndices[start.ParagraphId] + 1;

    private (int First, int Start, int Last, int End) Order(TextRangePoint anchor, TextRangePoint focus)
    {
        var (start, end) = InDocumentOrder(anchor, focus);
        return (_paragraphIndices[start.ParagraphId], start.Offset, _paragraphIndices[end.ParagraphId], end.Offset);
    }

    private bool BeforeOrEqual(TextRangePoint anchor, TextRangePoint focus)
    {
        int first = Validate(anchor), last = Validate(focus);
        return first < last || first == last && anchor.Offset <= focus.Offset;

        int Validate(TextRangePoint point)
        {
            ArgumentNullException.ThrowIfNull(point);
            if (!_paragraphIndices.TryGetValue(point.ParagraphId, out int index))
                throw new ArgumentOutOfRangeException(nameof(point), "文字位置不属于当前文档版式。");
            if (!_visibleGraphemes.TryGetValue(point.ParagraphId, out var source))
            {
                string text = _paragraphs[index].Text;
                source = (StringInfo.ParseCombiningCharacters(text), text.Length);
            }
            if ((uint)point.Offset > (uint)source.Length ||
                point.Offset != source.Length && Array.BinarySearch(source.Elements, point.Offset) < 0)
                throw new ArgumentOutOfRangeException(nameof(point), "文字位置必须落在完整字素的边界。");
            return index;
        }
    }
}

public static partial class WordSdk
{
    /// <summary>Obtains the editable source positions of the visible body and table text on the requested physical page.</summary>
    public static Task<WordPageTextLayout> GetPageTextLayoutAsync(WorksSession session, int pageNumber, long? revision = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return BuildPageTextLayoutAsync(session.GetSnapshot(revision), pageNumber, cancellationToken);
    }

    internal static async Task<WordPageTextLayout> BuildPageTextLayoutAsync(DocumentSnapshot snapshot, int pageNumber,
        CancellationToken token)
    {
        var geometry = await DocumentOutput.GetWordTextPageAsync(snapshot, pageNumber, token).ConfigureAwait(false);
        return new(snapshot, pageNumber, geometry, token);
    }
}
