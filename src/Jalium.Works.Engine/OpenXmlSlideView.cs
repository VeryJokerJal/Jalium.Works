using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly XNamespace LayoutView = "urn:jalium:works:presentation:view:1";
    private const string LayoutViewExtension = "{2B5DA8B6-254D-4917-A923-DAC46FD82B07}";

    private static SlideViewSettings? ReadPresentationView(PackageReader package, string presentationPart,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (package.Related(presentationPart, "viewProps") is not { } part) return null;
        var root = package.TryXml(part);
        if (root?.Name.LocalName != "viewPr")
        {
            notices.Add(Loss("PPT-VIEW", part, "无法读取演示文稿的编辑视图设置。"));
            return null;
        }
        var slide = Child(Child(root, "slideViewPr"), "cSldViewPr");
        var spacing = Child(root, "gridSpacing");
        var options = Items(Child(root, "extLst"), "ext").FirstOrDefault(item => Attr(item, "uri") == LayoutViewExtension)?.Element(LayoutView + "layout");
        bool limited = false;
        double gridWidth = ReadInterval("cx"), gridHeight = ReadInterval("cy");
        var guides = ImmutableArray.CreateBuilder<SlideGuide>();
        var lines = new HashSet<(SlideGuideOrientation Axis, int Position)>();
        var ids = new HashSet<Guid>();
        int index = 0;
        foreach (var guide in Items(Child(slide, "guideLst"), "guide"))
        {
            package.CheckCancellation();
            Guid id = package.Identity($"view:guide:{index++}");
            bool valid = int.TryParse(Attr(guide, "pos") ?? "0", NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int position);
            string? orientation = Attr(guide, "orient");
            var axis = orientation == "horz" ? SlideGuideOrientation.Horizontal : SlideGuideOrientation.Vertical;
            if (!valid || position is < -115_200 or > 115_200 || orientation is not (null or "horz" or "vert") ||
                guides.Count >= SlideViewSettings.MaximumGuides || !ids.Add(id) || !lines.Add((axis, position)))
            { limited = true; continue; }
            guides.Add(new(id, axis, position / 8d));
        }
        if (limited)
            notices.Add(Loss("PPT-VIEW", part, "部分参考线或网格间距超出可编辑范围。"));
        return new(gridWidth, gridHeight, Flag(options, "grid", false), Flag(options, "rulers", false), Flag(slide, "showGuides", true),
            Flag(slide, "snapToGrid", true), Flag(options, "snapToGuides", true), Flag(slide, "snapToObjects", false)) { Guides = guides.ToImmutable() };

        double ReadInterval(string key)
        {
            var raw = Attr(spacing, key);
            if (raw is null) return 4;
            double value = Number(raw, double.NaN) / EmuPerPoint;
            if (SlideViewSettings.ValidInterval(value)) return value;
            limited = true;
            return 4;
        }

        static bool Flag(XElement? element, string name, bool fallback) => Attr(element, name) switch
        { "1" or "true" => true, "0" or "false" => false, _ => fallback };
    }

    private static void WritePresentationView(PackageWriter package, SlideViewSettings? settings,
        List<(string Id, string Type, string Target)> relationships)
    {
        if (settings is null) return;
        relationships.Add(("rIdViewProperties", "viewProps", "viewProps.xml"));
        var guideList = new XElement(P + "guideLst");
        for (int i = 0; i < settings.Guides.Length; i++)
        {
            var guide = settings.Guides[i];
            package.Identity($"view:guide:{i}", guide.Id);
            guideList.Add(new XElement(P + "guide",
                new XAttribute("orient", guide.Orientation == SlideGuideOrientation.Horizontal ? "horz" : "vert"),
                new XAttribute("pos", SlideViewSettings.NativeCoordinate(guide.Position))));
        }
        var view = new XElement(P + "cViewPr", new XAttribute("varScale", 1),
            new XElement(P + "scale", new XElement(A + "sx", new XAttribute("n", 1), new XAttribute("d", 1)),
                new XElement(A + "sy", new XAttribute("n", 1), new XAttribute("d", 1))),
            new XElement(P + "origin", new XAttribute("x", 0), new XAttribute("y", 0)));
        package.Add("ppt/viewProps.xml", new XElement(P + "viewPr", DeckNamespaces(),
            new XElement(P + "slideViewPr", new XElement(P + "cSldViewPr",
                new XAttribute("showGuides", settings.ShowGuides ? 1 : 0), new XAttribute("snapToGrid", settings.SnapToGrid ? 1 : 0),
                new XAttribute("snapToObjects", settings.SnapToObjects ? 1 : 0), view, settings.Guides.IsEmpty ? null : guideList)),
            new XElement(P + "gridSpacing", new XAttribute("cx", Emu(settings.GridWidth)), new XAttribute("cy", Emu(settings.GridHeight))),
            new XElement(P + "extLst", new XElement(P + "ext", new XAttribute("uri", LayoutViewExtension),
                new XElement(LayoutView + "layout", new XAttribute("grid", settings.ShowGrid ? 1 : 0),
                    new XAttribute("rulers", settings.ShowRulers ? 1 : 0), new XAttribute("snapToGuides", settings.SnapToGuides ? 1 : 0))))),
            DeckMime + "viewProps+xml");
    }
}
