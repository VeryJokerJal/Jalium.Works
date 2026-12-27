using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

public static partial class WorksheetAdvancedCharts
{
    private static AdvancedChartData? ReadData(XElement space, WorksheetAdvancedChartKind kind, XElement[] series)
    {
        if (kind == WorksheetAdvancedChartKind.Stock) return series.Length == 1 ? ReadQuotes(series[0]) : null;
        if (series.Length == 0 || series.Length > MaxSeries ||
            series.Any(node => (string?)node.Attribute("hidden") is "1" or "true")) return null;
        var source = space.Element(Cx + "chartData")?.Elements(Cx + "data").Take(MaxSeries + 1).ToArray();
        if (source is null || source.Length > MaxSeries) return null;
        if (kind == WorksheetAdvancedChartKind.Pareto)
        {
            if (series.Length == 2 && (string?)series[0].Attribute("layoutId") == "clusteredColumn" &&
                (string?)series[1].Attribute("layoutId") == "paretoLine" &&
                (string?)series[1].Attribute("ownerIdx") is null or "0") series = [series[0]];
            else if (series.Length != 1) return null;
        }
        if (series.Length > 1 && kind != WorksheetAdvancedChartKind.BoxAndWhisker) return null;
        var boxes = new List<BoxSummary>();
        var names = new List<string>();
        int remaining = MaxPoints;
        foreach (var group in series)
        {
            if (kind == WorksheetAdvancedChartKind.BoxAndWhisker && (string?)group.Attribute("layoutId") != "boxWhisker") return null;
            string? id = (string?)group.Element(Cx + "dataId")?.Attribute("val");
            if (id is null) return null;
            var matched = source.Where(item => (string?)item.Attribute("id") == id).ToArray();
            if (matched.Length != 1) return null;
            var numeric = matched[0].Elements(Cx + "numDim").Where(dim => (string?)dim.Attribute("type") == "val")
                .SelectMany(dim => dim.Elements(Cx + "lvl")).Take(2).ToArray();
            if (numeric.Length != 1 || Numbers(numeric[0], Cx, remaining) is not { } numbers) return null;
            remaining -= numbers.Length;
            var layout = group.Element(Cx + "layoutPr");
            var labelLevels = matched[0].Elements(Cx + "strDim").Where(dim => (string?)dim.Attribute("type") == "cat")
                .SelectMany(dim => dim.Elements(Cx + "lvl")).Take(5).ToArray();
            if (labelLevels.Length > 4) return null;
            var labels = new string[labelLevels.Length][];
            for (int level = 0; level < labels.Length; level++)
            {
                if (Strings(labelLevels[level], Cx, numbers.Length) is not { } namesAtLevel) return null;
                labels[labels.Length - level - 1] = namesAtLevel;
            }
            switch (kind)
            {
                case WorksheetAdvancedChartKind.BoxAndWhisker:
                    bool inclusive = (string?)layout?.Element(Cx + "statistics")?.Attribute("quartileMethod") == "inclusive";
                    string? caption = group.Element(Cx + "tx")?.Element(Cx + "txData")?.Element(Cx + "v")?.Value ??
                        (string?)numeric[0].Attribute("name");
                    if (labels.Length > 1) return null;
                    if (labels.Length == 0)
                    {
                        if (numbers.Length < 2) return null;
                        boxes.Add(Summary(numbers, inclusive));
                        names.Add(string.IsNullOrWhiteSpace(caption) ? $"系列 {boxes.Count}" : Short(caption, 128));
                    }
                    else
                    {
                        foreach (var category in Enumerable.Range(0, numbers.Length).GroupBy(i => labels[0][i]))
                        {
                            if (boxes.Count >= MaxCategories || category.Count() < 2) return null;
                            boxes.Add(Summary(category.Select(i => numbers[i]).ToArray(), inclusive));
                            names.Add(category.Key);
                        }
                    }
                    break;
                case WorksheetAdvancedChartKind.Histogram:
                case WorksheetAdvancedChartKind.Pareto:
                    return Frequencies(numbers, labels, layout, kind == WorksheetAdvancedChartKind.Pareto);
                case WorksheetAdvancedChartKind.Waterfall:
                    if (numbers.Length > MaxCategories || labels.Length > 1) return null;
                    var totals = new bool[numbers.Length];
                    foreach (var node in layout?.Element(Cx + "subtotals")?.Elements(Cx + "idx") ?? [])
                    {
                        if (!Index(node.Attribute("val")?.Value, numbers.Length, out int index)) return null;
                        totals[index] = true;
                    }
                    return new(numbers, labels) { Totals = totals };
                case WorksheetAdvancedChartKind.Treemap:
                case WorksheetAdvancedChartKind.Sunburst:
                case WorksheetAdvancedChartKind.Funnel:
                    if (numbers.Length > MaxCategories || numbers.Any(value => value < 0) || numbers.Max() == 0 ||
                        (kind == WorksheetAdvancedChartKind.Funnel ? labels.Length > 1 : labels.Length == 0)) return null;
                    return new(numbers, labels);
                default:
                    return null;
            }
        }
        return boxes.Count is > 0 and <= MaxCategories ? new(boxes.Select(item => item.Median).ToArray(), [names.ToArray()])
            { Boxes = boxes.ToArray() } : null;
    }

    private static bool Index(string? raw, int count, out int index) =>
        int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out index) && index >= 0 && index < count;

    // A gap or duplicate invalidates the projection. Never pair a value with a different category.
    private static string[]? Points(XElement level, XNamespace ns, int limit)
    {
        string? countText = ns == Cx ? (string?)level.Attribute("ptCount") : (string?)level.Element(C + "ptCount")?.Attribute("val");
        if (!Index(countText, limit + 1, out int count) || count == 0) return null;
        var result = new string[count];
        int seen = 0;
        foreach (var point in level.Elements(ns + "pt"))
        {
            if (!Index((string?)point.Attribute("idx"), count, out int i) || result[i] is not null) return null;
            var value = ns == Cx ? point : point.Element(C + "v");
            if (value is null || value.HasElements || string.IsNullOrWhiteSpace(value.Value) || value.Value.Length > 512) return null;
            result[i] = value.Value;
            seen++;
        }
        return seen == count ? result : null;
    }

    private static string[]? Strings(XElement level, XNamespace ns, int count) =>
        Points(level, ns, count) is { } labels && labels.Length == count ? labels : null;

    private static double[]? Numbers(XElement level, XNamespace ns, int limit)
    {
        if (Points(level, ns, limit) is not { } points) return null;
        var values = new double[points.Length];
        for (int i = 0; i < values.Length; i++)
            if (!double.TryParse(points[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]) ||
                !Finite(values[i])) return null;
        return values;
    }

    private static bool Finite(double number) => double.IsFinite(number) && Math.Abs(number) <= 1e100 &&
        (number == 0 || Math.Abs(number) >= 1e-100);

    private static AdvancedChartData? ReadQuotes(XElement group)
    {
        var series = group.Elements(C + "ser").Take(5).ToArray();
        if (series.Length is not (3 or 4)) return null;
        var quotes = new double[series.Length][];
        string[]? labels = null;
        for (int i = 0; i < series.Length; i++)
        {
            var level = series[i].Element(C + "val")?.Descendants()
                .FirstOrDefault(node => node.Name == C + "numLit" || node.Name == C + "numCache");
            if (level is null || Numbers(level, C, MaxCategories) is not { } values ||
                i > 0 && values.Length != quotes[0].Length) return null;
            quotes[i] = values;
            if (series[i].Element(C + "cat") is not { } categories) continue;
            var text = categories.Descendants().FirstOrDefault(node => node.Name.Namespace == C &&
                node.Name.LocalName is "strLit" or "strCache" or "numLit" or "numCache");
            if (text is null || Strings(text, C, values.Length) is not { } names ||
                labels is not null && !labels.SequenceEqual(names)) return null;
            labels = names;
        }
        for (int i = 0; i < quotes[0].Length; i++)
        {
            double high = quotes[^3][i], low = quotes[^2][i];
            if (quotes.Any(items => items[i] < low || items[i] > high)) return null;
        }
        return new(quotes[^1], labels is null ? [] : [labels]) { Quotes = quotes };
    }

    private static BoxSummary Summary(double[] values, bool inclusive)
    {
        Array.Sort(values);
        int half = (values.Length + (inclusive ? 1 : 0)) / 2;
        double lower = Median(0, half), upper = Median(values.Length - half, half);
        double fence = 1.5 * (upper - lower);
        int left = Array.FindIndex(values, value => value >= lower - fence);
        int right = Array.FindLastIndex(values, value => value <= upper + fence);
        return new(values[left], lower, Median(0, values.Length), upper, values[right],
            [.. values.AsSpan(0, left), .. values.AsSpan(right + 1)]);

        double Median(int start, int length) => (values[start + (length - 1) / 2] + values[start + length / 2]) / 2;
    }

    private static AdvancedChartData? Frequencies(double[] values, string[][] labels, XElement? layout, bool pareto)
    {
        if (labels.Length > 1) return null;
        var binning = layout?.Element(Cx + "binning");
        string[] names;
        double[] counts;
        if (labels.Length == 1 && binning is null)
        {
            var groups = Enumerable.Range(0, values.Length).GroupBy(i => labels[0][i])
                .Select(group => (group.Key, Amount: group.Sum(i => values[i]))).ToArray();
            if (groups.Length > MaxCategories || values.Any(value => value < 0)) return null;
            counts = groups.Select(group => group.Amount).ToArray();
            names = groups.Select(group => group.Key).ToArray();
        }
        else
        {
            if (binning?.Attributes().Any(attribute => attribute.Name.LocalName is "underflow" or "overflow" && attribute.Value != "auto") == true)
                return null;
            double min = values.Min(), max = values.Max();
            bool leftClosed = (string?)binning?.Attribute("intervalClosed") == "l";
            int count = Math.Clamp((int)Math.Ceiling(Math.Sqrt(values.Length)), 1, 32);
            if (binning?.Element(Cx + "binCount") is { } requested &&
                (!Index(requested.Value, MaxCategories + 1, out count) || count < 1)) return null;
            if (min == max) count = 1;
            double width = (max - min) / count;
            if (binning?.Element(Cx + "binSize") is { } size)
            {
                if (!double.TryParse(size.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out width) ||
                    !Finite(width) || width <= 0 || (max - min) / width > MaxCategories) return null;
                count = Math.Max(1, (int)Math.Ceiling((max - min) / width));
            }
            counts = new double[count];
            names = new string[count];
            for (int i = 0; i < count; i++)
            {
                double start = min + i * width, end = min + (i + 1) * width;
                string lo = i == 0 || leftClosed ? "[" : "(", hi = i == count - 1 || !leftClosed ? "]" : ")";
                if (i > 0 && start <= min || count > 1 && end <= start) return null;
                names[i] = min == max ? min.ToString("G5", CultureInfo.InvariantCulture) :
                    FormattableString.Invariant($"{lo}{start:G5}, {end:G5}{hi}");
            }
            foreach (var value in values)
            {
                int bin = 0;
                while (bin < count - 1 && (leftClosed ? value >= min + (bin + 1) * width : value > min + (bin + 1) * width)) bin++;
                counts[bin]++;
            }
        }
        double total = counts.Sum();
        if (total <= 0) return null;
        if (!pareto) return new(counts, [names]);
        var sorted = Enumerable.Range(0, counts.Length).OrderByDescending(i => counts[i]).ToArray();
        var cumulative = new double[counts.Length];
        double running = 0;
        for (int i = 0; i < sorted.Length; i++) cumulative[i] = (running += counts[sorted[i]]) / total;
        cumulative[^1] = 1;
        return new(sorted.Select(i => counts[i]).ToArray(), [sorted.Select(i => names[i]).ToArray()]) { Cumulative = cumulative };
    }
}
