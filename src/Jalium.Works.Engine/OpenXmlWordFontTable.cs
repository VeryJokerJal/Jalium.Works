using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string ObfuscatedWordFontType = "application/vnd.openxmlformats-officedocument.obfuscatedFont";
    private static readonly string[] WordFontFaces = ["embedRegular", "embedBold", "embedItalic", "embedBoldItalic"];

    private static TextFontTable? ReadWordFontTable(PackageReader package, string documentPart,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (package.Related(documentPart, "fontTable") is not { } tablePart) return null;
        if (package.TryXml(tablePart) is not { } table || table.Name.LocalName != "fonts")
        {
            notices.Add(Loss("DOC-FONT-TABLE", tablePart, "字体清单部件无法读取。"));
            return null;
        }
        var families = ImmutableArray.CreateBuilder<TextDocumentFont>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int count = 0, total = 0;
        bool unsupported = false;
        foreach (var font in Items(table, "font"))
        {
            package.CheckCancellation();
            string? alternate = Attr(Child(font, "altName"), "val");
            var embedded = font.Elements().Where(element => WordFontFaces.Contains(element.Name.LocalName)).ToArray();
            if (alternate is null && embedded.Length == 0) continue;
            string? family = Attr(font, "name");
            if (!TextFontTable.ValidFamily(family) || families.Count >= TextFontTable.MaximumFamilies || !names.Add(family!))
            {
                unsupported = true;
                continue;
            }
            if (alternate is not null && (!TextFontTable.ValidFamily(alternate) ||
                string.Equals(family, alternate, StringComparison.OrdinalIgnoreCase)))
            {
                unsupported = true;
                alternate = null;
            }
            var faces = ImmutableArray.CreateBuilder<TextEmbeddedFont>();
            var styles = new HashSet<TextFontFaceStyle>();
            foreach (var element in embedded)
            {
                package.CheckCancellation();
                var style = (TextFontFaceStyle)Array.IndexOf(WordFontFaces, element.Name.LocalName);
                bool subset = Attr(element, "subsetted") is "1" or "true" or "on";
                if (count >= TextFontTable.MaximumFaces || !styles.Add(style) ||
                    Attr(element, "id") is not { Length: > 0 } id || package.Related(tablePart, "font", id) is not { } part)
                {
                    unsupported = true;
                    continue;
                }
                try
                {
                    var bytes = package.ReadEmbeddedPart(part, Math.Min(TextFontTable.MaximumFaceBytes, TextFontTable.MaximumBytes - total));
                    string? keyValue = Attr(element, "fontKey");
                    if (Guid.TryParse(keyValue, out var key))
                    {
                        if (key != Guid.Empty) TransformWordFont(bytes, key);
                    }
                    else if (keyValue is not null ||
                        package.ContentTypeOf(part) == ObfuscatedWordFontType) throw new InvalidDataException("缺少有效的嵌入字体键。");
                    if (!TextFontTable.CanEmbed(bytes, subset)) throw new InvalidDataException("字体格式或许可不支持可编辑嵌入。");
                    faces.Add(new(style, ImmutableCollectionsMarshal.AsImmutableArray(bytes), subset));
                    count++;
                    total += bytes.Length;
                }
                catch (InvalidDataException) { unsupported = true; }
            }
            if (alternate is not null || faces.Count != 0) families.Add(new(family!, alternate) { Faces = faces.ToImmutable() });
        }
        if (unsupported)
            notices.Add(Loss("DOC-FONT-EMBEDDING", tablePart, "部分嵌入字体或替换规则超出可编辑范围，原始部件随源文件保留。"));
        return families.Count == 0 ? null : new(families.ToImmutable());
    }

    private static void WriteWordFontTable(PackageWriter package, TextDocument document,
        List<(string Id, string Type, string Target)> relationships)
    {
        if (document.FontTable is not { } table) return;
        const string part = "word/fontTable.xml";
        var fonts = new XElement(W + "fonts", new XAttribute(XNamespace.Xmlns + "w", W), new XAttribute(XNamespace.Xmlns + "r", R));
        var parts = new List<(string, string, string)>();
        foreach (var entry in table.Families)
        {
            package.CheckCancellation();
            var font = new XElement(W + "font", new XAttribute(W + "name", entry.Family));
            if (entry.AlternateName is { } name) font.Add(new XElement(W + "altName", new XAttribute(W + "val", name)));
            foreach (var face in entry.Faces.OrderBy(face => face.Style))
            {
                package.CheckCancellation();
                string partName = $"fonts/font{parts.Count + 1}.odttf", relationship = $"rIdFont{parts.Count + 1}";
                var key = StableIds.From(document.Id.ToString("N"), $"font:{entry.Family}:{face.Style}");
                byte[] bytes = face.Bytes.AsSpan().ToArray();
                TransformWordFont(bytes, key);
                package.AddEmbeddedPart("word/" + partName, bytes, ObfuscatedWordFontType);
                parts.Add((relationship, "font", partName));
                font.Add(new XElement(W + WordFontFaces[(int)face.Style], new XAttribute(R + "id", relationship),
                    new XAttribute(W + "fontKey", key.ToString("B").ToUpperInvariant()),
                    face.IsSubset ? new XAttribute(W + "subsetted", "1") : null));
            }
            fonts.Add(font);
        }
        package.Add(part, fonts, WordMime + "fontTable+xml");
        if (parts.Count != 0) package.Relationships(part, parts.ToArray());
        relationships.Add(("rIdFontTable", "fontTable", "fontTable.xml"));
    }

    private static void TransformWordFont(Span<byte> bytes, Guid key)
    {
        if (bytes.Length < 32) throw new InvalidDataException("嵌入的字体部件长度无效。");
        Span<byte> mask = stackalloc byte[16];
        key.TryWriteBytes(mask, bigEndian: true, out _);
        for (int index = 0; index < 32; index++)
            bytes[index] ^= mask[15 - (index & 15)];
    }
}
