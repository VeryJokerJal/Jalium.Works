using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

/// <summary>A native text range with zero-based inclusive endpoints and visible bounds in rotated crop-box fractions.</summary>
public sealed record PdfTextSelection(int PageNumber, long Revision, int Start, int End, string Text,
    ImmutableArray<LogicalBounds> Bounds);

/// <summary>Selectable native text for one PDF page, in reading order.</summary>
public sealed class PdfTextPage
{
    private readonly string _text;
    private readonly PdfTextCluster[] _clusters;
    private readonly int[] _lineEnds;
    private readonly PdfTextBox[] _bounds;
    private readonly int _leaf;
    private readonly double _xScale, _yScale;

    internal PdfTextPage(int pageNumber, long revision, string text, PdfTextCluster[] clusters,
        NativePdfPageMetadata frame, CancellationToken token)
    {
        PageNumber = pageNumber;
        Revision = revision;
        _text = text;
        _clusters = clusters;
        double width = frame.CropBox.Right - frame.CropBox.Left, height = frame.CropBox.Top - frame.CropBox.Bottom;
        if (frame.Rotation is 90 or 270) (width, height) = (height, width);
        double scale = Math.Max(width, height);
        _xScale = width / scale;
        _yScale = height / scale;
        if (clusters.Length == 0)
        {
            _lineEnds = [];
            _bounds = [];
            return;
        }

        // The same tree narrows point queries and aggregates a contiguous range for each highlighted line.
        _leaf = 1;
        while (_leaf < clusters.Length) _leaf *= 2;
        _bounds = new PdfTextBox[2 * _leaf];
        var lineEnds = new List<int>();
        for (int i = 0; i < clusters.Length; i++)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            _bounds[_leaf + i] = clusters[i].Box;
            if (i == clusters.Length - 1 || clusters[i].Line != clusters[i + 1].Line)
                lineEnds.Add(i);
        }
        _lineEnds = lineEnds.ToArray();
        for (int i = _leaf - 1; i > 0; i--)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            _bounds[i] = _bounds[i * 2].Union(_bounds[i * 2 + 1]);
        }
    }

    /// <summary>The one-based page number.</summary>
    public int PageNumber { get; }
    public long Revision { get; }
    /// <summary>The number of selectable units. A unit can include multiple Unicode characters or glyphs.</summary>
    public int GlyphCount => _clusters.Length;
    public bool HasText => GlyphCount > 0;

    /// <summary>Selectable text in reading order, including inferred spaces and line breaks.</summary>
    public string Text => _text;

    /// <summary>Map a UTF-16 match to its visible glyphs. Keeps ligatures intact and rejects partial text elements.</summary>
    public PdfTextSelection? SelectText(int start, int length)
    {
        if (!HasText || start < 0 || length <= 0 || start > _text.Length - length) return null;
        int end = start + length;
        int first = FindCluster(start), last = FindCluster(end - 1);
        if (first == _clusters.Length || last == _clusters.Length || _clusters[first].Start > start ||
            _clusters[last].Start >= end) return null;
        if (_clusters[first].Start != start || _clusters[last].End != end)
        {
            int[] boundaries = StringInfo.ParseCombiningCharacters(_text);
            if (Array.BinarySearch(boundaries, start) < 0 ||
                (end < _text.Length && Array.BinarySearch(boundaries, end) < 0)) return null;
        }
        return Select(first, last);

        int FindCluster(int offset)
        {
            int left = 0, right = _clusters.Length;
            while (left < right)
            {
                int middle = left + (right - left) / 2;
                if (_clusters[middle].End <= offset) left = middle + 1;
                else right = middle;
            }
            return left;
        }
    }

    /// <summary>Returns the unit at fractions of the visible rotated page, measured from the upper left.
    /// When nearest is enabled, points beyond the page are clamped to its edge.</summary>
    public int? HitTest(double x, double y, bool nearest = false)
    {
        if (!HasText || !double.IsFinite(x) || !double.IsFinite(y)) return null;
        if (nearest)
        {
            x = Math.Clamp(x, 0, 1);
            y = Math.Clamp(y, 0, 1);
        }
        else if (x is < 0 or > 1 || y is < 0 or > 1) return null;

        double bestDistance = nearest ? double.PositiveInfinity : 0;
        int best = int.MaxValue;
        Visit(1, 0, _leaf, Distance(1));
        return best == int.MaxValue ? null : best;

        double Distance(int node) => _bounds[node].Distance(x, y, _xScale, _yScale);

        void Visit(int node, int first, int count, double distance)
        {
            if (_bounds[node].IsEmpty || distance > bestDistance || (distance == bestDistance && first >= best)) return;
            if (count == 1)
            {
                best = first;
                bestDistance = distance;
                return;
            }
            int left = node * 2, half = count / 2, middle = first + half;
            double leftDistance = Distance(left), rightDistance = Distance(left + 1);
            if (leftDistance <= rightDistance)
            {
                Visit(left, first, half, leftDistance);
                Visit(left + 1, middle, half, rightDistance);
            }
            else
            {
                Visit(left + 1, middle, half, rightDistance);
                Visit(left, first, half, leftDistance);
            }
        }
    }

    /// <summary>Selects an inclusive range in reading order, regardless of drag direction.</summary>
    public PdfTextSelection Select(int anchor, int active)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)anchor, (uint)GlyphCount, nameof(anchor));
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)active, (uint)GlyphCount, nameof(active));
        int start = Math.Min(anchor, active), end = Math.Max(anchor, active);
        int line = Array.BinarySearch(_lineEnds, start);
        if (line < 0) line = ~line;
        var rectangles = ImmutableArray.CreateBuilder<LogicalBounds>();
        for (int first = start; first <= end; first = _lineEnds[line++] + 1)
            rectangles.Add(RangeBounds(first, Math.Min(end, _lineEnds[line])).ToBounds());
        return new(PageNumber, Revision, start, end, _text[_clusters[start].Start.._clusters[end].End],
            rectangles.ToImmutable());
    }

    private PdfTextBox RangeBounds(int start, int end)
    {
        PdfTextBox result = default;
        for (int first = start + _leaf, last = end + _leaf; first <= last; first /= 2, last /= 2)
        {
            if ((first & 1) == 1) result = result.Union(_bounds[first++]);
            if ((last & 1) == 0) result = result.Union(_bounds[last--]);
        }
        return result;
    }
}

internal readonly record struct PdfTextCluster(int Start, int End, int Line, PdfTextBox Box);

internal readonly record struct PdfTextBox(double Left, double Top, double Right, double Bottom)
{
    internal bool IsEmpty => Left >= Right || Top >= Bottom;
    internal LogicalBounds ToBounds() => new(Left, Top, Right - Left, Bottom - Top);

    internal PdfTextBox Union(PdfTextBox other)
    {
        if (IsEmpty) return other;
        if (other.IsEmpty) return this;
        return new(Math.Min(Left, other.Left), Math.Min(Top, other.Top), Math.Max(Right, other.Right),
            Math.Max(Bottom, other.Bottom));
    }

    internal double Distance(double x, double y, double xScale, double yScale)
    {
        if (IsEmpty) return double.PositiveInfinity;
        double dx = Math.Max(0, Math.Max(Left - x, x - Right)) * xScale;
        double dy = Math.Max(0, Math.Max(Top - y, y - Bottom)) * yScale;
        return dx * dx + dy * dy;
    }
}

public static partial class DocumentOutput
{
    internal static Task<PdfTextPage> ReadPdfTextPageCoreAsync(ImmutableArray<byte> bytes, long revision, int pageNumber,
        CancellationToken token, ReadOnlyMemory<char>? password) => Task.Run(() =>
    {
        if (bytes.IsDefaultOrEmpty || bytes.Length > PdfPageComposer.MaximumBytes)
            throw new InvalidDataException("输入无效或超过 PDF 文件预算。");
        try
        {
            var page = NativePdfStructure.ReadSelectionPage(bytes.AsMemory(), pageNumber, token, password);
            var result = BuildTextPage(page, pageNumber, revision, token);
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception error) when (error is DecoderFallbackException or CryptographicException)
        {
            throw new InvalidDataException("无法读取此 PDF 页面的文字位置。", error);
        }
    }, token);

    internal static PdfTextPage BuildTextPage(NativePdfTextSearchPage page, int pageNumber, long revision,
        CancellationToken token)
    {
        var letters = page.Glyphs is IReadOnlyList<NativePdfTextGlyph> positioned
            ? OrderVerticalColumns(positioned, token, out _) : page.Glyphs;
        var text = new StringBuilder();
        var whitespace = new StringBuilder();
        var glyphs = new List<PdfTextCluster>();
        NativePdfTextGlyph? previous = null;
        int line = 0, visited = 0;
        bool explicitBreak = false;
        foreach (var letter in letters)
        {
            if ((++visited & 1023) == 0) token.ThrowIfCancellationRequested();
            string value = letter.Value;
            if (value.Length > MaximumSearchPageCharacters - text.Length - whitespace.Length - 1)
                throw new InvalidDataException($"第 {pageNumber} 页的文字量超过文字选择预算。");
            if (string.IsNullOrWhiteSpace(value))
            {
                whitespace.Append(value);
                explicitBreak |= value.AsSpan().IndexOfAny('\r', '\n') >= 0;
                continue;
            }
            var box = NormalizePdfTextBounds(letter.Ink, page.Frame);
            if (box.IsEmpty && !IsUnpaintedTextContinuation(value)) continue;
            if (previous is { } prior)
            {
                var (newLine, gap) = Separation(prior, letter);
                if (explicitBreak || newLine && !ContinuesTextElement(prior.Value, value))
                {
                    text.Append('\n');
                    line++;
                }
                else if (whitespace.Length > 0) text.Append(whitespace);
                else if (gap && !(EastAsianSearch(prior.Value[^1]) && EastAsianSearch(value[0])) &&
                    !ContinuesTextElement(prior.Value, value)) text.Append(' ');
            }
            int start = text.Length;
            text.Append(value);
            glyphs.Add(new(start, text.Length, line, box));
            previous = letter;
            whitespace.Clear();
            explicitBreak = false;
        }

        string raw = text.ToString();
        var boundaries = new bool[raw.Length];
        for (int i = 0, elements = 0; i < raw.Length; i += StringInfo.GetNextTextElementLength(raw.AsSpan(i)))
        {
            if ((elements++ & 1023) == 0) token.ThrowIfCancellationRequested();
            boundaries[i] = true;
        }
        var clusters = new List<PdfTextCluster>(glyphs.Count);
        foreach (var glyph in glyphs)
        {
            if ((++visited & 1023) == 0) token.ThrowIfCancellationRequested();
            if (clusters.Count > 0 && !boundaries[glyph.Start] && clusters[^1].End == glyph.Start)
            {
                var prior = clusters[^1];
                clusters[^1] = prior with { End = glyph.End, Box = prior.Box.Union(glyph.Box) };
            }
            else if (!glyph.Box.IsEmpty) clusters.Add(glyph);
        }
        return new(pageNumber, revision, raw, clusters.ToArray(), page.Frame, token);
    }

    private static bool IsUnpaintedTextContinuation(string value)
    {
        foreach (var rune in value.EnumerateRunes())
            if (Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or
                UnicodeCategory.SpacingCombiningMark or UnicodeCategory.Format))
                return false;
        return true;
    }

    private static bool ContinuesTextElement(string previous, string value)
    {
        int last = previous.Length;
        // The caller only needs this check where it would otherwise insert a separator.
        var joined = string.Concat(previous, value);
        for (int index = 0; index < last;)
        {
            index += StringInfo.GetNextTextElementLength(joined.AsSpan(index));
            if (index >= last) return index > last;
        }
        return false;
    }

    private static PdfTextBox NormalizePdfTextBounds(NativePdfBox? rectangle, NativePdfPageMetadata frame)
    {
        if (rectangle is not { } box || !double.IsFinite(box.Left + box.Right + box.Top + box.Bottom)) return default;
        var crop = frame.CropBox;
        double width = crop.Right - crop.Left, height = crop.Top - crop.Bottom;
        if (!double.IsFinite(width + height) || width <= 0 || height <= 0) return default;
        double left = Math.Clamp((box.Left - crop.Left) / width, 0, 1);
        double right = Math.Clamp((box.Right - crop.Left) / width, 0, 1);
        double top = Math.Clamp(1 - (box.Top - crop.Bottom) / height, 0, 1);
        double bottom = Math.Clamp(1 - (box.Bottom - crop.Bottom) / height, 0, 1);
        if (left >= right || top >= bottom) return default;
        return frame.Rotation switch
        {
            90 => new(1 - bottom, left, 1 - top, right),
            180 => new(1 - right, 1 - bottom, 1 - left, 1 - top),
            270 => new(top, 1 - right, bottom, 1 - left),
            _ => new(left, top, right, bottom)
        };
    }
}
