using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private sealed record WordTabLayout(ImmutableArray<TextTabStop> Stops, float Interval, string Decimal, Func<float> Origin);

        private static string WordDecimalSymbol(string? language) => TextTabStop.DecimalSymbol(language);

        private static GlyphPiece SetWordTab(GlyphPiece span, WordTabLayout tabs, List<ComplexCluster> clusters, WordGlyph[]? spacing,
            UnicodeBidi? bidi, bool rightToLeft, int at, float x, float limit, float pictureHeight)
        {
            float absolute = tabs.Origin() + x;
            var stop = TextTabStop.Next(tabs.Stops, absolute, tabs.Interval);
            float field = 0, decimalAt = float.NaN;
            if (stop.Alignment is TextTabAlignment.Center or TextTabAlignment.Right or TextTabAlignment.Decimal)
            {
                int start = at + 1, end = start, decimalCluster = -1, radix = -1;
                for (; end < clusters.Count && clusters[end].Span.Text != "\t"; end++)
                    if (stop.Alignment == TextTabAlignment.Decimal && decimalCluster < 0 &&
                        (radix = clusters[end].Span.Text.IndexOf(tabs.Decimal, StringComparison.Ordinal)) >= 0)
                        decimalCluster = end;

                // Identify the first decimal separator in source order, then count
                // the advances on its visual left using the same runs as painting.
                int[]? order = null;
                if (decimalCluster >= 0 && bidi is not null)
                {
                    int from = clusters[start].Start, to = clusters[end - 1].Start + clusters[end - 1].Length;
                    if (bidi.Levels.AsSpan(from, to - from).ContainsAnyExcept((byte)0))
                    {
                        var section = new ComplexCluster[end - start];
                        clusters.CopyTo(start, section, 0, section.Length);
                        order = VisualClusterOrder(section, bidi.LineRuns(from, to)).Order;
                    }
                }
                if (spacing is not null && start < end) field = spacing[start].GapBefore;
                for (int visual = 0; visual < end - start; visual++)
                {
                    int index = start + (order?[visual] ?? visual);
                    var part = clusters[index].Span;
                    if (index == decimalCluster)
                        decimalAt = field + (radix == 0 ? 0 : part.Font?.MeasureText(part.Text[..radix]) ?? 0);
                    field += part switch
                    {
                        { Picture: { } picture } => (float)picture.Model.Layout(limit, pictureHeight).Width,
                        { Equation: { } equation } => equation.Fit(limit, pictureHeight).Width,
                        _ => part.Advance(0)
                    };
                    if (spacing is not null && index + 1 < end) field += spacing[index + 1].GapBefore;
                }
            }
            if (rightToLeft && !float.IsNaN(decimalAt)) decimalAt = field - decimalAt;
            float offset = (float)stop.FieldOffset(field, float.IsNaN(decimalAt) ? null : decimalAt);
            return span with
            {
                Width = Math.Max(.05f, (float)stop.Position - absolute - offset),
                TabLeader = stop.Leader,
                JustifyAfter = false,
                Underline = false
            };
        }

        private static IEnumerable<FixedPageRect> WordTabMarks(GlyphPiece span, float x, float baseline) =>
            TabLeaderMarks(span.TabLeader, span.Font?.Size ?? 11.5f, x, span.Width, baseline);
    }

    internal static IEnumerable<FixedPageRect> TabLeaderMarks(TextTabLeader leader, float size, float x, float width, float baseline)
    {
        if (leader == TextTabLeader.None || width <= 1) yield break;
        float left = x + Math.Min(1.5f, width / 3), right = x + width - Math.Min(1.5f, width / 3);
        if (leader is TextTabLeader.Underline or TextTabLeader.Heavy)
        {
            yield return FixedPageRect.Create(left, baseline + .8f, right - left, leader == TextTabLeader.Heavy ? 1.15f : .55f);
            yield break;
        }
        float mark = leader == TextTabLeader.Hyphen ? Math.Max(1.6f, size * .24f) : Math.Max(.6f, size * .065f);
        float stride = Math.Max(2.35f, size * (leader == TextTabLeader.Hyphen ? .42f : .26f));
        float y = baseline - (leader == TextTabLeader.Dot ? .65f : size * .29f);
        for (float at = left; at + mark <= right; at += stride)
            yield return FixedPageRect.Create(at, y, mark, .63f);
    }
}
