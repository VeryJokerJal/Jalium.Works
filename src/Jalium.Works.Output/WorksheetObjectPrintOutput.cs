using Jalium.Works.Engine;
using SkiaSharp;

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

        private void RenderAnchoredWorksheet(PageTarget target, Worksheet sheet, WorkbookCalculation calculation,
            WorksheetRowVisibility visibility, WorksheetColumnVisibility columnVisibility, WorksheetPrintSettings settings)
        {
            const double point = WorksheetGridLayout.PointsPerPixel;
            var layout = new WorksheetGridLayout(sheet, visibility, columnVisibility);
            var objects = settings.Draft ? [] : sheet.Charts.Where(chart => chart.PrintWithSheet)
                .Select(chart => new WorksheetPrintObject(chart.DrawingOrder, layout.ChartBounds(chart.Anchor), Chart: chart))
                .Concat(sheet.Drawings.Where(drawing => drawing.PrintWithSheet)
                    .Select(drawing => new WorksheetPrintObject(drawing.DrawingOrder, layout.ChartBounds(drawing.Anchor), Drawing: drawing)))
                .OrderBy(item => item.Order)
                .Where(item => item.Bounds.Width > 0 && item.Bounds.Height > 0).ToArray();
            var area = settings.PrintArea ?? Extent();
            var (paperWidth, paperHeight) = settings.PaperPoints();
            var margins = settings.Margins;
            double width = paperWidth - (margins.Left + margins.Right) * 72;
            double height = paperHeight - (margins.Top + margins.Bottom) * 72;
            float headingWidth = settings.PrintHeadings ? PrintRowHeadingWidth : 0;
            float headingHeight = settings.PrintHeadings ? (float)(layout.VisibleRowPosition(1) * point) : 0;
            var rows = new AnchoredPrintAxis(layout.RowRank(area.Top), layout.RowRank(area.Bottom + 1),
                settings.RepeatRows is { } rowTitles ? layout.RowRank(rowTitles.First) : 0,
                settings.RepeatRows is { } endRowTitles ? layout.RowRank(endRowTitles.Last + 1) : 0,
                rank => layout.VisibleRowPosition(rank) * point);
            var columns = new AnchoredPrintAxis(layout.ColumnRank(area.Left), layout.ColumnRank(area.Right + 1),
                settings.RepeatColumns is { } columnTitles ? layout.ColumnRank(columnTitles.First) : 0,
                settings.RepeatColumns is { } endColumnTitles ? layout.ColumnRank(endColumnTitles.Last + 1) : 0,
                column => column * WorksheetGridLayout.ColumnWidth * point);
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
            var projections = new Dictionary<Guid, WorksheetChartProjection>();
            int total = rowPages.Count * columnPages.Count;
            for (int page = 0; page < total; page++)
            {
                var canvas = Begin(target, paperWidth, paperHeight, SKColors.White);
                if (canvas is null) continue;
                bool down = settings.PageOrder == WorksheetPageOrder.DownThenOver;
                var rowSlice = rowPages[down ? page % rowPages.Count : page / columnPages.Count];
                var colSlice = columnPages[down ? page / rowPages.Count : page % columnPages.Count];
                int[] ranks = rows.Indices(rowSlice);
                int[] cols = columns.Indices(colSlice);
                var rowStops = rows.Stops(ranks);
                var colStops = columns.Stops(cols);
                double left = margins.Left * 72 + (settings.CenterHorizontally ? (width - (headingWidth + colStops[^1]) * scale) / 2 : 0);
                double top = margins.Top * 72 + (settings.CenterVertically ? (height - (headingHeight + rowStops[^1]) * scale) / 2 : 0);
                canvas.Save();
                canvas.Translate((float)left, (float)top);
                canvas.Scale((float)scale);
                DrawWorksheetPrintPage(canvas, sheet, calculation, settings, ranks.Select(visibility.RowAt).ToArray(),
                    cols.Select(columnVisibility.ColumnAt).ToArray(), headingWidth, headingHeight, rowStops, colStops);
                foreach (var y in rows.Runs(ranks, rowStops, headingHeight))
                foreach (var x in columns.Runs(cols, colStops, headingWidth))
                {
                    foreach (var item in objects)
                    {
                        var visual = item.VisualBounds;
                        var bounds = item.Bounds;
                        if (visual.X * point >= x.End || (visual.X + visual.Width) * point <= x.Begin ||
                            visual.Y * point >= y.End || (visual.Y + visual.Height) * point <= y.Begin) continue;
                        canvas.Save();
                        canvas.ClipRect(SKRect.Create(x.Destination, y.Destination, (float)(x.End - x.Begin), (float)(y.End - y.Begin)));
                        canvas.Translate((float)(x.Destination + bounds.X * point - x.Begin), (float)(y.Destination + bounds.Y * point - y.Begin));
                        canvas.Scale((float)point);
                        if (item.Drawing is { } drawing)
                            DrawWorksheetObject(canvas, drawing, bounds, settings.Monochrome);
                        else if (item.Chart is { } chart)
                        {
                            if (!projections.TryGetValue(chart.Id, out var projection))
                                projections.Add(chart.Id, projection = calculation.CalculateChart(sheet.Id, chart));
                            var clip = new ChartRect(x.Begin / point - bounds.X, y.Begin / point - bounds.Y,
                                (x.End - x.Begin) / point, (y.End - y.Begin) / point);
                            Fill(canvas, SKRect.Create(0, 0, (float)bounds.Width, (float)bounds.Height), SKColors.White);
                            Stroke(canvas, SKRect.Create(0, 0, (float)bounds.Width, (float)bounds.Height), new SKColor(216, 226, 219), .8f);
                            WorksheetChartGeometry.Draw(new FixedChartDrawing(this, canvas, clip, settings.Monochrome), projection,
                                bounds.Width, bounds.Height, culture);
                        }
                        canvas.Restore();
                    }
                }
                canvas.Restore();
                DrawWorksheetPageBands(canvas, sheet.Name, settings, page + 1, scale);
                target.End();
                if (target.LastPage == _pageCount) return;
            }

            CellRange Extent()
            {
                var used = PrintableExtent(sheet, visibility, calculation, columnVisibility);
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

        private sealed class FixedChartDrawing(PageRenderer renderer, SKCanvas canvas, ChartRect pageClip, bool monochrome)
            : IWorksheetChartDrawing
        {
            public void PushClip(ChartRect bounds) { canvas.Save(); canvas.ClipRect(Rectangle(bounds)); }
            public void PopClip() => canvas.Restore();

            public void DrawLine(ChartPen pen, ChartPoint first, ChartPoint last)
            {
                using var paint = Paint(pen.Brush, pen.Thickness);
                canvas.DrawLine((float)first.X, (float)first.Y, (float)last.X, (float)last.Y, paint);
            }

            public void DrawRectangle(ChartBrush brush, ChartPen? pen, ChartRect bounds)
            {
                using var paint = Paint(brush);
                canvas.DrawRect(Rectangle(bounds), paint);
                if (pen is not { } edge) return;
                using var stroke = Paint(edge.Brush, edge.Thickness);
                canvas.DrawRect(Rectangle(bounds), stroke);
            }

            public void DrawRoundedRectangle(ChartBrush brush, ChartPen? pen, ChartRect bounds, double radiusX, double radiusY)
            {
                using var paint = Paint(brush);
                canvas.DrawRoundRect(Rectangle(bounds), (float)radiusX, (float)radiusY, paint);
                if (pen is not { } edge) return;
                using var stroke = Paint(edge.Brush, edge.Thickness);
                canvas.DrawRoundRect(Rectangle(bounds), (float)radiusX, (float)radiusY, stroke);
            }

            public void DrawEllipse(ChartBrush brush, ChartPen? pen, ChartPoint center, double radiusX, double radiusY)
            {
                using var paint = Paint(brush);
                canvas.DrawOval((float)center.X, (float)center.Y, (float)radiusX, (float)radiusY, paint);
                if (pen is not { } edge) return;
                using var stroke = Paint(edge.Brush, edge.Thickness);
                canvas.DrawOval((float)center.X, (float)center.Y, (float)radiusX, (float)radiusY, stroke);
            }

            public void DrawPolygon(IList<ChartPoint> points, ChartBrush fill)
            {
                using var path = new SKPath();
                path.MoveTo((float)points[0].X, (float)points[0].Y);
                for (int i = 1; i < points.Count; i++) path.LineTo((float)points[i].X, (float)points[i].Y);
                path.Close();
                using var paint = Paint(fill);
                canvas.DrawPath(path, paint);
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
                renderer.DrawSingle(canvas, text, (float)bounds.Left, (float)(bounds.Top + Math.Max(0, (bounds.Height - size * 1.2) / 2)),
                    (float)bounds.Width, new TextPiece("", null, (float)size, Color(brush), bold), placement);
            }

            private SKPaint Paint(ChartBrush brush, double? stroke = null) => new()
            {
                Color = Color(brush), IsAntialias = true, IsStroke = stroke.HasValue,
                StrokeWidth = (float)(stroke ?? 0)
            };

            private SKColor Color(ChartBrush brush)
            {
                var (red, green, blue) = brush.Paint switch
                {
                    WorksheetChartPaint.Ink => (23, 41, 34), WorksheetChartPaint.Muted => (92, 110, 100),
                    WorksheetChartPaint.Rule => (221, 229, 220), WorksheetChartPaint.SeriesOne => (34, 99, 73),
                    WorksheetChartPaint.SeriesTwo => (90, 112, 166), WorksheetChartPaint.SeriesThree => (172, 102, 66),
                    WorksheetChartPaint.SeriesFour => (123, 92, 146), WorksheetChartPaint.SeriesFive => (75, 123, 130),
                    _ => (157, 116, 58)
                };
                if (brush.CustomColor is { } custom && SKColor.TryParse(custom, out var color))
                    (red, green, blue) = (color.Red, color.Green, color.Blue);
                if (monochrome) red = green = blue = (299 * red + 587 * green + 114 * blue) / 1000;
                return new SKColor((byte)red, (byte)green, (byte)blue, brush.Alpha);
            }

            private static SKRect Rectangle(ChartRect rect) => SKRect.Create((float)rect.X, (float)rect.Y, (float)rect.Width, (float)rect.Height);
        }
    }
}
