using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal static partial class BinaryPresentation
{
    private sealed partial class Reader
    {
        private int _tableCells;

        private bool IsTable(PptRecord root, string location)
        {
            try
            {
                var table = ShapeProperties.Read(root.Child(0xf122)).Get(0x039f) ??
                    ShapeProperties.Read(root.Child(0xf121)).Get(0x039f) ?? 0;
                return (table & 1) != 0;
            }
            catch (InvalidDataException) { DrawLoss(location); return false; }
        }

        private SlideTable? ReadTable(PptRecord group, LogicalBounds frame, GroupSpace space, DrawingContext context)
        {
            var cells = new List<(PptRecord Shape, LogicalBounds Frame)>();
            var lines = new List<(LogicalBounds Frame, SlideTableBorder Border, bool Horizontal)>();
            int count = 0;
            foreach (var shape in group.Children.Skip(1))
            {
                _token.ThrowIfCancellationRequested();
                if (shape.Type != ArtShape || ++count > SlideObjectTree.MaximumObjects) return null;
                var type = shape.Child(ArtShapeFlags);
                var bounds = ReadFrame(shape, space);
                if (bounds is null || type.Type == 0) return null;
                if (type.Instance == 1) cells.Add((shape, bounds));
                else if (type.Instance is 20 or 32)
                {
                    var style = ReadProperties(shape, context.Location);
                    if (style.Boolean(0x01ff, 3) == false) continue;
                    if (Math.Min(bounds.Width, bounds.Height) > .1 || Rotation(style) % 180 != 0) return null;
                    if (style.Get(0x01ce) is > 0) TableLoss();
                    string color = DrawingColor(style.Get(0x01c0), context.Palette) ?? Color(context.Palette[1]);
                    double width = Math.Clamp((style.Get(0x01cb) ?? 12_700) / 12_700d, .05, 100);
                    lines.Add((bounds, new(color, width), bounds.Width >= bounds.Height));
                }
                else return null;
            }

            var x = Axis(cells.SelectMany(cell => new[] { cell.Frame.X, cell.Frame.X + cell.Frame.Width }), frame.Width);
            var y = Axis(cells.SelectMany(cell => new[] { cell.Frame.Y, cell.Frame.Y + cell.Frame.Height }), frame.Height);
            int columns = x.Length - 1, rows = y.Length - 1;
            if (columns is < 1 or > SlideTable.MaximumColumns || rows is < 1 or > SlideTable.MaximumRows ||
                _tableCells + rows * columns > SlideTable.MaximumDocumentCells)
                return null;
            var positions = new Dictionary<(int Row, int Column), SlideTableRange>();
            var result = new SlideTableCell[rows, columns];
            var spans = ImmutableArray.CreateBuilder<SlideTableRange>();
            var horizontal = new Dictionary<int, List<TableEdge>>();
            var vertical = new Dictionary<int, List<TableEdge>>();
            foreach (var (bounds, border, alongX) in lines)
            {
                int coordinate = Offset(alongX ? y : x, alongX ? bounds.Y : bounds.X);
                if (coordinate < 0) { TableLoss(); continue; }
                var axis = alongX ? horizontal : vertical;
                if (!axis.TryGetValue(coordinate, out var edges)) axis.Add(coordinate, edges = []);
                double start = alongX ? bounds.X : bounds.Y;
                edges.Add(new(start, start + (alongX ? bounds.Width : bounds.Height), border));
            }
            foreach (var (cell, bounds) in cells)
            {
                int left = Offset(x, bounds.X), top = Offset(y, bounds.Y);
                int right = Offset(x, bounds.X + bounds.Width), bottom = Offset(y, bounds.Y + bounds.Height);
                if (left < 0 || top < 0 || right <= left || bottom <= top) return null;
                var range = new SlideTableRange(top, left, bottom - 1, right - 1);
                for (int row = top; row < bottom; row++)
                    for (int column = left; column < right; column++)
                        if (!positions.TryAdd((row, column), range)) return null;
                var style = ReadProperties(cell, context.Location);
                var labels = ShapeText(cell, context);
                var rich = labels is { Text.Length: > 0 } ? ReadRichText(labels, context) : null;
                var paragraph = rich?.Paragraphs[0];
                var font = paragraph?.Runs.FirstOrDefault()?.Style ?? GetTextDefault(labels?.Kind ?? 4, 0, context.Master, context.Palette).Font;
                if (rich?.Paragraphs.Any(paragraph => paragraph.Bullet != SlideBulletKind.None ||
                    paragraph.Runs.Any(run => run.Style != font)) == true || font.Underline)
                    TableLoss();
                var box = ReadTextBox(style, SlideObjectKind.Rectangle, font, context.Location);
                var borders = new SlideTableBorders(
                    Edge(vertical, left, y[top], y[bottom]), Edge(vertical, right, y[top], y[bottom]),
                    Edge(horizontal, top, x[left], x[right]), Edge(horizontal, bottom, x[left], x[right]));
                result[top, left] = new(rich?.PlainText ?? "", ReadFill(style, context, true), font.Color ?? Color(context.Palette[1]),
                    font.PointSize ?? 24, font.Bold == true, font.Italic, font.LatinFont,
                    paragraph?.Alignment ?? ParagraphAlignment.Left, box.Anchor switch
                    {
                        SlideTextAnchor.Center => SlideCellAnchor.Center, SlideTextAnchor.Bottom => SlideCellAnchor.Bottom, _ => SlideCellAnchor.Top
                    },
                    Borders: borders, Margins: new(Margin(box.LeftInset), Margin(box.TopInset), Margin(box.RightInset), Margin(box.BottomInset)));
                if (bottom - top > 1 || right - left > 1) spans.Add(range);
            }
            if (positions.Count != columns * rows) return null;
            var table = new SlideTable(Differences(x).ToImmutableArray(), Differences(y).Select((height, row) =>
                new SlideTableRow(height, Enumerable.Range(0, columns).Select(column => result[row, column] ?? new()).ToImmutableArray())).ToImmutableArray())
            {
                Merges = spans.ToImmutable()
            };
            try { table.Validate(); }
            catch (InvalidDataException) { return null; }
            _tableCells += columns * rows;
            return table;

            double Margin(double value)
            {
                if (value is < 0 or > 1_584) TableLoss();
                return Math.Clamp(value, 0, 1_584);
            }

            SlideTableBorder? Edge(Dictionary<int, List<TableEdge>> model, int key, double start, double end)
            {
                if (!model.TryGetValue(key, out var segments)) return null;
                var present = segments.Where(edge => edge.End > start + .02 && edge.Start < end - .02)
                    .OrderBy(edge => edge.Start).ToArray();
                double filled = start;
                foreach (var edge in present)
                {
                    if (edge.Start > filled + .05 || edge.Border != present[0].Border) TableLoss();
                    filled = Math.Max(filled, edge.End);
                }
                if (present.Length != 0 && filled < end - .05) TableLoss();
                return present.FirstOrDefault()?.Border;
            }

            void TableLoss() => Loss("PPT-BINARY-TABLE-STYLE", context.Location,
                "部分旧版表格边线或单元格混合排版已简化，表格结构和文字可继续编辑。");
        }
    }

    private sealed record TableEdge(double Start, double End, SlideTableBorder Border);

    private static double[] Axis(IEnumerable<double> source, double scale)
    {
        var edges = new List<double>();
        foreach (double point in source.Append(0).Append(scale).Order())
            if (edges.Count == 0 || point > edges[^1] + .02) edges.Add(point);
        return [.. edges];
    }

    private static int Offset(double[] points, double value)
    {
        int at = Array.BinarySearch(points, value);
        if (at >= 0) return at;
        at = ~at;
        if (at > 0 && Math.Abs(points[at - 1] - value) < .05) return at - 1;
        return at < points.Length && Math.Abs(points[at] - value) < .05 ? at : -1;
    }

    private static IEnumerable<double> Differences(double[] axis) =>
        Enumerable.Range(1, axis.Length - 1).Select(index => axis[index] - axis[index - 1]);
}
