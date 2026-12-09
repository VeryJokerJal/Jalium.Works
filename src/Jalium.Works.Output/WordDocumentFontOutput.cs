using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    internal static TextDocumentFont ReadWordEmbeddedFont(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length > TextFontTable.MaximumFaceBytes)
            throw new InvalidDataException("字体文件超出 24 MiB 的容量。");
        byte[] data = bytes.ToArray();
        if (!TextFontTable.CanEmbed(data))
            throw new InvalidDataException("请选择允许可编辑嵌入的静态 TrueType 字体。");
        if (!ManagedOpenTypeFace.TryOpen(data, 0, out var face) || !CanUse(face) || !TextFontTable.ValidFamily(face.FamilyName))
            throw new InvalidDataException("无法识别字体名称、字形或字符映射。");
        var style = (face.Weight >= 700, face.Italic) switch
        {
            (true, true) => TextFontFaceStyle.BoldItalic,
            (true, false) => TextFontFaceStyle.Bold,
            (false, true) => TextFontFaceStyle.Italic,
            _ => TextFontFaceStyle.Regular
        };
        return new(face.FamilyName)
        {
            Faces = [new(style, ImmutableCollectionsMarshal.AsImmutableArray(data))]
        };
    }

    internal static (int PageCount, ImmutableArray<FixedPageFontUse> Fonts, bool Complete, ImmutableDictionary<WordLayoutAnchor, WordAnchorPage> Annotations)
        InspectWordFontLayout(DocumentSnapshot snapshot, ImmutableArray<WordLayoutAnchor> anchors, CultureInfo culture, CancellationToken token)
    {
        var fonts = new FixedPageFontCollector();
        var locator = new WordAnchorLocator(anchors);
        using var renderer = new PageRenderer(snapshot, token, culture: culture) { FontUsage = fonts };
        int pages = renderer.GetWordPreviewPageBounds((TextDocument)snapshot.Document, locator).Length;
        return (pages, fonts.Snapshot(), fonts.IsComplete, locator.Complete());
    }
}
