namespace Jalium.Works.Engine;

public sealed partial class WorksheetChartGeometry
{
    private sealed record ChartTableLayout(WorksheetChartTableView View, WorksheetChartDataTable Options, ChartRect Bounds,
        double Heading, double Column, double Row, bool Aligned);

    private ChartTableLayout? ArrangeDataTable(WorksheetChartProjection projection, WorksheetChartDataTable options,
        double leftGutter, double gutter, ref ChartRect plot)
    {
        var table = projection.GetDataTable(culture);
        if (table.SeriesCount == 0 || table.CategoryCount == 0) return null;
        // With a uniform category axis the table headers replace the axis labels. Numeric dates and
        // horizontal bars keep their own ticks because their points do not correspond to equal columns.
        bool align = !projection.Chart.DateAxis && projection.Chart.Kind != WorksheetChartKind.Bar;
        double start = leftGutter + 9, end = align ? plot.Right : ActualWidth - gutter + leftGutter - 9;
        double nameWidth = projection.Series.Max(s => TableTextWidth(s.Name)) + (options.ShowLegendKeys ? 23 : 10);
        double heading = Math.Clamp(nameWidth, 49, Math.Max(49, Math.Min(134, (end - start) * .31)));
        if (align) heading = Math.Max(heading, plot.Left - start);
        double width = (end - start - heading) / table.CategoryCount;
        double bottom = plot.Bottom + 17;
        double gap = align ? 4 : 23;
        double available = bottom - plot.Top - gap - 56;
        double height = Math.Min(20, Math.Floor(available / (table.SeriesCount + 1)));
        if (height < 14 || width < 32)
        {
            // Never present a subset of categories as the complete table, or overwrite the graph.
            var summary = new ChartRect(start, bottom - 18, Math.Max(1, ActualWidth - gutter - 18), 18);
            plot = plot with { Height = Math.Max(1, summary.Top - 23 - plot.Top) };
            return new(table, options, summary, 0, 0, 0, false);
        }
        var bounds = new ChartRect(start, bottom - height * (table.SeriesCount + 1), end - start, height * (table.SeriesCount + 1));
        double left = align ? start + heading : plot.Left;
        plot = new ChartRect(left, plot.Top, plot.Right - left, bounds.Top - gap - plot.Top);
        return new(table, options, bounds, heading, width, height, align);
    }

    private void DrawDataTable(IWorksheetChartDrawing context, WorksheetChart chart, ChartBrush[] palette, ChartTableLayout layout)
    {
        var (view, options, box, heading, column, row, _) = layout;
        if (row == 0)
        {
            Text(context, $"数据表 · {view.SeriesCount} 个系列 × {view.CategoryCount} 个类别，放大图表查看",
                box, 10, Muted, alignment: WorksheetChartTextAlignment.Center);
            return;
        }
        var grid = new ChartPen(Rule, .8);
        context.DrawRectangle(Rule with { Alpha = 84 }, null, new(box.Left, box.Top, box.Width, row));
        if (options.Outline)
        {
            Horizontal(box.Top);
            Horizontal(box.Bottom);
            Vertical(box.Left);
            Vertical(box.Right);
        }
        for (int i = 0; i < view.CategoryCount; i++)
        {
            double x = box.Left + heading + i * column;
            if (options.VerticalBorders) Vertical(x);
            Cell(view.Category(i), x, box.Top, header: true);
        }
        for (int s = 0; s < view.SeriesCount; s++)
        {
            double top = box.Top + (s + 1) * row;
            if (options.HorizontalBorders) Horizontal(top);
            if (options.ShowLegendKeys)
            {
                var color = SeriesBrush(chart, palette, s);
                double middle = top + row / 2;
                if ((chart.Series[s].Combo?.Kind ?? chart.Kind) == WorksheetChartKind.Line)
                {
                    context.DrawLine(new(color, 1.5), new(box.Left + 4, middle), new(box.Left + 15, middle));
                    context.DrawEllipse(color, null, new(box.Left + 9.5, middle), 2.4, 2.4);
                }
                else context.DrawRoundedRectangle(color, null, new(box.Left + 5, middle - 3.5, 7, 7), 1.5, 1.5);
            }
            double inset = options.ShowLegendKeys ? 18 : 5;
            Text(context, view.SeriesName(s), new(box.Left + inset, top, heading - inset - 3, row), 9, Ink, bold: true);
            for (int i = 0; i < view.CategoryCount; i++)
                Cell(view.Value(s, i), box.Left + heading + i * column, top, header: false);
        }

        void Horizontal(double y) => context.DrawLine(grid, new(box.Left, y), new(box.Right, y));
        void Vertical(double x) => context.DrawLine(grid, new(x, box.Top), new(x, box.Bottom));
        void Cell(string value, double x, double y, bool header)
        {
            if (value.Length == 0) return;
            double estimate = TableTextWidth(value);
            double size = estimate > column - 4 ? 8 : 9;
            // A clipped number could silently change its magnitude. Use spreadsheet overflow notation.
            if (!header && estimate * size / 9 > column - 3) value = "###";
            Text(context, value, new(x + 1.5, y, column - 3, row), size, header ? Muted : Ink,
                bold: header, alignment: WorksheetChartTextAlignment.Center);
        }
    }

    // Approximate advances at 9 logical pixels. Punctuation and spaces in "34.00 %" are
    // much narrower than digits, while percentage signs and CJK characters are wider.
    private static double TableTextWidth(string value) => value.Take(128).Sum(c => c switch
    {
        ' ' or '.' or ',' or ':' or '\u00A0' or '\u202F' => 2.6,
        >= '0' and <= '9' => 5.2,
        '%' => 8,
        _ => char.IsAscii(c) ? 5.6 : 9.5
    });
}
