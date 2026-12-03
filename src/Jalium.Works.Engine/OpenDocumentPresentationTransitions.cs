using System.Xml;
using System.Xml.Linq;
using static Jalium.Works.Engine.OpenDocumentStyles;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentPresentation
{
    private sealed partial class Reader
    {
        private SlideTransition? ReadTransition(XElement page, Properties style, string location)
        {
            var begin = new[] { Value(page, Draw + "id"), Value(page, XNamespace.Xml + "id") }
                .Where(value => value is not null).Select(value => value + ".begin").ToHashSet(StringComparer.Ordinal);
            var filters = page.Descendants(Animation + "transitionFilter").Where(node =>
                Value(node, Smil + "targetElement") is null &&
                (node.Parent == page || node.Ancestors(Animation + "par").Any(parent =>
                    Value(parent, Smil + "begin") is { } start && begin.Contains(start)))).Take(2).ToArray();
            var filter = filters.FirstOrDefault();
            bool objectEffects = page.Element(Presentation + "animations") is not null || page.Descendants().Any(node =>
                node.Name.Namespace == Animation && node.Name.LocalName is not ("par" or "seq") && node != filter);
            if (objectEffects)
                Loss("ODP-ANIMATION", location, "原生对象动画、时间轴或转场音效仅随源文件保留。");
            if (filters.Length > 1) TransitionLoss();
            string? type = Value(filter, Smil + "type") ?? style[Smil + "type"];
            string? subtype = Value(filter, Smil + "subtype") ?? style[Smil + "subtype"];
            bool reverse = (Value(filter, Smil + "direction") ?? style[Smil + "direction"]) == "reverse";
            var transition = DecodeTransition(type, subtype, reverse, Value(filter, Smil + "fadeColor") ?? style[Smil + "fadeColor"]);
            if (transition is null || type is null && style[Presentation + "transition-style"] is not (null or "none"))
                TransitionLoss();
            var (kind, direction) = transition ?? (SlideTransitionKind.Cut, SlideTransitionDirection.Left);
            uint? length = Duration(Value(filter, Smil + "dur"));
            uint speed = style[Presentation + "transition-speed"] switch { "fast" => 250, "slow" => 1200, _ => 600 };
            string? mode = style[Presentation + "transition-type"];
            string? automatic = style[Presentation + "duration"];
            uint? advance = mode is "automatic" or "semi-automatic" ? Duration(automatic) : null;
            if (mode is "automatic" or "semi-automatic" && advance is null)
                TransitionLoss();
            bool click = mode is not ("automatic" or "semi-automatic") && Value(page, Presentation + "transition-on-click") != "disabled";
            if (kind == SlideTransitionKind.Cut && advance is null && click) return null;
            return new(kind, kind == SlideTransitionKind.Cut ? 0 : length ?? speed, direction, click, advance);

            void TransitionLoss() => Loss("ODP-TRANSITION", location, "部分幻灯片切换、时长或推进方式不能等价编辑。");
        }
    }

    private static (SlideTransitionKind Kind, SlideTransitionDirection Direction)? DecodeTransition(
        string? type, string? subtype, bool reverse, string? color) => (type, subtype) switch
    {
        (null, _) => (SlideTransitionKind.Cut, SlideTransitionDirection.Left),
        ("fade", null or "crossfade") => (SlideTransitionKind.Fade, SlideTransitionDirection.Left),
        ("fade", "fadeOverColor") when Color(color) is null or "#000000" =>
            (SlideTransitionKind.FadeThroughBlack, SlideTransitionDirection.Left),
        ("barWipe", null or "leftToRight") => (SlideTransitionKind.Wipe, reverse ? SlideTransitionDirection.Left : SlideTransitionDirection.Right),
        ("barWipe", "topToBottom") => (SlideTransitionKind.Wipe, reverse ? SlideTransitionDirection.Up : SlideTransitionDirection.Down),
        ("pushWipe", null or "fromLeft") => (SlideTransitionKind.Push, reverse ? SlideTransitionDirection.Left : SlideTransitionDirection.Right),
        ("pushWipe", "fromRight") => (SlideTransitionKind.Push, reverse ? SlideTransitionDirection.Right : SlideTransitionDirection.Left),
        ("pushWipe", "fromTop") => (SlideTransitionKind.Push, reverse ? SlideTransitionDirection.Up : SlideTransitionDirection.Down),
        ("pushWipe", "fromBottom") => (SlideTransitionKind.Push, reverse ? SlideTransitionDirection.Down : SlideTransitionDirection.Up),
        _ => null
    };

    private static IEnumerable<XAttribute> TransitionProperties(SlideTransition transition)
    {
        string? type = transition.Kind switch
        {
            SlideTransitionKind.Fade or SlideTransitionKind.FadeThroughBlack => "fade",
            SlideTransitionKind.Wipe => "barWipe", SlideTransitionKind.Push => "pushWipe", _ => null
        };
        if (type is null) yield break;
        yield return new(Smil + "type", type);
        yield return new(Smil + "subtype", transition.Kind switch
        {
            SlideTransitionKind.Fade => "crossfade",
            SlideTransitionKind.FadeThroughBlack => "fadeOverColor",
            SlideTransitionKind.Wipe => transition.Direction is SlideTransitionDirection.Up or SlideTransitionDirection.Down ? "topToBottom" : "leftToRight",
            _ => transition.Direction switch
            {
                SlideTransitionDirection.Left => "fromRight", SlideTransitionDirection.Right => "fromLeft",
                SlideTransitionDirection.Up => "fromBottom", _ => "fromTop"
            }
        });
        if (transition.Kind == SlideTransitionKind.Wipe && transition.Direction is SlideTransitionDirection.Up or SlideTransitionDirection.Left)
            yield return new(Smil + "direction", "reverse");
        if (transition.Kind == SlideTransitionKind.FadeThroughBlack) yield return new(Smil + "fadeColor", "#000000");
    }

    private static uint? Duration(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        double milliseconds;
        if (value.StartsWith("PT", StringComparison.Ordinal))
        {
            try { milliseconds = XmlConvert.ToTimeSpan(value).TotalMilliseconds; }
            catch (Exception error) when (error is FormatException or OverflowException) { return null; }
        }
        else if (value.EndsWith("ms", StringComparison.Ordinal)) milliseconds = Number(value[..^2], double.NaN);
        else if (value.EndsWith('s')) milliseconds = Number(value[..^1], double.NaN) * 1000;
        else return null;
        return milliseconds is >= 0 and <= SlideTransition.MaximumAdvanceMilliseconds ? (uint)Math.Round(milliseconds) : null;
    }
}
