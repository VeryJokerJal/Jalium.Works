using System.Collections.Immutable;
using System.Text;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string WordMime = "application/vnd.openxmlformats-officedocument.wordprocessingml.";

    private static bool PageFlag(XElement? element) => element is not null && Attr(element, "val") is not ("0" or "false" or "off");

    private static PageHeaderFooter? ReadPageHeaderFooter(PackageReader package, string part, XElement? section,
        XElement? margins, bool even, ImmutableArray<CompatibilityNotice>.Builder notices, int sectionIndex,
        WordWatermarkReader watermarkReader, Dictionary<TextPageVariant, TextPageWatermark?> watermarks)
    {
        var references = section?.Elements().Where(node => node.Name.LocalName is "headerReference" or "footerReference").ToArray() ?? [];
        bool first = PageFlag(Child(section, "titlePg"));
        double headerDistance = Number(Attr(margins, "header"), 480) / 20;
        double footerDistance = Number(Attr(margins, "footer"), 480) / 20;
        if (references.Length == 0 && !first && !even && headerDistance == 24 && footerDistance == 24)
            return null;

        var bands = new Dictionary<(string Type, string Variant), RunningPageText>();
        foreach (var reference in references)
        {
            string type = reference.Name.LocalName == "headerReference" ? "header" : "footer";
            string variant = Attr(reference, "type") ?? "default";
            string? id = RelationshipId(reference);
            if (variant is not ("default" or "first" or "even") || id is null ||
                package.Related(part, type, id) is not { } location || package.TryXml(location) is not { } root)
            {
                notices.Add(Loss("DOC-RUNNING-REFERENCE", part, "部分页眉或页脚的引用无法解析。"));
                continue;
            }
            var decoration = type == "header" ? watermarkReader.Read(root, location) : null;
            if (type == "header") watermarks.TryAdd(NativeVariant(variant), decoration?.Watermark);
            if (type == "header" && package.Identity(InheritedDecorativeHeaderKey(sectionIndex, variant)) == DecorationMarker) continue;
            if (!bands.TryAdd((type, variant), ReadRunningText(root, location, notices, decoration?.Element)))
                notices.Add(Loss("DOC-RUNNING-REFERENCE", location, "同一页类别有多个页眉或页脚引用，当前保留第一个。"));
        }
        if (!double.IsFinite(headerDistance) || headerDistance is < 0 or > 14_400 ||
            !double.IsFinite(footerDistance) || footerDistance is < 0 or > 14_400)
        {
            notices.Add(Loss("DOC-RUNNING-DISTANCE", part, "页眉或页脚的物理距离超出支持范围，预览使用默认距离。"));
            headerDistance = footerDistance = 24;
        }
        return new PageHeaderFooter(
            bands.GetValueOrDefault(("header", "default")), bands.GetValueOrDefault(("footer", "default")),
            bands.GetValueOrDefault(("header", "first")), bands.GetValueOrDefault(("footer", "first")),
            bands.GetValueOrDefault(("header", "even")), bands.GetValueOrDefault(("footer", "even")),
            first, even, headerDistance, footerDistance);

    }

    private static RunningPageText ReadRunningText(XElement root, string location, ImmutableArray<CompatibilityNotice>.Builder notices, XElement? watermark = null)
    {
        var paragraphs = Items(root, "p").Where(HasContent).ToArray();
        var alignment = ParagraphAlign(paragraphs.FirstOrDefault());
        if (root.Elements().Any(node => node.Name.LocalName != "p") || paragraphs.Any(node => ParagraphAlign(node) != alignment)
            || paragraphs.Any(node => Child(node, "pPr")?.Elements().Any(child => child.Name.LocalName is not ("jc" or "pStyle")) == true))
            notices.Add(Loss("DOC-RUNNING-STRUCTURE", location, "页眉页脚中的表格、结构和段落级格式简化为连续文本。"));
        string content = string.Join('\n', paragraphs.Select(Parse));
        if (content.Length > RunningPageText.MaximumLength)
        {
            content = content[..RunningPageText.MaximumLength];
            notices.Add(Loss("DOC-RUNNING-LENGTH", location, "页眉或页脚文本超出编辑容量，超出部分保留在原文件。"));
        }
        return new RunningPageText(content, alignment);

        bool HasContent(XElement node) => watermark is null || !node.Descendants().Contains(watermark) ||
            node.Elements().Any(item => item.Name.LocalName is not ("pPr" or "r") || Items(item, "t").Any() ||
                item.Name.LocalName == "r" && item.Elements().Any(leaf => leaf.Name.LocalName != "rPr" && !ReferenceEquals(leaf, watermark)));

        static ParagraphAlignment ParagraphAlign(XElement? node) => Attr(Child(Child(node, "pPr"), "jc"), "val") switch
        {
            "center" => ParagraphAlignment.Center, "right" or "end" => ParagraphAlignment.Right, _ => ParagraphAlignment.Left
        };

        string Parse(XElement paragraph)
        {
            var result = new StringBuilder();
            StringBuilder? instruction = null;
            var fallback = new StringBuilder();
            bool unsupported = false;
            foreach (var node in paragraph.Elements())
            {
                if (node.Name.LocalName == "fldSimple")
                {
                    AppendField(Attr(node, "instr") ?? "", string.Concat(ChildrenDeep(node, "t").Select(text => text.Value)));
                    continue;
                }
                if (node.Name.LocalName != "r")
                {
                    if (node.Name.LocalName is not ("pPr" or "proofErr")) unsupported = true;
                    continue;
                }
                foreach (var leaf in node.Elements())
                {
                    if (ReferenceEquals(leaf, watermark)) continue;
                    switch (leaf.Name.LocalName)
                    {
                        case "fldChar" when Attr(leaf, "fldCharType") == "begin":
                            if (instruction is not null) unsupported = true;
                            instruction = new StringBuilder();
                            fallback.Clear();
                            break;
                        case "fldChar" when Attr(leaf, "fldCharType") == "end" && instruction is not null:
                            AppendField(instruction.ToString(), fallback.ToString());
                            instruction = null;
                            break;
                        case "fldChar":
                            break;
                        case "instrText" when instruction is not null:
                            instruction.Append(leaf.Value);
                            break;
                        case "t":
                        case "tab":
                        case "br":
                        case "cr":
                            string text = leaf.Name.LocalName == "t" ? leaf.Value : leaf.Name.LocalName == "tab" ? "\t" : "\n";
                            if (instruction is not null) fallback.Append(text);
                            else result.Append(RunningPageText.Escape(text));
                            break;
                        default:
                            unsupported = true;
                            break;
                    }
                }
            }
            if (instruction is not null)
            {
                unsupported = true;
                result.Append(RunningPageText.Escape(fallback.ToString()));
            }
            if (unsupported)
                notices.Add(Loss("DOC-RUNNING-CONTENT", location, "页眉页脚的字符格式、图形或其他域以当前可读取的文本呈现。"));
            return result.ToString();

            void AppendField(string command, string cached)
            {
                var parts = command.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var name = parts.FirstOrDefault()?.ToUpperInvariant();
                if (name is "PAGE" or "NUMPAGES")
                {
                    if (parts.Length > 1 && !parts[1].Equals(@"\* MERGEFORMAT", StringComparison.OrdinalIgnoreCase))
                        unsupported = true;
                    result.Append('{').Append(name).Append('}');
                }
                else
                {
                    unsupported = true;
                    result.Append(RunningPageText.Escape(cached));
                }
            }
        }
    }

    private static TextPunctuationCompression? ReadPunctuationCompression(XElement? settings, string part,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (Child(settings, "characterSpacingControl") is not { } control) return null;
        var value = Attr(control, "val");
        if (value is not ("doNotCompress" or "compressPunctuation" or "compressPunctuationAndJapaneseKana"))
            notices.Add(Loss("DOC-PUNCTUATION-SPACING", part, "文档中的标点压缩设置超出支持范围。"));
        return value switch
        {
            "doNotCompress" => TextPunctuationCompression.None,
            "compressPunctuation" => TextPunctuationCompression.Punctuation,
            "compressPunctuationAndJapaneseKana" => TextPunctuationCompression.PunctuationAndKana,
            _ => null
        };
    }

    private static void WriteTextSettings(PackageWriter package, List<(string Id, string Type, string Target)> relationships,
        bool evenPages, TextPageBinding binding, TextPunctuationCompression? compression, bool trackRevisions, bool displayBackground,
        TextEditingProtection? protection, XElement? footnotes, XElement? endnotes, TextTheme? theme, double? defaultTabWidth,
        bool ignoreHangingIndentForNumberingTab, bool keepFloatingTablesOnPage)
    {
        var themeSettings = WriteWordThemeSettings(theme).ToArray();
        if (!evenPages && binding == TextPageBinding.Standard && compression is null && !trackRevisions && !displayBackground && protection is null && footnotes is null &&
            endnotes is null && themeSettings.Length == 0 && defaultTabWidth is null && !ignoreHangingIndentForNumberingTab &&
            !keepFloatingTablesOnPage) return;
        relationships.Add(("rIdSettings", "settings", "settings.xml"));
        package.Add("word/settings.xml", new XElement(W + "settings",
            displayBackground ? new XElement(W + "displayBackgroundShape") : null,
            binding == TextPageBinding.Mirrored ? new XElement(W + "mirrorMargins") : null,
            binding == TextPageBinding.Top ? new XElement(W + "gutterAtTop") : null,
            trackRevisions ? new XElement(W + "trackRevisions") : null,
            WriteWordEditingProtection(protection),
            evenPages ? new XElement(W + "evenAndOddHeaders") : null,
            defaultTabWidth is { } interval ? new XElement(W + "defaultTabStop", TwipAttribute("val", interval)) : null,
            compression is null ? null : new XElement(W + "characterSpacingControl", new XAttribute(W + "val", compression switch
            {
                TextPunctuationCompression.None => "doNotCompress",
                TextPunctuationCompression.PunctuationAndKana => "compressPunctuationAndJapaneseKana",
                _ => "compressPunctuation"
            })), footnotes, endnotes,
            ignoreHangingIndentForNumberingTab || keepFloatingTablesOnPage ? new XElement(W + "compat",
                keepFloatingTablesOnPage ? new XElement(W + "doNotBreakWrappedTables") : null,
                ignoreHangingIndentForNumberingTab ? new XElement(W + "doNotUseIndentAsNumberingTabStop") : null) : null,
            themeSettings), WordMime + "settings+xml");
    }

    private static IEnumerable<XElement> WritePageHeaderFooter(PackageWriter package, PageHeaderFooter? content,
        List<(string Id, string Type, string Target)> relationships, int section, TextSectionLayout layout,
        TextPageDecorations? previous, ImmutableDictionary<Guid, RasterAsset> assets)
    {
        var references = new List<XElement>();
        Add("header", "default", content?.Header, layout.HeaderFooter?.Header);
        Add("header", "first", content?.FirstHeader, layout.HeaderFooter?.FirstHeader);
        Add("header", "even", content?.EvenHeader, layout.HeaderFooter?.EvenHeader);
        Add("footer", "default", content?.Footer);
        Add("footer", "first", content?.FirstFooter);
        Add("footer", "even", content?.EvenFooter);
        return references;

        void Add(string type, string variant, RunningPageText? band, RunningPageText? effective = null)
        {
            var kind = NativeVariant(variant);
            var watermark = type == "header" ? layout.Decorations?.ForVariant(kind) : null;
            if (band is null && (type != "header" || watermark == previous?.ForVariant(kind))) return;
            if (band is null)
            {
                package.Identity(InheritedDecorativeHeaderKey(section, variant), DecorationMarker);
                band = effective ?? new RunningPageText("");
            }
            string target = section == 0 ? $"{type}-{variant}.xml" : $"{type}-{variant}-{section + 1}.xml";
            string id = $"rId{relationships.Count + 1}";
            relationships.Add((id, type, target));
            references.Add(new XElement(W + (type + "Reference"), new XAttribute(W + "type", variant), new XAttribute(R + "id", id)));
            var para = new XElement(W + "p");
            if (band.Alignment != ParagraphAlignment.Left)
                para.Add(new XElement(W + "pPr", new XElement(W + "jc", new XAttribute(W + "val",
                    band.Alignment == ParagraphAlignment.Center ? "center" : "right"))));
            foreach (var segment in band.GetParts())
            {
                if (segment.Kind == RunningField.Text)
                    para.Add(WriteRun(new TextRun(segment.Literal ?? "")));
                else
                    para.Add(new XElement(W + "fldSimple", new XAttribute(W + "instr", segment.Kind == RunningField.PageNumber ? " PAGE " : " NUMPAGES "),
                        new XAttribute(W + "dirty", true), WriteRun(new TextRun("1"))));
            }
            string path = "word/" + target;
            var part = new XElement(W + (type == "header" ? "hdr" : "ftr"), para);
            int shapeId = 100_000 + section * 3 + (int)kind;
            if (watermark?.AssetId is { } asset)
            {
                var picture = new TextPicture(StableIds.From("watermark", path), asset, watermark.Width, watermark.Height, Rotation: watermark.Rotation)
                {
                    Anchor = new(TextPictureHorizontalReference.Page, TextPictureVerticalReference.Page,
                        HorizontalAlignment: TextPictureAlignment.Center, VerticalAlignment: TextPictureAlignment.Center,
                        Wrap: TextPictureWrap.BehindText, LayoutInCell: false)
                };
                var writer = new WordPictureWriter(package, assets);
                para.Add(writer.Write(picture, picture.Id, 0, watermark.Opacity, shapeId));
                part.Add(writer.Namespaces);
                package.Relationships(path, writer.Relationships.ToArray());
            }
            else if (watermark is not null) para.Add(WriteWordTextWatermark(watermark, shapeId));
            package.Add(path, part, WordMime + type + "+xml");
        }
    }

    private static TextPageVariant NativeVariant(string variant) => variant switch
    {
        "first" => TextPageVariant.First, "even" => TextPageVariant.Even, _ => TextPageVariant.Regular
    };
}
