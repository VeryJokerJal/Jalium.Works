using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private const uint SlideOverflowInk = 0xffa6551d;

        private void DrawSlideText(FixedPageCanvas canvas, SlideObject item, bool defaultItalic = false, bool showOverflow = true)
        {
            var layout = LayoutSlideText(item, defaultItalic);
            if (layout.Bounds is { Width: > 0, Height: > 0 } bounds)
            {
                canvas.Save();
                canvas.ClipRect(FixedPageRect.Create((float)bounds.X, (float)bounds.Y, (float)bounds.Width, (float)bounds.Height));
                foreach (var line in layout.Lines)
                    DrawLine(canvas, line.Measure.Content with { EndsParagraph = line.EndsParagraph }, (float)line.Left,
                        (float)line.Top, (float)line.AvailableWidth, line.Alignment);
                canvas.Restore();
            }
            if (showOverflow && layout.Overflow)
            {
                foreach (var path in SlideOverflowPaths(item)) canvas.DrawPath(path, SlideOverflowInk, null);
            }
        }

        private static void DrawManagedRasterLine(ManagedPageRaster raster, TextLine line, float left, float top, float width,
            ParagraphAlignment alignment, float clipLeft, float clipTop, float clipWidth, float clipHeight,
            Action<InlinePicture, float, float>? drawPicture = null)
        {
            (float at, float baseline, float expansion) = LineOrigin(line, left, top, width, alignment);
            var complex = line.Complex;
            var offsets = complex?.Offsets(expansion);
            raster.Save();
            try
            {
                if (!raster.Clip(clipLeft, clipTop, clipWidth, clipHeight)) return;
                for (int index = 0; index < line.Spans.Count; index++)
                {
                    var span = line.Spans[index];
                    float spanLeft = offsets is null ? at : at + offsets[index];
                    if (span.Equation is not null || span.NoteId is not null) throw new ManagedWordFontUnavailableException();
                    if (span.Picture is { } picture)
                    {
                        if (drawPicture is null) throw new ManagedWordFontUnavailableException();
                        drawPicture(picture, spanLeft, baseline - (float)picture.Frame.Height);
                    }
                    else if (span.Text.Length != 0)
                        raster.DrawSpan(span.Text, span.Font?.Managed, spanLeft, baseline, span.Color,
                            span.Underline ? span.Width : 0, complex?.Clusters[index].Glyphs);
                    if (offsets is null) at += span.Advance(expansion);
                }
            }
            finally { raster.Restore(); }
        }

        private static (float X, float Y) SlideOverflowPosition(SlideObject item) =>
            ((float)(item.Bounds.X + item.Bounds.Width - 15), (float)(item.Bounds.Y + item.Bounds.Height - 5));

        private static IEnumerable<FixedPathSegment[]> SlideOverflowPaths(SlideObject item)
        {
            const float radius = 1.35f;
            var (x, y) = SlideOverflowPosition(item);
            for (int dot = 0; dot < 3; dot++)
            {
                float center = x + 4 * dot;
                yield return GraphicsSlideReader.Ellipse(center - radius, y - radius, center + radius, y + radius);
            }
        }

        private static bool ReserveManagedSlideText(SlideObject item, Func<string, bool> reserve)
        {
            if (item.RichText is not { } rich) return reserve(item.Text);
            foreach (var paragraph in rich.Paragraphs)
            {
                if (paragraph.Bullet != SlideBulletKind.None && !reserve(paragraph.BulletCharacter ?? "•")) return false;
                foreach (var run in paragraph.Runs)
                    if (run.Equation is not null || !reserve(run.Text)) return false;
            }
            return true;
        }

        private SlideTextLayoutResult<TextLine> LayoutSlideText(SlideObject item, bool defaultItalic = false)
        {
            var box = item.TextBox ?? SlideTextBox.DefaultFor(item.Kind);
            if (item.RichText is { } rich) return LayoutRichSlideText(item, box, rich, defaultItalic);
            if (box.Columns > 1 || box.Fit == SlideTextFit.ShrinkText)
                return LayoutRichSlideText(item, box, SlideRichText.FromPlainText(item.Text));

            var bounds = box.ContentBounds(item.Bounds);
            bool grows = box.Fit == SlideTextFit.GrowShape;
            if ((!grows || box.Wrap) && bounds.Width <= 0 || !grows && bounds.Height <= 0)
                return new(bounds, [], false);

            float points = (float)(item.PointSize * box.FontScale);
            var style = new TextPiece("", box.LatinFont ?? SlideTextBox.DefaultLatinFont, points,
                FixedPageColor.Parse(item.Color, FixedPageColor.Black), item.Bold);
            var metrics = Font(style, "A").Metrics;
            var (ascent, naturalHeight) = box.LineMetrics(points, -metrics.Ascent,
                -metrics.Ascent + metrics.Descent + Math.Max(0, metrics.Leading));
            float advance = (float)box.LineAdvance(naturalHeight);
            float left = (float)bounds.X, top = (float)bounds.Y, width = (float)bounds.Width, height = (float)bounds.Height;
            var lines = Lines(SlideTextPieces(item.Text, style, box.EastAsianFont ?? SlideTextBox.DefaultEastAsianFont),
                box.Wrap ? width : float.PositiveInfinity, points);
            if (!grows && advance > 0)
                lines = lines.Take((int)Math.Min(int.MaxValue, Math.Ceiling(height / advance)));
            var measured = lines.ToArray();
            if (measured.Length == 0) return new(bounds, [], false);

            float blockHeight = (float)naturalHeight + (measured.Length - 1) * advance;
            if (grows)
            {
                height = Math.Max(height, blockHeight);
                if (!box.Wrap) width = Math.Max(width, measured.Max(line => line.Width));
            }

            var clip = new LogicalBounds(left, top, width, height);
            top += (float)box.Offset(height, blockHeight);
            var placed = new List<SlideTextPlacement<TextLine>>(measured.Length);
            foreach (var line in measured)
            {
                var content = line with { Ascent = (float)ascent };
                placed.Add(new(new(content, line.Width, content.Ascent, line.Height), left, top, width, item.Alignment, line.EndsParagraph));
                top += advance;
            }
            return new(clip, placed, false);
        }

        private SlideTextLayoutResult<TextLine> LayoutRichSlideText(SlideObject item, SlideTextBox box, SlideRichText text, bool defaultItalic = false)
        {
            return SlideRichTextLayout.Layout(item, box, text, Measure);
            SlideTextMeasurement<TextLine> Measure(IReadOnlyList<SlideTextRun> runs, double scale)
            {
                string latin = box.LatinFont ?? SlideTextBox.DefaultLatinFont;
                string eastAsian = box.EastAsianFont ?? SlideTextBox.DefaultEastAsianFont;
                float points = (float)(item.PointSize * scale);
                var pieces = runs.SelectMany(run =>
                {
                    var style = run.Style;
                    var piece = new TextPiece("", style?.LatinFont ?? latin, (float)((style?.PointSize ?? item.PointSize) * scale),
                        FixedPageColor.Parse(style?.Color ?? item.Color, FixedPageColor.Black), style?.Bold ?? item.Bold,
                        style?.Italic ?? defaultItalic, style?.Underline ?? false);
                    return run.Equation is { } expression
                        ? [piece with { Equation = new TextEquation(Guid.Empty, expression, run.DisplayEquation) }]
                        : SlideTextPieces(run.Text, piece, style?.EastAsianFont ?? eastAsian);
                });
                var line = Lines(pieces, float.PositiveInfinity, points).First();
                return new(line, line.Width, line.Ascent, line.Height);
            }
        }
    }
}
