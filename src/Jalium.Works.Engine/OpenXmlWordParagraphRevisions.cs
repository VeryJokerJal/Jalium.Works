using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static TextParagraph ReadWordParagraphProperties(XElement? properties, Guid id, WordNumberingReader numbering,
        HashSet<string>? styleIds, string part, ImmutableArray<CompatibilityNotice>.Builder notices, out bool unsupported,
        bool current = false, bool sectionAtParagraph = false, bool paragraphMark = false)
    {
        string? nativeStyleId = Attr(Child(properties, "pStyle"), "val");
        string? styleId = nativeStyleId is not null && styleIds?.Contains(nativeStyleId) == true ? nativeStyleId : null;
        bool missingStyle = styleIds is not null && nativeStyleId is not null && styleId is null;
        if (missingStyle && !notices.Any(item => item.Code == "DOC-STYLE-REFERENCE"))
            notices.Add(Loss("DOC-STYLE-REFERENCE", part, "部分段落引用了无法使用的样式。编辑副本使用当前文档的默认样式。"));
        string roleText = (nativeStyleId ?? "").Replace(" ", "", StringComparison.Ordinal).ToUpperInvariant();
        int styledLevel = roleText.Length == 8 && roleText.StartsWith("HEADING", StringComparison.Ordinal) && roleText[7] is >= '1' and <= '9'
            ? roleText[7] - '0' : 0;
        int? outlineLevel = ReadWordOutline(Attr(Child(properties, "outlineLvl"), "val")) ??
            (styleId is null && styledLevel >= 3 ? styledLevel : roleText == "SUBTITLE" ? 0 : null);
        string? nativeAlignment = Attr(Child(properties, "jc"), "val");
        var alignment = ReadWordAlignment(nativeAlignment);
        var list = numbering.Read(properties, out bool suppressStyleNumbering);
        if (list is { FromParagraphStyle: true } && nativeStyleId is not null && styleId is null)
            list = list with { FromParagraphStyle = false };
        unsupported = !current && (missingStyle || nativeAlignment is not null && alignment is null ||
            Child(properties, "numPr") is not null && list is null && !suppressStyleNumbering);
        var layout = ReadWordParagraphLayout(properties, ref unsupported);
        unsupported |= properties?.Elements().Any(item => item.Name.LocalName is not
            ("pStyle" or "jc" or "numPr" or "kinsoku" or "autoSpaceDE" or "autoSpaceDN" or "outlineLvl" or "snapToGrid" or "suppressLineNumbers")
            && !IsWordPaginationProperty(item.Name.LocalName)
            && !IsWordParagraphLayout(item.Name.LocalName)
            && !(item.Name.LocalName == "rPr" && item.Elements().All(property => property.Name.LocalName is "lang" or "noProof" ||
                paragraphMark && property.Name.LocalName is "ins" or "del"))
            && !(current && item.Name.LocalName == "pPrChange")
            && !(sectionAtParagraph && item.Name.LocalName == "sectPr")) == true;
        var typography = new TextTypography(Flag("kinsoku"), Flag("autoSpaceDE"), Flag("autoSpaceDN")) { SnapToGrid = Flag("snapToGrid") };
        var marker = Child(properties, "rPr");
        string? language = ReadProofingLanguage(marker);
        bool noProof = PageFlag(Child(marker, "noProof"));
        return new(id, [], TextStyleResolver.RoleFor(nativeStyleId), alignment ?? ParagraphAlignment.Left)
        {
            StyleId = styleId,
            ExplicitAlignment = alignment == ParagraphAlignment.Left,
            Numbering = list,
            SuppressStyleNumbering = suppressStyleNumbering,
            Typography = typography == new TextTypography() ? null : typography,
            Pagination = ReadWordPagination(properties),
            Layout = layout,
            SuppressLineNumbering = Flag("suppressLineNumbers") == true,
            OutlineLevel = outlineLevel,
            Proofing = language is not null || noProof ? new(language, noProof) : null
        };

        bool? Flag(string name) => Child(properties, name) is { } flag ? PageFlag(flag) : null;
    }
}
