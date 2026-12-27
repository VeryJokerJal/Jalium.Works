using System.Numerics;
using System.Runtime.CompilerServices;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private static readonly ConditionalWeakTable<SlideObject, SlideObject> FittedSlideTextFrames = new();

    internal static SlideObject FitSlideTextFrame(SlideObject item)
    {
        if (!UsesGrowingSlideTextFrame(item)) return item;

        return FittedSlideTextFrames.GetValue(item, static shape =>
        {
            var (bounds, _, _) = InspectSlideTextFit(shape);
            return shape.Bounds == bounds ? shape : shape with { Bounds = bounds };
        });
    }

    private static bool UsesGrowingSlideTextFrame(SlideObject item) => item.TextBox?.Fit == SlideTextFit.GrowShape &&
        item.Kind is SlideObjectKind.Text or SlideObjectKind.Rectangle or SlideObjectKind.Ellipse &&
        (item.Text.Length != 0 || item.RichText is not null);

    internal static (LogicalBounds Bounds, double FontScale, bool Overflow) InspectSlideTextFit(SlideObject item)
    {
        using var renderer = SlideTextMeasurementRenderer();
        var box = item.TextBox ?? SlideTextBox.DefaultFor(item.Kind);
        return renderer.InspectSlideTextFit(item, box);
    }

    private static PageRenderer SlideTextMeasurementRenderer(CancellationToken token = default) => new(new DocumentSnapshot(0,
        new TextDocument(Guid.Empty, [TextParagraph.Create()], new PageSetup())), token);

    // Keep the same font and shaping cache throughout one publication or mail-merge proof.
    internal sealed class SlideTextInspector(CancellationToken token) : IDisposable
    {
        private readonly PageRenderer _renderer = SlideTextMeasurementRenderer(token);

        internal bool Overflows(SlideObject item)
        {
            token.ThrowIfCancellationRequested();
            return _renderer.InspectSlideTextFit(item, item.TextBox ?? SlideTextBox.DefaultFor(item.Kind)).Overflow;
        }

        public void Dispose() => _renderer.Dispose();
    }

    private sealed partial class PageRenderer
    {
        private const uint SlideOverflowInk = 0xffa6551d;

        private void DrawSlideText(FixedPageCanvas canvas, SlideObject item, bool defaultItalic = false, bool showOverflow = true,
            bool includeImages = true, VideoBuild? build = null)
        {
            var layout = LayoutSlideText(item, defaultItalic);
            if (layout.Bounds is { Width: > 0, Height: > 0 } bounds)
            {
                var clip = FixedPageRect.Create((float)bounds.X, (float)bounds.Y, (float)bounds.Width, (float)bounds.Height);
                canvas.Save();
                if (build is null) canvas.ClipRect(clip);
                foreach (var line in layout.Lines)
                {
                    using var part = build?.Begin(new(SlideAnimationPartKind.Paragraph, line.ParagraphIndex));
                    if (build is not null)
                    {
                        canvas.Save();
                        canvas.ClipRect(clip);
                    }
                    var transform = layout.TransformFor(line);
                    if (!transform.IsIdentity)
                    {
                        canvas.Save();
                        canvas.Transform(transform);
                    }
                    if (line.PictureAssetId is { } picture)
                    {
                        if (includeImages && snapshot.Document is PresentationDocument deck && deck.Assets.TryGetValue(picture, out var image))
                            DrawRaster(canvas, FixedPageRect.Create((float)line.Left, (float)line.Top,
                                (float)line.Measure.Width, (float)line.Measure.Height), image, crop: null);
                    }
                    else
                        DrawLine(canvas, line.Measure.Content with { EndsParagraph = line.EndsParagraph }, (float)line.Left,
                            (float)line.Top, (float)line.AvailableWidth, line.Alignment);
                    if (!transform.IsIdentity) canvas.Restore();
                    if (build is not null) canvas.Restore();
                }
                canvas.Restore();
            }
            if (showOverflow && layout.Overflow)
            {
                foreach (var path in SlideOverflowPaths(item)) canvas.DrawPath(path, SlideOverflowInk, null);
            }
        }

        private static void DrawManagedRasterLine(ManagedPageRaster raster, TextLine line, float left, float top, float width,
            ParagraphAlignment alignment, float clipLeft, float clipTop, float clipWidth, float clipHeight,
            Action<InlinePicture, float, float>? drawPicture = null, Matrix3x2? textTransform = null)
        {
            (float at, float baseline, float expansion) = LineOrigin(line, left, top, width, alignment);
            var complex = line.Complex;
            var offsets = complex?.Offsets(expansion);
            raster.Save();
            try
            {
                if (textTransform is { IsIdentity: false } transform) raster.Transform(transform);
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
            var list = new SlideListCounter();
            foreach (var paragraph in rich.Paragraphs)
            {
                if (list.Marker(paragraph) is { } marker && !reserve(marker)) return false;
                foreach (var run in paragraph.Runs)
                    if (run.Equation is not null || !reserve(run.Text)) return false;
            }
            return true;
        }

        internal (LogicalBounds Bounds, double FontScale, bool Overflow) InspectSlideTextFit(SlideObject item, SlideTextBox box)
        {
            if (item.Text.Length == 0 && item.RichText is null) return (item.Bounds, box.FontScale, false);
            var layout = LayoutRichSlideText(item, box, item.RichText ?? SlideRichText.FromPlainText(item.Text));
            if (box.Fit != SlideTextFit.GrowShape) return (item.Bounds, layout.FontScale, layout.Overflow);

            var original = item.Bounds;
            var content = box.ContentBounds(original);
            double width = layout.Bounds.Width > content.Width
                ? Math.Max(original.Width, Math.Min(SlideRichTextLayout.MaximumShapeExtent, layout.Bounds.Width + box.LeftInset + box.RightInset))
                : original.Width;
            double height = layout.Bounds.Height > content.Height
                ? Math.Max(original.Height, Math.Min(SlideRichTextLayout.MaximumShapeExtent, layout.Bounds.Height + box.TopInset + box.BottomInset))
                : original.Height;
            double halfWidth = (width - original.Width) / 2, halfHeight = (height - original.Height) / 2;
            var (dx, dy) = SlideObjectTree.Rotate(halfWidth, halfHeight, item.Rotation);
            // Preserve the visible, rotated top-left corner as the bottom and right edges move.
            var bounds = new LogicalBounds(original.X + dx - halfWidth, original.Y + dy - halfHeight, width, height);
            return (bounds, layout.FontScale, layout.Overflow);
        }

        private SlideTextLayoutResult<TextLine> LayoutSlideText(SlideObject item, bool defaultItalic = false)
        {
            var box = item.TextBox ?? SlideTextBox.DefaultFor(item.Kind);
            if (box.Fit == SlideTextFit.GrowShape) box = box with { Fit = SlideTextFit.None };
            if (item.RichText is { } rich) return LayoutRichSlideText(item, box, rich, defaultItalic);
            if (box.Columns > 1 || box.Fit != SlideTextFit.Default || box.Direction != SlideTextDirection.Horizontal)
                return LayoutRichSlideText(item, box, SlideRichText.FromPlainText(item.Text), defaultItalic);

            var bounds = box.ContentBounds(item.Bounds);
            if (bounds.Width <= 0 || bounds.Height <= 0)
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
            if (advance > 0)
                lines = lines.Take((int)Math.Min(int.MaxValue, Math.Ceiling(height / advance)));
            var measured = lines.ToArray();
            if (measured.Length == 0) return new(bounds, [], false);

            float blockHeight = (float)naturalHeight + (measured.Length - 1) * advance;
            var clip = new LogicalBounds(left, top, width, height);
            top += (float)box.Offset(height, blockHeight);
            var placed = new List<SlideTextPlacement<TextLine>>(measured.Length);
            int paragraphIndex = 0;
            foreach (var line in measured)
            {
                var content = line with { Ascent = (float)ascent };
                placed.Add(new(new(content, line.Width, content.Ascent, line.Height), left, top, width, item.Alignment, line.EndsParagraph)
                    { ParagraphIndex = paragraphIndex });
                if (line.EndsParagraph) paragraphIndex++;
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
                float points = (float)((runs.FirstOrDefault()?.Style?.PointSize ?? item.PointSize) * scale);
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
                if (box.Direction != SlideTextDirection.Horizontal && line.Complex is null)
                {
                    float ascent = 0, descent = 0;
                    foreach (var span in line.Spans)
                    {
                        if (span.Font?.Metrics is { } metrics)
                        {
                            ascent = Math.Max(ascent, -metrics.Ascent);
                            descent = Math.Max(descent, metrics.Descent + Math.Max(0, metrics.Leading));
                        }
                        else if (span.Equation is { } equation)
                        {
                            ascent = Math.Max(ascent, equation.Above);
                            descent = Math.Max(descent, equation.Below);
                        }
                    }
                    // Vertical spacing depends on the glyph's font metrics, including each stacked character.
                    if (ascent > 0) line = line with { Ascent = ascent, Height = ascent + descent };
                }
                return new(line, line.Width, line.Ascent, line.Height);
            }
        }
    }
}
