using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

public sealed partial record SlideShapeEffects
{
    private static XElement Root() => new("effects", new XAttribute(XNamespace.Xmlns + "a", A.NamespaceName));

    internal static bool IsEffect(XElement node) => node.Name.Namespace == A &&
        node.Name.LocalName is "effectLst" or "effectDag" or "scene3d" or "sp3d";

    internal static SlideShapeEffects? Read(XElement? properties)
    {
        var nodes = properties?.Elements().Where(IsEffect).ToArray();
        if (nodes is not { Length: > 0 }) return null;
        if (nodes.Length > 3 || nodes.SelectMany(n => n.DescendantsAndSelf()).Take(513).Count() > 512)
            return new(SourceOnly);
        var root = Root();
        foreach (var node in nodes) root.Add(new XElement(node));
        SlideShapeEffects original;
        try { original = new(root.ToString(System.Xml.Linq.SaveOptions.DisableFormatting)); }
        catch (InvalidDataException) { return new(SourceOnly); }
        var ext = properties!.Element(A + "extLst")?.Elements(A + "ext").Where(IsPreview).Take(2).ToArray();
        if (ext is not [var container] || container.Elements().ToArray() is not [var preview] ||
            preview.HasElements || (string?)preview.Attribute("version") != "1" ||
            (string?)preview.Attribute("source") != original.SourceDigest || preview.Value.Length > MaximumCharacters)
            return original;
        // An obsolete, ambiguous or malformed preview must never hide or invalidate the original stack.
        try { return new(original.DrawingXml, preview.Value); }
        catch (InvalidDataException) { return original; }
    }

    private const string PreviewUri = "{6D5DAA9F-2BFA-47A7-A5D4-D62F594803D2}";
    private static readonly XName PreviewName = XName.Get("effectPreview", "urn:jalium:works:slide-effects:1");
    private string SourceDigest => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(DrawingXml)));
    private static bool IsPreview(XElement extension) =>
        (string?)extension.Attribute("uri") == PreviewUri && extension.Element(PreviewName) is not null;

    private XElement PreviewExtension() => new(A + "ext", new XAttribute("uri", PreviewUri),
        new XElement(PreviewName, new XAttribute("version", "1"), new XAttribute("source", SourceDigest), ApprovedPreviewXml));

    internal IEnumerable<XElement> Elements()
    {
        if (RequiresSourcePackage)
            throw new InvalidDataException("此形状的效果引用原文件资源。请保留原始 PPTX 包，或明确移除不兼容的效果后再另存。");
        foreach (var node in ReadRoot(DrawingXml).Elements()) yield return new XElement(node);
        if (ApprovedPreview is not null) yield return new XElement(A + "extLst", PreviewExtension());
    }

    // Editing one toggle should not rewrite untouched native attributes, including alignment
    // and identity transforms that the simplified inspector does not expose.
    internal SlideShapeEffects KeepNativeSettingsFrom(SlideShapeEffects original)
    {
        if (original.Present != original.Renderable || Present != Renderable)
            throw new InvalidOperationException("不能用局部编辑覆盖只能保留的效果。");
        var oldRoot = ReadRoot(original.DrawingXml);
        var updated = ReadRoot(DrawingXml);
        var prior = oldRoot.Element(A + "effectLst");
        var list = updated.Element(A + "effectLst");
        CopyPart("outerShdw", Shadow == original.Shadow);
        CopyPart("glow", Glow == original.Glow);
        CopyPart("reflection", Reflection == original.Reflection);
        CopyPart("softEdge", SoftEdge == original.SoftEdge);
        if (Depth is not null && original.Depth is not null)
        {
            updated.Element(A + "scene3d")!.ReplaceWith(new XElement(oldRoot.Element(A + "scene3d")!));
            if (Depth == original.Depth) updated.Element(A + "sp3d")!.ReplaceWith(new XElement(oldRoot.Element(A + "sp3d")!));
        }
        return new(updated.ToString(System.Xml.Linq.SaveOptions.DisableFormatting));

        void CopyPart(string name, bool equal)
        {
            if (prior?.Element(A + name) is not { } old || list?.Element(A + name) is not { } next) return;
            if (equal) next.ReplaceWith(new XElement(old));
            else if (name is "outerShdw" or "reflection")
                foreach (var key in new[] { "algn", "sx", "sy", "kx", "ky" })
                    next.SetAttributeValue(key, (string?)old.Attribute(key));
        }
    }

    internal static void Patch(XElement properties, SlideShapeEffects? effects)
    {
        var extensions = properties.Element(A + "extLst");
        if (extensions is not null)
        {
            foreach (var extension in extensions.Elements(A + "ext").Where(IsPreview).ToArray())
            {
                extension.Elements(PreviewName).Remove();
                if (!extension.HasElements) extension.Remove();
            }
        }
        // For a preview-only edit leave the source nodes (and their namespace declarations) in place.
        if (effects?.DrawingXml != Read(properties)?.DrawingXml)
        {
            properties.Elements().Where(IsEffect).Remove();
            if (effects is not null)
            {
                var nodes = effects.Elements().Where(IsEffect);
                if (extensions is not null) extensions.AddBeforeSelf(nodes);
                else properties.Add(nodes);
            }
        }
        if (effects?.ApprovedPreview is not null)
        {
            if (extensions is null) properties.Add(extensions = new XElement(A + "extLst"));
            extensions.Add(effects.PreviewExtension());
        }
        else if (extensions is { HasElements: false } && !extensions.HasAttributes) extensions.Remove();
    }

    // Accept only a small, relationship-free DrawingML subtree. Never copy arbitrary foreign nodes
    // or resolve references from a clipboard payload or a JSON snapshot into an output package.
    private static XElement ReadRoot(string xml)
    {
        static InvalidDataException Invalid() => new("形状效果超出可独立保存的 DrawingML 范围。");
        if (string.IsNullOrEmpty(xml) || xml.Length > MaximumCharacters) throw Invalid();
        try
        {
            using var text = new StringReader(xml);
            using var reader = XmlReader.Create(text, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreWhitespace = true,
                MaxCharactersInDocument = MaximumCharacters
            });
            var root = XElement.Load(reader);
            if (root.Name != "effects" || !root.HasElements || root.Attributes().Any(attr => !attr.IsNamespaceDeclaration) ||
                root.Elements().Any(child => !IsEffect(child)) || root.Elements().GroupBy(child => child.Name).Any(group => group.Count() > 1) ||
                root.Element(A + "effectLst") is not null && root.Element(A + "effectDag") is not null) throw Invalid();
            int count = 0;
            foreach (var node in root.Descendants())
            {
                if (++count > 512 || node.Ancestors().Take(25).Count() > 24 || node.Name.Namespace != A ||
                    node.Name.LocalName is "hlinkClick" or "hlinkHover" or "blip" or "extLst" or "graphicData" or "oleObj" ||
                    node.Attributes().Any(attr => !attr.IsNamespaceDeclaration && (attr.Name.Namespace != XNamespace.None ||
                        attr.Value.Length > 1024))) throw Invalid();
            }
            if (root.DescendantNodes().Any(node => node is not XElement)) throw Invalid();
            return root;
        }
        catch (XmlException error) { throw new InvalidDataException("无效的形状效果标记。", error); }
    }

    private static SlideEffectKind Kind(string name) => name switch
    {
        "outerShdw" => SlideEffectKind.Shadow, "glow" => SlideEffectKind.Glow,
        "reflection" => SlideEffectKind.Reflection, "softEdge" => SlideEffectKind.SoftEdge,
        "innerShdw" => SlideEffectKind.InnerShadow, "blur" => SlideEffectKind.Blur,
        "prstShdw" => SlideEffectKind.PresetShadow, "fillOverlay" => SlideEffectKind.FillOverlay,
        _ => SlideEffectKind.Other
    };

    private static bool Plain(XElement node, params string[] names) =>
        node.Attributes().All(a => a.IsNamespaceDeclaration || names.Contains(a.Name.LocalName));

    private static double Scalar(XElement node, string key, double fallback)
    {
        if (node.Attribute(key) is not { } attribute) return fallback;
        return long.TryParse(attribute.Value, NumberStyles.Integer, Invariant, out var value) ? value : double.NaN;
    }

    private static double Points(XElement node, string key, double fallback) => Scalar(node, key, fallback * Units) / Units;

    private static (string? Color, double Opacity) ReadColor(XElement node)
    {
        if (node.Elements().ToArray() is not [var rgb] || rgb.Name != A + "srgbClr" || !Plain(rgb, "val")) return default;
        var color = "#" + (string?)rgb.Attribute("val");
        if (!ValidRgb(color)) return default;
        if (!rgb.HasElements) return (color, 1);
        if (rgb.Elements().ToArray() is not [var alpha] || alpha.Name != A + "alpha" || !Plain(alpha, "val") || alpha.HasElements)
            return default;
        var opacity = Scalar(alpha, "val", -1) / 100_000;
        return opacity is >= 0 and <= 1 ? (color, opacity) : default;
    }

    private static SlideShadow? ReadShadow(XElement? node)
    {
        if (node is null || !Plain(node, "blurRad", "dist", "dir", "algn", "rotWithShape", "sx", "sy", "kx", "ky") ||
            !Identity(node, 100_000)) return null;
        double angle = Scalar(node, "dir", 0) / 60_000;
        double distance = Points(node, "dist", 0), blur = Points(node, "blurRad", 0);
        var (color, opacity) = ReadColor(node);
        string? rotate = (string?)node.Attribute("rotWithShape");
        return color is not null && angle is >= 0 and < 360 && distance is >= 0 and <= 256 && blur is >= 0 and <= 256 &&
            rotate is null or "1" or "0" or "true" or "false"
            ? new(color, opacity, blur, distance, angle, rotate is not ("0" or "false")) : null;
    }

    private static bool Identity(XElement node, int y) => Scalar(node, "sx", 100_000) == 100_000 &&
        Scalar(node, "sy", 100_000) == y && Scalar(node, "kx", 0) == 0 && Scalar(node, "ky", 0) == 0;

    private static SlideGlow? ReadGlow(XElement? node)
    {
        if (node is null || !Plain(node, "rad")) return null;
        var (color, opacity) = ReadColor(node);
        var radius = Points(node, "rad", 0);
        return radius is > 0 and <= 256 && color is not null ? new(color, opacity, radius) : null;
    }

    private static SlideReflection? ReadReflection(XElement? node)
    {
        if (node is null || node.HasElements || !Identity(node, -100_000) ||
            !Plain(node, "dist", "dir", "stA", "stPos", "endA", "endPos", "fadeDir", "algn", "sx", "sy", "kx", "ky", "rotWithShape", "blurRad") ||
            (string?)node.Attribute("algn") is not ("bl" or "b" or "br") ||
            (string?)node.Attribute("rotWithShape") is not (null or "1" or "true") ||
            Scalar(node, "dir", 0) != 5_400_000 || Scalar(node, "fadeDir", 5_400_000) != 5_400_000 ||
            Scalar(node, "stPos", 0) != 0 || Scalar(node, "endA", 0) != 0 || Scalar(node, "blurRad", 0) != 0) return null;
        double distance = Points(node, "dist", 0), opacity = Scalar(node, "stA", 100_000) / 100_000,
            extent = Scalar(node, "endPos", 100_000) / 100_000;
        return distance is >= 0 and <= 256 && opacity is >= 0 and <= 1 && extent is >= .01 and <= 1
            ? new(distance, opacity, extent) : null;
    }

    private static SlideDepth? ReadDepth(XElement volume, XElement? scene)
    {
        if (scene is null || !Plain(scene) || scene.Elements().ToArray() is not [var camera, var light] ||
            camera.Name != A + "camera" || light.Name != A + "lightRig" || camera.HasElements || light.HasElements ||
            !Plain(camera, "prst") || !Plain(light, "rig", "dir") || (string?)camera.Attribute("prst") != "obliqueTopLeft" ||
            (string?)light.Attribute("rig") != "threePt" || (string?)light.Attribute("dir") != "t" ||
            !Plain(volume, "extrusionH", "prstMaterial") || (string?)volume.Attribute("prstMaterial") != "matte" ||
            volume.Elements().ToArray() is not [var tint] || tint.Name != A + "extrusionClr" || !Plain(tint)) return null;
        var (color, opacity) = ReadColor(tint);
        var height = Points(volume, "extrusionH", 0);
        return height is > 0 and <= 256 && color is not null && opacity == 1 ? new(height, color) : null;
    }
}
