using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private sealed record NativeGridVisibility(WorksheetRowVisibility Rows, WorksheetColumnVisibility Columns);

    private static NativeGridVisibility ReadNativeGridVisibility(XElement sheetXml, XElement data, Worksheet sheet)
    {
        var rows = data.Elements(data.Name.Namespace + "row").Where(row => Flag(row, "hidden"))
            .Select(row => Integer(Attr(row, "r")) - 1).ToImmutableArray();
        var columns = new SortedSet<int>();
        foreach (var column in NativeWorksheetColumns(sheetXml))
        {
            if (!Flag(column, "hidden") && Number(Attr(column, "width"), -1) != 0) continue;
            int first = Math.Max(1, Integer(Attr(column, "min"))), last = Math.Min(CellAddress.ColumnCount, Integer(Attr(column, "max")));
            for (int position = first; position <= last; position++) columns.Add(position - 1);
        }
        return new(new WorksheetRowVisibility([], rows, true),
            WorksheetColumnVisibility.For(sheet with { ManuallyHiddenColumns = [.. columns], Outline = null }));
    }

    private static (int Digit, double DefaultWidth) NativeDrawingColumnMetrics(XElement sheet, IReadOnlyList<XElement> anchors,
        Worksheet original, WorksheetColumnVisibility visibility)
    {
        var format = Child(sheet, "sheetFormatPr");
        double explicitWidth = Number(Attr(format, "defaultColWidth"), -1);
        int characters = Math.Clamp(Integer(Attr(format, "baseColWidth"), 8), 1, 256);
        double DefaultWidth(int digit) => explicitWidth is > 0 and <= 256 ? WorksheetGridLayout.WidthInPixels(explicitWidth, digit) :
            Math.Ceiling((characters * digit + 5) / 8d) * 8;

        // Physical transforms and source markers constrain the source font's digit width even on a host without that font.
        var hints = new List<(int First, int Last, double Pixels)>();
        foreach (var node in anchors.Take(64))
        {
            if (!TryReadChartAnchor(node, out var anchor) || anchor.To is not { } end ||
                anchor.Behavior == WorksheetChartAnchorBehavior.MoveAndResize)
                continue;
            var shape = node.Elements().FirstOrDefault(element => element.Name.LocalName is "sp" or "pic" or "cxnSp" or "grpSp" or "graphicFrame");
            var transform = Child(Child(shape, "spPr") ?? Child(shape, "grpSpPr") ?? shape, "xfrm");
            if (!TryLong(Attr(Child(transform, "ext"), "cx"), out long width) || width <= 0) continue;
            if (anchor.Behavior == WorksheetChartAnchorBehavior.Fixed && TryLong(Attr(Child(transform, "off"), "x"), out long x))
            {
                hints.Add((0, anchor.From.Cell.Column, ToPixels(x - anchor.From.ColumnOffset)));
                hints.Add((0, end.Cell.Column, ToPixels(x + width - end.ColumnOffset)));
            }
            else
                hints.Add((anchor.From.Cell.Column, end.Cell.Column, ToPixels(width + anchor.From.ColumnOffset - end.ColumnOffset)));
        }

        const int fallback = 7;
        if (hints.Count == 0) return (fallback, DefaultWidth(fallback));
        int last = hints.Max(hint => Math.Max(hint.First, hint.Last));
        var widths = new double?[last];
        foreach (var (column, width) in original.ColumnWidths)
            if (column < last) widths[column] = width;
        var visible = Enumerable.Range(0, last).Select(visibility.IsVisible).ToArray();
        var before = new double[last + 1];
        int best = fallback;
        double error = double.MaxValue;
        for (int digit = 1; digit <= 64; digit++)
        {
            double fallbackWidth = DefaultWidth(digit);
            for (int i = 0; i < last; i++)
                before[i + 1] = before[i] + (visible[i] ? widths[i] is { } width ? WorksheetGridLayout.WidthInPixels(width, digit) : fallbackWidth : 0);
            double candidate = hints.Sum(hint => Math.Abs(before[hint.Last] - before[hint.First] - hint.Pixels));
            if (candidate < error || candidate == error && Math.Abs(digit - fallback) < Math.Abs(best - fallback))
            {
                error = candidate;
                best = digit;
            }
        }
        if (error > hints.Count * 2) best = fallback;
        return (best, DefaultWidth(best));

        static double ToPixels(long emus) => emus / WorksheetGridLayout.EmusPerPixel;
    }
}
