using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string ZoomNamespacePrefix = "http://schemas.microsoft.com/office/powerpoint/2016/";
    private static readonly XNamespace SlideZoomNamespace = ZoomNamespacePrefix + "slidezoom";
    private static readonly XNamespace SectionZoomNamespace = ZoomNamespacePrefix + "sectionzoom";
    private static readonly XNamespace SummaryZoomNamespace = ZoomNamespacePrefix + "summaryzoom";
    private static readonly XNamespace ZoomPropertiesNamespace = ZoomNamespacePrefix + "6/main";

    private static XElement? NativeZoom(XElement wrapper)
    {
        if (wrapper.Name != MarkupCompatibility + "AlternateContent") return null;
        foreach (var choice in wrapper.Elements(MarkupCompatibility + "Choice"))
        {
            var element = choice.Elements().FirstOrDefault();
            if (element?.Name == P + "graphicFrame")
            {
                var data = element.Element(A + "graphic")?.Element(A + "graphicData");
                element = data?.Elements().FirstOrDefault();
                if (element?.Name.NamespaceName != Attr(data, "uri")) continue;
            }
            if (element is null || !(element.Name == SlideZoomNamespace + "sldZm" ||
                element.Name == SectionZoomNamespace + "sectionZm" || element.Name == SummaryZoomNamespace + "summaryZm"))
                continue;
            if (Attr(choice, "Requires")?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) is { Length: 1 } requires &&
                choice.GetNamespaceOfPrefix(requires[0]) == element.Name.Namespace)
                return element;
        }
        return null;
    }

    private static XElement? ZoomFallback(XElement wrapper, XElement zoom) =>
        wrapper.Element(MarkupCompatibility + "Fallback")?.Element(P +
            (zoom.Name.Namespace == SummaryZoomNamespace ? "grpSp" : "pic"));

    private static XElement NativeZoomPicture(XElement picture, XElement zoomItem)
    {
        var properties = zoomItem.Element(zoomItem.Name.Namespace + "zmPr");
        if (properties?.Element(ZoomPropertiesNamespace + "blipFill") is not { } fill ||
            properties.Element(ZoomPropertiesNamespace + "spPr") is not { } shape)
            return picture;
        var shapeProperties = new XElement(P + "spPr", shape.Attributes(), shape.Nodes());
        if (picture.Element(P + "spPr")?.Element(A + "xfrm") is { } fallbackTransform)
        {
            shapeProperties.Element(A + "xfrm")?.Remove();
            shapeProperties.AddFirst(fallbackTransform);
        }
        return new XElement(P + "pic", picture.Element(P + "nvPicPr"),
            new XElement(P + "blipFill", fill.Attributes(), fill.Nodes()), shapeProperties);
    }

    private static SlideZoom? ReadZoomItem(XElement? item, IReadOnlyDictionary<uint, Guid> slideIds, IReadOnlySet<Guid> sectionIds)
    {
        if (item is null || item.Element(item.Name.Namespace + "zmPr") is not { } properties)
            return null;
        SlideZoomTargetKind kind;
        Guid target;
        if (item.Name == SlideZoomNamespace + "sldZmObj")
        {
            kind = SlideZoomTargetKind.Slide;
            if (!uint.TryParse(Attr(item, "sldId"), NumberStyles.None, CultureInfo.InvariantCulture, out uint number) ||
                !slideIds.TryGetValue(number, out target)) return null;
        }
        else
        {
            kind = SlideZoomTargetKind.Section;
            if (!Guid.TryParse(Attr(item, "sectionId"), out target) || !sectionIds.Contains(target)) return null;
        }

        if (!TryZoomDuration(Attr(properties, "transitionDur"), out uint? duration)) return null;
        return new(kind, target, Attr(properties, "returnToParent") is not ("0" or "false"), duration,
            Attr(properties, "showBg") is not ("0" or "false"), Attr(properties, "imageType") == "cover");
    }

    private static bool TryZoomDuration(string? raw, out uint? duration)
    {
        duration = null;
        if (raw is null) return true;
        // Office duration values can use the explicit units of ST_UniversalTimeOffset.
        int split = 0;
        while (split < raw.Length && (char.IsAsciiDigit(raw[split]) || raw[split] == '.')) split++;
        if (!decimal.TryParse(raw.AsSpan(0, split), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal offset))
            return false;
        decimal factor = raw[split..] switch
        {
            "" or "ms" => 1, "s" => 1000, "min" => 60_000, "h" => 3_600_000, "µs" => .001m, "ns" => .000001m, _ => 0
        };
        if (factor == 0 || offset > uint.MaxValue / factor) return false;
        duration = (uint)Math.Round(offset * factor, MidpointRounding.AwayFromZero);
        return true;
    }

    private static SlideAction ZoomAction(SlideZoom zoom, string? tooltip) =>
        new(SlideActionKind.Zoom, ScreenTip: tooltip) { Zoom = zoom };

    private static XElement WrapZoomPicture(SlideObject item, SlideZoom zoom, XElement preview, IReadOnlyDictionary<Guid, int> slideNumbers)
    {
        bool isSlide = zoom.TargetKind == SlideZoomTargetKind.Slide;
        XNamespace ns = isSlide ? SlideZoomNamespace : SectionZoomNamespace;
        string name = isSlide ? "sldZm" : "sectionZm";
        return ZoomAlternate(isSlide ? "pslz" : "psez",
            new XElement(ns + name, new XElement(ns + (name + "Obj"),
                isSlide ? new XAttribute("sldId", NativePresentationSlideId(slideNumbers[zoom.TargetId]))
                    : new XAttribute("sectionId", ZoomGuid(zoom.TargetId)),
                WriteZoomProperties(ns, item, zoom, preview, new(0, 0, item.Bounds.Width, item.Bounds.Height)))), preview);
    }

    private static XElement WrapZoomSummary(SlideObject summary, SlideObjectGroup group, XElement preview)
    {
        var ns = SummaryZoomNamespace;
        var pictures = preview.Elements(P + "pic");
        double horizontal = group.ChildBounds.Width > 0 ? summary.Bounds.Width / group.ChildBounds.Width : 1;
        double vertical = group.ChildBounds.Height > 0 ? summary.Bounds.Height / group.ChildBounds.Height : 1;
        var entries = group.Children.Zip(pictures, (item, picture) =>
        {
            var zoom = item.ClickAction!.Zoom!;
            var local = new LogicalBounds((item.Bounds.X - group.ChildBounds.X) * horizontal,
                (item.Bounds.Y - group.ChildBounds.Y) * vertical, item.Bounds.Width * horizontal, item.Bounds.Height * vertical);
            return new XElement(ns + "summaryZmObj", new XAttribute("sectionId", ZoomGuid(zoom.TargetId)),
                item.AlternateText is { Length: > 0 } title ? new XAttribute("title", title) : null,
                WriteZoomProperties(ns, item, zoom, picture, local));
        });
        return ZoomAlternate("psuz", new XElement(ns + "summaryZm", entries, new XElement(ns + "fixedLayout")), preview);
    }

    private static XElement WriteZoomProperties(XNamespace ns, SlideObject item, SlideZoom zoom, XElement preview, LogicalBounds bounds)
    {
        var fill = preview.Element(P + "blipFill")!;
        var shape = new XElement(preview.Element(P + "spPr")!);
        var transform = shape.Element(A + "xfrm")!;
        transform.Element(A + "off")!.ReplaceWith(new XElement(A + "off",
            new XAttribute("x", Emu(bounds.X)), new XAttribute("y", Emu(bounds.Y))));
        transform.Element(A + "ext")!.ReplaceWith(new XElement(A + "ext",
            new XAttribute("cx", Emu(bounds.Width)), new XAttribute("cy", Emu(bounds.Height))));
        return new XElement(ns + "zmPr", new XAttribute(XNamespace.Xmlns + "p166", ZoomPropertiesNamespace),
            new XAttribute("id", ZoomGuid(item.Id)), new XAttribute("returnToParent", zoom.ReturnToParent ? 1 : 0),
            new XAttribute("imageType", zoom.CustomCover ? "cover" : "preview"),
            zoom.TransitionMilliseconds is { } ms ? new XAttribute("transitionDur", ms) : null,
            new XAttribute("showBg", zoom.ShowBackground ? 1 : 0),
            new XElement(ZoomPropertiesNamespace + "blipFill", fill.Attributes(), fill.Nodes()),
            new XElement(ZoomPropertiesNamespace + "spPr", shape.Attributes(), shape.Nodes()));
    }

    private static XElement ZoomAlternate(string prefix, XElement native, XElement fallback)
    {
        bool summary = fallback.Name == P + "grpSp";
        var transform = fallback.Element(P + (summary ? "grpSpPr" : "spPr"))!.Element(A + "xfrm")!;
        var attributes = fallback.Element(P + (summary ? "nvGrpSpPr" : "nvPicPr"))!.Element(P + "cNvPr")!.Attributes();
        // Desktop PowerPoint stores the Zoom extension as graphic-frame data inside the choice.
        var frame = new XElement(P + "graphicFrame",
            new XElement(P + "nvGraphicFramePr", new XElement(P + "cNvPr", attributes),
                new XElement(P + "cNvGraphicFramePr", new XElement(A + "graphicFrameLocks", new XAttribute("noChangeAspect", 1))),
                new XElement(P + "nvPr")),
            new XElement(P + "xfrm", transform.Attributes(), transform.Element(A + "off"), transform.Element(A + "ext")),
            new XElement(A + "graphic", new XElement(A + "graphicData", new XAttribute("uri", native.Name.NamespaceName), native)));
        return new XElement(MarkupCompatibility + "AlternateContent", new XAttribute(XNamespace.Xmlns + "mc", MarkupCompatibility),
            new XElement(MarkupCompatibility + "Choice", new XAttribute(XNamespace.Xmlns + prefix, native.Name.Namespace),
                new XAttribute("Requires", prefix), frame),
            new XElement(MarkupCompatibility + "Fallback", fallback));
    }

    private static string ZoomGuid(Guid id) => id.ToString("B").ToUpperInvariant();
}
