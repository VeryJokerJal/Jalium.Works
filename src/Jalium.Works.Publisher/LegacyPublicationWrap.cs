using Jalium.Works.Engine;

namespace Jalium.Works.Publisher;

internal sealed partial class LegacyPublicationReader
{
    // Split a straight text frame at visible picture and caption edges. Keep one continuous reading column.
    private List<LogicalBounds> TextAreas(SourcePage page, int id, LogicalBounds box)
    {
        double x0 = box.X, x1 = box.X + box.Width, y0 = box.Y, y1 = box.Y + box.Height;
        var exclusions = new List<LogicalBounds>();
        var stops = new SortedSet<double> { y0, y1 };
        int start = Array.IndexOf(page.Objects, id);
        for (int i = start + 1; i < page.Objects.Length; i++)
        {
            int next = page.Objects[i];
            if (!_shapes.TryGetValue(next, out var other) || other is not { Hidden: false, Box: { } b } ||
                other.Rotation != 0 || !_layout!.Objects.TryGetValue(next, out var item) ||
                item.Kind is not (1 or 0x20) || item.Parent != page.Id) continue;
            if (other.Picture <= 0 && (item.Story is null || b.Width * b.Height >= box.Width * box.Height)) continue;
            double left = Math.Max(x0, b.X), top = Math.Max(y0, b.Y);
            double right = Math.Min(x1, b.X + b.Width), bottom = Math.Min(y1, b.Y + b.Height);
            if (right - left < 3 || bottom - top < 3) continue;
            if (exclusions.Count == 32) return [];
            top = Math.Max(y0, top - 3);
            bottom = Math.Min(y1, bottom + 3);
            stops.Add(top);
            stops.Add(bottom);
            exclusions.Add(new(left - 4, top, right - left + 8, bottom - top));
        }
        if (exclusions.Count == 0) return [box];

        var zones = new List<LogicalBounds>();
        var bands = stops.ToArray();
        exclusions.Sort((a, b) => a.X.CompareTo(b.X));
        for (int i = 1; i < bands.Length; i++)
        {
            double y = bands[i - 1], end = bands[i], cursor = x0, left = x0, width = 0;
            foreach (var exclusion in exclusions)
            {
                if (exclusion.Y >= end || exclusion.Y + exclusion.Height <= y + .001) continue;
                if (exclusion.X - cursor > width) (left, width) = (cursor, exclusion.X - cursor);
                cursor = Math.Max(cursor, exclusion.X + exclusion.Width);
            }
            if (x1 - cursor > width) (left, width) = (cursor, x1 - cursor);
            if (width < 25) continue;
            if (zones.Count > 0)
            {
                var last = zones[^1];
                double a = Math.Max(last.X, left), b = Math.Min(last.X + last.Width, left + width);
                if (Math.Abs(last.Y + last.Height - y) < .01 && b - a >= Math.Max(width, last.Width) * .9)
                {
                    zones[^1] = new(a, last.Y, b - a, end - last.Y);
                    continue;
                }
            }
            zones.Add(new(left, y, width, end - y));
        }
        return zones;
    }

    private static List<SlideObject>? FitText(string label, string text, ArtShape art, LogicalBounds box,
        List<LogicalBounds> areas, Func<SlideObject, bool> overflows, int? linkedSize = null)
    {
        if (box.Width < 1 || box.Height < 1 || areas.Count == 0) return null;
        bool wrapped = areas.Count > 1 || areas[0] != box;
        int point = linkedSize ?? Math.Clamp((int)(box.Height * .65), 7, text.Length <= 35 ? 20 : 11);
        var template = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, box, text, point,
            Ink(art.Fill), wrapped ? null : art.Fill, Rotation: art.Rotation)
        {
            Name = label,
            TextBox = new(Fit: SlideTextFit.None, LineSpacingPoints: linkedSize == 7 ? 8.5 : null)
        };
        for (; point >= (linkedSize ?? 7); point--)
        {
            int cursor = 0;
            var parts = new List<SlideObject>();
            for (int i = 0; i < areas.Count && cursor < text.Length; i++)
            {
                if (areas[i].Height < point) continue;
                var item = template with { Id = Guid.NewGuid(), Bounds = areas[i], PointSize = point, Text = text[cursor..] };
                if (overflows(item))
                {
                    if (linkedSize is null && i == areas.Count - 1) break;
                    int count = PublisherSdk.FitPrefix(item, overflows);
                    if (count == 0) continue;
                    item = item with { Text = item.Text[..count] };
                }
                parts.Add(item with { Name = wrapped ? $"{label} · {parts.Count + 1}" : label });
                cursor += item.Text.Length;
            }
            if (cursor != text.Length && linkedSize is null) continue;
            if (wrapped && art.Fill is { } fill)
                parts.Insert(0, new(Guid.NewGuid(), SlideObjectKind.Rectangle, box, Fill: fill)
                    { Name = label + " · 底色", IsDecorative = true });
            return parts;
        }
        return null;
    }
}
