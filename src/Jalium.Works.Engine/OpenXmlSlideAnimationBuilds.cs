using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private readonly record struct AnimationTarget(Guid ObjectId, SlideAnimationPart? Part);

    private static bool ReadAnimationPart(XElement target, out SlideAnimationPart? part)
    {
        part = null;
        if (!target.HasElements) return true;
        XNamespace ns = target.Name.Namespace;
        var children = target.Elements().Take(2).ToArray();
        if (children is not [var child]) return false;
        if (child.Name == ns + "bg" && !child.HasElements)
        {
            part = new(SlideAnimationPartKind.ShapeBackground);
            return true;
        }
        if (child.Name == ns + "txEl" && child.Elements().Take(2).ToArray() is [var range] &&
            range.Name == ns + "pRg" && !range.HasElements && PartIndex(range, "st", out int paragraph) &&
            PartIndex(range, "end", out int end) && end == paragraph)
        {
            part = new(SlideAnimationPartKind.Paragraph, paragraph);
            return true;
        }
        if (child.Name == ns + "graphicEl" && child.Elements().Take(2).ToArray() is [var chart] &&
            chart.Name.LocalName == "chart" && !chart.HasElements)
        {
            if (Attr(chart, "bldStep") == "series" && PartIndex(chart, "seriesIdx", out int index) &&
                Attr(chart, "categoryIdx") is null or "-1")
                part = new(SlideAnimationPartKind.ChartSeries, index);
            else if (Attr(chart, "bldStep") == "gridLegend" && Attr(chart, "seriesIdx") is null or "-1" &&
                Attr(chart, "categoryIdx") is null or "-1")
                part = new(SlideAnimationPartKind.ChartBackground);
            return part is not null;
        }
        return false;

        static bool PartIndex(XElement node, string name, out int index) =>
            int.TryParse(Attr(node, name), NumberStyles.None, CultureInfo.InvariantCulture, out index);
    }

    private static bool SupportedBuild(XElement build)
    {
        switch (build.Name.LocalName)
        {
            case "bldP":
                // The timing nodes carry the exact paragraph targets, including lists grouped by indentation.
                return (Attr(build, "build") is null or "allAtOnce" or "p") && !build.HasElements &&
                    Attr(build, "advAuto") is null or "0" or "indefinite";
            case "bldGraphic":
                if (build.Elements().Take(2).ToArray() is not [var definition]) return false;
                if (definition.Name.LocalName == "bldAsOne") return !definition.HasElements;
                return definition.Name.LocalName == "bldSub" && definition.Elements().Take(2).ToArray() is [var chart] &&
                    chart.Name.LocalName == "bldChart" && !chart.HasElements && Attr(chart, "bld") is null or "allAtOnce" or "series";
            default:
                return false;
        }
    }

    private static bool TryAnimationGroupDelay(XElement node, string? sequenceId, bool firstGroup, out long delay)
    {
        if (TryDelay(node, out delay, allowIndefinite: true)) return true;
        // PowerPoint also represents the initial automatic group as an indefinite gate with an onBegin of mainSeq.
        if (!firstGroup || sequenceId is null || Child(node, "stCondLst")?.Elements().Take(3).ToArray() is not [var gate, var begin] ||
            gate.Name.LocalName != "cond" || gate.HasElements || Attr(gate, "delay") != "indefinite" || Attr(gate, "evt") is not null ||
            begin.Name.LocalName != "cond" || Attr(begin, "evt") != "onBegin" ||
            begin.Elements().Take(2).ToArray() is not [var reference] || reference.Name.LocalName != "tn" ||
            Attr(reference, "val") != sequenceId)
            return false;
        return long.TryParse(Attr(begin, "delay") ?? "0", NumberStyles.None, CultureInfo.InvariantCulture, out delay) &&
            delay <= SlideAnimations.MaximumDelay;
    }

    private static XElement WriteAnimationGroupStart(bool automatically)
    {
        var gate = new XElement(P + "cond", new XAttribute("delay", "indefinite"));
        var begin = automatically ? new XElement(P + "cond", new XAttribute("evt", "onBegin"), new XAttribute("delay", 0),
            new XElement(P + "tn", new XAttribute("val", 2))) : null;
        return new XElement(P + "stCondLst", gate, begin);
    }

    private static XElement WriteAnimationTarget(int shape, SlideAnimationPart? part)
    {
        XElement? selector = part?.Kind switch
        {
            SlideAnimationPartKind.Paragraph => new XElement(P + "txEl", new XElement(P + "pRg",
                new XAttribute("st", part.Value.Index), new XAttribute("end", part.Value.Index))),
            SlideAnimationPartKind.ShapeBackground => new XElement(P + "bg"),
            SlideAnimationPartKind.ChartSeries => new XElement(P + "graphicEl", new XElement(A + "chart",
                new XAttribute("seriesIdx", part.Value.Index), new XAttribute("bldStep", "series"))),
            SlideAnimationPartKind.ChartBackground => new XElement(P + "graphicEl", new XElement(A + "chart",
                new XAttribute("bldStep", "gridLegend"))),
            _ => null
        };
        return new XElement(P + "tgtEl", new XElement(P + "spTgt", new XAttribute("spid", shape), selector));
    }

    private static IEnumerable<(Guid ObjectId, int BuildId, List<SlideAnimation> Effects)> AnimationBuilds(IEnumerable<SlideAnimation> effects)
    {
        foreach (var shape in effects.GroupBy(effect => effect.ObjectId))
        {
            int id = 0;
            foreach (var sequence in shape.GroupBy(effect => effect.TriggerObjectId).OrderBy(group => group.Key.HasValue))
            {
                List<SlideAnimation> build = [];
                var targets = new HashSet<SlideAnimationPart>();
                foreach (var effect in sequence)
                {
                    // PowerPoint interprets a repeated target with the same build ID as one effect.
                    bool distinctPart = effect.Part is { } candidate && !targets.Contains(candidate);
                    if (build.Count != 0 && (!distinctPart || build[0].Part is null))
                    {
                        yield return (shape.Key, id++, build);
                        build = [];
                        targets.Clear();
                    }
                    build.Add(effect);
                    if (effect.Part is { } part) targets.Add(part);
                }
                if (build.Count != 0) yield return (shape.Key, id++, build);
            }
        }
    }

    private static XElement? WriteAnimationBuild(SlideObject shape, int number, int group, IEnumerable<SlideAnimation> effects)
    {
        if (shape.Chart is not null && effects.Any(effect => effect.Part is not null))
            return new XElement(P + "bldGraphic", new XAttribute("spid", number), new XAttribute("grpId", group),
                new XElement(P + "bldSub", new XElement(A + "bldChart", new XAttribute("bld", "series"),
                    new XAttribute("animBg", effects.Any(effect => effect.Part?.Kind == SlideAnimationPartKind.ChartBackground) ? 1 : 0))));
        if (!SlideAnimations.HasTextParts(shape)) return null;
        bool byParagraph = effects.Any(effect => effect.Part?.Kind == SlideAnimationPartKind.Paragraph);
        bool background = effects.Any(effect => effect.Part?.Kind == SlideAnimationPartKind.ShapeBackground);
        if (!byParagraph && !background && shape.Kind != SlideObjectKind.Text && shape.Text.Length == 0 && shape.RichText is null) return null;
        return new XElement(P + "bldP", new XAttribute("spid", number), new XAttribute("grpId", group),
            byParagraph ? new XAttribute("build", "p") : null,
            background ? new XAttribute("animBg", 1) : null);
    }
}
