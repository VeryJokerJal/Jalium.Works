using System.Numerics;
using System.Runtime.CompilerServices;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal static class WorksheetCellDecorationDrawing
{
    internal delegate void FillRectangle(FixedPageRect bounds, string color);
    internal delegate void DrawLine(Vector2 start, Vector2 end, string color, float width);

    private static readonly ConditionalWeakTable<Worksheet, BorderIndex> BordersBySheet = new();

    internal static bool HasFill(CellStyle? style) => style?.Fill is not null || style?.PatternFill is not null;

    internal static WorksheetCellBorders? CellBorders(Worksheet sheet, CellAddress address)
    {
        var index = BordersBySheet.GetValue(sheet, value => new(value));
        if (index.Values.Count == 0) return null;
        var range = sheet.Merges.IsEmpty ? new CellRange(address, address) : sheet.MergeAt(address)?.Range ?? new(address, address);
        var style = index.Values.GetValueOrDefault(new(range.Top, range.Left)) ?? new();
        var edges = style with
        {
            Left = index.Shared(new(range.Top, range.Left - 1), new(range.Top, range.Left), vertical: true),
            Top = index.Shared(new(range.Top - 1, range.Left), new(range.Top, range.Left), vertical: false),
            Right = index.Shared(new(range.Top, range.Right), new(range.Top, range.Right + 1), vertical: true),
            Bottom = index.Shared(new(range.Bottom, range.Left), new(range.Bottom + 1, range.Left), vertical: false)
        };
        return edges.IsEmpty ? null : edges;
    }

    internal static void Fill(CellStyle? style, FixedPageRect bounds, WorkbookCellPalette palette, float scale, FillRectangle paint)
    {
        var pattern = style?.PatternFill;
        string? background = pattern?.BaseColor(palette) ?? style?.Fill;
        if (background is null || bounds.Width <= 0 || bounds.Height <= 0) return;
        paint(bounds, background);
        if (pattern is null || pattern.Pattern == WorksheetFillPattern.Solid) return;
        string foreground = palette.Resolve(pattern.Foreground);
        if (foreground == background) return;

        float step = Math.Max(.6f, .75f * scale);
        int rows = (int)MathF.Ceiling(bounds.Height / step), columns = (int)MathF.Ceiling(bounds.Width / step);
        for (int row = 0; row < rows; row++)
        {
            float top = bounds.Top + step * row;
            for (int start = 0; start < columns;)
            {
                if (!PatternAt(pattern.Pattern, start, row)) { start++; continue; }
                int end = start + 1;
                while (end < columns && PatternAt(pattern.Pattern, end, row)) end++;
                paint(new(bounds.Left + step * start, top, Math.Min(bounds.Right, bounds.Left + step * end),
                    Math.Min(bounds.Bottom, top + step)), foreground);
                start = end;
            }
        }
    }

    private static bool PatternAt(WorksheetFillPattern pattern, int x, int y) => pattern switch
    {
        WorksheetFillPattern.MediumGray => ((x + y) & 1) == 0,
        WorksheetFillPattern.DarkGray => (x & 1) == 0 || (y & 1) == 0,
        WorksheetFillPattern.LightGray => (x & 1) == 0 && (y & 1) == 0,
        WorksheetFillPattern.DarkHorizontal => (y & 3) < 2,
        WorksheetFillPattern.DarkVertical => (x & 3) < 2,
        WorksheetFillPattern.DarkDown => ((x - y) & 3) < 2,
        WorksheetFillPattern.DarkUp => ((x + y) & 3) < 2,
        WorksheetFillPattern.DarkGrid => (x & 3) < 2 || (y & 3) < 2,
        WorksheetFillPattern.DarkTrellis => ((x - y) & 3) < 2 || ((x + y) & 3) < 2,
        WorksheetFillPattern.LightHorizontal => (y & 3) == 0,
        WorksheetFillPattern.LightVertical => (x & 3) == 0,
        WorksheetFillPattern.LightDown => ((x - y) & 3) == 0,
        WorksheetFillPattern.LightUp => ((x + y) & 3) == 0,
        WorksheetFillPattern.LightGrid => (x & 3) == 0 || (y & 3) == 0,
        WorksheetFillPattern.LightTrellis => ((x - y) & 3) == 0 || ((x + y) & 3) == 0,
        WorksheetFillPattern.Gray125 => ((x - (y & 2)) & 3) == 0 && (y & 1) == 0,
        WorksheetFillPattern.Gray0625 => (x & 3) == 0 && (y & 3) == 0,
        _ => false
    };

    internal static void Diagonals(CellStyle? style, FixedPageRect bounds, WorkbookCellPalette palette, float scale, float minimum,
        DrawLine draw)
    {
        if (style?.Borders is not { Diagonal: { } border }) return;
        string color = palette.Resolve(border.Color);
        if (style.Borders.DiagonalUp)
            Stroke(border.Line, new(bounds.Left, bounds.Bottom), new(bounds.Right, bounds.Top), color, scale, minimum, draw);
        if (style.Borders.DiagonalDown)
            Stroke(border.Line, new(bounds.Left, bounds.Top), new(bounds.Right, bounds.Bottom), color, scale, minimum, draw);
    }

    internal static void Edges(Worksheet sheet, int[] rows, int[] columns, Func<int, int, FixedPageRect> cellBounds,
        WorkbookCellPalette palette, float scale, float minimum, DrawLine draw)
    {
        if (rows.Length == 0 || columns.Length == 0) return;
        var styles = BordersBySheet.GetValue(sheet, value => new(value));
        if (styles.Values.Count == 0) return;
        for (int row = 0; row < rows.Length; row++)
        {
            for (int edge = 0; edge <= columns.Length; edge++)
            {
                int left = edge == 0 ? columns[0] - 1 : columns[edge - 1];
                int right = edge == columns.Length ? columns[^1] + 1 : columns[edge];
                if (styles.Shared(new(rows[row], left), new(rows[row], right), vertical: true) is not { } border) continue;
                var bounds = cellBounds(row, Math.Min(edge, columns.Length - 1));
                float x = edge == columns.Length ? bounds.Right : bounds.Left;
                Stroke(border.Line, new(x, bounds.Top), new(x, bounds.Bottom), palette.Resolve(border.Color), scale, minimum, draw);
            }
        }
        for (int edge = 0; edge <= rows.Length; edge++)
        {
            int above = edge == 0 ? rows[0] - 1 : rows[edge - 1];
            int below = edge == rows.Length ? rows[^1] + 1 : rows[edge];
            for (int column = 0; column < columns.Length; column++)
            {
                if (styles.Shared(new(above, columns[column]), new(below, columns[column]), vertical: false) is not { } border) continue;
                var bounds = cellBounds(Math.Min(edge, rows.Length - 1), column);
                float y = edge == rows.Length ? bounds.Bottom : bounds.Top;
                Stroke(border.Line, new(bounds.Left, y), new(bounds.Right, y), palette.Resolve(border.Color), scale, minimum, draw);
            }
        }

    }

    private sealed class BorderIndex(Worksheet sheet)
    {
        internal Dictionary<CellAddress, WorksheetCellBorders> Values { get; } =
            sheet.Cells.Where(pair => pair.Value.Style?.Borders is { IsEmpty: false })
                .ToDictionary(pair => pair.Key, pair => pair.Value.Style!.Borders!);

        internal WorksheetCellBorder? Shared(CellAddress first, CellAddress second, bool vertical)
        {
            WorksheetMerge? firstMerge = !sheet.Merges.IsEmpty && first.IsValid ? sheet.MergeAt(first) : null;
            WorksheetMerge? secondMerge = !sheet.Merges.IsEmpty && second.IsValid ? sheet.MergeAt(second) : null;
            if (firstMerge is not null && firstMerge.Id == secondMerge?.Id) return null;
            var near = Read(first, firstMerge, trailing: true, vertical);
            var far = Read(second, secondMerge, trailing: false, vertical);
            if (near is null || far is null) return near ?? far;
            return Priority(near.Line) >= Priority(far.Line) ? near : far;
        }

        private WorksheetCellBorder? Read(CellAddress address, WorksheetMerge? merge, bool trailing, bool vertical)
        {
            if (merge is not null)
            {
                int index = vertical ? address.Column : address.Row;
                int edge = vertical ? trailing ? merge.Range.Right : merge.Range.Left : trailing ? merge.Range.Bottom : merge.Range.Top;
                if (index != edge) return null;
            }
            var cell = Side(Values.GetValueOrDefault(address));
            return cell ?? (merge is null ? null : Side(Values.GetValueOrDefault(merge.Anchor)));

            WorksheetCellBorder? Side(WorksheetCellBorders? value) => vertical
                ? trailing ? value?.Right : value?.Left : trailing ? value?.Bottom : value?.Top;
        }
    }

    private static int Priority(WorksheetBorderLine line) => line switch
    {
        WorksheetBorderLine.Double => 10,
        WorksheetBorderLine.Thick => 9,
        WorksheetBorderLine.Medium => 8,
        WorksheetBorderLine.MediumDashed => 7,
        WorksheetBorderLine.MediumDashDot or WorksheetBorderLine.MediumDashDotDot or WorksheetBorderLine.SlantDashDot => 6,
        WorksheetBorderLine.Thin => 5,
        WorksheetBorderLine.Dashed => 4,
        WorksheetBorderLine.DashDot or WorksheetBorderLine.DashDotDot => 3,
        WorksheetBorderLine.Dotted => 2,
        _ => 1
    };

    internal static void Stroke(WorksheetBorderLine line, Vector2 start, Vector2 end, string color, float scale, float minimum,
        DrawLine draw)
    {
        Vector2 vector = end - start;
        float length = vector.Length();
        if (length <= 0) return;
        Vector2 direction = vector / length;
        if (line == WorksheetBorderLine.Double)
        {
            float width = Math.Max(.55f * scale, minimum);
            float gap = Math.Max(.78f * scale, minimum * 1.45f);
            Vector2 offset = new Vector2(-direction.Y, direction.X) * ((width + gap) / 2);
            draw(start - offset, end - offset, color, width);
            draw(start + offset, end + offset, color, width);
            return;
        }
        float weight = line switch
        {
            WorksheetBorderLine.Hair => .26f,
            WorksheetBorderLine.Thick => 1.65f,
            WorksheetBorderLine.Medium or WorksheetBorderLine.MediumDashed or WorksheetBorderLine.MediumDashDot or
                WorksheetBorderLine.MediumDashDotDot or WorksheetBorderLine.SlantDashDot => 1.05f,
            _ => .55f
        };
        float stroke = Math.Max(weight * scale, minimum);
        ReadOnlySpan<float> pattern = line switch
        {
            WorksheetBorderLine.Dashed or WorksheetBorderLine.MediumDashed => [4, 2.4f],
            WorksheetBorderLine.Dotted => [.75f, 1.6f],
            WorksheetBorderLine.DashDot or WorksheetBorderLine.MediumDashDot => [4.5f, 2, .8f, 2],
            WorksheetBorderLine.DashDotDot or WorksheetBorderLine.MediumDashDotDot => [4.5f, 1.8f, .8f, 1.8f, .8f, 1.8f],
            WorksheetBorderLine.SlantDashDot => [5.5f, 2.4f, 1.2f, 2.4f],
            _ => []
        };
        if (pattern.IsEmpty) { draw(start, end, color, stroke); return; }
        for (float offset = 0; offset < length;)
            for (int index = 0; index < pattern.Length && offset < length; index++)
            {
                float next = Math.Min(length, offset + Math.Max(pattern[index] * scale, minimum));
                if ((index & 1) == 0) draw(start + offset * direction, start + next * direction, color, stroke);
                offset = next;
            }
    }

}
