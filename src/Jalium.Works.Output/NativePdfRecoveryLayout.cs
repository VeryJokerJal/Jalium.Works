using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private const double RecoveryTolerance = 0.00001;
    private const int MaximumNativeRecoveryWords = 800;
    private readonly record struct NativeRecoveryLine(int FirstWord, int EndWord, double Baseline, double Top);
    private readonly record struct RecoveryDistance(double Minimum, double Maximum);
    private readonly record struct RecoveryNeighbor(int Index, double SquaredDistance)
    {
        internal static RecoveryNeighbor Missing => new(-1, double.PositiveInfinity);
    }

    private static bool TryRecoverNativeParagraphs(IReadOnlyList<NativePdfTextGlyph> glyphs, Dictionary<int, string> fonts,
        CancellationToken token, out ImmutableArray<TextParagraph> paragraphs)
    {
        paragraphs = [];
        if (glyphs.Count > MaximumGeometryLettersPerPage) return false;
        if (glyphs.Count == 0) return true;
        var words = new List<NativeRecoveryWord>();
        var lines = new List<NativeRecoveryLine>();
        if (!TryReadNativeRecoveryLines(glyphs, fonts, words, lines, token)) return false;
        if (words.Count == 0) return true;
        if (!TryMeasureRecoverySpacing(words, token, out var blockThreshold)) return false;

        var connected = new bool[lines.Count - 1];
        for (int index = 0; index < lines.Count; index++)
        {
            var line = lines[index];
            double above = index > 0 ? lines[index - 1].Top - line.Baseline : double.PositiveInfinity;
            double below = index + 1 < lines.Count ? line.Baseline - lines[index + 1].Top : double.PositiveInfinity;
            double gap = Math.Min(above, below);
            if (gap >= blockThreshold.Minimum - RecoveryTolerance && gap <= blockThreshold.Maximum + RecoveryTolerance)
                return false;
            if (gap < blockThreshold.Minimum)
            {
                if (Math.Abs(above - below) < RecoveryTolerance) return false;
                connected[above < below ? index - 1 : index] = true;
            }
        }

        var result = ImmutableArray.CreateBuilder<TextParagraph>();
        double typicalSize = words.Select(word => WordSize(word.Word.Size)).Order().ElementAt(words.Count / 2);
        int blockStart = 0;
        for (int index = 0; index < lines.Count; index++)
        {
            if (index < connected.Length && connected[index]) continue;
            // Within the reader's spatial tolerance these could be independently ordered labels.
            if (index + 1 < lines.Count && lines[index].Baseline - lines[index + 1].Top <= 5) return false;
            int firstWord = lines[blockStart].FirstWord;
            int wordCount = lines[index].EndWord - firstWord;
            var entries = new RecoveryWord[wordCount];
            for (int word = 0; word < wordCount; word++) entries[word] = words[firstWord + word].Word;
            if (RecoveredParagraph(entries, index - blockStart + 1, typicalSize) is not { } paragraph) return false;
            result.Add(paragraph);
            blockStart = index + 1;
        }
        paragraphs = result.ToImmutable();
        return true;
    }

    private static bool TryReadNativeRecoveryLines(IReadOnlyList<NativePdfTextGlyph> glyphs, Dictionary<int, string> fonts,
        List<NativeRecoveryWord> words, List<NativeRecoveryLine> lines, CancellationToken token, bool requireSharedWidth = true)
    {
        double maximumGlyphReach = .2 * glyphs.Max(NeighborWidth);
        double commonLeft = double.NegativeInfinity, commonRight = double.PositiveInfinity;
        int first = 0;
        while (first < glyphs.Count)
        {
            double baseline = glyphs[first].Start.Y;
            int end = first + 1;
            while (end < glyphs.Count && glyphs[end].Start.Y == baseline) end++;
            if (end < glyphs.Count && baseline - glyphs[end].Start.Y <= maximumGlyphReach + RecoveryTolerance)
                return false;

            int firstWord = words.Count;
            if (!TryRecoverNativeLine(glyphs, first, end, fonts, words, token) || words.Count > MaximumNativeRecoveryWords)
                return false;
            first = end;
            if (words.Count == firstWord) continue;
            double left = words[firstWord].Left, right = words[^1].Right, top = baseline;
            for (int word = firstWord; word < words.Count; word++)
            {
                if (word > firstWord && words[word].Left <= words[word - 1].Right + RecoveryTolerance)
                    return false;
                top = Math.Max(top, words[word].Top);
            }
            if (lines.Count > 0 && top >= lines[^1].Baseline - RecoveryTolerance) return false;
            commonLeft = Math.Max(commonLeft, left);
            commonRight = Math.Min(commonRight, right);
            if (requireSharedWidth && lines.Count > 0 && commonRight - commonLeft <= 5) return false;
            lines.Add(new(firstWord, words.Count, baseline, top));
        }
        return lines.Count <= 1 || lines.All(line => line.Top > line.Baseline);
    }

    private static bool TryRecoverSeparatedLines(IReadOnlyList<NativePdfTextGlyph> glyphs, Dictionary<int, string> fonts,
        CancellationToken token, out ImmutableArray<TextParagraph> paragraphs)
    {
        paragraphs = [];
        if (glyphs.Count is 0 or > MaximumGeometryLettersPerPage) return false;
        var words = new List<NativeRecoveryWord>();
        var lines = new List<NativeRecoveryLine>();
        if (!TryReadNativeRecoveryLines(glyphs, fonts, words, lines, token, requireSharedWidth: false) || lines.Count < 2)
            return false;

        // Disjoint lines can be independent labels. Keep their spatial order and formatting.
        for (int i = 1; i < lines.Count; i++)
        {
            var above = lines[i - 1];
            var below = lines[i];
            double overlap = Math.Min(words[above.EndWord - 1].Right, words[below.EndWord - 1].Right) -
                Math.Max(words[above.FirstWord].Left, words[below.FirstWord].Left);
            if (overlap > RecoveryTolerance) return false;
        }

        double typicalSize = words.Select(word => WordSize(word.Word.Size)).Order().ElementAt(words.Count / 2);
        var result = ImmutableArray.CreateBuilder<TextParagraph>(lines.Count);
        foreach (var line in lines)
        {
            token.ThrowIfCancellationRequested();
            var entries = new RecoveryWord[line.EndWord - line.FirstWord];
            for (int i = 0; i < entries.Length; i++) entries[i] = words[line.FirstWord + i].Word;
            if (RecoveredParagraph(entries, 1, typicalSize) is not { } paragraph) return false;
            result.Add(paragraph);
        }
        paragraphs = result.MoveToImmutable();
        return true;
    }

    private static bool TryMeasureRecoverySpacing(List<NativeRecoveryWord> words, CancellationToken token,
        out RecoveryDistance blockThreshold)
    {
        blockThreshold = default;
        if (words.Count == 1) return true;
        var horizontal = new List<RecoveryDistance>(words.Count * 2);
        var vertical = new List<RecoveryDistance>(words.Count * 2);
        var fromRight = new (RecoveryNeighbor First, RecoveryNeighbor Second, bool BoundaryTie)[words.Count];
        for (int pivot = 0; pivot < words.Count; pivot++)
        {
            if ((pivot & 31) == 0) token.ThrowIfCancellationRequested();
            var word = words[pivot];
            var right = new ClosestRecoveryWords();
            var top = new ClosestRecoveryWords();
            for (int candidate = 0; candidate < words.Count; candidate++)
            {
                if (candidate == pivot) continue;
                var neighbor = words[candidate];
                double baselineOffset = word.Baseline - neighbor.Baseline;
                double dx = word.Right - neighbor.Left;
                right.Include(candidate, dx * dx + baselineOffset * baselineOffset);
                double leftOffset = word.Left - neighbor.Left, topOffset = word.Top - neighbor.Baseline;
                top.Include(candidate, leftOffset * leftOffset + topOffset * topOffset);
            }
            fromRight[pivot] = (right.First, right.Second, right.HasBoundaryTie);
            if (right.HasMultipleBoundaryTies || top.HasMultipleBoundaryTies) return false;
            if (right.HasBoundaryTie &&
                IsWithinRecoveryLine(word, words[right.Second.Index]) != IsWithinRecoveryLine(word, words[right.Third.Index]))
                return false;
            SampleHorizontal(right.First);
            SampleHorizontal(right.Second);
            if (!SampleVertical(top.First) || !SampleVertical(top.Second, top.HasBoundaryTie ? top.Third.Index : -1))
                return false;

            void SampleHorizontal(RecoveryNeighbor neighbor)
            {
                if (neighbor.Index >= 0 && IsWithinRecoveryLine(word, words[neighbor.Index]))
                {
                    double distance = Math.Sqrt(neighbor.SquaredDistance);
                    horizontal.Add(new(distance, distance));
                }
            }

            bool SampleVertical(RecoveryNeighbor neighbor, int alternative = -1)
            {
                if (neighbor.Index < 0) return true;
                double gap = VerticalRecoveryGap(word, words[neighbor.Index]);
                double otherGap = alternative < 0 ? gap : VerticalRecoveryGap(word, words[alternative]);
                if ((gap < 0) != (otherGap < 0)) return false;
                if (gap >= 0) vertical.Add(new(Math.Min(gap, otherGap), Math.Max(gap, otherGap)));
                return true;
            }
        }

        if (!TryPeakRecoveryDistance(horizontal, out var lineSpacing) ||
            !TryPeakRecoveryDistance(vertical, out var blockSpacing))
            return false;
        double lineThreshold = 3 * lineSpacing.Minimum;
        for (int index = 0; index < words.Count; index++)
        {
            var word = words[index];
            var (first, second, boundaryTie) = fromRight[index];
            double firstDistance = CandidateDistance(first), secondDistance = CandidateDistance(second);
            bool firstJoins = firstDistance < lineThreshold, secondJoins = secondDistance < lineThreshold;
            if (Math.Abs(firstDistance - lineThreshold) < RecoveryTolerance ||
                Math.Abs(secondDistance - lineThreshold) < RecoveryTolerance ||
                firstJoins && secondJoins && Math.Abs(firstDistance - secondDistance) < RecoveryTolerance ||
                !firstJoins && secondJoins && boundaryTie)
                return false;
            int joined = firstJoins ? first.Index : secondJoins ? second.Index : -1;
            if (joined >= 0 && words[joined].Baseline != word.Baseline) return false;
            if (index + 1 < words.Count && words[index + 1].Baseline == word.Baseline && joined != index + 1)
                return false;

            double CandidateDistance(RecoveryNeighbor neighbor) =>
                neighbor.Index >= 0 && IsWithinRecoveryLine(word, words[neighbor.Index])
                    ? Math.Sqrt(neighbor.SquaredDistance) : double.PositiveInfinity;
        }
        blockThreshold = new(1.3 * blockSpacing.Minimum, 1.3 * blockSpacing.Maximum);
        return true;
    }

    private static bool IsWithinRecoveryLine(NativeRecoveryWord word, NativeRecoveryWord neighbor) =>
        Math.Abs(word.Baseline - neighbor.Baseline) <= Math.Abs(word.Right - neighbor.Left) / Math.Sqrt(3);

    private static double VerticalRecoveryGap(NativeRecoveryWord word, NativeRecoveryWord neighbor)
    {
        double vertical = Math.Abs((word.Top + word.Baseline - neighbor.Top - neighbor.Baseline) / 2);
        double horizontal = Math.Abs((word.Left + word.Right - neighbor.Left - neighbor.Right) / 2);
        return vertical >= horizontal
            ? vertical - (Math.Abs(word.Top - word.Baseline) + Math.Abs(neighbor.Top - neighbor.Baseline)) / 2 : -1;
    }

    private static bool TryPeakRecoveryDistance(List<RecoveryDistance> samples, out RecoveryDistance spacing)
    {
        spacing = default;
        if (samples.Count == 0) return true;
        double binWidth = Math.Clamp(Math.Ceiling(samples.Max(sample => sample.Minimum)), 1, 10);
        if (binWidth != Math.Clamp(Math.Ceiling(samples.Max(sample => sample.Maximum)), 1, 10))
            return false;
        var bins = new Dictionary<int, (int Count, double Minimum, double Maximum)>();
        foreach (var sample in samples)
        {
            int bin = (int)(sample.Minimum / binWidth);
            if (bin != (int)(sample.Maximum / binWidth)) return false;
            bins.TryGetValue(bin, out var previous);
            bins[bin] = (previous.Count + 1, previous.Minimum + sample.Minimum, previous.Maximum + sample.Maximum);
        }
        var peak = bins.OrderByDescending(bin => bin.Value.Count).ThenBy(bin => bin.Key).First().Value;
        spacing = new(peak.Minimum / peak.Count, peak.Maximum / peak.Count);
        return true;
    }

    private struct ClosestRecoveryWords()
    {
        internal RecoveryNeighbor First { get; private set; } = RecoveryNeighbor.Missing;
        internal RecoveryNeighbor Second { get; private set; } = RecoveryNeighbor.Missing;
        internal RecoveryNeighbor Third { get; private set; } = RecoveryNeighbor.Missing;
        private double FourthDistance { get; set; } = double.PositiveInfinity;
        internal readonly bool HasBoundaryTie => Third.Index >= 0 &&
            Math.Abs(Third.SquaredDistance - Second.SquaredDistance) < RecoveryTolerance;
        internal readonly bool HasMultipleBoundaryTies =>
            Math.Abs(FourthDistance - Second.SquaredDistance) < RecoveryTolerance;

        internal void Include(int index, double distance)
        {
            var candidate = new RecoveryNeighbor(index, distance);
            if (distance < Third.SquaredDistance) FourthDistance = Third.SquaredDistance;
            else FourthDistance = Math.Min(distance, FourthDistance);
            if (distance < First.SquaredDistance) (First, Second, Third) = (candidate, First, Second);
            else if (distance < Second.SquaredDistance) (Second, Third) = (candidate, Second);
            else if (distance < Third.SquaredDistance) Third = candidate;
        }
    }
}
