using System.Numerics;
using Jalium.Works.Engine;
using static Jalium.Works.Engine.TextTableBorderEdges;
using static Jalium.Works.Engine.TextTableBorderStyle;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    internal static TextTableMargins ResolveWordCellMargins(TextDocument document, TextTable table, TextTableSlot slot)
    {
        var grid = new TextTableGrid(table);
        var style = new TextTableStyleResolver(document.TableStyles).ForTable(table);
        return ResolveWordCellMargins(table, slot, TextTableBorderGrid.ForDrawing(table, grid, style));
    }

    private static TextTableMargins ResolveWordCellMargins(TextTable table, TextTableSlot slot, TextTableBorderGrid? borders)
    {
        var margins = TextTableMargins.Resolve(slot.Cell.Margins, table.Rows[slot.Row].CellMargins, table.CellMargins);
        if (borders is null) return margins;
        double left = margins.Left!.Value, right = margins.Right!.Value, top = margins.Top!.Value, bottom = margins.Bottom!.Value;
        foreach (var segment in borders.Segments(slot.Range))
        {
            if ((segment.Edge & Outline) == 0) continue;
            float inset = WordBorderExtent(segment.Border);
            switch (segment.Edge)
            {
                case Left: left = Math.Max(left, inset); break;
                case Right: right = Math.Max(right, inset); break;
                case Top: top = Math.Max(top, inset); break;
                case Bottom: bottom = Math.Max(bottom, inset); break;
            }
        }
        return new(left, top, right, bottom);
    }

    private static float WordBorderExtent(TextTableBorder line)
    {
        var bands = WordCompoundBorder(line.Style);
        return line.Width * (bands.IsEmpty ? .5f : BandSpan(bands) / 2);
    }

    private static float BandSpan(ReadOnlySpan<float> bands)
    {
        float width = 0;
        foreach (float band in bands) width += band;
        return width;
    }

    // Widths and gaps are relative to the size of the base stroke in Word.
    private static ReadOnlySpan<float> WordCompoundBorder(TextTableBorderStyle style) => style switch
    {
        TextTableBorderStyle.Double => [1, 1, 1],
        Triple => [1, 1, 1, 1, 1],
        ThinThickSmallGap => [.25f, .25f, 1],
        ThickThinSmallGap => [1, .25f, .25f],
        ThinThickThinSmallGap => [.25f, .25f, 1, .25f, .25f],
        ThinThickMediumGap => [.5f, .5f, 1],
        ThickThinMediumGap => [1, .5f, .5f],
        ThinThickThinMediumGap => [.5f, .5f, 1, .5f, .5f],
        ThinThickLargeGap => [.25f, 1, .5f],
        ThickThinLargeGap => [.5f, 1, .25f],
        ThinThickThinLargeGap => [.25f, 1, .5f, 1, .25f],
        _ => []
    };

    private sealed partial class PageRenderer
    {
        private readonly record struct WordTableCellPaint(FixedPageRect Bounds, uint Fill, bool TopEdge, bool BottomEdge, List<WordTableBorderMark>? Borders)
        {
            internal static WordTableCellPaint Create(WordTableCellSlice slice, float x, float y, float height, int? repeatedHeaderRows = null)
            {
                var cell = slice.Cell;
                var bounds = FixedPageRect.Create(x, y, cell.Width, height);
                if (cell.BorderGrid is not { } borders) return new(bounds, cell.Fill, slice.TopEdge, slice.BottomEdge, null);
                var marks = new List<WordTableBorderMark>();
                var range = cell.Range;
                int endRow = slice.CompleteRows is null ? slice.Row + 1 : range.Bottom + 1;
                foreach (var edge in new[] { Left, Right })
                    foreach (var segment in borders.Vertical(range, slice.Row, endRow, edge))
                    {
                        float lineX = edge == Left ? bounds.Left : bounds.Right;
                        Stroke(segment, new(lineX, RowEdge(segment.Start)), new(lineX, RowEdge(segment.End)));
                    }
                if (slice.TopEdge) Horizontal(Top, bounds.Top);
                if (slice.BottomEdge) Horizontal(Bottom, bounds.Bottom);
                if (slice.TopEdge && slice.BottomEdge)
                {
                    Diagonal(DiagonalDown, new(bounds.Left, bounds.Top), new(bounds.Right, bounds.Bottom));
                    Diagonal(DiagonalUp, new(bounds.Right, bounds.Top), new(bounds.Left, bounds.Bottom));
                }
                return new(bounds, cell.Fill, slice.TopEdge, slice.BottomEdge, marks);

                float RowEdge(int index) => slice.CompleteRows is { } rows
                    ? bounds.Top + rows.Distance(slice.Row, index) : index == slice.Row ? bounds.Top : bounds.Bottom;
                float ColumnEdge(int index) => x + cell.ColumnEdges[index] - cell.X;

                void Horizontal(TextTableBorderEdges edge, float lineY)
                {
                    foreach (var segment in borders.Horizontal(range, edge, repeatedHeaderRows))
                        Stroke(segment, new(ColumnEdge(segment.Start), lineY), new(ColumnEdge(segment.End), lineY));
                }

                void Stroke(TextTableBorderSegment segment, Vector2 from, Vector2 to)
                {
                    // Each neighboring cell paint owns half of the shared stroke so later fills never cover it.
                    bool inside = borders.IsInside(range, segment.Edge);
                    var clip = inside ? bounds : (FixedPageRect?)null;
                    AddWordBorder(marks, segment.Border, from, to, clip, reverse: !inside && segment.Edge is Left or Bottom);
                }

                void Diagonal(TextTableBorderEdges edge, Vector2 from, Vector2 to)
                {
                    if (borders.Diagonal(range, edge) is not { } line) return;
                    if (line.Style is not (TextTableBorderStyle.Single or TextTableBorderStyle.Double or Dotted or Dashed or DashSmallGap or DotDash or DotDotDash))
                        line = line with { Style = TextTableBorderStyle.Single };
                    AddWordBorder(marks, line, from, to, bounds);
                }
            }
        }

        private readonly record struct WordTableBorderMark(FixedPathSegment[] Path, SlideSvgStroke Stroke, FixedPageRect? Clip);

        private static void AddWordBorder(List<WordTableBorderMark> marks, TextTableBorder line, Vector2 from, Vector2 to,
            FixedPageRect? clip, bool reverse = false)
        {
            Vector2 delta = to - from;
            float length = delta.Length();
            if (length <= .001f) return;
            Vector2 tangent = delta / length, normal = new(-tangent.Y, tangent.X);
            if (reverse) normal = -normal;
            float width = line.Width;
            uint color = 0xff000000 | line.Rgb;
            var bands = WordCompoundBorder(line.Style);
            if (!bands.IsEmpty)
            {
                float start = -BandSpan(bands) / 2;
                for (int index = 0; index < bands.Length; index++)
                {
                    float band = bands[index];
                    if ((index & 1) == 0) Add(band, start + band / 2);
                    start += band;
                }
                return;
            }

            switch (line.Style)
            {
                case Wave:
                    Wavy(0, .35f, .28f);
                    return;
                case DoubleWave:
                    Wavy(-.24f, .18f, .15f);
                    Wavy(.24f, .18f, .15f);
                    return;
                case ThreeDEmboss:
                case ThreeDEngrave:
                    uint light = Mix(color, 255, .45f);
                    uint dark = Mix(color, 0, .3f);
                    Add(.5f, -.25f, line.Style == ThreeDEmboss ? light : dark);
                    Add(.5f, .25f, line.Style == ThreeDEmboss ? dark : light);
                    return;
            }

            ReadOnlySpan<float> dash = line.Style switch
            {
                Dotted => [1, 1.5f],
                Dashed => [3, 2],
                DotDash => [3, 1.5f, 1, 1.5f],
                DotDotDash => [3, 1.5f, 1, 1.5f, 1, 1.5f],
                DashSmallGap => [3, 1],
                DashDotStroked => [4, 1.2f, 1, 1.2f],
                _ => []
            };
            if (dash.IsEmpty)
            {
                Add(1);
                return;
            }

            float unit = Math.Max(.85f, width);
            float period = 0;
            foreach (var part in dash) period += part * unit;
            float phase = Vector2.Dot(from, tangent);
            float distance = MathF.Floor(phase / period) * period - phase;
            int partIndex = 0;
            var segments = new List<FixedPathSegment>();
            while (distance < length)
            {
                float next = distance + dash[partIndex] * unit;
                if ((partIndex & 1) == 0 && next > 0)
                {
                    segments.Add(new(FixedPathVerb.Move, from + tangent * Math.Max(0, distance)));
                    segments.Add(new(FixedPathVerb.Line, from + tangent * Math.Min(length, next)));
                }
                distance = next;
                partIndex = (partIndex + 1) % dash.Length;
            }
            if (segments.Count != 0) AddPath(segments.ToArray(), width, color);

            void Add(float thickness, float offset = 0, uint? ink = null)
            {
                var shift = normal * (offset * width);
                AddPath([new(FixedPathVerb.Move, from + shift), new(FixedPathVerb.Line, to + shift)], thickness * width, ink ?? color);
            }

            void Wavy(float offset, float thickness, float amplitude)
            {
                float period = Math.Max(3, width * 2.5f);
                float phase = Vector2.Dot(from, tangent);
                int pieces = Math.Max(1, (int)Math.Ceiling(length / (period / 6)));
                var path = new FixedPathSegment[pieces + 1];
                for (int index = 0; index <= pieces; index++)
                {
                    float position = length * index / pieces;
                    float wave = MathF.Sin(MathF.Tau * (phase + position) / period);
                    path[index] = new(index == 0 ? FixedPathVerb.Move : FixedPathVerb.Line,
                        from + tangent * position + normal * (width * (offset + amplitude * wave)));
                }
                AddPath(path, thickness * width, color);
            }

            void AddPath(FixedPathSegment[] path, float thickness, uint ink) =>
                marks.Add(new(path, new(ink, thickness, SlideSvgLineCap.Butt, SlideSvgLineJoin.Round, 4), clip));

            static uint Mix(uint color, byte value, float part)
            {
                return FixedPageColor.Rgb(Channel((byte)(color >> 16)), Channel((byte)(color >> 8)), Channel((byte)color));

                byte Channel(byte source) => (byte)MathF.Round(source + (value - source) * part);
            }
        }
    }
}
