using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private readonly record struct WordLineRegion(float Left, float Width);
        private readonly record struct WordAnchorSite(float X, float Top, float Height);
        private sealed record WordFloatingObject(TextPictureAnchor Anchor, WordObjectBounds Bounds,
            InlinePicture? Picture = null, WordFigurePlacement? Figure = null, WordWrapGeometry? WrapGeometry = null,
            WordNestedBand? Table = null, Guid? Owner = null)
        {
            internal WordWrapExclusion Exclusion => new(Anchor, Bounds, WrapGeometry, Table is not null);
        }

        private readonly record struct WordObjectBounds(float Left, float Top, float Right, float Bottom)
        {
            internal static WordObjectBounds FromSize(float left, float top, float width, float height) =>
                new(left, top, left + width, top + height);

            internal WordObjectBounds MoveDown(float distance) => new(Left, Top + distance, Right, Bottom + distance);
        }

        private sealed class FloatingWordPage
        {
            internal List<WordFloatingObject> Objects { get; } = [];
            internal List<WordFloatingTableCursor> TableContinuations { get; } = [];
            internal float TableBottom { get; private set; }
            internal bool HasWrap => _hasPlacedWrap || _earlyWraps.Count != 0;
            internal float MinimumWrapTop { get; set; } = float.NegativeInfinity;
            private bool _hasPlacedWrap;
            private readonly List<WordEarlyPlacement> _earlyWraps = [];
            private readonly List<WordWrapInterval> _obstacles = [];
            private readonly List<WordWrapInterval> _projected = [];
            private readonly List<WordWrapGeometry.Crossing> _crossings = [];

            internal FloatingWordPage Copy()
            {
                var copy = new FloatingWordPage
                {
                    _hasPlacedWrap = _hasPlacedWrap,
                    TableBottom = TableBottom,
                    MinimumWrapTop = MinimumWrapTop
                };
                copy.Objects.AddRange(Objects);
                copy._earlyWraps.AddRange(_earlyWraps);
                copy.TableContinuations.AddRange(TableContinuations);
                return copy;
            }

            internal IOrderedEnumerable<WordFloatingObject> InPaintOrder(bool behind) =>
                Objects.Where(item => (item.Anchor.Wrap == TextPictureWrap.BehindText) == behind)
                    .OrderBy(item => item.Anchor.ZOrder);

            internal void Clear()
            {
                Objects.Clear();
                TableContinuations.Clear();
                TableBottom = 0;
                _hasPlacedWrap = false;
                _earlyWraps.Clear();
                MinimumWrapTop = float.NegativeInfinity;
            }

            internal void AddEarlyWraps(IEnumerable<WordEarlyPlacement> placements) => _earlyWraps.AddRange(placements);

            internal bool HasEarlyWrap(Guid paragraph) => _earlyWraps.Exists(item => item.Identity.Paragraph == paragraph);

            internal void RemoveEarlyWrap(Guid paragraph) => _earlyWraps.RemoveAll(item => item.Identity.Paragraph == paragraph);

            private WordWrapExclusion ExclusionAt(int index) => index < Objects.Count
                ? Objects[index].Exclusion : _earlyWraps[index - Objects.Count].Exclusion;

            internal void Add(WordFloatingObject item)
            {
                var anchor = item.Anchor;
                var bounds = item.Table is null ? AvoidOverlap(anchor, item.Bounds) : item.Bounds;
                var positioned = At(bounds);
                bool wraps = WrapsWordText(anchor);
                if (item.Table is null && item.Owner is not null && wraps)
                {
                    float difference = MinimumWrapTop - positioned.Exclusion.Visible.Top + (float)anchor.DistanceTop;
                    if (difference > 0) positioned = At(AvoidOverlap(anchor, bounds.MoveDown(difference)));
                }
                Objects.Add(positioned);
                _hasPlacedWrap |= wraps;
                if (item.Table is not null) TableBottom = Math.Max(TableBottom, positioned.Bounds.Bottom);

                WordFloatingObject At(WordObjectBounds target)
                {
                    var figure = item.Figure is { } placed ? placed with { Y = placed.Y + target.Top - item.Bounds.Top } : null;
                    var positioned = item with { Bounds = target, Figure = figure };
                    return anchor.UsesContour ? positioned with { WrapGeometry = WordWrapGeometry.Create(positioned) } : positioned;
                }
            }

            internal WordObjectBounds AvoidOverlap(TextPictureAnchor anchor, WordObjectBounds bounds)
            {
                // Each adjustment starts the object below the obstacle that displaced it.
                while (true)
                {
                    float clear = bounds.Top;
                    foreach (var existing in Objects)
                        if ((!anchor.AllowOverlap || !existing.Anchor.AllowOverlap) && Overlaps(bounds, existing.Bounds))
                            clear = Math.Max(clear, existing.Bounds.Bottom);
                    if (clear <= bounds.Top) break;
                    bounds = bounds.MoveDown(clear - bounds.Top);
                }
                return bounds;
            }

            internal (float Top, float Bottom) FindTableBand(float left, float width, float top, float bottom)
            {
                float right = left + width;
                while (top < bottom)
                {
                    float end = bottom, clear = top;
                    int count = Objects.Count + _earlyWraps.Count;
                    for (int index = 0; index < count; index++)
                    {
                        var item = ExclusionAt(index);
                        if (!item.Table || item.Bounds.Right + item.Anchor.DistanceRight <= left ||
                            item.Bounds.Left - item.Anchor.DistanceLeft >= right) continue;
                        float obstacleTop = item.Bounds.Top - (float)item.Anchor.DistanceTop;
                        float obstacleBottom = item.Bounds.Bottom + (float)item.Anchor.DistanceBottom;
                        if (obstacleBottom <= top) continue;
                        if (obstacleTop <= top) clear = Math.Max(clear, obstacleBottom);
                        else end = Math.Min(end, obstacleTop);
                    }
                    if (clear <= top) return (top, end);
                    top = clear;
                }
                return (top, bottom);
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
                    int count = Objects.Count + _earlyWraps.Count;
                    for (int index = 0; index < count; index++)
                    {
                        var item = ExclusionAt(index);
                        var anchor = item.Anchor;
                        if (!WrapsWordText(anchor)) continue;
                        var bounds = item.Visible;
                        float obstacleTop = bounds.Top - (float)anchor.DistanceTop;
                        float obstacleBottom = bounds.Bottom + (float)anchor.DistanceBottom;
                        if (bounds.Right + anchor.DistanceRight <= left || bounds.Left - anchor.DistanceLeft >= right ||
                            obstacleTop >= y + lineHeight || obstacleBottom <= y) continue;

                        int previous = _obstacles.Count;
                        if (item.Shape is { } geometry)
                        {
                            geometry.Project(y - (float)anchor.DistanceBottom, y + lineHeight + (float)anchor.DistanceTop,
                                _projected, _crossings);
                            if (_projected.Count == 0) continue;
                            if (anchor.Wrap == TextPictureWrap.Through && anchor.WrapSide == TextPictureWrapSide.Both)
                            {
                                foreach (var interval in _projected)
                                    AddObstacle(anchor, interval.Start, interval.End, left, right);
                            }
                            else AddObstacle(anchor, _projected.Min(interval => interval.Start), _projected.Max(interval => interval.End), left, right);
                            // A sloped edge may make room for text before the bottom of the object.
                            obstacleBottom = Math.Min(obstacleBottom, y + Math.Clamp(lineHeight / 6, 1, 3));
                        }
                        else AddObstacle(anchor, bounds.Left, bounds.Right, left, right);
                        if (_obstacles.Count == previous) continue;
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

            private void AddObstacle(TextPictureAnchor anchor, float from, float through, float left, float right)
            {
                float start = Math.Max(left, from - (float)anchor.DistanceLeft);
                float end = Math.Min(right, through + (float)anchor.DistanceRight);
                if (end <= start) return;
                if (anchor.Wrap == TextPictureWrap.TopAndBottom || anchor.WrapSide == TextPictureWrapSide.Right) start = left;
                if (anchor.Wrap == TextPictureWrap.TopAndBottom || anchor.WrapSide == TextPictureWrapSide.Left) end = right;
                _obstacles.Add(new(start, end));
            }

            private static bool Overlaps(WordObjectBounds a, WordObjectBounds b) => a.Left < b.Right && b.Left < a.Right &&
                a.Top < b.Bottom && b.Top < a.Bottom;
        }

        private static bool FollowsWordCharacter(TextPictureAnchor anchor) => anchor.AnchorToCharacter ||
            anchor.Horizontal == TextPictureHorizontalReference.Character || anchor.Vertical == TextPictureVerticalReference.Line;

        private static bool WrapsWordText(TextPictureAnchor anchor) =>
            anchor.Wrap is TextPictureWrap.Square or TextPictureWrap.TopAndBottom || anchor.UsesContour;

        private readonly record struct WordCharacterPicture(InlinePicture Picture, int Position)
        {
            internal bool Wraps => WrapsWordText(Picture.Model.Anchor!);
        }

        private static WordAnchorSite? LocateWordCharacter(IReadOnlyList<WordBodyRow> rows, int position, bool atEnd)
        {
            foreach (var row in rows)
                foreach (var part in row.Lines)
                    if (position < part.Line.Body.SourceEnd)
                        return PictureSite(row, part, position);

            if (atEnd && rows.Count != 0)
            {
                var last = rows[^1];
                return PictureSite(last, last.Lines[^1], position);
            }
            return null;
        }

        private static WordAnchorSite PictureSite(WordBodyRow row, WordBodyLine part, int position)
        {
            var line = part.Line;
            var body = line.PlaceBody(part.Region.Left, row.Top, part.Region.Width, row.Ascent);
            var (left, _, expansion) = LineOrigin(line.Body, body.Left, body.Top, body.Width, line.Alignment);
            var complex = line.Body.Complex;
            var offsets = complex?.Offsets(expansion);
            float at = left;
            float trailing = left;
            for (int index = 0; index < line.Body.Spans.Count; index++)
            {
                var span = line.Body.Spans[index];
                float from = offsets is null ? at : left + offsets[index];
                bool rightToLeft = complex?.RightToLeft?[index] == true;
                if (span.SourceEnd > position)
                {
                    float caret = rightToLeft ? from + span.Width : from;
                    if (complex is null && span.Font is { } font && span.SourceStart >= 0 &&
                        position > span.SourceStart && position - span.SourceStart < span.Text.Length)
                        caret += font.MeasureText(span.Text[..(position - span.SourceStart)]);
                    return new(caret, row.Top, line.Height);
                }
                if (span.SourceEnd >= 0) trailing = rightToLeft ? from : from + span.Width;
                at += span.Advance(expansion);
            }
            return new(trailing, row.Top, line.Height);
        }

        private void PlaceParagraphPictures(FloatingWordPage page, TextDocument document, WordParagraphFlow flow,
            WordFlowFragment fragment, PageSetup setup, WordBodyArea area, float paragraphTop)
        {
            var pictures = fragment.Pieces.Select(piece => piece.Picture)
                .OfType<InlinePicture>().Where(picture => picture.Model.Anchor is { } anchor && !FollowsWordCharacter(anchor)).ToArray();
            if (pictures.Length == 0) return;

            float lineHeight = flow.Points * 1.5f;
            float paragraphHeight = lineHeight;
            if (pictures.Any(picture => picture.Model.Anchor is
                    { Vertical: TextPictureVerticalReference.Paragraph, VerticalAlignment: not TextPictureAlignment.Offset }))
            {
                float y = paragraphTop;
                float bodyHeight = (float)(setup.Height - setup.Top - setup.Bottom);
                foreach (var line in WordLines(fragment.Pieces, area.Width, flow.Points, bodyHeight, measureFloating: true,
                    alignment: flow.Paragraph.Alignment, typography: flow.Paragraph.Typography,
                    punctuationCompression: document.PunctuationCompression, characterGrid: area.Grid, rightToLeft: flow.Layout.RightToLeft))
                {
                    var placement = GetWordLinePlacement(area.Grid, flow.Paragraph.Typography, area.Top, y, line.Height, line.Ascent);
                    y += placement.Advance;
                }
                paragraphHeight = y - paragraphTop;
            }

            var site = new WordAnchorSite(area.Left, paragraphTop, lineHeight);
            foreach (var picture in pictures)
            {
                token.ThrowIfCancellationRequested();
                PlaceWordPicture(page, picture, flow.Layout, setup, area, paragraphTop, paragraphHeight, site, flow.Paragraph.Id);
            }
        }

        private static void PlaceWordPicture(FloatingWordPage page, InlinePicture picture, TextParagraphLayout layout,
            PageSetup setup, WordBodyArea area, float paragraphTop, float paragraphHeight, WordAnchorSite site, Guid? owner = null)
        {
            var anchor = picture.Model.Anchor!;
            var horizontal = anchor.Horizontal switch
            {
                TextPictureHorizontalReference.Page => (0d, setup.Width),
                TextPictureHorizontalReference.Character => ((double)site.X, 0d),
                TextPictureHorizontalReference.Margin => (setup.Left, setup.Width - setup.Left - setup.Right),
                TextPictureHorizontalReference.ParagraphContent => ParagraphPictureArea(layout, area.Left, area.Width),
                _ => ((double)area.Left, (double)area.Width)
            };
            var vertical = anchor.Vertical switch
            {
                TextPictureVerticalReference.Page => (0d, setup.Height),
                TextPictureVerticalReference.Margin => (setup.Top, setup.Height - setup.Top - setup.Bottom),
                TextPictureVerticalReference.Line => ((double)site.Top, (double)site.Height),
                _ => ((double)paragraphTop, (double)paragraphHeight)
            };
            var frame = picture.Model.Layout(double.PositiveInfinity, double.PositiveInfinity);
            float x = Coordinate(horizontal, frame.ImageWidth, anchor.X, anchor.HorizontalAlignment) + (float)((frame.ImageWidth - frame.Width) / 2);
            float y = Coordinate(vertical, frame.ImageHeight, anchor.Y, anchor.VerticalAlignment) + (float)((frame.ImageHeight - frame.Height) / 2);
            page.Add(new(anchor, WordObjectBounds.FromSize(x, y, (float)frame.Width, (float)frame.Height), picture with { Frame = frame }, Owner: owner));
        }

        private static (double Start, double Length) ParagraphPictureArea(TextParagraphLayout layout, float left, float width)
        {
            double start = layout.LeftIndent ?? 0, end = layout.RightIndent ?? 0;
            return (left + (layout.RightToLeft == true ? end : start), Math.Max(1, width - start - end));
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
