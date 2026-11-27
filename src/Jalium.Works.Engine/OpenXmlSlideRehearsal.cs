using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string RehearsalExtensionUri = "https://works.jalium.app/office/presentation/rehearsal/1";
    private static readonly XNamespace RehearsalXml = RehearsalExtensionUri;

    private static SlideRehearsal? ReadSlideRehearsal(XElement slide, SlideTransition? transition, ImmutableArray<SlideAnimation> animations,
        string part, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var elements = slide.Elements(P + "extLst").Elements(P + "ext")
            .Where(element => (string?)element.Attribute("uri") == RehearsalExtensionUri).Take(2).ToArray();
        if (elements.Length == 0) return null;
        try
        {
            if (elements.Length != 1 || elements[0].Elements().Take(2).Count() != 1 ||
                elements[0].Element(RehearsalXml + "take") is not { } item ||
                !ReadTime(item.Attribute("duration"), out uint duration))
                throw new InvalidDataException("排练计时部件无效。");
            var clicks = ImmutableArray.CreateBuilder<uint>();
            foreach (var entry in item.Elements())
            {
                if (clicks.Count >= SlideAnimations.MaximumEffects || entry.Name != RehearsalXml + "click" ||
                    !ReadTime(entry.Attribute("at"), out uint click))
                    throw new InvalidDataException("动画点击提示无效。");
                clicks.Add(click);
            }
            var take = new SlideRehearsal(duration, clicks.ToImmutable());
            if (take.AdvanceDelay(animations) != transition?.AdvanceAfterMilliseconds)
                throw new InvalidDataException("本页的自动推进时间或动画已被外部编辑。");
            return take;
        }
        catch (InvalidDataException error)
        {
            notices.Add(new CompatibilityNotice("PPT-REHEARSAL", part, CompatibilityImpact.PotentialLoss,
                error.Message + "已保留文件的原生推进设置。"));
            return null;
        }

        static bool ReadTime(XAttribute? value, out uint milliseconds) =>
            uint.TryParse((string?)value, NumberStyles.None, CultureInfo.InvariantCulture, out milliseconds);
    }

    private static XElement? WriteSlideRehearsal(SlideRehearsal? take) => take is null ? null :
        new XElement(P + "ext", new XAttribute("uri", RehearsalExtensionUri),
            new XElement(RehearsalXml + "take", new XAttribute("duration", take.DurationMilliseconds),
                take.AnimationClicks.Select(time => new XElement(RehearsalXml + "click", new XAttribute("at", time)))));

    private static void ReadRehearsalShowSettings(PackageReader package, string presentationPart,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (package.Related(presentationPart, "presProps") is not { } part || package.TryXml(part) is not { } root)
            return;
        if (root.Name == P + "presentationPr" && root.Elements().Count() == 1 &&
            root.Element(P + "showPr") is { HasElements: false } settings && HasOnlyAttributes(settings, "useTimings") &&
            Attr(settings, "useTimings") is "1" or "true")
            return;
        notices.Add(Loss("PPT-SHOW-PROPERTIES", part, "自定义放映范围或其他设置仅随原文件保留。"));
    }

    private static void WriteRehearsalShowSettings(PackageWriter package, PresentationDocument document,
        List<(string Id, string Type, string Target)> relationships)
    {
        if (!document.Slides.Any(slide => slide.Rehearsal is not null)) return;
        relationships.Add(("rIdShowProperties", "presProps", "presProps.xml"));
        package.Add("ppt/presProps.xml", new XElement(P + "presentationPr", DeckNamespaces(),
            new XElement(P + "showPr", new XAttribute("useTimings", 1))), DeckMime + "presProps+xml");
    }
}
