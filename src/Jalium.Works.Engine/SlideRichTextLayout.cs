using System.Globalization;
using System.Numerics;
using System.Text;

namespace Jalium.Works.Engine;

internal readonly record struct SlideTextMeasurement<T>(T Content, double Width, double Ascent, double Height)
{
    internal List<SlideVerticalSpan<T>>? VerticalSpans { get; init; }
}

internal readonly record struct SlideVerticalSpan<T>(SlideTextMeasurement<T> Measure, double Advance, bool Upright, int Spaces);

internal readonly record struct SlideTextPlacement<T>(SlideTextMeasurement<T> Measure, double Left, double Top,
    double AvailableWidth, ParagraphAlignment Alignment, bool EndsParagraph)
{
    internal bool PhysicalCoordinates { get; init; }
    internal Guid? PictureAssetId { get; init; }
    internal int ParagraphIndex { get; init; }
    internal LogicalBounds PictureBounds => new(Left, Top, Measure.Width, Measure.Height);
}

internal sealed record SlideTextLayoutResult<T>(LogicalBounds Bounds, List<SlideTextPlacement<T>> Lines, bool Overflow, double FontScale = 1)
{
    internal LogicalBounds FlowBounds { get; init; } = Bounds;
    internal Matrix3x2 FlowTransform { get; init; } = Matrix3x2.Identity;

    internal Matrix3x2 TransformFor(SlideTextPlacement<T> line) => line.PhysicalCoordinates ? Matrix3x2.Identity : FlowTransform;
    internal LogicalBounds ClipFor(SlideTextPlacement<T> line) => line.PhysicalCoordinates ? Bounds : FlowBounds;
}

/// <summary>Shared line wrapping, paragraph spacing, column flow and fitted bounds for editable slide text.</summary>
internal static class SlideRichTextLayout
{
    internal const double MaximumShapeExtent = 14_400;
    private const double Tolerance = .001;

    internal static SlideTextLayoutResult<T> Layout<T>(SlideObject shape, SlideTextBox box, SlideRichText text,
        Func<IReadOnlyList<SlideTextRun>, double, SlideTextMeasurement<T>> measure)
    {
        var content = box.ContentBounds(shape.Bounds);
        bool vertical = box.Direction != SlideTextDirection.Horizontal;
        bool reverseBlock = box.Direction is SlideTextDirection.MongolianVertical or SlideTextDirection.Stacked;
        // Line breaking always works along x. A vertical flow exchanges the inline and block extents.
        var frame = vertical ? new LogicalBounds(0, 0, content.Height, content.Width) : content;
        double horizontalInsets = box.LeftInset + box.RightInset, verticalInsets = box.TopInset + box.BottomInset;
        double inlineInsets = vertical ? verticalInsets : horizontalInsets, blockInsets = vertical ? horizontalInsets : verticalInsets;
        var paragraphs = text.Paragraphs.Select(paragraph => new ParagraphText(paragraph, box.Direction, shape.PointSize)).ToArray();
        double highestScale = box.FontScale;
        if (box.Fit == SlideTextFit.GrowShape)
        {
            var required = At(highestScale, grow: true).Bounds;
            if (required.Width > frame.Width + Tolerance)
            {
                frame = frame with { Width = ExpandedExtent(frame.Width, required.Width, inlineInsets) };
                required = At(highestScale, grow: true).Bounds;
            }
            frame = frame with { Height = ExpandedExtent(frame.Height, required.Height, blockInsets) };
            // Reflow at the enlarged frame. In particular the final column must not hang below the others.
            return Orient(At(highestScale, grow: false));
        }

        var result = At(highestScale, grow: box.Fit == SlideTextFit.Default);
        if (box.Fit != SlideTextFit.ShrinkText || !result.Overflow) return Orient(result);
        const double minimum = .01;
        var best = At(minimum, grow: false);
        if (best.Overflow) return Orient(best);
        double low = minimum, high = highestScale;
        for (int step = 0; step < 12; step++)
        {
            double middle = (low + high) / 2;
            var candidate = At(middle, grow: false);
            if (candidate.Overflow) high = middle;
            else { low = middle; best = candidate; }
        }
        return Orient(best);

        SlideTextLayoutResult<T> Orient(SlideTextLayoutResult<T> measured)
        {
            if (!vertical) return measured;
            var flow = measured.Bounds;
            var bounds = content with { Width = flow.Height, Height = flow.Width };
            var transform = box.Direction == SlideTextDirection.Rotate270
                ? new Matrix3x2(0, -1, 1, 0, (float)bounds.X, (float)(bounds.Y + bounds.Height))
                : new Matrix3x2(0, 1, -1, 0, (float)(bounds.X + bounds.Width), (float)bounds.Y);
            return new(bounds, ExpandVerticalSpans(measured.Lines, transform), measured.Overflow, measured.FontScale)
            {
                FlowBounds = flow, FlowTransform = transform
            };
        }

        SlideTextLayoutResult<T> At(double scale, bool grow)
        {
            double gap = box.Columns == 1 ? 0 : Math.Min(box.ColumnGap, frame.Width / (box.Columns * 2));
            double width = Math.Max(1, (frame.Width - (box.Columns - 1) * gap) / box.Columns);
            bool overflow = !grow && (frame.Width <= 0 || frame.Height <= 0);
            var placed = new List<SlideTextPlacement<T>>();
            var columnTop = new double[box.Columns];
            var columnFrom = new int[box.Columns];
            var columnTo = new int[box.Columns];
            int column = 0, index = 0;
            var list = new SlideListCounter();
            double top = 0, right = frame.X + frame.Width, requiredColumnWidth = width;
            for (int paragraphIndex = 0; paragraphIndex < paragraphs.Length; paragraphIndex++)
            {
                var paragraph = text.Paragraphs[paragraphIndex];
                var spans = paragraphs[paragraphIndex];
                var alignment = paragraph.Alignment ?? shape.Alignment;
                double leftIndent = paragraph.LeftIndent;
                double firstIndent = Math.Max(0, leftIndent + paragraph.FirstLineIndent);
                var bullet = list.Marker(paragraph);
                SlideTextMeasurement<T>? marker = null;
                var picture = paragraph.PictureBullet;
                if (picture is not null)
                {
                    // DrawingML picture markers sit on the baseline at the height of a capital letter.
                    double height = SlidePictureBullet.Height(paragraph, shape.PointSize) * scale;
                    marker = new(default!, height * picture.AspectRatio, height, height);
                }
                else if (bullet is not null)
                {
                    var label = new SlideRichParagraph([new(bullet, MarkerStyle(paragraph, shape.PointSize))]);
                    var markerText = new ParagraphText(label, box.Direction, shape.PointSize);
                    marker = markerText.Measure(0, markerText.Count, scale, measure);
                }
                if (marker is { } m)
                {
                    double spacing = picture is not null ? scale :
                        Math.Max(1, (paragraph.Runs.FirstOrDefault()?.Style?.PointSize ?? shape.PointSize) * scale * .25);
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
                    if (top + height > frame.Height + Tolerance && top > (first ? before : 0) && column + 1 < box.Columns)
                    {
                        columnTop[column] = Math.Max(columnTop[column], top - (first ? before : 0));
                        columnTo[column] = index;
                        columnFrom[++column] = index;
                        top = first ? before : 0;
                    }
                    int physicalColumn = box.RightToLeftColumns ? box.Columns - 1 - column : column;
                    double columnLeft = frame.X + physicalColumn * (width + gap);
                    double y = frame.Y + (reverseBlock ? -top - height : top);
                    overflow |= !grow && (top + height > frame.Height + Tolerance || body.Width > available + Tolerance ||
                        first && marker is { } visibleMarker && firstIndent + visibleMarker.Width > width + Tolerance);
                    if (!grow && column == box.Columns - 1 && top >= frame.Height && placed.Count > 0)
                        return Complete(true);
                    if (activeMarker is { } markerText)
                    {
                        placed.Add(new(markerText, columnLeft + firstIndent, y + ascent - markerText.Ascent,
                            markerText.Width, ParagraphAlignment.Left, true)
                            { PictureAssetId = picture?.AssetId, ParagraphIndex = paragraphIndex });
                        index++;
                    }
                    placed.Add(new(body, columnLeft + lineInset, y + ascent - body.Ascent, available, alignment, finished)
                        { ParagraphIndex = paragraphIndex });
                    index++;
                    double lineWidth = lineInset + body.Width + paragraph.RightIndent;
                    right = Math.Max(right, columnLeft + lineWidth);
                    requiredColumnWidth = Math.Max(requiredColumnWidth, lineWidth);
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
                    double offset = reverseBlock ? heightLimit - inset : inset;
                    if (offset == 0) continue;
                    for (int row = columnFrom[i]; row < columnTo[i]; row++) placed[row] = placed[row] with { Top = placed[row].Top + offset };
                }
                double requiredWidth = right - frame.X;
                if (grow && box.Fit == SlideTextFit.GrowShape)
                {
                    // A long unwrapped line needs equal-width columns after the frame expands.
                    double expandedGap = Math.Min(box.ColumnGap, box.Columns * requiredColumnWidth / (box.Columns + 1));
                    requiredWidth = box.Columns * requiredColumnWidth + (box.Columns - 1) * expandedGap;
                }
                var flow = frame with { Width = grow ? Math.Max(frame.Width, requiredWidth) : frame.Width, Height = heightLimit };
                return new(flow, placed, clipped, scale);
            }
        }
    }

    private static List<SlideTextPlacement<T>> ExpandVerticalSpans<T>(List<SlideTextPlacement<T>> lines, Matrix3x2 transform)
    {
        if (!lines.Any(line => line.Measure.VerticalSpans is not null)) return lines;
        var placed = new List<SlideTextPlacement<T>>(lines.Count);
        foreach (var line in lines)
        {
            if (line.Measure.VerticalSpans is not { } spans)
            {
                placed.Add(line);
                continue;
            }
            double extra = Math.Max(0, line.AvailableWidth - line.Measure.Width);
            double at = line.Left + (line.Alignment == ParagraphAlignment.Center ? extra / 2 :
                line.Alignment == ParagraphAlignment.Right ? extra : 0);
            int spaces = line.Alignment == ParagraphAlignment.Justify && !line.EndsParagraph ? spans.Sum(span => span.Spaces) : 0;
            double expansion = spaces > 0 ? extra / spaces : 0;
            foreach (var span in spans)
            {
                var measure = span.Measure;
                double advance = span.Advance + span.Spaces * expansion;
                if (span.Upright)
                {
                    var center = Vector2.Transform(new((float)(at + span.Advance / 2), (float)(line.Top + line.Measure.Height / 2)), transform);
                    placed.Add(new(measure, center.X - measure.Width / 2, center.Y - measure.Height / 2,
                        measure.Width, ParagraphAlignment.Left, true) { PhysicalCoordinates = true, ParagraphIndex = line.ParagraphIndex });
                }
                else
                {
                    placed.Add(new(measure, at, line.Top + line.Measure.Ascent - measure.Ascent, advance,
                        expansion > 0 ? ParagraphAlignment.Justify : ParagraphAlignment.Left, expansion == 0)
                        { ParagraphIndex = line.ParagraphIndex });
                }
                at += advance;
            }
        }
        return placed;
    }

    private static double ExpandedExtent(double current, double required, double insets)
    {
        if (required <= current + Tolerance) return current;
        // Round outward to the native PPTX coordinate so a save/reopen does not lose the last line.
        double outer = Math.Min(MaximumShapeExtent, Math.Ceiling((required + insets) * 12_700) / 12_700);
        return Math.Max(current, outer - insets);
    }

    private static SlideRunStyle? MarkerStyle(SlideRichParagraph paragraph, double defaultSize)
    {
        var run = paragraph.Runs.FirstOrDefault(run => run.Text.Length > 0);
        var text = run is null ? paragraph.EmptyLineStyle : run.Style;
        if (paragraph.BulletAppearance is not { } marker) return text;
        string? family = marker.Font?.Family;
        if (family?.StartsWith('+') == true) family = paragraph.ResolvedBulletFont;
        if (paragraph.BulletCharacter == "\uF0B7" && string.Equals(family, "Symbol", StringComparison.OrdinalIgnoreCase))
            family = null;
        var paint = marker.Color?.Paint;
        string? color = paint is { FromTheme: false, Adjustments.IsDefaultOrEmpty: true } ? paint.Value :
            paint is null ? null : paragraph.ResolvedBulletColor;
        double? points = marker.Size?.Points ??
            (marker.Size?.Ratio is { } ratio ? (text?.PointSize ?? defaultSize) * ratio : text?.PointSize);
        return (text ?? SlideRunStyle.Default) with
        {
            PointSize = points, Color = color ?? text?.Color,
            LatinFont = family ?? text?.LatinFont, EastAsianFont = family ?? text?.EastAsianFont
        };
    }

    private sealed class ParagraphText
    {
        private readonly string _text;
        private readonly int[] _graphemes;
        private readonly int[] _breaks;
        private readonly (int End, SlideTextRun Run)[] _runs;
        private readonly SlideTextRun[] _empty;
        private readonly bool[]? _upright;
        private readonly bool _stacked;
        private readonly double _pointSize;

        internal ParagraphText(SlideRichParagraph paragraph, SlideTextDirection direction, double pointSize)
        {
            _text = paragraph.PlainText;
            _empty = paragraph.EmptyLineStyle is { } style ? [new("", style)] : [];
            _graphemes = StringInfo.ParseCombiningCharacters(_text);
            _breaks = Enumerable.Range(0, _graphemes.Length).Where(IsBreak).ToArray();
            _pointSize = pointSize;
            bool mixed = direction is SlideTextDirection.EastAsianVertical or SlideTextDirection.MongolianVertical;
            _stacked = direction is SlideTextDirection.Stacked or SlideTextDirection.StackedRightToLeft;
            if (mixed || _stacked)
            {
                _upright = new bool[_graphemes.Length];
                for (int index = 0; index < _upright.Length; index++)
                    _upright[index] = !mixed ||
                        UnicodeVerticalOrientation.IsUpright(_text.AsSpan(Offset(index), Offset(index + 1) - Offset(index)));
            }
            int offset = 0;
            _runs = paragraph.Runs.Where(run => run.Text.Length > 0).Select(run => (offset += run.Text.Length, run)).ToArray();
        }

        internal int Count => _graphemes.Length;
        internal bool IsBreak(int index) => _text[_graphemes[index]] == '\n';
        private int Offset(int index) => index == Count ? _text.Length : _graphemes[index];

        internal (int End, SlideTextMeasurement<T> Measure) WrappedLine<T>(int start, double width, bool wrap, double scale,
            Func<IReadOnlyList<SlideTextRun>, double, SlideTextMeasurement<T>> measure)
        {
            if (start >= Count || IsBreak(start)) return (start, measure(_empty, scale));
            int breakIndex = ~Array.BinarySearch(_breaks, start);
            int hardEnd = breakIndex == _breaks.Length ? Count : _breaks[breakIndex];
            if (!wrap) return (hardEnd, MeasureTo(hardEnd));

            int end = start + 1;
            var fitted = MeasureTo(end);
            if (fitted.Width > width || end == hardEnd) return (end, fitted);
            int high = end;
            while (high < hardEnd)
            {
                high = Math.Min(hardEnd, start + 2 * (high - start));
                var candidate = MeasureTo(high);
                if (candidate.Width > width) break;
                end = high;
                fitted = candidate;
            }
            int low = end + 1;
            while (low < high)
            {
                int middle = (low + high) / 2;
                var candidate = MeasureTo(middle);
                if (candidate.Width > width) high = middle;
                else { low = middle + 1; end = middle; fitted = candidate; }
            }
            if (end == hardEnd || _stacked) return (end, fitted);
            int fallback = 0;
            for (int cut = end; cut > start; cut--)
            {
                int previous = Offset(cut - 1);
                if (EastAsianLineBreaks.Prohibited(_text[previous], _text[Offset(cut)])) continue;
                if (fallback == 0) fallback = cut;
                if (char.IsWhiteSpace(_text[previous]) || _text[previous] is '-' or '/' ||
                    Rune.TryGetRuneAt(_text, previous, out var rune) && SlideTextBox.UsesEastAsianFont(rune.Value))
                    return (cut, cut == end ? fitted : MeasureTo(cut));
            }
            return fallback > 0 && fallback != end ? (fallback, MeasureTo(fallback)) : (end, fitted);

            SlideTextMeasurement<T> MeasureTo(int to) => Measure(start, to, scale, measure);
        }

        internal SlideTextMeasurement<T> Measure<T>(int start, int end, double scale,
            Func<IReadOnlyList<SlideTextRun>, double, SlideTextMeasurement<T>> measure)
        {
            if (_upright is null) return measure(Slice(Offset(start), Offset(end)), scale);
            var spans = new List<SlideVerticalSpan<T>>();
            double width = 0, ascent = 0, descent = 0;
            while (start < end)
            {
                bool upright = _upright[start];
                int next = start + 1;
                // Keep adjacent sideways graphemes in one run so their shaping and advances stay intact.
                while (!upright && next < end && !_upright[next]) next++;
                var runs = Slice(Offset(start), Offset(next));
                var measured = measure(runs, scale);
                double advance = measured.Width, side = 0;
                if (upright)
                {
                    double em = Math.Max(.01, runs.Max(run => run.Style?.PointSize ?? _pointSize) * scale);
                    // Stacked WordArt uses individual glyph cells with extra leading. East Asian text uses em advances.
                    advance = _stacked ? Math.Max(em, measured.Height) * 1.15 : em;
                    double crossWidth = Math.Max(measured.Width, _stacked ? advance : measured.Height);
                    side = Math.Max(0, crossWidth - measured.Height) / 2;
                }
                int spaces = _text.AsSpan(Offset(start), Offset(next) - Offset(start)).Count(' ');
                spans.Add(new(measured, advance, upright, spaces));
                width += advance;
                ascent = Math.Max(ascent, measured.Ascent + side);
                descent = Math.Max(descent, measured.Height - measured.Ascent + side);
                start = next;
            }
            return new(default!, width, ascent, ascent + descent) { VerticalSpans = spans };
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
