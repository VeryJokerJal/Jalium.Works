using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private readonly record struct WordLineRegion(float Left, float Width);
        private readonly record struct WordAnchorSite(float X, float Top, float Height);
        private sealed record WordFloatingObject(TextPictureAnchor Anchor, WordObjectBounds Bounds,
            InlinePicture? Picture = null, WordFigurePlacement? Figure = null);

        private readonly record struct WordObjectBounds(float Left, float Top, float Right, float Bottom)
        {
            internal static WordObjectBounds FromSize(float left, float top, float width, float height) =>
                new(left, top, left + width, top + height);

            internal WordObjectBounds MoveDown(float distance) => new(Left, Top + distance, Right, Bottom + distance);
        }

        private sealed class FloatingWordPage
        {
            internal List<WordFloatingObject> Objects { get; } = [];
            internal bool HasWrap { get; private set; }
            private readonly List<(float Start, float End)> _obstacles = [];

            internal FloatingWordPage Copy()
            {
                var copy = new FloatingWordPage { HasWrap = HasWrap };
                copy.Objects.AddRange(Objects);
                return copy;
            }

            internal IOrderedEnumerable<WordFloatingObject> InPaintOrder(bool behind) =>
                Objects.Where(item => (item.Anchor.Wrap == TextPictureWrap.BehindText) == behind)
                    .OrderBy(item => item.Anchor.ZOrder);

            internal void Clear()
            {
                Objects.Clear();
                HasWrap = false;
            }

            internal void Add(WordFloatingObject item)
            {
                var anchor = item.Anchor;
                var bounds = item.Bounds;
                // Every adjustment advances past an existing picture's lower edge.
                while (true)
                {
                    float clear = bounds.Top;
                    foreach (var existing in Objects)
                        if ((!anchor.AllowOverlap || !existing.Anchor.AllowOverlap) && Overlaps(bounds, existing.Bounds))
                            clear = Math.Max(clear, existing.Bounds.Bottom);
                    if (clear <= bounds.Top) break;
                    bounds = bounds.MoveDown(clear - bounds.Top);
                }
                var figure = item.Figure is { } placed ? placed with { Y = placed.Y + bounds.Top - item.Bounds.Top } : null;
                Objects.Add(item with { Bounds = bounds, Figure = figure });
                HasWrap |= anchor.Wrap is TextPictureWrap.Square or TextPictureWrap.TopAndBottom;
            }

            internal float FindRegions(float left, float width, float y, float bottom, float lineHeight, List<WordLineRegion> regions)
            {
                regions.Clear();
                float right = left + width, minimum = Math.Min(width, Math.Max(12, lineHeight * 1.5f));
                while (HasWrap && y < bottom)
                {
                    float clear = bottom;
                    bool largestOnly = false;
                    _obstacles.Clear();
                    foreach (var item in Objects)
                    {
                        var anchor = item.Anchor;
                        var bounds = item.Bounds;
                        if (anchor.Wrap is TextPictureWrap.BehindText or TextPictureWrap.InFrontOfText) continue;
                        float start = Math.Max(left, bounds.Left - (float)anchor.DistanceLeft);
                        float end = Math.Min(right, bounds.Right + (float)anchor.DistanceRight);
                        float obstacleTop = bounds.Top - (float)anchor.DistanceTop;
                        float obstacleBottom = bounds.Bottom + (float)anchor.DistanceBottom;
                        if (end <= start || obstacleTop >= y + lineHeight || obstacleBottom <= y) continue;

                        if (anchor.Wrap == TextPictureWrap.TopAndBottom || anchor.WrapSide == TextPictureWrapSide.Right) start = left;
                        if (anchor.Wrap == TextPictureWrap.TopAndBottom || anchor.WrapSide == TextPictureWrapSide.Left) end = right;
                        _obstacles.Add((start, end));
                        largestOnly |= anchor.WrapSide == TextPictureWrapSide.Largest;
                        clear = Math.Min(clear, obstacleBottom);
                    }
                    if (_obstacles.Count == 0) break;
                    _obstacles.Sort(static (a, b) => a.Start.CompareTo(b.Start));
                    float edge = left;
                    foreach (var (start, end) in _obstacles)
                    {
                        if (start - edge >= minimum) regions.Add(new(edge, start - edge));
                        edge = Math.Max(edge, end);
                    }
                    if (right - edge >= minimum) regions.Add(new(edge, right - edge));
                    if (regions.Count > 0)
                    {
                        if (largestOnly && regions.Count > 1)
                        {
                            var largest = regions.MaxBy(region => region.Width);
                            regions.Clear();
                            regions.Add(largest);
                        }
                        return y;
                    }
                    y = clear;
                }
                regions.Add(new(left, width));
                return y;
            }

            private static bool Overlaps(WordObjectBounds a, WordObjectBounds b) => a.Left < b.Right && b.Left < a.Right &&
                a.Top < b.Bottom && b.Top < a.Bottom;
        }

        private void PlaceWordPictures(FloatingWordPage page, TextDocument document, TextParagraph paragraph,
            TextParagraphLayout layout, PageSetup setup, float columnLeft, float columnWidth, float paragraphTop, float points, IEnumerable<TextPiece> pieces,
            TextDocumentGrid? grid, float columnTop)
        {
            var pictures = pieces.Select(piece => piece.Picture?.Model).OfType<TextPicture>().Where(picture => picture.Anchor is not null).ToArray();
            float bodyWidth = (float)(setup.Width - setup.Left - setup.Right), bodyHeight = (float)(setup.Height - setup.Top - setup.Bottom);
            float lineHeight = points * 1.5f, paragraphHeight = lineHeight;
            Dictionary<Guid, WordAnchorSite>? sites = null;
            if (pictures.Any(picture => picture.Anchor is { } anchor && (anchor.Horizontal == TextPictureHorizontalReference.Character ||
                anchor.Vertical == TextPictureVerticalReference.Line || anchor.Vertical == TextPictureVerticalReference.Paragraph &&
                anchor.VerticalAlignment != TextPictureAlignment.Offset)))
            {
                sites = [];
                float y = paragraphTop;
                foreach (var line in WordLines(pieces, columnWidth, points, bodyHeight, measureFloating: true,
                    alignment: paragraph.Alignment, typography: paragraph.Typography, punctuationCompression: document.PunctuationCompression,
                    characterGrid: grid))
                {
                    var placement = GetWordLinePlacement(grid, paragraph.Typography, columnTop, y, line.Height, line.Ascent);
                    float free = Math.Max(0, columnWidth - line.Width);
                    float x = columnLeft + (paragraph.Alignment == ParagraphAlignment.Center ? free / 2
                        : paragraph.Alignment == ParagraphAlignment.Right ? free : 0);
                    float expansion = line.Expansion(paragraph.Alignment, free);
                    var complexOffsets = line.Complex?.Offsets(expansion);
                    for (int index = 0; index < line.Spans.Count; index++)
                    {
                        var span = line.Spans[index];
                        if (span.Picture is { Model.Anchor: not null } marker)
                            sites.Add(marker.Model.Id, new(x + (complexOffsets?[index] ?? 0), placement.Top, line.Height));
                        if (complexOffsets is null) x += span.Advance(expansion);
                    }
                    y += placement.Advance;
                }
                paragraphHeight = y - paragraphTop;
            }

            foreach (var picture in pictures)
            {
                token.ThrowIfCancellationRequested();
                var anchor = picture.Anchor!;
                var site = sites is not null && sites.TryGetValue(picture.Id, out var found)
                    ? found : new(columnLeft, paragraphTop, lineHeight);
                var horizontal = anchor.Horizontal switch
                {
                    TextPictureHorizontalReference.Page => (0d, setup.Width),
                    TextPictureHorizontalReference.Character => ((double)site.X, 0d),
                    TextPictureHorizontalReference.Margin => (setup.Left, (double)bodyWidth),
                    TextPictureHorizontalReference.ParagraphContent => ParagraphPictureArea(layout, columnLeft, columnWidth),
                    _ => ((double)columnLeft, (double)columnWidth)
                };
                var vertical = anchor.Vertical switch
                {
                    TextPictureVerticalReference.Page => (0d, setup.Height),
                    TextPictureVerticalReference.Margin => (setup.Top, (double)bodyHeight),
                    TextPictureVerticalReference.Line => ((double)site.Top, (double)site.Height),
                    _ => ((double)paragraphTop, (double)paragraphHeight)
                };
                var frame = picture.Layout(double.PositiveInfinity, double.PositiveInfinity);
                float x = Coordinate(horizontal, frame.ImageWidth, anchor.X, anchor.HorizontalAlignment) + (float)((frame.ImageWidth - frame.Width) / 2);
                float y = Coordinate(vertical, frame.ImageHeight, anchor.Y, anchor.VerticalAlignment) + (float)((frame.ImageHeight - frame.Height) / 2);
                page.Add(new(anchor, WordObjectBounds.FromSize(x, y, (float)frame.Width, (float)frame.Height),
                    new InlinePicture(picture, document.Assets.GetValueOrDefault(picture.AssetId), frame)));
            }
        }

        private static (double Start, double Length) ParagraphPictureArea(TextParagraphLayout layout, float left, float width)
        {
            double indent = layout.LeftIndent ?? 0;
            return (left + indent, Math.Max(1, width - indent - (layout.RightIndent ?? 0)));
        }

        private static float Coordinate((double Start, double Length) basis, double objectSize, double offset, TextPictureAlignment alignment) =>
            (float)(basis.Start + (alignment switch
            {
                TextPictureAlignment.Center => (basis.Length - objectSize) / 2,
                TextPictureAlignment.End => basis.Length - objectSize,
                _ => offset
            }));

        private void DrawFloatingWordObjects(FixedPageCanvas canvas, FloatingWordPage page, bool behind)
        {
            foreach (var item in page.InPaintOrder(behind))
            {
                token.ThrowIfCancellationRequested();
                if (item.Picture is { } picture) DrawTextPicture(canvas, item.Bounds.Left, item.Bounds.Top, picture);
                else if (item.Figure is { } figure) DrawWordFigure(canvas, figure);
            }
        }

        private const uint WordPicturePlaceholderEdge = 0xffa7b4ad;
        private const uint WordPicturePlaceholderFill = 0xfff3f6f4;

        private static FixedPageRect WordPicturePlaceholderInterior(FixedPageRect bounds)
        {
            float inset = Math.Min(.8f, Math.Min(bounds.Width, bounds.Height) / 4);
            return FixedPageRect.Create(bounds.Left + inset, bounds.Top + inset, bounds.Width - 2 * inset, bounds.Height - 2 * inset);
        }

        private void DrawTextPicture(FixedPageCanvas canvas, float x, float y, InlinePicture picture)
        {
            byte opacity = picture.Model.Alpha;
            if (opacity == 0) return;
            var frame = picture.Frame;
            float centerX = x + (float)frame.Width / 2, centerY = y + (float)frame.Height / 2;
            float width = (float)frame.ImageWidth, height = (float)frame.ImageHeight;
            canvas.Save();
            if (picture.Model.Rotation % 360 != 0)
                canvas.Rotate((float)(picture.Model.Rotation % 360), centerX, centerY);
            var bounds = FixedPageRect.Create(centerX - width / 2, centerY - height / 2, width, height);
            var colors = picture.Model.ColorAdjustments.GetValueOrDefault();
            if (picture.Model.Svg is not { } svg ||
                !DrawSvg(canvas, svg.Drawing, new(bounds.Left, bounds.Top, bounds.Width, bounds.Height), picture.Model.Crop, opacity, colors))
            {
                if (picture.Asset is { } asset)
                    DrawRaster(canvas, bounds, asset, picture.Model.Crop, opacity: opacity, colors: colors);
                else
                {
                    Fill(canvas, bounds, WordPicturePlaceholderEdge);
                    Fill(canvas, WordPicturePlaceholderInterior(bounds), WordPicturePlaceholderFill);
                }
            }
            canvas.Restore();
        }
    }
}
