using System.Collections.Immutable;
using System.Numerics;

namespace Jalium.Works.Engine;

internal readonly record struct WorksheetIconPolygon(string Color, ImmutableArray<Vector2> Points);

internal static class WorksheetIconArtwork
{
    private const string Red = "#B73D41";
    private const string Amber = "#946314";
    private const string Green = "#226D51";
    private const string Slate = "#506565";
    private const string Light = "#B8C8C3";
    private const string Dark = "#374B50";
    private const string Gold = "#A8711C";

    private static readonly Vector2 Center = new(.5f, .5f);
    private static readonly IReadOnlyDictionary<WorksheetIconReference, ImmutableArray<WorksheetIconPolygon>> Artwork =
        WorksheetIconSets.All.SelectMany(set => Enumerable.Range(0, WorksheetIconSets.LevelCount(set))
            .Select(index => new WorksheetIconReference(set, index))).ToDictionary(icon => icon, Build);

    internal static ImmutableArray<WorksheetIconPolygon> Draw(WorksheetIconReference icon)
        => Artwork.TryGetValue(icon, out var parts) ? parts : [];

    internal static string Color(WorksheetIconReference icon)
    {
        if (!WorksheetIconSets.Contains(icon)) return Slate;
        int level = icon.Index, last = WorksheetIconSets.LevelCount(icon.Set) - 1;
        return icon.Set switch
        {
            WorksheetIconSet.GrayArrows or WorksheetIconSet.FourGrayArrows or WorksheetIconSet.FiveGrayArrows => Slate,
            WorksheetIconSet.FourRatings or WorksheetIconSet.FiveRatings or WorksheetIconSet.Boxes => level == 0 ? Slate : "#226965",
            WorksheetIconSet.Quarters => Dark,
            WorksheetIconSet.Stars => level == 0 ? Slate : Gold,
            WorksheetIconSet.RedToBlack => level switch { 0 => Red, 1 => "#AE6868", 2 => "#667A7A", _ => Dark },
            WorksheetIconSet.FourTrafficLights => level switch { 0 => Dark, 1 => Red, 2 => Amber, _ => Green },
            _ => level == 0 ? Red : level == last ? Green : level < last / 2f ? "#996338" : level > last / 2f ? "#4C7758" : Amber
        };
    }

    internal static string Glyph(WorksheetIconReference icon)
    {
        if (!WorksheetIconSets.Contains(icon)) return "";
        int index = icon.Index, last = WorksheetIconSets.LevelCount(icon.Set) - 1;
        return icon.Set switch
        {
            WorksheetIconSet.Arrows or WorksheetIconSet.GrayArrows => index switch { 0 => "↓", 1 => "→", _ => "↑" },
            WorksheetIconSet.FourArrows or WorksheetIconSet.FourGrayArrows => index switch { 0 => "↓", 1 => "↘", 2 => "↗", _ => "↑" },
            WorksheetIconSet.FiveArrows or WorksheetIconSet.FiveGrayArrows => index switch { 0 => "↓", 1 => "↘", 2 => "→", 3 => "↗", _ => "↑" },
            WorksheetIconSet.Symbols or WorksheetIconSet.PlainSymbols => index switch { 0 => "×", 1 => "!", _ => "✓" },
            WorksheetIconSet.Flags => "⚑",
            WorksheetIconSet.Signs => index switch { 0 => "◆", 1 => "▲", _ => "●" },
            WorksheetIconSet.Triangles => index switch { 0 => "▼", 1 => "―", _ => "▲" },
            WorksheetIconSet.Stars => index == last ? "★" : "☆",
            WorksheetIconSet.FourRatings or WorksheetIconSet.FiveRatings => "▥",
            WorksheetIconSet.Boxes => "▦",
            WorksheetIconSet.Quarters => index switch { 0 => "○", 1 => "◔", 2 => "◑", 3 => "◕", _ => "●" },
            WorksheetIconSet.TrafficLights => index switch { 0 => "●", 1 => "◐", _ => "○" },
            _ => "●"
        };
    }

    private static ImmutableArray<WorksheetIconPolygon> Build(WorksheetIconReference icon)
    {
        var paths = ImmutableArray.CreateBuilder<WorksheetIconPolygon>();
        string ink = Color(icon);
        int index = icon.Index, last = WorksheetIconSets.LevelCount(icon.Set) - 1;
        switch (icon.Set)
        {
            case WorksheetIconSet.Arrows or WorksheetIconSet.GrayArrows or WorksheetIconSet.FourArrows or WorksheetIconSet.FourGrayArrows or
                WorksheetIconSet.FiveArrows or WorksheetIconSet.FiveGrayArrows:
                float angle = last == 3 ? new[] { 90f, 40f, -40f, -90f }[index] : 90f - 180f * index / last;
                var rotation = Matrix3x2.CreateRotation(angle * MathF.PI / 180, Center);
                Shape(ink, new Vector2[] { new(.12f, .40f), new(.50f, .40f), new(.50f, .19f), new(.9f, .5f),
                    new(.50f, .81f), new(.50f, .60f), new(.12f, .60f) }.Select(point => Vector2.Transform(point, rotation)));
                break;
            case WorksheetIconSet.Flags:
                Line(Slate, new(.21f, .12f), new(.21f, .87f), .095f);
                Shape(ink, [new(.26f, .15f), new(.87f, .15f), new(.73f, .35f), new(.87f, .57f), new(.26f, .57f)]);
                break;
            case WorksheetIconSet.TrafficLights:
            case WorksheetIconSet.FourTrafficLights:
            case WorksheetIconSet.FramedTrafficLights:
                if (icon.Set == WorksheetIconSet.FramedTrafficLights)
                    Shape(Slate, [new(.11f, .23f), new(.23f, .11f), new(.77f, .11f), new(.89f, .23f),
                        new(.89f, .77f), new(.77f, .89f), new(.23f, .89f), new(.11f, .77f)]);
                Shape(ink, Circle(icon.Set == WorksheetIconSet.FramedTrafficLights ? .30f : .39f));
                Shape("#FFF8EB", Circle(.067f).Select(point => point + new Vector2(-.12f, -.15f)));
                break;
            case WorksheetIconSet.RedToBlack:
                Shape(ink, Circle(.38f));
                break;
            case WorksheetIconSet.Signs:
                if (index == 0) Shape(ink, [new(.5f, .07f), new(.93f, .5f), new(.5f, .93f), new(.07f, .5f)]);
                else if (index == 1) Shape(ink, [new(.5f, .11f), new(.94f, .84f), new(.06f, .84f)]);
                else Shape(ink, Circle(.37f));
                break;
            case WorksheetIconSet.Symbols:
            case WorksheetIconSet.PlainSymbols:
                string stroke = ink;
                float inset = .25f;
                if (icon.Set == WorksheetIconSet.Symbols)
                {
                    Shape(ink, Circle(.43f));
                    stroke = "#FFFFFF";
                    inset = .30f;
                }
                if (index == 0)
                {
                    Line(stroke, new(inset, inset), new(1 - inset, 1 - inset), .105f);
                    Line(stroke, new(1 - inset, inset), new(inset, 1 - inset), .105f);
                }
                else if (index == 1)
                {
                    Line(stroke, new(.5f, .24f), new(.5f, .57f), .114f);
                    Box(stroke, .447f, .66f, .106f, .106f);
                }
                else
                {
                    Line(stroke, new(inset - .025f, .51f), new(.43f, .67f), .094f);
                    Line(stroke, new(.43f, .67f), new(1 - inset + .045f, .34f), .094f);
                }
                break;
            case WorksheetIconSet.FourRatings:
            case WorksheetIconSet.FiveRatings:
                for (int column = 0; column < last; column++)
                {
                    float step = .84f / last;
                    float height = .23f + .55f * column / (last - 1);
                    Box(column < index ? ink : Light, .08f + step * column, .89f - height, step - .04f, height);
                }
                break;
            case WorksheetIconSet.Quarters:
                Ring(ink, Circle(.42f), .78f);
                if (index > 0)
                    Shape(ink, [Center, .. Enumerable.Range(0, index * 6 + 1)
                        .Select(step => Polar(.346f, step * MathF.Tau / 24 - MathF.PI / 2))]);
                break;
            case WorksheetIconSet.Triangles:
                if (index == 0) Shape(ink, [new(.08f, .22f), new(.92f, .22f), new(.5f, .86f)]);
                else if (index == 1) Box(ink, .16f, .425f, .68f, .15f);
                else Shape(ink, [new(.5f, .14f), new(.92f, .78f), new(.08f, .78f)]);
                break;
            case WorksheetIconSet.Stars:
                var star = Enumerable.Range(0, 10).Select(vertex =>
                    Polar(vertex % 2 == 0 ? .47f : .209f, vertex * MathF.Tau / 10 - MathF.PI / 2)).ToArray();
                Ring(ink, star, .73f);
                if (index == 2) Shape(ink, star);
                else if (index == 1) Shape(ink, LeftHalf(star));
                break;
            case WorksheetIconSet.Boxes:
                for (int box = 0; box < 4; box++)
                {
                    float x = .11f + .405f * (box % 2), y = .11f + .405f * (box / 2);
                    if (box < index) Box(ink, x, y, .35f, .35f);
                    else
                    {
                        Box(Light, x, y, .35f, .064f);
                        Box(Light, x, y + .286f, .35f, .064f);
                        Box(Light, x, y + .064f, .064f, .222f);
                        Box(Light, x + .286f, y + .064f, .064f, .222f);
                    }
                }
                break;
        }
        return paths.ToImmutable();

        void Shape(string color, IEnumerable<Vector2> points) => paths.Add(new(color, points.ToImmutableArray()));
        void Box(string color, float x, float y, float width, float height) =>
            Shape(color, [new(x, y), new(x + width, y), new(x + width, y + height), new(x, y + height)]);
        void Line(string color, Vector2 from, Vector2 to, float width)
        {
            Vector2 side = Vector2.Normalize(new Vector2(from.Y - to.Y, to.X - from.X)) * (width / 2);
            Shape(color, [from + side, to + side, to - side, from - side]);
        }
        void Ring(string color, Vector2[] outside, float ratio)
        {
            var loop = outside.Append(outside[0]).ToArray();
            Shape(color, loop.Concat(loop.Reverse().Select(point => Vector2.Lerp(Center, point, ratio))));
        }
    }

    private static Vector2[] Circle(float radius) => Enumerable.Range(0, 24).Select(i => Polar(radius, MathF.Tau * i / 24)).ToArray();
    private static Vector2 Polar(float radius, float angle) => Center + radius * new Vector2(MathF.Cos(angle), MathF.Sin(angle));

    private static IEnumerable<Vector2> LeftHalf(Vector2[] points)
    {
        for (int index = 0; index < points.Length; index++)
        {
            var from = points[index];
            var to = points[(index + 1) % points.Length];
            if (from.X <= .5f) yield return from;
            if ((from.X < .5f && to.X > .5f) || (from.X > .5f && to.X < .5f))
                yield return Vector2.Lerp(from, to, (.5f - from.X) / (to.X - from.X));
        }
    }
}
