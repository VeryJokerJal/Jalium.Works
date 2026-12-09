using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string RehearsalExtensionUri = "https://works.jalium.app/office/presentation/rehearsal/1";
    private static readonly XNamespace RehearsalXml = RehearsalExtensionUri;

    private static SlideRehearsal? ReadSlideRehearsal(XElement slide, SlideTransition? transition, ImmutableArray<SlideAnimation> animations,
        IReadOnlyDictionary<uint, Guid> shapes, string part, ImmutableArray<CompatibilityNotice>.Builder notices)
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
            var objectClicks = ImmutableArray.CreateBuilder<SlideAnimationObjectClick>();
            foreach (var entry in item.Elements())
            {
                if (entry.Name == RehearsalXml + "click" && clicks.Count < SlideAnimations.MaximumEffects &&
                    ReadTime(entry.Attribute("at"), out uint click))
                    clicks.Add(click);
                else if (entry.Name == RehearsalXml + "objectClick" && objectClicks.Count < SlideAnimations.MaximumObjectClicks &&
                    ReadTime(entry.Attribute("at"), out uint time) && ReadTime(entry.Attribute("spid"), out uint shape) &&
                    shapes.TryGetValue(shape, out Guid id))
                    objectClicks.Add(new(id, time));
                else throw new InvalidDataException("动画点击提示无效。");
            }
            var take = new SlideRehearsal(duration, clicks.ToImmutable())
            {
                ObjectClicks = objectClicks.Count == 0 ? default : objectClicks.ToImmutable()
            };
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

    private static XElement? WriteSlideRehearsal(Slide slide)
    {
        if (slide.Rehearsal is not { } take) return null;
        var entry = new XElement(RehearsalXml + "take", new XAttribute("duration", take.DurationMilliseconds),
            take.AnimationClicks.Select(time => new XElement(RehearsalXml + "click", new XAttribute("at", time))));
        if (!take.ObjectClicks.IsDefaultOrEmpty)
        {
            var shapes = SlideObjectTree.All(slide.Objects).Select((shape, index) => (shape.Id, Number: index + 2))
                .ToDictionary(item => item.Id, item => item.Number);
            entry.Add(take.ObjectClicks.Select(click => new XElement(RehearsalXml + "objectClick",
                new XAttribute("spid", shapes[click.ObjectId]), new XAttribute("at", click.ElapsedMilliseconds))));
        }
        return new XElement(P + "ext", new XAttribute("uri", RehearsalExtensionUri), entry);
    }

}
