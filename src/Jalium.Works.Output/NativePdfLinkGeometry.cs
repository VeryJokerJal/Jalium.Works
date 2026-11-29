using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal readonly record struct NativePdfLinkPoint(double X, double Y);

internal sealed record NativePdfPageLink(int Index, string? Label,
    ImmutableArray<ImmutableArray<NativePdfLinkPoint>> Regions, NativePdfDestination? Destination, Uri? Address);

internal static class NativePdfLinkGeometry
{
    internal const int MaximumAnnotations = 4096;
    internal const int MaximumQuads = 2048;
    internal const int MaximumPageRegions = 16_384;
    internal const int MaximumAddress = 8192;
    internal const int HiddenFlags = 1 | 2 | 32 | 256;

    internal static ImmutableArray<ImmutableArray<NativePdfLinkPoint>> Project(NativePdfBox crop, int rotation,
        NativePdfBox rectangle, ReadOnlySpan<double> quadPoints)
    {
        double width = crop.Right - crop.Left, height = crop.Top - crop.Bottom;
        if (width is <= 0 or > 1_000_000 || height is <= 0 or > 1_000_000 || !double.IsFinite(width + height) ||
            !double.IsFinite(rectangle.Left) || !double.IsFinite(rectangle.Right) ||
            !double.IsFinite(rectangle.Bottom) || !double.IsFinite(rectangle.Top) ||
            rectangle.Left >= rectangle.Right || rectangle.Bottom >= rectangle.Top)
            return [];

        var regions = ImmutableArray.CreateBuilder<ImmutableArray<NativePdfLinkPoint>>();
        if (!quadPoints.IsEmpty && quadPoints.Length % 8 == 0 && quadPoints.Length / 8 <= MaximumQuads)
        {
            bool valid = true;
            for (int index = 0; index < quadPoints.Length; index += 8)
            {
                var points = new NativePdfLinkPoint[4];
                for (int corner = 0; corner < 4; corner++)
                    points[corner] = new(quadPoints[index + 2 * corner], quadPoints[index + 2 * corner + 1]);
                if (points.Any(point => !double.IsFinite(point.X) || !double.IsFinite(point.Y) ||
                        point.X < rectangle.Left || point.X > rectangle.Right ||
                        point.Y < rectangle.Bottom || point.Y > rectangle.Top) || !OrderConvexQuad(points))
                {
                    valid = false;
                    break;
                }

                var clipped = Clip(Clip(Clip(Clip(points, crop.Left, horizontal: true, keepGreater: true),
                    crop.Right, horizontal: true, keepGreater: false), crop.Bottom, horizontal: false, keepGreater: true),
                    crop.Top, horizontal: false, keepGreater: false);
                if (clipped.Count >= 3)
                {
                    var normalized = clipped.Select(Normalize).ToImmutableArray();
                    if (Math.Abs(SignedArea(normalized)) > 0) regions.Add(normalized);
                }
            }
            if (valid) return regions.ToImmutable();
        }

        double left = Math.Max(crop.Left, rectangle.Left), right = Math.Min(crop.Right, rectangle.Right);
        double bottom = Math.Max(crop.Bottom, rectangle.Bottom), top = Math.Min(crop.Top, rectangle.Top);
        if (left >= right || bottom >= top) return [];
        ImmutableArray<NativePdfLinkPoint> fallback =
            [Normalize(new(left, bottom)), Normalize(new(right, bottom)), Normalize(new(right, top)), Normalize(new(left, top))];
        return Math.Abs(SignedArea(fallback)) > 0 ? [fallback] : [];

        NativePdfLinkPoint Normalize(NativePdfLinkPoint point)
        {
            double x = Math.Clamp((point.X - crop.Left) / width, 0, 1);
            double y = Math.Clamp((crop.Top - point.Y) / height, 0, 1);
            return rotation switch
            {
                90 => new(1 - y, x),
                180 => new(1 - x, 1 - y),
                270 => new(y, 1 - x),
                _ => new(x, y)
            };
        }
    }

    private static bool OrderConvexQuad(NativePdfLinkPoint[] points)
    {
        double x = points.Average(point => point.X), y = points.Average(point => point.Y);
        Array.Sort(points, (left, right) => Math.Atan2(left.Y - y, left.X - x).CompareTo(Math.Atan2(right.Y - y, right.X - x)));
        for (int index = 0; index < points.Length; index++)
        {
            var a = points[index];
            var b = points[(index + 1) % points.Length];
            var c = points[(index + 2) % points.Length];
            if ((b.X - a.X) * (c.Y - b.Y) - (b.Y - a.Y) * (c.X - b.X) <= 0) return false;
        }
        return true;
    }

    private static IReadOnlyList<NativePdfLinkPoint> Clip(IReadOnlyList<NativePdfLinkPoint> points,
        double edge, bool horizontal, bool keepGreater)
    {
        if (points.Count == 0) return points;
        var result = new List<NativePdfLinkPoint>(points.Count + 1);
        var previous = points[^1];
        double from = Distance(previous);
        foreach (var point in points)
        {
            double to = Distance(point);
            if ((from >= 0) != (to >= 0))
            {
                double fraction = from / (from - to);
                var crossing = horizontal
                    ? new NativePdfLinkPoint(edge, previous.Y + (point.Y - previous.Y) * fraction)
                    : new NativePdfLinkPoint(previous.X + (point.X - previous.X) * fraction, edge);
                result.Add(crossing);
            }
            if (to >= 0) result.Add(point);
            previous = point;
            from = to;
        }
        return result;

        double Distance(NativePdfLinkPoint point)
        {
            double value = (horizontal ? point.X : point.Y) - edge;
            return keepGreater ? value : -value;
        }
    }

    private static double SignedArea(IReadOnlyList<NativePdfLinkPoint> points)
    {
        var origin = points[0];
        double area = 0;
        for (int index = 1; index + 1 < points.Count; index++)
        {
            var a = points[index];
            var b = points[index + 1];
            area += (a.X - origin.X) * (b.Y - origin.Y) - (a.Y - origin.Y) * (b.X - origin.X);
        }
        return area;
    }

    internal static Uri? Address(string? value, string? baseValue = null)
    {
        if (!SafeText(value)) return null;
        if (!TextNavigation.TryBrowserAddress(value!, out var address))
        {
            if (!SafeText(baseValue) || !TextNavigation.TryBrowserAddress(baseValue!, out var root) ||
                root is null || root.Scheme is not ("http" or "https") ||
                !Uri.TryCreate(root, value, out address) || !TextNavigation.IsBrowserAddress(address))
                return null;
        }

        if (address is null) return null;
        try
        {
            if (address.Scheme is "http" or "https" && !address.Host.Equals(address.IdnHost, StringComparison.Ordinal))
                address = new UriBuilder(address) { Host = address.IdnHost }.Uri;
            string canonical = address.AbsoluteUri;
            if (canonical.Length > MaximumAddress || address.Scheme == "mailto" && HasMailHeaderBreak(canonical)) return null;
            return address;
        }
        catch (UriFormatException) { return null; }

        static bool SafeText(string? text) => text is { Length: > 0 and <= MaximumAddress } &&
            !char.IsWhiteSpace(text[0]) && !char.IsWhiteSpace(text[^1]) && !text.Contains('\\') &&
            !text.EnumerateRunes().Any(rune => Rune.IsControl(rune) || Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format);
    }

    private static bool HasMailHeaderBreak(string address)
    {
        int query = address.IndexOf('?');
        if (query < 0) return HasLineBreak(address);
        if (HasLineBreak(address.AsSpan(0, query))) return true;
        return address[(query + 1)..].Split('&').Any(field =>
            !field.StartsWith("body=", StringComparison.OrdinalIgnoreCase) && HasLineBreak(field));

        static bool HasLineBreak(ReadOnlySpan<char> field) =>
            field.Contains("%0a", StringComparison.OrdinalIgnoreCase) || field.Contains("%0d", StringComparison.OrdinalIgnoreCase);
    }

    internal static ImmutableArray<NativePdfPageLink> Order(List<NativePdfPageLink> links, string? tabOrder,
        IReadOnlyDictionary<int, int>? structure = null) => tabOrder switch
    {
        "S" when structure is { Count: > 0 } => [.. links.OrderBy(link => structure.GetValueOrDefault(link.Index, int.MaxValue))],
        "R" => [.. links.OrderBy(Top).ThenBy(Left)],
        "C" => [.. links.OrderBy(Left).ThenBy(Top)],
        _ => [.. links]
    };

    private static double Left(NativePdfPageLink link) => link.Regions.SelectMany(region => region.AsEnumerable()).Min(point => point.X);
    private static double Top(NativePdfPageLink link) => link.Regions.SelectMany(region => region.AsEnumerable()).Min(point => point.Y);

    internal static string? Label(string? text)
    {
        if (text is null) return null;
        const int maximum = 255;
        var label = new StringBuilder();
        bool gap = false;
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune) || Rune.IsControl(rune))
            {
                gap = label.Length > 0;
                continue;
            }
            if (label.Length + rune.Utf16SequenceLength + (gap ? 1 : 0) > maximum) break;
            if (gap) label.Append(' ');
            label.Append(rune.ToString());
            gap = false;
        }
        return label.Length == 0 ? null : label.ToString();
    }
}
