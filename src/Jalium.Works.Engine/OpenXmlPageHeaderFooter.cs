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
        WordWatermarkReader watermarkReader, Dictionary<TextPageVariant, TextPageWatermark?> watermarks, TextStyleSheet? styles)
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
            if (!bands.TryAdd((type, variant), ReadRunningText(root, location, notices, styles, decoration?.Element)))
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

    private static RunningPageText ReadRunningText(XElement root, string location,
        ImmutableArray<CompatibilityNotice>.Builder notices, TextStyleSheet? styles, XElement? watermark = null)
    {
        bool unsupported = root.Elements().Any(node => node.Name.LocalName != "p");
        var paragraphs = ImmutableArray.CreateBuilder<RunningTextParagraph>();
        int remaining = RunningPageText.MaximumLength;
        bool truncated = false;
        foreach (var paragraph in Items(root, "p").Where(HasContent))
        {
            if (remaining <= 0) { truncated = true; break; }
            var content = ReadParagraph(paragraph);
            paragraphs.Add(content);
            remaining -= 1 + content.Parts.Sum(part => RunningPageText.PartTemplate(part).Length);
        }
        if (paragraphs.Count == 0) paragraphs.Add(new([]));
        var model = paragraphs.ToImmutable();
        var template = RunningPageText.ParagraphTemplate(model);
        if (unsupported)
            notices.Add(Loss("DOC-RUNNING-CONTENT", location, "页眉页脚中的部分图形、非页码字段或高级格式随源文件保留。"));
        if (truncated || template.Length > RunningPageText.MaximumLength)
        {
            notices.Add(Loss("DOC-RUNNING-LENGTH", location, "页眉或页脚文本超出编辑容量，超出部分保留在原文件。"));
            int end = Math.Min(template.Length, RunningPageText.MaximumLength);
            if (end > 0 && char.IsHighSurrogate(template[end - 1])) end--;
            return new(template[..end]);
        }
        if (model is [{ StyleId: null, Layout: null } single] && single.Alignment != ParagraphAlignment.Justify &&
            single.Parts.All(part => part.Format is null))
            return new(template, single.Alignment ?? ParagraphAlignment.Left);
        return RunningPageText.FromParagraphs(model);

        bool HasContent(XElement node) => watermark is null || !node.Descendants().Contains(watermark) ||
            node.Elements().Any(item => item.Name.LocalName is not ("pPr" or "r") || Items(item, "t").Any() ||
                item.Name.LocalName == "r" && item.Elements().Any(leaf => leaf.Name.LocalName != "rPr" &&
                    !leaf.DescendantsAndSelf().Contains(watermark)));

        RunningTextParagraph ReadParagraph(XElement paragraph)
        {
            var properties = Child(paragraph, "pPr");
            string? style = Attr(Child(properties, "pStyle"), "val");
            if (style is not null && styles?.ParagraphStyles.Any(item => item.Id == style) != true)
            {
                unsupported = true;
                style = null;
            }
            var alignment = ReadWordAlignment(Attr(Child(properties, "jc"), "val"));
            var layout = ReadWordParagraphLayout(properties, ref unsupported);
            if (properties?.Elements().Any(item => item.Name.LocalName is not ("pStyle" or "jc" or "rPr") &&
                !IsWordParagraphLayout(item.Name.LocalName)) == true ||
                paragraph.Elements().Any(item => item.Name.LocalName is not ("pPr" or "r" or "fldSimple" or "proofErr")))
                unsupported = true;
            var runs = ImmutableArray.CreateBuilder<TextRun>();
            int length = 0;
            var fields = new WordFieldReader(() => length, _ => Guid.Empty, () => unsupported = true);
            foreach (var (run, action) in WordInlines(paragraph, paragraph.Name.Namespace))
            {
                if (length > remaining) { truncated = true; break; }
                if (action == WordInlineEvent.SimpleBegin) { fields.Begin(run, true); continue; }
                if (action == WordInlineEvent.SimpleEnd) { fields.End(true); continue; }
                if (run.Name.LocalName != "r") { unsupported = true; continue; }
                var runProperties = Child(run, "rPr");
                var format = ReadWordRunFormat(runProperties);
                if (UnsupportedWordRunFormat(runProperties) || !DocumentValidation.ValidTextRunFormat(format) ||
                    format.CharacterStyleId is { } character && styles?.CharacterStyles.Any(item => item.Id == character) != true)
                {
                    unsupported = true;
                    if (!DocumentValidation.ValidTextRunFormat(format)) format = new();
                    else if (format.CharacterStyleId is { } id && styles?.CharacterStyles.Any(item => item.Id == id) != true)
                        format = format with { CharacterStyleId = null };
                }
                var buffer = new StringBuilder();
                foreach (var leaf in run.Elements())
                {
                    if (watermark is not null && leaf.DescendantsAndSelf().Contains(watermark)) continue;
                    string? text = leaf.Name.LocalName switch
                    {
                        "t" => leaf.Value,
                        "tab" => "\t",
                        "br" or "cr" => "\n",
                        "noBreakHyphen" => "‑",
                        _ => null
                    };
                    if (text is not null)
                    {
                        if (text.Length > remaining + 1 - buffer.Length)
                        {
                            truncated = true;
                            text = text[..Math.Max(0, remaining + 1 - buffer.Length)];
                        }
                        buffer.Append(text);
                    }
                    else if (leaf.Name.LocalName == "fldChar") { Flush(); fields.Marker(leaf); }
                    else if (leaf.Name.LocalName == "instrText") { Flush(); fields.Code(leaf.Value); }
                    else if (leaf.Name.LocalName != "rPr") unsupported = true;
                }
                Flush();

                void Flush()
                {
                    if (buffer.Length == 0) return;
                    string text = buffer.ToString();
                    if (fields.Cache(text)) { runs.Add(new(text, format)); length += text.Length; }
                    buffer.Clear();
                }
            }
            var visible = runs.ToImmutable();
            var parts = ImmutableArray.CreateBuilder<RunningTextPart>();
            int copied = 0;
            foreach (var field in fields.Complete())
            {
                var tokens = TextFields.InstructionTokens(field.Definition.Code);
                var kind = tokens.FirstOrDefault()?.ToUpperInvariant() switch
                {
                    "PAGE" => RunningField.PageNumber,
                    "NUMPAGES" => RunningField.PageCount,
                    _ => RunningField.Text
                };
                if (kind == RunningField.Text || field.Definition.Locked || !field.Definition.Arguments.IsEmpty ||
                    !field.ResultFields.IsEmpty || !(tokens.Count == 1 || tokens.Count == 3 && tokens[1] == @"\*" &&
                        tokens[2].Equals("MERGEFORMAT", StringComparison.OrdinalIgnoreCase)))
                {
                    unsupported = true;
                    continue;
                }
                CopyText(copied, field.Start - copied);
                var fieldStyle = TextRevisions.Slice(visible, field.Start, field.Length).FirstOrDefault()?.Format;
                parts.Add(new(kind) { Format = fieldStyle == new TextFormat() ? null : fieldStyle });
                copied = field.Start + field.Length;
            }
            CopyText(copied, length - copied);
            return new(parts.ToImmutable(), alignment, style, layout);

            void CopyText(int start, int count)
            {
                foreach (var run in TextRevisions.Slice(visible, start, count))
                    parts.Add(new(RunningField.Text, run.Text) { Format = run.Format == new TextFormat() ? null : run.Format });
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
            var paragraphs = band.ParagraphsForEditing().Select(WriteRunningParagraph).ToArray();
            var para = paragraphs[0];
            string path = "word/" + target;
            var part = new XElement(W + (type == "header" ? "hdr" : "ftr"), paragraphs);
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

    private static XElement WriteRunningParagraph(RunningTextParagraph paragraph)
    {
        var properties = new XElement(W + "pPr",
            paragraph.StyleId is { } style ? new XElement(W + "pStyle", new XAttribute(W + "val", style)) : null,
            WriteWordTabs(paragraph.Layout), WriteWordSpacing(paragraph.Layout), WriteWordParagraphIndent(paragraph.Layout),
            WriteWordStyleAlignment(paragraph.Alignment));
        return new XElement(W + "p", properties.HasElements ? properties : null,
            paragraph.Parts.Select(part => part.Kind == RunningField.Text
                ? WriteRun(new TextRun(part.Literal ?? "", part.Format ?? new()))
                : new XElement(W + "fldSimple",
                    new XAttribute(W + "instr", part.Kind == RunningField.PageNumber ? " PAGE " : " NUMPAGES "),
                    new XAttribute(W + "dirty", true), WriteRun(new TextRun("1", part.Format ?? new())))));
    }

    private static TextPageVariant NativeVariant(string variant) => variant switch
    {
        "first" => TextPageVariant.First, "even" => TextPageVariant.Even, _ => TextPageVariant.Regular
    };
}
