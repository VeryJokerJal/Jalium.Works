using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly XNamespace Transition2010 = "http://schemas.microsoft.com/office/powerpoint/2010/main";
    private static readonly XNamespace Transition2016 = "http://schemas.microsoft.com/office/powerpoint/2015/09/main";
    private static readonly XNamespace TransitionCompatibility = "http://schemas.openxmlformats.org/markup-compatibility/2006";

    private static SlideTransition? ReadSlideTransition(XElement root, string part, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var direct = Child(root, "transition");
        var alternatives = root.Elements(TransitionCompatibility + "AlternateContent");
        var choice = alternatives.SelectMany(item => item.Elements(TransitionCompatibility + "Choice"))
            .Select(item => Child(item, "transition")).FirstOrDefault(item => item is not null);
        var fallback = alternatives.SelectMany(item => item.Elements(TransitionCompatibility + "Fallback"))
            .Select(item => Child(item, "transition")).FirstOrDefault(item => item is not null);
        var transition = direct ?? choice ?? fallback;
        if (transition is null) return null;

        bool limited = false;
        var effect = Effect(transition);
        var model = Model(effect);
        if (model is null)
        {
            limited = true;
            effect = fallback is null ? null : Effect(fallback);
            model = Model(effect);
        }
        var kind = model ?? SlideTransitionKind.Cut;
        var morphDetail = kind == SlideTransitionKind.Morph ? Attr(effect, "option") switch
        {
            "byWord" => SlideMorphDetail.Words, "byChar" => SlideMorphDetail.Characters, _ => SlideMorphDetail.Objects
        } : SlideMorphDetail.Objects;
        if (transition.Elements().Any(item => item.Name.LocalName is "sndAc" or "extLst") ||
            effect?.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration &&
                attribute.Name.LocalName is not ("dir" or "thruBlk") &&
                !(kind == SlideTransitionKind.Morph && attribute.Name == "option")) == true)
            limited = true;
        var direction = SlideTransitionDirection.Left;
        if (kind is SlideTransitionKind.Push or SlideTransitionKind.Wipe)
        {
            direction = Attr(effect, "dir") switch
            {
                "r" => SlideTransitionDirection.Right, "u" => SlideTransitionDirection.Up, "d" => SlideTransitionDirection.Down,
                _ => SlideTransitionDirection.Left
            };
            limited |= Attr(effect, "dir") is not (null or "l" or "r" or "u" or "d");
        }

        string? clickValue = Attr(transition, "advClick") ?? Attr(fallback, "advClick");
        bool click = clickValue is not ("0" or "false");
        limited |= clickValue is not (null or "0" or "false" or "1" or "true");
        var advanceText = Attr(transition, "advTm") ?? Attr(fallback, "advTm");
        uint? advance = uint.TryParse(advanceText, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint delay)
            && delay <= SlideTransition.MaximumAdvanceMilliseconds ? delay : null;
        var durationText = (string?)transition.Attribute(Transition2010 + "dur");
        uint? duration = ReadTransitionDuration(durationText);
        limited |= (advanceText is not null && advance is null) || (durationText is not null && duration is null);
        string? speed = Attr(transition, "spd") ?? Attr(fallback, "spd");
        limited |= speed is not (null or "fast" or "med" or "slow");
        uint legacy = kind == SlideTransitionKind.Cut ? 0u : speed switch { "fast" => 500u, "slow" => 1_000u, _ => 750u };
        if (limited) notices.Add(Loss("PPT-TRANSITION", part,
            "部分切换效果、声音或扩展参数仅随原文件保留。受支持的推进时间可继续使用。"));
        if (morphDetail != SlideMorphDetail.Objects)
            notices.Add(new("PPT-MORPH-DETAIL", part, CompatibilityImpact.Information,
                "保留原生逐词或逐字变形设置，Jalium 放映按对象变形。"));
        return new SlideTransition(kind, duration ?? legacy, direction, click, advance, morphDetail);

        static XElement? Effect(XElement item) => item.Elements().FirstOrDefault(child =>
            child.Name.Namespace != item.Name.Namespace || child.Name.LocalName is not ("sndAc" or "extLst"));
        static SlideTransitionKind? Model(XElement? item) => item?.Name.LocalName switch
        {
            null => SlideTransitionKind.Cut,
            "morph" when item!.Name.Namespace == Transition2016 && Attr(item, "option") is "byObject" or "byWord" or "byChar" => SlideTransitionKind.Morph,
            _ when item!.Name.Namespace != item.Parent!.Name.Namespace => null,
            "cut" when Attr(item, "thruBlk") is not ("1" or "true") => SlideTransitionKind.Cut,
            "fade" => Attr(item, "thruBlk") is "1" or "true" ? SlideTransitionKind.FadeThroughBlack : SlideTransitionKind.Fade,
            "push" => SlideTransitionKind.Push, "wipe" => SlideTransitionKind.Wipe,
            _ => null
        };
    }

    private static uint? ReadTransitionDuration(string? value)
    {
        if (value is null) return null;
        ReadOnlySpan<char> input = value.AsSpan();
        int length = 0;
        while (length < input.Length && (char.IsAsciiDigit(input[length]) || input[length] == '.')) length++;
        if (length == 0 || !char.IsAsciiDigit(input[0]) || !char.IsAsciiDigit(input[length - 1]) ||
            !decimal.TryParse(input[..length], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal time))
            return null;
        decimal scale = input[length..] switch
        {
            "" or "ms" => 1, "h" => 3_600_000, "min" => 60_000, "s" => 1_000, "µs" => 0.001m, "ns" => 0.000001m, _ => 0
        };
        if (scale == 0 || time > uint.MaxValue / scale) return null;
        return (uint)decimal.Round(time * scale, MidpointRounding.AwayFromZero);
    }

    private static XElement? WriteSlideTransition(SlideTransition? transition)
    {
        if (transition is null) return null;
        string direction = transition.Direction switch
        {
            SlideTransitionDirection.Right => "r", SlideTransitionDirection.Up => "u", SlideTransitionDirection.Down => "d", _ => "l"
        };
        var effect = transition.Kind switch
        {
            SlideTransitionKind.Fade => new XElement(P + "fade"),
            SlideTransitionKind.FadeThroughBlack => new XElement(P + "fade", new XAttribute("thruBlk", 1)),
            SlideTransitionKind.Push => new XElement(P + "push", new XAttribute("dir", direction)),
            SlideTransitionKind.Wipe => new XElement(P + "wipe", new XAttribute("dir", direction)),
            SlideTransitionKind.Morph => new XElement(P + "fade"),
            _ => new XElement(P + "cut")
        };
        var fallback = new XElement(P + "transition",
            new XAttribute("spd", transition.DurationMilliseconds switch { <= 500 => "fast", <= 750 => "med", _ => "slow" }),
            new XAttribute("advClick", transition.AdvanceOnClick ? 1 : 0),
            transition.AdvanceAfterMilliseconds is { } advance ? new XAttribute("advTm", advance) : null,
            effect);
        var choice = new XElement(fallback);
        choice.SetAttributeValue(Transition2010 + "dur", transition.DurationMilliseconds);
        if (transition.Kind == SlideTransitionKind.Morph)
            choice.ReplaceNodes(new XElement(Transition2016 + "morph", new XAttribute("option", transition.MorphDetail switch
            {
                SlideMorphDetail.Words => "byWord", SlideMorphDetail.Characters => "byChar", _ => "byObject"
            })));
        return new XElement(TransitionCompatibility + "AlternateContent",
            new XAttribute(XNamespace.Xmlns + "p14", Transition2010),
            transition.Kind == SlideTransitionKind.Morph ? new XAttribute(XNamespace.Xmlns + "p159", Transition2016) : null,
            new XElement(TransitionCompatibility + "Choice", new XAttribute("Requires", transition.Kind == SlideTransitionKind.Morph ? "p159" : "p14"), choice),
            new XElement(TransitionCompatibility + "Fallback", fallback));
    }
}
