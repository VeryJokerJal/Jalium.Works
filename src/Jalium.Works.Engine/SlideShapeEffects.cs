using System.Globalization;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

/// <summary>All distances are points, direction is clockwise degrees and opacity is in [0, 1].</summary>
public sealed record SlideShadow(string Color = "#122138", double Opacity = .32, double Blur = 8,
    double Distance = 5, double Direction = 90, bool RotateWithShape = false);
public sealed record SlideGlow(string Color = "#5C65E6", double Opacity = .5, double Radius = 9);
public sealed record SlideReflection(double Distance = 3, double Opacity = .4, double Extent = .55);
public sealed record SlideDepth(double Height = 8, string Color = "#27395A");

[Flags]
public enum SlideEffectKind
{
    None = 0, Shadow = 1, Glow = 2, Reflection = 4, SoftEdge = 8, Depth = 16,
    InnerShadow = 32, Blur = 64, PresetShadow = 128, FillOverlay = 256, EffectGraph = 512,
    Scene = 1024, Other = 2048
}

/// <summary>Rendering and persistence are independent. A static preview never replaces editable DrawingML.</summary>
public sealed record SlideEffectCapabilities(SlideEffectKind Present, SlideEffectKind StaticPreview,
    SlideEffectKind PreservedOnly, bool RequiresSourcePackage)
{
    /// <summary>When set, these effects replace the entire local stack for display only.</summary>
    public SlideEffectKind ApprovedAppearance { get; init; }
}

/// <summary>Bounded, inert DrawingML for one object's explicit effects, plus typed projections for rendering.
/// Preserves the original effect graph, colors and model parameters across edits and JSON snapshots.</summary>
public sealed partial record SlideShapeEffects
{
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private const string SourceOnly = "<effects sourceOnly=\"1\" />";
    private const int MaximumCharacters = 65_536;
    private const double Units = PresentationPageSize.EmuPerPoint;
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public string DrawingXml { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ApprovedPreviewXml => ApprovedPreview?.DrawingXml;
    [JsonIgnore] public SlideShapeEffects? ApprovedPreview { get; }
    [JsonIgnore] internal SlideShapeEffects Display => ApprovedPreview ?? this;
    [JsonIgnore] public SlideShadow? Shadow { get; }
    [JsonIgnore] public SlideGlow? Glow { get; }
    [JsonIgnore] public SlideReflection? Reflection { get; }
    [JsonIgnore] public double? SoftEdge { get; }
    [JsonIgnore] public SlideDepth? Depth { get; }
    [JsonIgnore] public SlideEffectKind Present { get; }
    [JsonIgnore] public bool RequiresSourcePackage => DrawingXml == SourceOnly;

    [JsonConstructor]
    public SlideShapeEffects(string drawingXml, string? approvedPreviewXml = null)
    {
        if (drawingXml == SourceOnly)
        {
            if (approvedPreviewXml is not null) throw new InvalidDataException("依赖原文件的效果不能指定替代预览。");
            DrawingXml = SourceOnly;
            Present = SlideEffectKind.Other;
            return;
        }
        var root = ReadRoot(drawingXml);
        DrawingXml = root.ToString(System.Xml.Linq.SaveOptions.DisableFormatting);
        var list = root.Element(A + "effectLst");
        if (list is not null)
        {
            if (!Plain(list) || list.Elements().GroupBy(n => n.Name).Any(g => g.Count() > 1))
                Present |= SlideEffectKind.Other;
            foreach (var node in list.Elements()) Present |= Kind(node.Name.LocalName);
            Shadow = ReadShadow(list.Element(A + "outerShdw"));
            Glow = ReadGlow(list.Element(A + "glow"));
            Reflection = ReadReflection(list.Element(A + "reflection"));
            if (list.Element(A + "softEdge") is { } edge && Plain(edge, "rad") && !edge.HasElements &&
                Points(edge, "rad", 0) is > 0 and <= 256 and var radius)
                SoftEdge = radius;
        }
        if (root.Element(A + "effectDag") is not null) Present |= SlideEffectKind.EffectGraph;
        if (root.Element(A + "sp3d") is { } volume)
        {
            Present |= SlideEffectKind.Depth;
            Depth = ReadDepth(volume, root.Element(A + "scene3d"));
        }
        if (Depth is null && root.Element(A + "scene3d") is not null) Present |= SlideEffectKind.Scene;
        if (approvedPreviewXml is not null)
        {
            var preview = new SlideShapeEffects(approvedPreviewXml);
            if (Present == Renderable || preview.Present == SlideEffectKind.None || preview.Present != preview.Renderable)
                throw new InvalidDataException("只有需要保留原始参数的效果才能指定完整可显示的替代预览。");
            ApprovedPreview = preview;
        }
    }

    /// <summary>Builds a native set of effects. Use null on SlideObject.Effects to remove all local effects.</summary>
    public static SlideShapeEffects Create(SlideShadow? shadow = null, SlideGlow? glow = null,
        SlideReflection? reflection = null, double? softEdge = null, SlideDepth? depth = null)
    {
        if (shadow is null && glow is null && reflection is null && softEdge is null && depth is null)
            throw new ArgumentException("请至少选择一种形状效果。");
        var list = new XElement(A + "effectLst");
        if (glow is { } light)
            list.Add(new XElement(A + "glow", Measure("rad", light.Radius, positive: true), Paint(light.Color, light.Opacity)));
        if (shadow is { } shade)
        {
            if (!(shade.Direction is >= 0 and < 360)) throw new ArgumentOutOfRangeException(nameof(shadow));
            list.Add(new XElement(A + "outerShdw", Measure("blurRad", shade.Blur), Measure("dist", shade.Distance),
                new XAttribute("dir", Math.Min(21_599_999, (int)Math.Round(shade.Direction * 60_000))),
                new XAttribute("algn", "ctr"), new XAttribute("rotWithShape", shade.RotateWithShape ? 1 : 0),
                Paint(shade.Color, shade.Opacity)));
        }
        if (reflection is { } mirror)
        {
            if (!(mirror.Extent is >= .01 and <= 1)) throw new ArgumentOutOfRangeException(nameof(reflection));
            list.Add(new XElement(A + "reflection", Percent("stA", mirror.Opacity), Percent("endA", 0),
                Percent("endPos", mirror.Extent), Measure("dist", mirror.Distance), new XAttribute("dir", 5_400_000),
                new XAttribute("fadeDir", 5_400_000), new XAttribute("sy", -100_000), new XAttribute("algn", "bl"),
                new XAttribute("rotWithShape", 1)));
        }
        if (softEdge is { } radius) list.Add(new XElement(A + "softEdge", Measure("rad", radius, positive: true)));

        var root = Root();
        if (list.HasElements) root.Add(list);
        if (depth is { } volume)
        {
            root.Add(new XElement(A + "scene3d", new XElement(A + "camera", new XAttribute("prst", "obliqueTopLeft")),
                new XElement(A + "lightRig", new XAttribute("rig", "threePt"), new XAttribute("dir", "t"))));
            root.Add(new XElement(A + "sp3d", Measure("extrusionH", volume.Height, positive: true),
                new XAttribute("prstMaterial", "matte"), new XElement(A + "extrusionClr", Paint(volume.Color, 1))));
        }
        return new(root.ToString(System.Xml.Linq.SaveOptions.DisableFormatting));

        static XAttribute Measure(string name, double points, bool positive = false)
        {
            if (!(points is >= 0 and <= 256) || positive && Math.Round(points * Units) < 1)
                throw new ArgumentOutOfRangeException(name, "效果长度应在 0 到 256 磅之间，半径与厚度须为正。");
            return new(name, (int)Math.Round(points * Units));
        }
        static XAttribute Percent(string name, double value) => value is >= 0 and <= 1
            ? new(name, (int)Math.Round(value * 100_000)) : throw new ArgumentOutOfRangeException(name);
        static XElement Paint(string color, double opacity) => ValidRgb(color)
            ? new(A + "srgbClr", new XAttribute("val", color[1..].ToUpperInvariant()),
                opacity == 1 ? null : new XElement(A + "alpha", Percent("val", opacity)))
            : throw new ArgumentException("形状效果颜色应为 #RRGGBB。");
    }

    private SlideEffectKind Renderable =>
        (Shadow is null ? 0 : SlideEffectKind.Shadow) |
        (Glow is null ? 0 : SlideEffectKind.Glow) |
        (Reflection is null ? 0 : SlideEffectKind.Reflection) |
        (SoftEdge is null ? 0 : SlideEffectKind.SoftEdge) |
        (Depth is null ? 0 : SlideEffectKind.Depth);

    public SlideEffectCapabilities Capabilities(SlideObject item)
    {
        ArgumentNullException.ThrowIfNull(item);
        bool supported = SupportsSilhouette(item);
        var painted = supported ? Renderable : SlideEffectKind.None;
        return new(Present, painted, Present & ~painted, RequiresSourcePackage)
        {
            ApprovedAppearance = supported && ApprovedPreview is { } preview ? preview.Present : SlideEffectKind.None
        };
    }

    /// <summary>Chooses a static approximation for Works only. Null restores the default rendering.
    /// All original DrawingML parameters remain intact, including those Works cannot render.</summary>
    public SlideShapeEffects WithApprovedPreview(SlideShapeEffects? preview)
    {
        if (preview?.ApprovedPreview is not null)
            throw new ArgumentException("替代预览不能再包含其他替代预览。", nameof(preview));
        return new(DrawingXml, preview?.DrawingXml);
    }

    internal static string Describe(SlideEffectKind kinds)
    {
        List<string> labels = [];
        void Add(SlideEffectKind flag, string label) { if ((kinds & flag) != 0) labels.Add(label); }
        Add(SlideEffectKind.Shadow, "外阴影");
        Add(SlideEffectKind.Glow, "发光");
        Add(SlideEffectKind.Reflection, "倒影");
        Add(SlideEffectKind.SoftEdge, "柔化边缘");
        Add(SlideEffectKind.Depth, "立体");
        Add(SlideEffectKind.InnerShadow, "内阴影");
        Add(SlideEffectKind.Blur, "模糊");
        Add(SlideEffectKind.PresetShadow, "预设阴影");
        Add(SlideEffectKind.FillOverlay, "填充叠加");
        Add(SlideEffectKind.EffectGraph, "组合效果");
        Add(SlideEffectKind.Scene, "三维场景");
        Add(SlideEffectKind.Other, "其他效果");
        return string.Join("、", labels);
    }

    internal static IEnumerable<SlideObject> MasterArtwork(PresentationDocument document) =>
        (document.Design?.Masters ?? []).SelectMany(master => SlideObjectTree.All(master.Artwork))
        .Concat((document.Design?.Layouts ?? []).SelectMany(layout => SlideObjectTree.All(layout.Artwork)))
        .Concat(SlideObjectTree.All(document.HandoutMaster?.Artwork ?? []))
        .Concat(SlideObjectTree.All(document.NotesMaster?.Artwork ?? []));

    public static bool SupportsSilhouette(SlideObject item) =>
        item.Kind is SlideObjectKind.Rectangle or SlideObjectKind.Ellipse or SlideObjectKind.Text && ValidRgb(item.Fill);

    internal static bool HasContainer(SlideObject item) =>
        item.Kind is not (SlideObjectKind.Table or SlideObjectKind.Chart) && item.Group?.Diagram is null;

    private static bool ValidRgb(string? color) => color is { Length: 7 } && color[0] == '#' &&
        uint.TryParse(color.AsSpan(1), NumberStyles.AllowHexSpecifier, Invariant, out _);
}
