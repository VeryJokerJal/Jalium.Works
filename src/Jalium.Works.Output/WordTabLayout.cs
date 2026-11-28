using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private sealed record WordTabLayout(ImmutableArray<TextTabStop> Stops, float Interval, string Decimal, Func<float> Origin)
        {
            internal TextTabStop Next(float position)
            {
                TextTabStop? next = null;
                foreach (var stop in Stops)
                    if (stop.Position > position + .025 && stop.Alignment is not (TextTabAlignment.Clear or TextTabAlignment.Bar or TextTabAlignment.Number) &&
                        (next is null || stop.Position < next.Position))
                        next = stop;
                return next ?? new((MathF.Floor((position + .025f) / Interval) + 1) * Interval);
            }
        }

        private static string WordDecimalSymbol(string? language)
        {
            if (language is null) return ".";
            try { return CultureInfo.GetCultureInfo(language).NumberFormat.NumberDecimalSeparator; }
            catch (CultureNotFoundException) { return "."; }
        }

        private static GlyphPiece SetWordTab(GlyphPiece span, WordTabLayout tabs, List<ComplexCluster> clusters, WordGlyph[]? spacing,
            int at, float x, float limit, float pictureHeight)
        {
            float absolute = tabs.Origin() + x;
            var stop = tabs.Next(absolute);
            float field = 0, decimalAt = float.NaN;
            if (stop.Alignment is TextTabAlignment.Center or TextTabAlignment.Right or TextTabAlignment.Decimal)
                for (int index = at + 1; index < clusters.Count; index++)
                {
                    var part = clusters[index].Span;
                    if (part.Text == "\t") break;
                    if (spacing is not null) field += spacing[index].GapBefore;
                    if (float.IsNaN(decimalAt) && stop.Alignment == TextTabAlignment.Decimal &&
                        part.Text.IndexOf(tabs.Decimal, StringComparison.Ordinal) is >= 0 and var radix)
                        decimalAt = field + (radix == 0 ? 0 : part.Font?.MeasureText(part.Text[..radix]) ?? 0);
                    field += part switch
                    {
                        { Picture: { } picture } => (float)picture.Model.Layout(limit, pictureHeight).Width,
                        { Equation: { } equation } => equation.Fit(limit, pictureHeight).Width,
                        _ => part.Advance(0)
                    };
                }
            float offset = stop.Alignment switch
            {
                TextTabAlignment.Center => field / 2, TextTabAlignment.Right => field,
                TextTabAlignment.Decimal => float.IsNaN(decimalAt) ? field : decimalAt, _ => 0
            };
            return span with
            {
                Width = Math.Max(.05f, (float)stop.Position - absolute - offset),
                TabLeader = stop.Leader,
                JustifyAfter = false,
                Underline = false
            };
        }

        private static IEnumerable<FixedPageRect> WordTabMarks(GlyphPiece span, float x, float baseline)
        {
            if (span.TabLeader == TextTabLeader.None || span.Width <= 1) yield break;
            float size = span.Font?.Size ?? 11.5f;
            float left = x + Math.Min(1.5f, span.Width / 3), right = x + span.Width - Math.Min(1.5f, span.Width / 3);
            if (span.TabLeader is TextTabLeader.Underline or TextTabLeader.Heavy)
            {
                yield return FixedPageRect.Create(left, baseline + .8f, right - left, span.TabLeader == TextTabLeader.Heavy ? 1.15f : .55f);
                yield break;
            }
            float mark = span.TabLeader == TextTabLeader.Hyphen ? Math.Max(1.6f, size * .24f) : Math.Max(.6f, size * .065f);
            float stride = Math.Max(2.35f, size * (span.TabLeader == TextTabLeader.Hyphen ? .42f : .26f));
            float y = baseline - (span.TabLeader == TextTabLeader.Dot ? .65f : size * .29f);
            for (float at = left; at + mark <= right; at += stride)
                yield return FixedPageRect.Create(at, y, mark, .63f);
        }
    }
}
