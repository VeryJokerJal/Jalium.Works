using System.Globalization;
using Kind = Jalium.Works.Engine.WorksheetAdvancedChartKind;
using Align = Jalium.Works.Engine.WorksheetChartTextAlignment;

namespace Jalium.Works.Engine;

public sealed partial class WorksheetChartGeometry
{
    /// <summary>Renders a retained chart's preview. A missing decoder falls back to cached values, never a replacement object.</summary>
    public static void DrawAdvanced(IWorksheetChartDrawing context, WorksheetAdvancedChart chart, double width, double height,
        Func<RasterAsset, ChartRect, bool>? drawImage = null, CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(chart);
        if (!double.IsFinite(width) || !double.IsFinite(height) || width < 1 || height < 1) return;
        context.PushClip(new(0, 0, width, height));
        try
        {
            if (chart.Picture is { } picture && drawImage is not null)
            {
                double scale = Math.Min(width / picture.PixelWidth, height / picture.PixelHeight);
                double w = picture.PixelWidth * scale, h = picture.PixelHeight * scale;
                if (drawImage(picture, new((width - w) / 2, (height - h) / 2, w, h))) return;
            }
            if (width < 120 || height < 96) return;
            bool compact = width < 320 || height < 185;
            double inset = compact ? 10 : 16;
            bool hasKind = width >= 238;
            double caption = hasKind ? 110 : 0;
            Text(context, chart.Title, new(inset, 7, width - inset * 2 - caption, 24),
                compact ? 13 : 15, Ink, bold: true);
            if (hasKind) Text(context, chart.Profile.Name + (chart.Data is null ? " · 已保留" : " · 快照"),
                new(width - inset - caption, 8, caption, 22), 11, Muted, alignment: Align.Right);
            var area = new ChartRect(inset, 38, width - inset * 2, height - 38 - inset);
            if (chart.Data is not { } data)
            {
                context.DrawRoundedRectangle(new(WorksheetChartPaint.Rule, 60), null, area, 6, 6);
                Text(context, "原始图表已保留", new(area.Left, area.Top + area.Height / 2 - 20, area.Width, 20), 13, Ink, true, Align.Center);
                Text(context, "无可用预览", new(area.Left, area.Top + area.Height / 2 + 2, area.Width, 18), 11, Muted, alignment: Align.Center);
                return;
            }
            var plot = new AdvancedPlot(context, data, chart.Kind, area, culture ?? CultureInfo.CurrentCulture);
            switch (chart.Kind)
            {
                case Kind.Funnel: plot.Funnel(); break;
                case Kind.Treemap or Kind.Sunburst: plot.Hierarchy(); break;
                default: plot.Cartesian(); break;
            }
        }
        finally { context.PopClip(); }
    }

    private sealed partial class AdvancedPlot(IWorksheetChartDrawing canvas, AdvancedChartData data, Kind kind,
        ChartRect area, CultureInfo culture)
    {
        private static ChartBrush Tone(int index, byte alpha = 255) =>
            new((WorksheetChartPaint)((int)WorksheetChartPaint.SeriesOne + index % 6), alpha);
        private string Number(double value) => value.ToString("G4", culture);
        private void Stroke(double x, double y, double endX, double endY, ChartBrush brush, double thickness = 1) =>
            canvas.DrawLine(new(brush, thickness), new(x, y), new(endX, endY));

        internal void Cartesian()
        {
            bool pareto = kind == Kind.Pareto;
            bool waterfall = kind == Kind.Waterfall;
            bool box = kind == Kind.BoxAndWhisker;
            bool stock = kind == Kind.Stock;
            int n = data.Values.Length;
            var start = new double[n];
            var end = data.Values;
            double min = 0, max = 0;
            if (waterfall)
            {
                end = new double[n];
                for (int i = 0; i < n; i++)
                {
                    if (i > 0 && !data.Totals[i]) start[i] = end[i - 1];
                    end[i] = start[i] + data.Values[i];
                }
            }
            if (stock || box)
            {
                min = stock ? data.Quotes[^2].Min() : data.Boxes.Min(item => Math.Min(item.Low, item.Outliers.DefaultIfEmpty(item.Low).Min()));
                max = stock ? data.Quotes[^3].Max() : data.Boxes.Max(item => Math.Max(item.High, item.Outliers.DefaultIfEmpty(item.High).Max()));
                double pad = max == min ? Math.Max(1, Math.Abs(max) * .05) : (max - min) * .07;
                min -= pad;
                max += pad;
            }
            else
            {
                min = Math.Min(min, end.Min());
                max = Math.Max(max, end.Max());
                if (max == min) max = 1;
            }
            double left = area.Left + (area.Width < 185 ? 28 : 48);
            double right = area.Right - (pareto ? 34 : 2);
            double top = area.Top + 6, bottom = area.Bottom - 22;
            if (right - left < 16 || bottom - top < 12) return;
            double span = bottom - top;
            double step = (right - left) / n;
            double barWidth = kind == Kind.Histogram ? step * .98 : Math.Min(68, step * .64);
            var axis = ChartNumericAxis.Create([min, max], null, includeZero: !stock && !box, decimalTicks: true);
            double Y(double value)
            {
                var p = axis.Project(value);
                return bottom - (double.IsFinite(p) ? Math.Clamp(p, 0, 1) : (value - min) / (max - min)) * span;
            }
            double lastY = double.PositiveInfinity;
            foreach (var tick in axis.MajorTicks)
            {
                double y = bottom - span * tick.Position;
                if (!double.IsFinite(y) || lastY - y < 17) continue;
                Stroke(left, y, right, y, Rule);
                Text(canvas, Number(tick.Value), new(area.Left, y - 8, left - area.Left - 6, 16),
                    10, Muted, alignment: Align.Right);
                lastY = y;
            }
            if (pareto)
            {
                int intervals = span >= 136 ? 4 : span >= 65 ? 2 : 1;
                for (int i = 0; i <= intervals; i++)
                {
                    double p = (double)i / intervals;
                    Text(canvas, $"{p * 100:0}%", new(right + 5, bottom - span * p - 8, 30, 16), 10, Tone(2));
                }
            }
            if (min <= 0 && max >= 0) Stroke(left, Y(0), right, Y(0), Muted, 1.1);
            int skip = Math.Max(1, (int)Math.Ceiling((kind == Kind.Histogram ? 68 : 43) / step));
            for (int i = 0; i < n; i++)
            {
                double center = left + step * (i + .5);
                double x = center - barWidth / 2;
                if (stock) Candle(i, center, barWidth, Y);
                else if (box) Box(data.Boxes[i], center, barWidth, Y, Tone(i));
                else
                {
                    double from = Y(start[i]), to = Y(end[i]);
                    int tone = waterfall && data.Totals[i] ? 1 : data.Values[i] < 0 ? 2 : 0;
                    if (waterfall && i > 0 && !data.Totals[i])
                        Stroke(center - step + barWidth / 2, from, x, from, Muted);
                    if (from != to)
                        canvas.DrawRectangle(Tone(tone), null, new(x, Math.Min(from, to), barWidth, Math.Abs(to - from)));
                }
                if (i % skip != 0) continue;
                double labelWidth = Math.Min(step * skip - 2, (right - left));
                double labelLeft = Math.Clamp(center - labelWidth / 2, left, Math.Max(left, right - labelWidth));
                Text(canvas, data.Label(i), new(labelLeft, bottom + 5, labelWidth, 17), 10.5, Muted, alignment: Align.Center);
            }
            if (!pareto) return;
            for (int i = 0; i < n; i++)
            {
                var dot = new ChartPoint(left + step * (i + .5), bottom - data.Cumulative[i] * span);
                if (i != 0) Stroke(dot.X - step, bottom - data.Cumulative[i - 1] * span, dot.X, dot.Y, Tone(2), 2);
                canvas.DrawEllipse(Tone(2), null, dot, 2.6, 2.6);
            }
        }

        private void Candle(int i, double x, double width, Func<double, double> y)
        {
            var prices = data.Quotes;
            double close = y(prices[^1][i]);
            Stroke(x, y(prices[^3][i]), x, y(prices[^2][i]), Ink, 1.25);
            if (prices.Length == 3)
            {
                Stroke(x - width * .29, close, x + width * .29, close, Tone(0), 2);
                return;
            }
            double open = y(prices[0][i]);
            var color = Tone(close <= open ? 0 : 2);
            if (open == close) Stroke(x - width / 2, close, x + width / 2, close, color, 2);
            else canvas.DrawRectangle(color, null, new(x - width / 2, Math.Min(open, close), width, Math.Abs(open - close)));
        }

        private void Box(BoxSummary item, double x, double width, Func<double, double> y, ChartBrush color)
        {
            foreach (var value in new[] { item.Low, item.High })
                Stroke(x - width / 4, y(value), x + width / 4, y(value), color);
            Stroke(x, y(item.Low), x, y(item.Q1), color);
            Stroke(x, y(item.High), x, y(item.Q3), color);
            double left = x - width / 2;
            canvas.DrawRectangle(color with { Alpha = 48 }, new(color, 1.25), new(left, y(item.Q3), width, Math.Max(1, y(item.Q1) - y(item.Q3))));
            Stroke(left, y(item.Median), left + width, y(item.Median), color, 2);
            foreach (double outlier in item.Outliers) canvas.DrawEllipse(color, null, new(x, y(outlier)), 2, 2);
        }

        internal void Funnel()
        {
            double line = area.Height / data.Values.Length;
            double max = data.Values.Max();
            double names = Math.Min(100, area.Width * .22), numbers = Math.Min(72, area.Width * .20);
            double center = area.Left + names + (area.Width - names - numbers) / 2;
            int skip = Math.Max(1, (int)Math.Ceiling(17 / line));
            for (int i = 0; i < data.Values.Length; i++)
            {
                double w = (area.Width - names - numbers) * (data.Values[i] / max);
                double h = line - Math.Min(4, line * .16);
                double y = area.Top + line * (i + .5);
                if (w > 0) canvas.DrawRectangle(Tone(0, (byte)(255 - i * 112 / data.Values.Length)), null,
                    new(center - w / 2, y - h / 2, w, h));
                if (i % skip != 0) continue;
                Text(canvas, data.Label(i), new(area.Left, y - 9, names - 6, 18), 11, Ink);
                Text(canvas, Number(data.Values[i]), new(area.Right - numbers + 4, y - 9, numbers - 4, 18), 11, Ink, true, Align.Right);
            }
        }
    }
}
