using System.Numerics;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private static readonly WorksheetPrintSettings DefaultObjectPrint = new()
        {
            Orientation = WorksheetPageOrientation.Landscape, Margins = new(.5, .5, .5, .5),
            PrintGridLines = true, PrintHeadings = true
        };

        private void RenderAnchoredWorksheet(WorksheetPageTarget target, Worksheet sheet, WorkbookCalculation calculation,
            WorksheetRowVisibility visibility, WorksheetColumnVisibility columnVisibility, WorksheetPrintSettings settings)
        {
            const double point = WorksheetGridLayout.PointsPerPixel;
            var layout = CreateWorksheetGeometry(sheet, calculation, visibility, columnVisibility, token);
            var objects = settings.Draft ? [] : sheet.Charts.Where(chart => chart.PrintWithSheet)
                .Select(chart => new WorksheetPrintObject(chart.DrawingOrder, layout.ChartBounds(chart.Anchor), Chart: chart))
                .Concat(sheet.Drawings.Where(drawing => drawing.PrintWithSheet)
                    .Select(drawing => new WorksheetPrintObject(drawing.DrawingOrder, layout.ChartBounds(drawing.Anchor), Drawing: drawing)))
                .OrderBy(item => item.Order)
                .Where(item => item.Bounds.Width > 0 && item.Bounds.Height > 0).ToArray();
            var (paperWidth, paperHeight) = settings.PaperPoints();
            var margins = settings.Margins;
            double width = paperWidth - (margins.Left + margins.Right) * 72;
            double height = paperHeight - (margins.Top + margins.Bottom) * 72;
            float headingWidth = settings.PrintHeadings ? PrintRowHeadingWidth : 0;
            float headingHeight = settings.PrintHeadings ? (float)(sheet.DefaultRowHeight ?? WorksheetGridLayout.DefaultRowHeightPoints) : 0;
            var projections = new Dictionary<Guid, WorksheetChartProjection>();
            int firstPage = _pageCount;
            var areas = settings.PrintAreas;
            if (areas.IsEmpty) RenderArea(null);
            foreach (var area in areas)
            {
                RenderArea(area);
                if (target.LastPage == _pageCount) return;
            }

            void RenderArea(CellRange? requested)
            {
                token.ThrowIfCancellationRequested();
                var cells = requested ?? PrintableExtent(sheet, visibility, calculation, columnVisibility);
                var spills = CollectWorksheetPrintSpills(sheet, calculation, cells, visibility, columnVisibility,
                    column => layout.ColumnPosition(column) * point, settings, requested.HasValue);
                var area = requested ?? Extent(spills.Area);
                var rows = new AnchoredPrintAxis(layout.RowRank(area.Top), layout.RowRank(area.Bottom + 1),
                    settings.RepeatRows is { } rowTitles ? layout.RowRank(rowTitles.First) : 0,
                    settings.RepeatRows is { } endRowTitles ? layout.RowRank(endRowTitles.Last + 1) : 0,
                    rank => layout.VisibleRowPosition(rank) * point);
                var columns = new AnchoredPrintAxis(layout.ColumnRank(area.Left), layout.ColumnRank(area.Right + 1),
                    settings.RepeatColumns is { } columnTitles ? layout.ColumnRank(columnTitles.First) : 0,
                    settings.RepeatColumns is { } endColumnTitles ? layout.ColumnRank(endColumnTitles.Last + 1) : 0,
                    column => layout.VisibleColumnPosition(column) * point);
                double scale = settings.FitToPages ? 1 : settings.ScalePercent / 100.0;
                if (settings.FitToPages)
                {
                    scale = Fits(rows, height, headingHeight, settings.FitHeight, scale);
                    scale = Fits(columns, width, headingWidth, settings.FitWidth, scale);
                }
                if (scale < .1 - 1e-9) throw new InvalidDataException($"工作表「{sheet.Name}」需要低于 10% 的缩放。");
                var rowPages = rows.Partition(height / scale - headingHeight, PageLimit);
                var columnPages = columns.Partition(width / scale - headingWidth, PageLimit);
                if (rowPages is null || columnPages is null || (long)_pageCount + (long)rowPages.Count * columnPages.Count > PageLimit)
                    throw new InvalidDataException("当前可打印区域容不下行或列，或分页超过 1,000 页。请调整边距或缩放。");
                int total = rowPages.Count * columnPages.Count;
                for (int page = 0; page < total; page++)
                {
                    var drawing = BeginWorksheet(target, paperWidth, paperHeight);
                    if (drawing is null) continue;
                    bool down = settings.PageOrder == WorksheetPageOrder.DownThenOver;
                    var rowSlice = rowPages[down ? page % rowPages.Count : page / columnPages.Count];
                    var colSlice = columnPages[down ? page / rowPages.Count : page % columnPages.Count];
                    int[] ranks = rows.Indices(rowSlice);
                    int[] cols = columns.Indices(colSlice);
                    var rowStops = rows.Stops(ranks);
                    var colStops = columns.Stops(cols);
                    double left = margins.Left * 72 + (settings.CenterHorizontally ? (width - (headingWidth + colStops[^1]) * scale) / 2 : 0);
                    double top = margins.Top * 72 + (settings.CenterVertically ? (height - (headingHeight + rowStops[^1]) * scale) / 2 : 0);
                    drawing.Save();
                    drawing.Translate((float)left, (float)top);
                    drawing.Scale((float)scale);
                    DrawWorksheetPrintPage(drawing, sheet, calculation, settings, ranks.Select(visibility.RowAt).ToArray(),
                        cols.Select(columnVisibility.ColumnAt).ToArray(), headingWidth, headingHeight, spills, rowStops, colStops);
                    foreach (var y in rows.Runs(ranks, rowStops, headingHeight))
                    foreach (var x in columns.Runs(cols, colStops, headingWidth))
                    {
                        foreach (var item in objects)
                        {
                            var visual = item.VisualBounds;
                            var bounds = item.Bounds;
                            if (visual.X * point >= x.End || (visual.X + visual.Width) * point <= x.Begin ||
                                visual.Y * point >= y.End || (visual.Y + visual.Height) * point <= y.Begin) continue;
                            drawing.Save();
                            drawing.ClipRect(FixedPageRect.Create(x.Destination, y.Destination, (float)(x.End - x.Begin), (float)(y.End - y.Begin)));
                            drawing.Translate((float)(x.Destination + bounds.X * point - x.Begin), (float)(y.Destination + bounds.Y * point - y.Begin));
                            drawing.Scale((float)point);
                            if (item.Drawing is { } artwork)
                                DrawWorksheetObject(drawing, artwork, bounds, settings.Monochrome);
                            else if (item.Chart is { } chart)
                            {
                                if (!projections.TryGetValue(chart.Id, out var projection))
                                    projections.Add(chart.Id, projection = calculation.CalculateChart(sheet.Id, chart));
                                var clip = new ChartRect(x.Begin / point - bounds.X, y.Begin / point - bounds.Y,
                                    (x.End - x.Begin) / point, (y.End - y.Begin) / point);
                                drawing.Fill(FixedPageRect.Create(0, 0, (float)bounds.Width, (float)bounds.Height), FixedPageColor.White);
                                drawing.Stroke(FixedPageRect.Create(0, 0, (float)bounds.Width, (float)bounds.Height), FixedPageColor.Rgb(216, 226, 219), .8f);
                                WorksheetChartGeometry.Draw(new FixedChartDrawing(drawing, clip, settings.Monochrome), projection,
                                    bounds.Width, bounds.Height, culture);
                            }
                            drawing.Restore();
                        }
                    }
                    drawing.Restore();
                    DrawWorksheetPageBands(drawing, sheet.Name, settings, _pageCount - firstPage, scale);
                    target.End();
                    if (target.LastPage == _pageCount) return;
                }
            }

            CellRange Extent(CellRange used)
            {
                if (objects.Length == 0 || layout.VisibleRows == 0 || layout.VisibleColumns == 0) return used;
                bool hasCells = sheet.Cells.Keys.Concat(calculation.CalculatedDestinations(sheet.Id)).Concat(WorkbookSparklines.Destinations(sheet))
                    .Any(address => visibility.IsVisible(address.Row) && columnVisibility.IsVisible(address.Column)) ||
                    sheet.Merges.Any(merge => layout.RowRank(merge.Range.Top) < layout.RowRank(merge.Range.Bottom + 1) &&
                        layout.ColumnRank(merge.Range.Left) < layout.ColumnRank(merge.Range.Right + 1));
                int top = hasCells ? used.Top : CellAddress.RowCount - 1;
                int left = hasCells ? used.Left : CellAddress.ColumnCount - 1;
                int bottom = hasCells ? used.Bottom : 0, right = hasCells ? used.Right : 0;
                foreach (var item in objects)
                {
                    var bounds = item.VisualBounds;
                    var first = layout.CellAt(bounds.X, bounds.Y);
                    var last = layout.CellAt(Math.BitDecrement(bounds.X + bounds.Width), Math.BitDecrement(bounds.Y + bounds.Height));
                    top = Math.Min(top, first.Row);
                    left = Math.Min(left, first.Column);
                    bottom = Math.Max(bottom, last.Row);
                    right = Math.Max(right, last.Column);
                }
                return new CellRange(new(top, left), new(bottom, right));
            }

            static double Fits(AnchoredPrintAxis axis, double measured, double heading, int pages, double maximum)
            {
                if (pages <= 0 || axis.Partition(measured / maximum - heading, pages) is not null) return maximum;
                double low = .1, high = maximum;
                if (axis.Partition(measured / low - heading, pages) is null) return 0;
                for (int round = 0; round < 32; round++)
                {
                    double trial = (low + high) / 2;
                    if (axis.Partition(measured / trial - heading, pages) is null) high = trial;
                    else low = trial;
                }
                return low;
            }
        }

        private readonly record struct AnchoredPrintAxis(int First, int Last, int RepeatFirst, int RepeatLast, Func<int, double> Position)
        {
            private int RepeatCount => RepeatLast - RepeatFirst;
            private int BeforeRepeat => RepeatCount == 0 ? Last - First : Math.Clamp(RepeatFirst - First, 0, Last - First);
            private int AfterFirst => Math.Max(First, RepeatLast);
            private int BodyCount => BeforeRepeat + (RepeatCount == 0 ? 0 : Math.Max(0, Last - AfterFirst));

            internal List<(int First, int Count)>? Partition(double width, int limit)
            {
                double available = width - (Position(RepeatLast) - Position(RepeatFirst));
                if (available < 0) return null;
                if (BodyCount == 0) return [(0, 0)];
                var result = new List<(int, int)>();
                for (int start = 0; start < BodyCount;)
                {
                    int low = start, high = BodyCount + 1;
                    double offset = BodyPosition(start);
                    while (high - low > 1)
                    {
                        int top = (low + high) / 2;
                        if (BodyPosition(top) - offset <= available + 1e-7) low = top;
                        else high = top;
                    }
                    if (low == start || result.Count == limit) return null;
                    result.Add((start, low - start));
                    start = low;
                }
                return result;
            }

            private double BodyPosition(int offset) => offset <= BeforeRepeat
                ? Position(First + offset) - Position(First)
                : Position(First + BeforeRepeat) - Position(First) + Position(AfterFirst + offset - BeforeRepeat) - Position(AfterFirst);

            internal int[] Indices((int First, int Count) page)
            {
                var result = new int[RepeatCount + page.Count];
                for (int i = 0; i < RepeatCount; i++) result[i] = RepeatFirst + i;
                for (int index = 0; index < page.Count; index++)
                {
                    int i = page.First + index;
                    result[RepeatCount + index] = i < BeforeRepeat ? First + i : AfterFirst + i - BeforeRepeat;
                }
                return result;
            }

            internal float[] Stops(int[] indices)
            {
                var stops = new float[indices.Length + 1];
                double position = 0;
                for (int i = 0; i < indices.Length; i++)
                {
                    position += Position(indices[i] + 1) - Position(indices[i]);
                    stops[i + 1] = (float)position;
                }
                return stops;
            }

            internal List<(double Begin, double End, float Destination)> Runs(int[] indices, float[] stops, float initial)
            {
                var runs = new List<(double, double, float)>();
                for (int i = 0; i < indices.Length;)
                {
                    int end = i + 1;
                    while (end < indices.Length && indices[end] == indices[end - 1] + 1) end++;
                    runs.Add((Position(indices[i]), Position(indices[end - 1] + 1), initial + stops[i]));
                    i = end;
                }
                return runs;
            }
        }

        private sealed class FixedChartDrawing(WorksheetPageDrawing drawing, ChartRect pageClip, bool monochrome)
            : IWorksheetChartDrawing
        {
            public void PushClip(ChartRect bounds) { drawing.Save(); drawing.ClipRect(Rectangle(bounds)); }
            public void PopClip() => drawing.Restore();

            public void DrawLine(ChartPen pen, ChartPoint first, ChartPoint last)
            {
                drawing.Line(new((float)first.X, (float)first.Y), new((float)last.X, (float)last.Y), Color(pen.Brush), (float)pen.Thickness);
            }

            public void DrawRectangle(ChartBrush brush, ChartPen? pen, ChartRect bounds)
            {
                drawing.Fill(Rectangle(bounds), Color(brush));
                if (pen is { } edge) drawing.Stroke(Rectangle(bounds), Color(edge.Brush), (float)edge.Thickness);
            }

            public void DrawRoundedRectangle(ChartBrush brush, ChartPen? pen, ChartRect bounds, double radiusX, double radiusY)
            {
                var rect = Rectangle(bounds);
                drawing.RoundRectangle(rect, (float)radiusX, (float)radiusY, Color(brush));
                if (pen is { } edge) drawing.RoundRectangle(rect, (float)radiusX, (float)radiusY, Color(edge.Brush), (float)edge.Thickness);
            }

            public void DrawEllipse(ChartBrush brush, ChartPen? pen, ChartPoint center, double radiusX, double radiusY)
            {
                var point = new Vector2((float)center.X, (float)center.Y);
                drawing.Ellipse(point, (float)radiusX, (float)radiusY, Color(brush));
                if (pen is { } edge) drawing.Ellipse(point, (float)radiusX, (float)radiusY, Color(edge.Brush), (float)edge.Thickness);
            }

            public void DrawPolygon(IList<ChartPoint> points, ChartBrush fill)
            {
                drawing.Polygon(points, Color(fill));
            }

            public void DrawText(string text, ChartRect bounds, double size, ChartBrush brush, bool bold, WorksheetChartTextAlignment alignment)
            {
                if (bounds.Left >= pageClip.Right || bounds.Right <= pageClip.Left ||
                    bounds.Top >= pageClip.Bottom || bounds.Bottom <= pageClip.Top) return;
                var placement = alignment switch
                {
                    WorksheetChartTextAlignment.Center => ParagraphAlignment.Center,
                    WorksheetChartTextAlignment.Right => ParagraphAlignment.Right,
                    _ => ParagraphAlignment.Left
                };
                drawing.DrawSingle(text, (float)bounds.Left, (float)(bounds.Top + Math.Max(0, (bounds.Height - size * 1.2) / 2)),
                    (float)bounds.Width, new TextPiece("", null, (float)size, Color(brush), bold), placement);
            }

            private uint Color(ChartBrush brush)
            {
                var (red, green, blue) = brush.Paint switch
                {
                    WorksheetChartPaint.Ink => (23, 41, 34), WorksheetChartPaint.Muted => (92, 110, 100),
                    WorksheetChartPaint.Rule => (221, 229, 220), WorksheetChartPaint.SeriesOne => (34, 99, 73),
                    WorksheetChartPaint.SeriesTwo => (90, 112, 166), WorksheetChartPaint.SeriesThree => (172, 102, 66),
                    WorksheetChartPaint.SeriesFour => (123, 92, 146), WorksheetChartPaint.SeriesFive => (75, 123, 130),
                    _ => (157, 116, 58)
                };
                uint color = FixedPageColor.Parse(brush.CustomColor, FixedPageColor.Rgb((byte)red, (byte)green, (byte)blue));
                color = color & 0x00ffffff | (uint)brush.Alpha << 24;
                return monochrome ? FixedPageColor.Grayscale(color) : color;
            }

            private static FixedPageRect Rectangle(ChartRect rect) => FixedPageRect.Create((float)rect.X, (float)rect.Y, (float)rect.Width, (float)rect.Height);
        }
    }
}
