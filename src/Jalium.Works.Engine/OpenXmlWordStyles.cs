using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string StyleSheetIdentityKey = "word:styleSheet";
    private static readonly Guid StyleSheetMarker = new("7f1e9d39-de7b-4a98-a49c-60f20dcbbaca");

    private static TextStyleSheet? ReadWordStyles(PackageReader package, string part, XElement? settings,
        ImmutableArray<CompatibilityNotice>.Builder notices, WordNumberingReader numbering, out TextTableStyleSheet? tableStyles)
    {
        var theme = ReadWordTheme(package, part, settings, notices);
        tableStyles = null;
        if (package.Related(part, "styles") is not { } path || package.TryXml(path) is not { } root)
            return theme is null ? null : new TextStyleSheet([]) { Theme = theme };
        tableStyles = ReadWordTableStyles(package, root, path, notices);
        if (package.UsesWorksIdentities && package.Identity(StyleSheetIdentityKey) != StyleSheetMarker && !numbering.HasParagraphStyleBindings)
            return null;
        bool unsupported = root.Elements().Any(child => child.Name.LocalName is not ("style" or "docDefaults" or "latentStyles"));
        var defaults = Child(root, "docDefaults");
        var defaultFormat = ReadWordStyleProperties(Child(Child(defaults, "rPrDefault"), "rPr"), Child(Child(defaults, "pPrDefault"), "pPr"), ref unsupported);
        var styles = new Dictionary<string, TextParagraphStyle>(StringComparer.Ordinal);
        var characters = new Dictionary<string, TextCharacterStyle>(StringComparer.Ordinal);
        var links = new List<(string Paragraph, string Character)>();
        string? defaultStyle = null, defaultCharacter = null;
        foreach (var definition in Items(root, "style"))
        {
            package.CheckCancellation();
            string? id = Attr(definition, "styleId");
            string? kind = Attr(definition, "type");
            if (kind is "table" or "numbering") continue;
            if (kind is not ("paragraph" or "character"))
            {
                unsupported = true;
                continue;
            }
            if ((kind == "paragraph" ? styles.Count : characters.Count) == TextStyleResolver.MaximumStyles || !TextStyleResolver.ValidId(id) ||
                styles.ContainsKey(id!) || characters.ContainsKey(id!))
            {
                unsupported = true;
                continue;
            }
            string? name = Attr(Child(definition, "name"), "val");
            if (!TextStyleResolver.ValidName(name)) name = id;
            var paragraph = Child(definition, "pPr");
            var format = ReadWordStyleProperties(Child(definition, "rPr"), kind == "paragraph" ? paragraph : null, ref unsupported,
                allowNumbering: kind == "paragraph");
            if (definition.Elements().Any(child => child.Name.LocalName is not
                ("name" or "basedOn" or "next" or "link" or "qFormat" or "uiPriority" or "semiHidden" or "unhideWhenUsed" or "pPr" or "rPr" or "rsid")) ||
                kind == "character" && paragraph is not null)
                unsupported = true;
            var basedOn = Attr(Child(definition, "basedOn"), "val");
            var link = Attr(Child(definition, "link"), "val");
            bool isDefault = Attr(definition, "default") is "1" or "true" or "on";
            if (kind == "paragraph")
            {
                styles.Add(id!, new(id!, name!, basedOn, format) { NumberingListId = numbering.ParagraphListId(id!) });
                if (isDefault) defaultStyle = id;
                if (link is not null) links.Add((id!, link));
            }
            else
            {
                characters.Add(id!, new(id!, name!, basedOn, format));
                if (isDefault) defaultCharacter = id;
                if (link is not null) links.Add((link, id!));
            }
        }
        foreach (var style in styles.Values.ToArray())
            if (!ValidChain(style.Id, style.BasedOn, id => styles.GetValueOrDefault(id)?.BasedOn, styles.ContainsKey))
            {
                styles[style.Id] = style with { BasedOn = null };
                unsupported = true;
            }
        foreach (var style in characters.Values.ToArray())
            if (!ValidChain(style.Id, style.BasedOn, id => characters.GetValueOrDefault(id)?.BasedOn, characters.ContainsKey))
            {
                characters[style.Id] = style with { BasedOn = null };
                unsupported = true;
            }
        var paired = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (paragraph, character) in links.AsEnumerable().Reverse())
        {
            if (!styles.TryGetValue(paragraph, out var style) || !characters.ContainsKey(character)) { unsupported = true; continue; }
            if (style.LinkedCharacterStyleId == character) continue;
            if (style.LinkedCharacterStyleId is not null || !paired.Add(character)) { unsupported = true; continue; }
            styles[paragraph] = style with { LinkedCharacterStyleId = character };
        }
        if (unsupported)
            notices.Add(Loss("DOC-STYLESET", path, "部分样式元数据或无法解析的继承关系保留在原文件。编辑副本使用受支持的格式。"));
        if (styles.Count == 0 && characters.Count == 0 && defaultFormat is null && theme is null) return null;
        return new([.. styles.Values], defaultStyle, defaultFormat)
        {
            CharacterStyles = [.. characters.Values], DefaultCharacterStyleId = defaultCharacter, Theme = theme
        };

        static bool ValidChain(string style, string? next, Func<string, string?> parent, Func<string, bool> contains)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal) { style };
            for (; next is not null; next = parent(next))
                if (!visited.Add(next) || !contains(next)) return false;
            return true;
        }
    }

    private static TextStyleProperties? ReadWordStyleProperties(XElement? run, XElement? paragraph, ref bool unsupported, bool allowNumbering = false)
    {
        if (UnsupportedWordRunFormat(run) || run?.Elements().Any(child => child.Name.LocalName is not
                ("rFonts" or "sz" or "color" or "b" or "i" or "u" or "lang" or "noProof" or "highlight" or "spacing" or "vertAlign" or "em" or "vanish")) == true ||
            paragraph?.Elements().Any(child => child.Name.LocalName is not ("jc" or "outlineLvl") &&
                !IsWordPaginationProperty(child.Name.LocalName) && !IsWordParagraphLayout(child.Name.LocalName) &&
                !(allowNumbering && child.Name.LocalName == "numPr")) == true)
            unsupported = true;
        var format = ReadWordRunFormat(run);
        var layout = ReadWordParagraphLayout(paragraph, ref unsupported);
        var geometry = layout is null ? null : layout with { SpaceBefore = null, SpaceAfter = null };
        var properties = new TextStyleProperties(format.Font, format.PointSize, format.Color,
            StyleFlag(run, "b"), StyleFlag(run, "i"), StyleFlag(run, "u"),
            ReadWordAlignment(Attr(Child(paragraph, "jc"), "val")),
            layout?.SpaceBefore, layout?.SpaceAfter, ReadWordOutline(Attr(Child(paragraph, "outlineLvl"), "val")))
        {
            Fonts = format.Fonts, ThemeColor = format.ThemeColor, Pagination = ReadWordPagination(paragraph),
            Highlight = format.Highlight, CharacterSpacing = format.CharacterSpacing, Baseline = format.Baseline,
            Emphasis = format.Emphasis, Hidden = format.Hidden,
            ParagraphLayout = geometry == TextParagraphLayout.Empty ? null : geometry
        };
        return properties == new TextStyleProperties() ? null : properties;
    }

    private static ParagraphAlignment? ReadWordAlignment(string? value) => value switch
    {
        "start" => ParagraphAlignment.Start, "end" => ParagraphAlignment.End,
        "left" => ParagraphAlignment.Left, "center" => ParagraphAlignment.Center,
        "right" => ParagraphAlignment.Right, "both" or "distribute" => ParagraphAlignment.Justify, _ => null
    };

    private static int? ReadWordOutline(string? value) => OptionalInt(value) switch
    {
        >= 0 and < 9 and var level => level + 1, 9 => 0, _ => null
    };

    private static bool? StyleFlag(XElement? properties, string name) => Child(properties, name) is { } property
        ? Attr(property, "val") is not ("0" or "false" or "off" or "none") : null;

    private static XElement? WriteWordStyleAlignment(ParagraphAlignment? alignment) =>
        alignment is { } value ? StyleProperty("jc", value switch
        {
            ParagraphAlignment.Start => "start", ParagraphAlignment.End => "end",
            ParagraphAlignment.Center => "center", ParagraphAlignment.Right => "right",
            ParagraphAlignment.Justify => "both", _ => "left"
        }) : null;

    private static XElement? WriteWordStyleOutline(int? outline) =>
        outline is { } level ? StyleProperty("outlineLvl", level == 0 ? 9 : level - 1) : null;

    private static XElement StyleProperty(string name, object value) => new(W + name, new XAttribute(W + "val", value));

    private static XElement? WriteStyleRunFormat(TextStyleProperties? properties)
    {
        if (properties is null) return null;
        var overrides = TextFormatOverride.None;
        if (properties.Bold == false) overrides |= TextFormatOverride.Bold;
        if (properties.Italic == false) overrides |= TextFormatOverride.Italic;
        if (properties.Underline == false) overrides |= TextFormatOverride.Underline;
        return WriteWordRunFormat(new(properties.Font, properties.PointSize, properties.Color, properties.Bold == true,
            properties.Italic == true, properties.Underline == true)
        {
            ExplicitOverrides = overrides, Fonts = properties.Fonts, ThemeColor = properties.ThemeColor,
            Highlight = properties.Highlight, CharacterSpacing = properties.CharacterSpacing, Baseline = properties.Baseline,
            Emphasis = properties.Emphasis, Hidden = properties.Hidden
        });
    }

    private static XElement? WriteStyleParagraphFormat(TextStyleProperties? format, XElement? numbering = null)
    {
        if (format is null) return numbering is null ? null : new XElement(W + "pPr", numbering);
        var result = new XElement(W + "pPr", WriteWordPagination(format.Pagination), numbering, WriteWordTabs(format.ParagraphLayout),
            WriteWordDirection(format.ParagraphLayout),
            WriteWordSpacing(format.ParagraphLayout, format.SpaceBefore, format.SpaceAfter), WriteWordParagraphIndent(format.ParagraphLayout),
            WriteWordStyleAlignment(format.Alignment), WriteWordStyleOutline(format.OutlineLevel));
        return result.HasElements ? result : null;
    }

    private static IEnumerable<XElement> WriteNamedWordStyles(TextStyleSheet sheet, WordNumberingWriter numbering)
    {
        foreach (var style in sheet.ParagraphStyles)
        {
            var run = WriteStyleRunFormat(style.Properties);
            yield return new XElement(W + "style", new XAttribute(W + "type", "paragraph"), new XAttribute(W + "styleId", style.Id),
                style.Id == sheet.DefaultStyleId ? new XAttribute(W + "default", 1) : null, StyleProperty("name", style.Name),
                style.BasedOn is { } parent ? StyleProperty("basedOn", parent) : null,
                style.LinkedCharacterStyleId is { } link ? StyleProperty("link", link) : null, new XElement(W + "qFormat"),
                WriteStyleParagraphFormat(style.Properties, numbering.WriteStyleNumbering(style)), run?.HasElements == true ? run : null);
        }
        var links = sheet.ParagraphStyles.Where(style => style.LinkedCharacterStyleId is not null)
            .ToDictionary(style => style.LinkedCharacterStyleId!, style => style.Id, StringComparer.Ordinal);
        foreach (var style in sheet.CharacterStyles)
        {
            var run = WriteStyleRunFormat(style.Properties);
            yield return new XElement(W + "style", new XAttribute(W + "type", "character"), new XAttribute(W + "styleId", style.Id),
                style.Id == sheet.DefaultCharacterStyleId ? new XAttribute(W + "default", 1) : null, StyleProperty("name", style.Name),
                style.BasedOn is { } parent ? StyleProperty("basedOn", parent) : null,
                links.GetValueOrDefault(style.Id) is { } link ? StyleProperty("link", link) : null, new XElement(W + "qFormat"),
                run?.HasElements == true ? run : null);
        }
    }

    private static TextDocument KeepKnownWordCharacterStyles(TextDocument document,
        ImmutableArray<CompatibilityNotice>.Builder notices, string location)
    {
        var known = document.Styles?.CharacterStyles.Select(style => style.Id).ToHashSet(StringComparer.Ordinal);
        bool missing = false;
        var result = document with
        {
            Paragraphs = document.Paragraphs.Select(UpdateParagraph).ToImmutableArray(),
            Tables = document.Tables.Select(table => table with
            {
                Rows = table.Rows.Select(UpdateRow).ToImmutableArray()
            }).ToImmutableArray(),
            StructureRevisions = document.StructureRevisions.IsEmpty ? document.StructureRevisions :
                [.. document.StructureRevisions.Select(item => item is TextTableRowRevision { Removed: { } row } revision
                    ? revision with { Removed = UpdateRow(row) } : item)],
            Revisions = document.Revisions.Select(revision =>
            {
                var updated = UpdateRuns(revision.PreviousRuns);
                return updated == revision.PreviousRuns ? revision : revision with { PreviousRuns = updated };
            }).ToImmutableArray()
        };
        if (missing)
            notices.Add(Loss("DOC-CHARACTER-STYLE-REFERENCE", location, "部分文字引用了无法使用的字符样式。编辑副本保留直接指定的格式。"));
        return result;

        TextTableRow UpdateRow(TextTableRow row) => row with
        {
            Cells = [.. row.Cells.Select(cell => cell with { Paragraphs = [.. cell.Paragraphs.Select(UpdateParagraph)] })]
        };

        TextParagraph UpdateParagraph(TextParagraph paragraph)
        {
            var runs = UpdateRuns(paragraph.Runs);
            return runs == paragraph.Runs ? paragraph : paragraph with { Runs = runs };
        }

        ImmutableArray<TextRun> UpdateRuns(ImmutableArray<TextRun> runs)
        {
            ImmutableArray<TextRun>.Builder? updated = null;
            for (int index = 0; index < runs.Length; index++)
            {
                var run = runs[index];
                if (run.Format.CharacterStyleId is { } id && known?.Contains(id) != true)
                {
                    run = run with { Format = run.Format with { CharacterStyleId = null } };
                    missing = true;
                }
                if (run.ContentControl is { } control && UpdateRuns(control.RichRuns) is var rich && rich != control.RichRuns)
                    run = run with { ContentControl = control with { RichRuns = rich } };
                if (!ReferenceEquals(run, runs[index])) (updated ??= runs.ToBuilder())[index] = run;
            }
            return updated?.ToImmutable() ?? runs;
        }
    }
}
