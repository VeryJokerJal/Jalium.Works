namespace Jalium.Works.Engine;

public sealed partial class WorksheetChartGeometry
{
    private sealed partial class AdvancedPlot
    {
        private sealed record Group(string Label, double Weight, Group[] Children, string Path);
        private static readonly ChartBrush White = new(WorksheetChartPaint.Ink) { CustomColor = "#FFFFFF" };

        internal void Hierarchy()
        {
            var groups = Groups(Enumerable.Range(0, data.Values.Length).Where(i => data.Values[i] > 0), 0);
            if (groups.Length == 0) return;
            bool radial = kind == WorksheetAdvancedChartKind.Sunburst;
            if (!radial)
            {
                Tiles(groups, 0, groups.Length, area, -1, 0);
                return;
            }
            bool legend = area.Width >= 192;
            double reserved = legend ? Math.Clamp(area.Width * .36, 85, 156) : 0;
            double radius = Math.Min(area.Width - reserved, area.Height) / 2;
            var center = new ChartPoint(area.Left + (area.Width - reserved) / 2, area.Top + area.Height / 2);
            Rings(groups, center, radius, -Math.PI / 2, 2 * Math.PI, -1, 0);
            if (!legend) return;
            int rows = Math.Max(1, (int)(area.Height / 21));
            int visible = Math.Min(rows, groups.Length);
            double x = area.Right - reserved + 10, y = area.Top + (area.Height - visible * 21) / 2;
            for (int i = 0; i < visible; i++, y += 21)
            {
                if (i == visible - 1 && groups.Length > visible)
                {
                    Text(canvas, $"另 {groups.Length - i} 组", new(x, y, reserved - 10, 21), 11, Muted);
                    break;
                }
                var group = groups[i];
                canvas.DrawEllipse(Tone(i), null, new(x + 4, y + 10.5), 4, 4);
                bool detail = reserved > 120;
                Text(canvas, group.Label, new(x + 15, y, reserved - (detail ? 73 : 25), 21), 11, Ink);
                if (detail) Text(canvas, Number(group.Weight), new(area.Right - 48, y, 48, 21), 10, Muted, alignment: WorksheetChartTextAlignment.Right);
            }
        }

        private Group[] Groups(IEnumerable<int> indices, int depth, string parent = "") =>
            indices.GroupBy(i => data.Labels[depth][i], StringComparer.Ordinal).Select(group =>
            {
                string path = depth == 0 ? group.Key : parent + " · " + group.Key;
                return new Group(group.Key, group.Sum(i => data.Values[i]),
                    depth + 1 == data.Labels.Length ? [] : Groups(group, depth + 1, path), path);
            }).OrderByDescending(item => item.Weight).ToArray();

        private void Tiles(Group[] groups, int first, int count, ChartRect rect, int tone, int depth)
        {
            if (rect.Width <= 0 || rect.Height <= 0) return;
            if (count > 1)
            {
                double total = 0;
                for (int i = first; i < first + count; i++) total += groups[i].Weight;
                int pivot = first + 1;
                double sum = groups[first].Weight;
                while (pivot < first + count - 1 && Math.Abs(sum + groups[pivot].Weight - total / 2) < Math.Abs(sum - total / 2))
                    sum += groups[pivot++].Weight;
                bool across = rect.Width >= rect.Height;
                double cut = (across ? rect.Width : rect.Height) * sum / total;
                Tiles(groups, first, pivot - first, across ? rect with { Width = cut } : rect with { Height = cut }, tone, depth);
                Tiles(groups, pivot, first + count - pivot, across ?
                    new(rect.X + cut, rect.Y, rect.Width - cut, rect.Height) :
                    new(rect.X, rect.Y + cut, rect.Width, rect.Height - cut), tone, depth);
                return;
            }
            var group = groups[first];
            if (tone < 0) tone = first;
            if (group.Children.Length != 0)
            {
                Tiles(group.Children, 0, group.Children.Length, rect, tone, depth + 1);
                return;
            }
            double gap = Math.Min(1, Math.Min(rect.Width, rect.Height) * .08);
            var tile = new ChartRect(rect.X + gap, rect.Y + gap, rect.Width - gap * 2, rect.Height - gap * 2);
            canvas.DrawRectangle(Tone(tone, (byte)(255 - (depth == 0 ? 0 : first % 3 * 12))), null, tile);
            if (tile.Width < 32 || tile.Height < 20) return;
            double mid = tile.Top + tile.Height / 2;
            bool amount = tile.Height >= 43;
            string label = tile.Width >= 12 * group.Path.Length + 8 ? group.Path : group.Label;
            Text(canvas, label, new(tile.Left + 4, mid - (amount ? 18 : 9), tile.Width - 8, 18), 11, White, true,
                WorksheetChartTextAlignment.Center);
            if (amount) Text(canvas, Number(group.Weight), new(tile.Left + 4, mid + 1, tile.Width - 8, 16), 10, White,
                alignment: WorksheetChartTextAlignment.Center);
        }

        private void Rings(Group[] groups, ChartPoint center, double radius, double start, double sweep, int tone, int depth)
        {
            double level = radius / data.Labels.Length;
            double inner = depth * level, outer = (depth + 1) * level - .7;
            if (outer <= inner) return;
            double total = groups.Sum(group => group.Weight);
            for (int i = 0; i < groups.Length; i++)
            {
                double arc = sweep * (groups[i].Weight / total);
                int color = tone < 0 ? i : tone;
                double gap = Math.Min(arc * .08, .8 / outer);
                int steps = Math.Max(1, (int)Math.Ceiling(arc * 24));
                var points = new List<ChartPoint>(2 * (steps + 1));
                for (int j = 0; j <= steps; j++) points.Add(At(outer, j));
                if (inner == 0) points.Add(center);
                else for (int j = steps; j >= 0; j--) points.Add(At(inner, j));
                canvas.DrawPolygon(points, Tone(color, (byte)(255 - depth * 38 - (depth > 0 ? i % 3 * 12 : 0))));
                if (groups[i].Children.Length > 0) Rings(groups[i].Children, center, radius, start, arc, color, depth + 1);
                if (depth > 0 && groups[i].Children.Length == 0 && level > 22)
                {
                    double distance = (inner + outer) / 2;
                    double angle = start + arc / 2;
                    double labelWidth = Math.Min(level - 5, distance * Math.Sin(Math.Min(Math.PI, arc) / 2) * 1.5);
                    if (groups[i].Label.Length * 11 <= labelWidth)
                    {
                        double x = center.X + distance * Math.Cos(angle), y = center.Y + distance * Math.Sin(angle);
                        Text(canvas, groups[i].Label, new(x - labelWidth / 2, y - 8, labelWidth, 16), 10,
                            depth == 1 ? White : Ink, true, WorksheetChartTextAlignment.Center);
                    }
                }
                start += arc;

                ChartPoint At(double distance, int step)
                {
                    double angle = start + gap / 2 + (arc - gap) * step / steps;
                    return new(center.X + distance * Math.Cos(angle), center.Y + distance * Math.Sin(angle));
                }
            }
        }
    }
}
