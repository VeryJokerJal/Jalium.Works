using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private readonly record struct AnimationTiming(uint Duration, uint Repeats, bool Reverse, SlideAnimationEasing? Easing);

    private static bool TryAnimationPreset(XElement node, out SlideAnimationKind kind, out SlideAnimationDirection direction)
    {
        string? category = Attr(node, "presetClass"), preset = Attr(node, "presetID"), subtype = Attr(node, "presetSubtype");
        kind = default;
        direction = default;
        if (category == "path")
        {
            kind = SlideAnimationKind.MotionPath;
            return uint.TryParse(preset, NumberStyles.None, CultureInfo.InvariantCulture, out _) && subtype is null or "0";
        }

        if (preset == "2" && category is "entr" or "exit")
        {
            kind = category == "entr" ? SlideAnimationKind.FlyIn : SlideAnimationKind.FlyOut;
            SlideAnimationDirection? edge = subtype switch
            {
                "1" => SlideAnimationDirection.Top, "2" => SlideAnimationDirection.Right,
                "4" => SlideAnimationDirection.Bottom, "8" => SlideAnimationDirection.Left,
                "3" => SlideAnimationDirection.TopRight, "6" => SlideAnimationDirection.BottomRight,
                "9" => SlideAnimationDirection.TopLeft, "12" => SlideAnimationDirection.BottomLeft, _ => null
            };
            if (edge is not { } value) return false;
            direction = value;
            return true;
        }

        SlideAnimationKind? valueKind = (category, preset) switch
        {
            ("entr", "1") => SlideAnimationKind.Appear, ("exit", "1") => SlideAnimationKind.Disappear,
            ("entr", "10") => SlideAnimationKind.FadeIn, ("exit", "10") => SlideAnimationKind.FadeOut,
            ("emph", "8") => SlideAnimationKind.Spin, ("emph", "6") => SlideAnimationKind.GrowShrink, _ => null
        };
        if (valueKind is not { } parsed || subtype is not (null or "0")) return false;
        kind = parsed;
        return true;
    }

    private static bool ReadEffectTiming(XElement effect, XElement behavior, out AnimationTiming timing)
    {
        timing = default;
        if (!TryDelay(behavior, out long delay) || delay != 0 ||
            !uint.TryParse(Attr(behavior, "dur"), NumberStyles.None, CultureInfo.InvariantCulture, out uint duration) ||
            !Repeat(effect, behavior, out uint repeats, out bool reverse) ||
            !ReadEasing(effect, behavior, out var ease))
            return false;
        timing = new(duration, repeats, reverse, ease);
        return true;
    }

    private static bool ReadEasing(XElement effect, XElement behavior, out SlideAnimationEasing? ease)
    {
        ease = null;
        var outerStart = Attr(effect, "accel");
        var outerEnd = Attr(effect, "decel");
        var innerStart = Attr(behavior, "accel");
        var innerEnd = Attr(behavior, "decel");
        if (outerStart is not null && innerStart is not null || outerEnd is not null && innerEnd is not null) return false;
        string? start = outerStart ?? innerStart, end = outerEnd ?? innerEnd;
        if (start is null && end is null) return true;
        if (!TryAnimationPercentage(start, out double accelerate) || !TryAnimationPercentage(end, out double decelerate)) return false;
        ease = new(accelerate, decelerate);
        return ease.IsValid;
    }

    private static bool TryReadAnimationBehavior(XElement[] leaves, ref SlideAnimation effect)
    {
        var leaf = leaves[0];
        switch (effect.Kind)
        {
            case SlideAnimationKind.FadeIn:
            case SlideAnimationKind.FadeOut:
                return leaf.Name.LocalName == "animEffect" && Attr(leaf, "filter") == "fade" &&
                    Attr(leaf, "transition") == (SlideAnimations.IsEntrance(effect.Kind) ? "in" : "out");
            case SlideAnimationKind.FlyIn:
            case SlideAnimationKind.FlyOut:
                var (expectedX, expectedY) = FlyFormulas(effect.Direction);
                bool entrance = effect.Kind == SlideAnimationKind.FlyIn;
                bool x = false, y = false;
                foreach (var axis in leaves)
                {
                    var attributes = BehaviorAttributes(axis).Take(2).ToArray();
                    if (attributes is ["ppt_x"] && !x && MatchesFlyAxis(axis, "ppt_x", expectedX, entrance)) x = true;
                    else if (attributes is ["ppt_y"] && !y && MatchesFlyAxis(axis, "ppt_y", expectedY, entrance)) y = true;
                    else return false;
                }
                return x && y;
            case SlideAnimationKind.Spin:
                if (leaf.Name.LocalName != "animRot" || Attr(leaf, "from") is not null || Attr(leaf, "to") is not null ||
                    !int.TryParse(Attr(leaf, "by"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int angle) ||
                    !BehaviorAttributes(leaf).SequenceEqual(["r"])) return false;
                effect = effect with { RotationDegrees = angle == SlideAnimations.DefaultRotation * 60_000 ? null : angle / 60_000d };
                return true;
            case SlideAnimationKind.GrowShrink:
                var scale = Child(leaf, "by");
                if (leaf.Name.LocalName != "animScale" || Child(leaf, "from") is not null || Child(leaf, "to") is not null ||
                    scale is null || !TryAnimationPercentage(Attr(scale, "x"), out double horizontal) ||
                    !TryAnimationPercentage(Attr(scale, "y"), out double vertical)) return false;
                effect = effect with { Scale = horizontal == SlideAnimations.DefaultScale && vertical == SlideAnimations.DefaultScale
                    ? null : new(horizontal, vertical) };
                return true;
            case SlideAnimationKind.MotionPath:
                if (leaf.Name.LocalName != "animMotion" || Attr(leaf, "origin") is not (null or "layout") ||
                    Attr(leaf, "pathEditMode") is not (null or "relative") ||
                    leaf.Elements().Any(item => item.Name.LocalName != "cBhvr") ||
                    !BehaviorAttributes(leaf).SequenceEqual(["ppt_x", "ppt_y"]) ||
                    !SlideMotionPath.TryOfficePath(Attr(leaf, "path"), out var path)) return false;
                effect = effect with { Path = path };
                return true;
            default:
                return false;
        }
    }

    private static bool MatchesFlyAxis(XElement axis, string property, string outside, bool entrance)
    {
        if (axis.Name.LocalName != "anim" || Attr(axis, "calcmode") is not (null or "lin") || Attr(axis, "valueType") != "num" ||
            Attr(Child(axis, "cBhvr"), "additive") is not (null or "base")) return false;
        var values = Items(Child(axis, "tavLst"), "tav").Take(3).ToArray();
        if (values is not [var first, var last] || Attr(first, "tm") != "0" || Attr(last, "tm") != "100000" ||
            Attr(first, "fmla") is not null || Attr(last, "fmla") is not null)
            return false;
        string? start = Attr(Child(Child(first, "val"), "strVal"), "val")?.Replace("#", "", StringComparison.Ordinal);
        string? end = Attr(Child(Child(last, "val"), "strVal"), "val")?.Replace("#", "", StringComparison.Ordinal);
        return entrance ? start == outside && end == property : start == property && end == outside;
    }

    private static IEnumerable<string> BehaviorAttributes(XElement leaf) =>
        Items(Child(Child(leaf, "cBhvr"), "attrNameLst"), "attrName").Select(item => item.Value);

    private static bool TryAnimationPercentage(string? text, out double value)
    {
        value = 0;
        if (text is null) return true;
        bool percent = text.EndsWith('%');
        if (!double.TryParse(percent ? text.AsSpan(0, text.Length - 1) : text.AsSpan(),
                NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out double raw) ||
            !double.IsFinite(raw)) return false;
        value = raw / (percent ? 100 : 100_000);
        return true;
    }

    private static long AnimationPercentage(double factor) => (long)Math.Round(factor * 100_000);
    private static (string X, string Y) FlyFormulas(SlideAnimationDirection direction) =>
        (direction switch
        {
            SlideAnimationDirection.TopLeft or SlideAnimationDirection.Left or SlideAnimationDirection.BottomLeft => "0-ppt_w/2",
            SlideAnimationDirection.TopRight or SlideAnimationDirection.Right or SlideAnimationDirection.BottomRight => "1+ppt_w/2",
            _ => "ppt_x"
        },
        direction switch
        {
            SlideAnimationDirection.TopLeft or SlideAnimationDirection.Top or SlideAnimationDirection.TopRight => "0-ppt_h/2",
            SlideAnimationDirection.BottomLeft or SlideAnimationDirection.Bottom or SlideAnimationDirection.BottomRight => "1+ppt_h/2",
            _ => "ppt_y"
        });

    private static (string Class, int Preset, int Subtype) AnimationPreset(SlideAnimation effect) => effect.Kind switch
    {
        SlideAnimationKind.Appear => ("entr", 1, 0), SlideAnimationKind.Disappear => ("exit", 1, 0),
        SlideAnimationKind.FadeIn => ("entr", 10, 0), SlideAnimationKind.FadeOut => ("exit", 10, 0),
        SlideAnimationKind.Spin => ("emph", 8, 0), SlideAnimationKind.GrowShrink => ("emph", 6, 0),
        SlideAnimationKind.MotionPath => ("path", 0, 0),
        _ => (SlideAnimations.IsEntrance(effect.Kind) ? "entr" : "exit", 2, effect.Direction switch
        {
            SlideAnimationDirection.Top => 1, SlideAnimationDirection.Right => 2,
            SlideAnimationDirection.Left => 8, SlideAnimationDirection.TopRight => 3,
            SlideAnimationDirection.BottomRight => 6, SlideAnimationDirection.TopLeft => 9,
            SlideAnimationDirection.BottomLeft => 12, _ => 4
        })
    };

    private static XElement[] WriteAnimationBehavior(SlideAnimation effect, int shapeId, ref int id)
    {
        int next = id;
        bool entrance = SlideAnimations.IsEntrance(effect.Kind);
        XElement[] behaviors = effect.Kind switch
        {
            SlideAnimationKind.FadeIn or SlideAnimationKind.FadeOut =>
                [new(P + "animEffect", new XAttribute("transition", entrance ? "in" : "out"),
                    new XAttribute("filter", "fade"), Common([], fade: true))],
            SlideAnimationKind.Spin => [new(P + "animRot",
                new XAttribute("by", (int)Math.Round((effect.RotationDegrees ?? SlideAnimations.DefaultRotation) * 60_000)), Common(["r"]))],
            SlideAnimationKind.GrowShrink => [new(P + "animScale", Common([]),
                new XElement(P + "by", new XAttribute("x", AnimationPercentage(effect.Scale?.X ?? SlideAnimations.DefaultScale)),
                    new XAttribute("y", AnimationPercentage(effect.Scale?.Y ?? SlideAnimations.DefaultScale))))],
            SlideAnimationKind.MotionPath => [new(P + "animMotion", new XAttribute("origin", "layout"),
                new XAttribute("path", effect.Path!.ToOfficePath()), new XAttribute("pathEditMode", "relative"),
                new XAttribute("ptsTypes", ""), Common(["ppt_x", "ppt_y"]))],
            SlideAnimationKind.FlyIn or SlideAnimationKind.FlyOut =>
                [FlyAxis("ppt_x", FlyFormulas(effect.Direction).X), FlyAxis("ppt_y", FlyFormulas(effect.Direction).Y)],
            _ => throw new InvalidDataException("动画效果无连续行为。")
        };
        id = next;
        return behaviors;

        XElement Common(string[] properties, bool fade = false, bool fly = false) =>
            new(P + "cBhvr", fly ? new XAttribute("additive", "base") : null,
                new XElement(P + "cTn", new XAttribute("id", ++next), new XAttribute("dur", effect.DurationMilliseconds),
                    !fade && (!fly || entrance) ? new XAttribute("fill", "hold") : null,
                    (fade || fly) && effect.RepeatCount > 1 ? new XAttribute("repeatCount", effect.RepeatCount * 1000) : null,
                    (fade || fly) && effect.AutoReverse ? new XAttribute("autoRev", 1) : null),
                new XElement(P + "tgtEl", new XElement(P + "spTgt", new XAttribute("spid", shapeId))),
                properties.Length == 0 ? null : new XElement(P + "attrNameLst", properties.Select(value => new XElement(P + "attrName", value))));

        XElement FlyAxis(string attribute, string outside)
        {
            string previous = entrance ? Prefix(outside) : attribute;
            string last = entrance ? Prefix(attribute) : outside;
            return new XElement(P + "anim", new XAttribute("calcmode", "lin"), new XAttribute("valueType", "num"),
                Common([attribute], fly: true), new XElement(P + "tavLst", Value(0, previous), Value(100_000, last)));
        }

        static string Prefix(string expression) => expression.Replace("ppt_", "#ppt_", StringComparison.Ordinal);
        static XElement Value(int time, string expression) =>
            new(P + "tav", new XAttribute("tm", time), new XElement(P + "val", new XElement(P + "strVal", new XAttribute("val", expression))));
    }
}
