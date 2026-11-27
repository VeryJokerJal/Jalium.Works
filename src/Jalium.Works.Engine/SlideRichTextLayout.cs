using System.Globalization;
using System.Text;

namespace Jalium.Works.Engine;

internal readonly record struct SlideTextMeasurement<T>(T Content, double Width, double Ascent, double Height);
internal readonly record struct SlideTextPlacement<T>(SlideTextMeasurement<T> Measure, double Left, double Top,
    double AvailableWidth, ParagraphAlignment Alignment, bool EndsParagraph);
internal sealed record SlideTextLayoutResult<T>(LogicalBounds Bounds, List<SlideTextPlacement<T>> Lines, bool Overflow);

/// <summary>Shared line wrapping, paragraph spacing, column flow and fitted bounds for editable slide text.</summary>
internal static class SlideRichTextLayout
{
    internal static SlideTextLayoutResult<T> Layout<T>(SlideObject shape, SlideTextBox box, SlideRichText text,
        Func<IReadOnlyList<SlideTextRun>, double, SlideTextMeasurement<T>> measure)
    {
        var frame = box.ContentBounds(shape.Bounds);
        bool grow = box.Fit is SlideTextFit.Default or SlideTextFit.GrowShape;
        double highestScale = box.FontScale;
        var result = At(highestScale, grow);
        if (box.Fit != SlideTextFit.ShrinkText || !result.Overflow) return result;
        const double minimum = .01;
        var best = At(minimum, grow: false);
        if (best.Overflow) return best;
        double low = minimum, high = highestScale;
        for (int step = 0; step < 12; step++)
        {
            double middle = (low + high) / 2;
            var candidate = At(middle, grow: false);
            if (candidate.Overflow) high = middle;
            else { low = middle; best = candidate; }
        }
        return best;

        SlideTextLayoutResult<T> At(double scale, bool grow)
        {
            double gap = box.Columns == 1 ? 0 : Math.Min(box.ColumnGap, frame.Width / (box.Columns * 2));
            double width = Math.Max(1, (frame.Width - (box.Columns - 1) * gap) / box.Columns);
            bool overflow = !grow && (frame.Width <= 0 || frame.Height <= 0);
            var placed = new List<SlideTextPlacement<T>>();
            var columnTop = new double[box.Columns];
            var columnFrom = new int[box.Columns];
            var columnTo = new int[box.Columns];
            int column = 0, index = 0, ordinal = 0;
            double top = 0, right = frame.X + frame.Width;
            foreach (var paragraph in text.Paragraphs)
            {
                var spans = new ParagraphText(paragraph);
                var alignment = paragraph.Alignment ?? shape.Alignment;
                double leftIndent = paragraph.LeftIndent;
                double firstIndent = Math.Max(0, leftIndent + paragraph.FirstLineIndent);
                var bullet = Marker(paragraph, ref ordinal);
                SlideTextMeasurement<T>? marker = bullet is null ? null : measure([new(bullet, paragraph.Runs.FirstOrDefault()?.Style)], scale);
                if (marker is { } m)
                {
                    double spacing = Math.Max(1, (paragraph.Runs.FirstOrDefault()?.Style?.PointSize ?? shape.PointSize) * scale * .25);
                    leftIndent = Math.Max(leftIndent, firstIndent + m.Width + spacing);
                }
                double before = paragraph.SpaceBefore * scale, after = paragraph.SpaceAfter * scale;
                int start = 0;
                bool first = true;
                do
                {
                    double lineInset = marker is null && first ? firstIndent : leftIndent;
                    double available = Math.Max(.01, width - lineInset - paragraph.RightIndent);
                    var (end, body) = spans.WrappedLine(start, available, box.Wrap, scale, measure);
                    int next = end < spans.Count && spans.IsBreak(end) ? end + 1 : end;
                    bool finished = end >= spans.Count;
                    var activeMarker = first ? marker : null;
                    double ascent = Math.Max(body.Ascent, activeMarker?.Ascent ?? 0);
                    double height = ascent + Math.Max(body.Height - body.Ascent, activeMarker is { } label ? label.Height - label.Ascent : 0);
                    double advance = paragraph.LineSpacingPoints is { } points ? points * scale
                        : paragraph.LineSpacingRatio is { } ratio ? height * ratio : box.LineAdvance(height);
                    if (first) top += before;
                    if (top + height > frame.Height && top > (first ? before : 0) && column + 1 < box.Columns)
                    {
                        columnTop[column] = Math.Max(columnTop[column], top - (first ? before : 0));
                        columnTo[column] = index;
                        columnFrom[++column] = index;
                        top = first ? before : 0;
                    }
                    double columnLeft = frame.X + column * (width + gap);
                    double y = frame.Y + top;
                    overflow |= !grow && (top + height > frame.Height + .001 || body.Width > available + .001);
                    if (!grow && column == box.Columns - 1 && top >= frame.Height && placed.Count > 0)
                        return Complete(true);
                    if (activeMarker is { } markerText)
                    {
                        placed.Add(new(markerText, columnLeft + firstIndent, y + ascent - markerText.Ascent,
                            markerText.Width, ParagraphAlignment.Left, true));
                        index++;
                    }
                    placed.Add(new(body, columnLeft + lineInset, y + ascent - body.Ascent, available, alignment, finished));
                    index++;
                    right = Math.Max(right, columnLeft + lineInset + body.Width + paragraph.RightIndent);
                    columnTop[column] = Math.Max(columnTop[column], top + height);
                    top += Math.Max(.01, advance);
                    if (finished) break;
                    start = next;
                    first = false;
                } while (start <= spans.Count);
                top = Math.Max(top, columnTop[column]) + after;
            }
            return Complete(overflow);

            SlideTextLayoutResult<T> Complete(bool clipped)
            {
                columnTo[column] = index;
                double heightLimit = grow ? Math.Max(frame.Height, columnTop.Max()) : frame.Height;
                for (int i = 0; i <= column; i++)
                {
                    double inset = box.Offset(heightLimit, columnTop[i]);
                    if (inset <= 0) continue;
                    for (int row = columnFrom[i]; row < columnTo[i]; row++) placed[row] = placed[row] with { Top = placed[row].Top + inset };
                }
                var bounds = frame with { Width = grow ? right - frame.X : frame.Width, Height = heightLimit };
                return new(bounds, placed, clipped);
            }
        }
    }

    private static string? Marker(SlideRichParagraph paragraph, ref int ordinal)
    {
        if (paragraph.Bullet == SlideBulletKind.ArabicPeriod)
        {
            ordinal = paragraph.StartAt ?? ordinal + 1;
            return ordinal.ToString(CultureInfo.InvariantCulture) + ".";
        }
        ordinal = 0;
        return paragraph.Bullet == SlideBulletKind.Character ? paragraph.BulletCharacter : null;
    }

    private sealed class ParagraphText
    {
        private readonly string _text;
        private readonly int[] _graphemes;
        private readonly int[] _breaks;
        private readonly (int End, SlideTextRun Run)[] _runs;

        internal ParagraphText(SlideRichParagraph paragraph)
        {
            _text = paragraph.PlainText;
            _graphemes = StringInfo.ParseCombiningCharacters(_text);
            _breaks = Enumerable.Range(0, _graphemes.Length).Where(IsBreak).ToArray();
            int offset = 0;
            _runs = paragraph.Runs.Where(run => run.Text.Length > 0).Select(run => (offset += run.Text.Length, run)).ToArray();
        }

        internal int Count => _graphemes.Length;
        internal bool IsBreak(int index) => _text[_graphemes[index]] == '\n';
        private int Offset(int index) => index == Count ? _text.Length : _graphemes[index];

        internal (int End, SlideTextMeasurement<T> Measure) WrappedLine<T>(int start, double width, bool wrap, double scale,
            Func<IReadOnlyList<SlideTextRun>, double, SlideTextMeasurement<T>> measure)
        {
            if (start >= Count || IsBreak(start)) return (start, measure([], scale));
            int breakIndex = ~Array.BinarySearch(_breaks, start);
            int hardEnd = breakIndex == _breaks.Length ? Count : _breaks[breakIndex];
            if (!wrap) return (hardEnd, Measure(hardEnd));

            int end = start + 1;
            var fitted = Measure(end);
            if (fitted.Width > width || end == hardEnd) return (end, fitted);
            int high = end;
            while (high < hardEnd)
            {
                high = Math.Min(hardEnd, start + 2 * (high - start));
                var candidate = Measure(high);
                if (candidate.Width > width) break;
                end = high;
                fitted = candidate;
            }
            int low = end + 1;
            while (low < high)
            {
                int middle = (low + high) / 2;
                var candidate = Measure(middle);
                if (candidate.Width > width) high = middle;
                else { low = middle + 1; end = middle; fitted = candidate; }
            }
            if (end == hardEnd) return (end, fitted);
            for (int cut = end; cut > start; cut--)
            {
                int previous = Offset(cut - 1);
                if (char.IsWhiteSpace(_text[previous]) || _text[previous] is '-' or '/' ||
                    Rune.TryGetRuneAt(_text, previous, out var rune) && SlideTextBox.UsesEastAsianFont(rune.Value))
                    return (cut, cut == end ? fitted : Measure(cut));
            }
            return (end, fitted);

            SlideTextMeasurement<T> Measure(int to) => measure(Slice(Offset(start), Offset(to)), scale);
        }

        private List<SlideTextRun> Slice(int start, int end)
        {
            var slices = new List<SlideTextRun>();
            int low = 0, high = _runs.Length;
            while (low < high)
            {
                int middle = (low + high) / 2;
                if (_runs[middle].End <= start) low = middle + 1;
                else high = middle;
            }
            for (int index = low; index < _runs.Length; index++)
            {
                var (limit, run) = _runs[index];
                int origin = limit - run.Text.Length;
                if (origin >= end) break;
                int left = Math.Max(start, origin) - origin, right = Math.Min(end, limit) - origin;
                slices.Add(run with { Text = run.Text[left..right] });
            }
            return slices;
        }
    }
}
