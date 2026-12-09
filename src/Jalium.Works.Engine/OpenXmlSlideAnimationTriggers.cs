using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static bool TryObjectAnimationTrigger(XElement sequence, XElement time, out uint trigger)
    {
        trigger = 0;
        if (Attr(sequence, "concurrent") is not (null or "1" or "true") || Attr(sequence, "nextAc") is not (null or "seek") ||
            Attr(time, "nodeType") != "interactiveSeq" || Attr(time, "restart") != "whenNotActive" ||
            Attr(time, "evtFilter") != "cancelBubble" || Attr(time, "fill") is not (null or "hold") ||
            time.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration &&
                attribute.Name.LocalName is not ("id" or "nodeType" or "restart" or "evtFilter" or "fill")) ||
            time.Elements().Any(node => node.Name.LocalName is not ("stCondLst" or "endSync" or "childTnLst")) ||
            sequence.Elements().Any(node => node.Name.LocalName is not ("cTn" or "nextCondLst")) ||
            !TryTrigger(Child(time, "stCondLst"), out uint start) || !TryTrigger(Child(sequence, "nextCondLst"), out uint next) ||
            start != next || Child(time, "endSync") is not { } end || Attr(end, "evt") != "end" ||
            Attr(end, "delay") is not (null or "0") || end.Elements().Take(2).ToArray() is not [var all] ||
            all.Name.LocalName != "rtn" || Attr(all, "val") != "all" || all.HasElements)
            return false;

        trigger = start;
        return true;

        static bool TryTrigger(XElement? conditions, out uint number)
        {
            number = 0;
            return conditions?.Elements().Take(2).ToArray() is [var condition] && condition.Name.LocalName == "cond" &&
                Attr(condition, "evt") == "onClick" && Attr(condition, "delay") is null or "0" &&
                condition.Elements().Take(2).ToArray() is [var target] && target.Name.LocalName == "tgtEl" &&
                target.Elements().Take(2).ToArray() is [var shape] && shape.Name.LocalName == "spTgt" && !shape.HasElements &&
                uint.TryParse(Attr(shape, "spid"), NumberStyles.None, CultureInfo.InvariantCulture, out number);
        }
    }

    private static XElement WriteObjectAnimationSequence(int id, int shape, XElement[] groups) =>
        new(P + "seq", new XAttribute("concurrent", 1), new XAttribute("nextAc", "seek"),
            new XElement(P + "cTn", new XAttribute("id", id), new XAttribute("restart", "whenNotActive"),
                new XAttribute("fill", "hold"), new XAttribute("evtFilter", "cancelBubble"), new XAttribute("nodeType", "interactiveSeq"),
                Trigger("stCondLst", shape), new XElement(P + "endSync", new XAttribute("evt", "end"), new XAttribute("delay", 0),
                    new XElement(P + "rtn", new XAttribute("val", "all"))),
                new XElement(P + "childTnLst", groups)),
            Trigger("nextCondLst", shape));

    private static XElement Trigger(string list, int shape) =>
        new(P + list, new XElement(P + "cond", new XAttribute("evt", "onClick"), new XAttribute("delay", 0),
            WriteAnimationTarget(shape, null)));
}
