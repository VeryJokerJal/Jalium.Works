using System.Collections.Immutable;
using System.Text;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentPresentation
{
    private sealed record Properties(ImmutableDictionary<XName, string> Attributes)
    {
        internal static readonly Properties Empty = new(ImmutableDictionary<XName, string>.Empty);
        internal string? this[XName name] => Attributes.GetValueOrDefault(name);
        internal Properties Over(Properties foundation) => Attributes.IsEmpty ? foundation :
            foundation.Attributes.IsEmpty ? this : new(foundation.Attributes.SetItems(Attributes));
    }

    private sealed class StyleCatalog
    {
        private readonly Dictionary<(string Family, string Name), XElement> _named = [];
        private readonly Dictionary<string, Properties> _defaults = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Family, string Name), Properties> _resolved = [];
        private readonly Dictionary<string, string> _fonts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, XElement> _lists = new(StringComparer.Ordinal);
        private readonly Dictionary<string, XElement> _tableTemplates = new(StringComparer.Ordinal);

        internal StyleCatalog(XElement? styles, XElement? content)
        {
            Add(styles);
            Add(content);
        }

        private void Add(XElement? document)
        {
            foreach (var face in document?.Element(Office + "font-face-decls")?.Elements(Style + "font-face") ?? [])
                if (Value(face, Style + "name") is { Length: > 0 } id && Value(face, Svg + "font-family") is { Length: > 0 } family)
                    _fonts[id] = family;
            foreach (var container in new[] { document?.Element(Office + "styles"), document?.Element(Office + "automatic-styles") })
            {
                foreach (var item in container?.Elements() ?? [])
                {
                    string? family = Value(item, Style + "family"), name = Value(item, Style + "name");
                    if (item.Name == Style + "default-style" && !string.IsNullOrEmpty(family)) _defaults[family] = Collect(item);
                    else if (item.Name == Style + "style" && !string.IsNullOrEmpty(family) && !string.IsNullOrEmpty(name))
                        _named[(family, name)] = item;
                    else if (item.Name == Text + "list-style" && !string.IsNullOrEmpty(name)) _lists[name] = item;
                    else if (item.Name == Table + "table-template" && Value(item, Table + "name") is { Length: > 0 } tableName)
                        _tableTemplates[tableName] = item;
                }
            }
        }

        internal Properties Get(string family, string? name, bool defaults = true)
        {
            var basis = defaults ? _defaults.GetValueOrDefault(family) ?? Properties.Empty : Properties.Empty;
            if (string.IsNullOrEmpty(name)) return basis;
            var key = (family, name);
            if (!_resolved.TryGetValue(key, out var known))
            {
                var ordered = new Stack<XElement>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                string? current = name;
                while (current is not null && _named.TryGetValue((family, current), out var item))
                {
                    if (!seen.Add(current) || ordered.Count == 64)
                        throw new InvalidDataException("ODP 的样式继承包含循环或超出层级预算。");
                    ordered.Push(item);
                    current = Value(item, Style + "parent-style-name");
                }
                known = Properties.Empty;
                foreach (var item in ordered) known = Collect(item).Over(known);
                _resolved[key] = known;
            }
            return known.Over(basis);
        }

        internal XElement? ListLevel(string? name, int level) => name is null ? null : _lists.GetValueOrDefault(name)?.Elements()
            .FirstOrDefault(item => Integer(Value(item, Text + "level"), 1) == level);

        internal XElement? TableTemplate(string? name) => name is null ? null : _tableTemplates.GetValueOrDefault(name);

        internal string? Font(string? name, string? face)
        {
            name ??= face is null ? null : _fonts.GetValueOrDefault(face) ?? face;
            name = name?.Trim().Trim('\'', '"');
            return name is { Length: > 0 and <= 127 } && !name.Any(char.IsControl) ? name : null;
        }

        private static Properties Collect(XElement item)
        {
            var properties = ImmutableDictionary.CreateBuilder<XName, string>();
            foreach (var section in item.Elements().Where(section => section.Name.Namespace == Style &&
                section.Name.LocalName.EndsWith("-properties", StringComparison.Ordinal)))
            {
                foreach (var attribute in section.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration))
                    properties[attribute.Name] = attribute.Value;
                if (section.Element(Style + "columns") is { } columns)
                {
                    if (Value(columns, Fo + "column-count") is { } count) properties[Fo + "column-count"] = count;
                    if (Value(columns, Fo + "column-gap") is { } gap) properties[Fo + "column-gap"] = gap;
                }
            }
            return new(properties.ToImmutable());
        }
    }

    private sealed partial class Reader
    {
        private SlideRichText? ReadText(XElement source, Properties basis, StyleCatalog catalog, string location)
        {
            var paragraphs = ImmutableArray.CreateBuilder<SlideRichParagraph>();
            int runCount = 0, characters = 0;
            ReadBlocks(source, null, 0);
            if (paragraphs.Count == 0) return null;
            var rich = new SlideRichText(paragraphs.ToImmutable());
            rich.Validate();
            return rich;

            void ReadBlocks(XElement container, string? inheritedList, int depth)
            {
                if (depth > 16) throw new InvalidDataException("ODP 文本列表超出嵌套预算。");
                foreach (var block in container.Elements())
                {
                    _token.ThrowIfCancellationRequested();
                    if (block.Name == Text + "p" || block.Name == Text + "h") AddParagraph(block);
                    else if (block.Name == Text + "list") ReadList(block, inheritedList, depth);
                    else if (block.Name == Text + "section") ReadBlocks(block, inheritedList, depth + 1);
                }
            }

            void ReadList(XElement block, string? inheritedList, int depth)
            {
                if (depth > 16) throw new InvalidDataException("ODP 文本列表超出嵌套预算。");
                if (depth != 0 || True(Value(block, Text + "continue-numbering")) || Value(block, Text + "continue-list") is not null)
                    TextLoss(location, "列表层级或续编关系将转换为独立段落。");
                string? style = Value(block, Text + "style-name") ?? inheritedList;
                var level = catalog.ListLevel(style, depth + 1);
                var bullet = level?.Name.LocalName == "list-level-style-number" ? SlideBulletKind.ArabicPeriod : SlideBulletKind.Character;
                string character = Value(level, Text + "bullet-char") ?? "•";
                if (character.Length is 0 or > 16 || character.Any(char.IsControl)) character = "•";
                if (level?.Name.LocalName is not ("list-level-style-bullet" or "list-level-style-number") ||
                    bullet == SlideBulletKind.ArabicPeriod && (Value(level, Style + "num-format") is not (null or "1") ||
                        Value(level, Style + "num-prefix") is not (null or "") || Value(level, Style + "num-suffix") is not (null or ".")))
                    TextLoss(location, "部分项目符号或编号样式已映射到可编辑的数字和圆点。");
                int number = Integer(Value(level, Text + "start-value"), 1);
                foreach (var item in block.Elements())
                {
                    var marker = item.Name == Text + "list-item" ? bullet : SlideBulletKind.None;
                    number = Integer(Value(item, Text + "start-value"), number);
                    foreach (var child in item.Elements())
                    {
                        if (child.Name == Text + "p" || child.Name == Text + "h")
                        {
                            AddParagraph(child, marker, character, marker == SlideBulletKind.ArabicPeriod ? Math.Clamp(number++, 1, 32767) : null);
                            marker = SlideBulletKind.None;
                        }
                        else if (child.Name == Text + "list") ReadList(child, style, depth + 1);
                    }
                }
            }

            void AddParagraph(XElement paragraph, SlideBulletKind bullet = SlideBulletKind.None, string character = "•", int? start = null)
            {
                if (paragraphs.Count == SlideRichText.MaximumParagraphs)
                    throw new InvalidDataException("ODP 文本框超出可编辑段落数量。");
                var properties = catalog.Get("paragraph", Value(paragraph, Text + "style-name"), defaults: false).Over(basis);
                var runs = ReadInline(paragraph, properties, catalog, location);
                runCount += runs.Length;
                characters += runs.Sum(run => run.Text.Length) + 1;
                if (runCount > SlideRichText.MaximumRuns || characters > SlideRichText.MaximumCharacters + 1)
                    throw new InvalidDataException("ODP 文本框超出可编辑文字预算。");

                var line = properties[Fo + "line-height"];
                var lineRatio = Ratio(line);
                double? linePoints = line is null or "normal" || lineRatio is not null ? null : Bounded(Length(line), 0, 1584, location);
                paragraphs.Add(new(runs, Alignment(properties[Fo + "text-align"]),
                    Bounded(Length(properties[Fo + "margin-left"]), 0, 4032, location),
                    Bounded(Length(properties[Fo + "margin-right"]), 0, 4032, location),
                    Bounded(Length(properties[Fo + "text-indent"]), -4032, 4032, location),
                    Bounded(Length(properties[Fo + "margin-top"]), 0, 1584, location),
                    Bounded(Length(properties[Fo + "margin-bottom"]), 0, 1584, location), linePoints,
                    lineRatio is { } ratio ? Bounded(ratio, 0, 132, location) : null, bullet, character, start));
            }
        }

        private ImmutableArray<SlideTextRun> ReadInline(XElement element, Properties basis, StyleCatalog catalog, string location,
            int maximumCharacters = SlideRichText.MaximumCharacters)
        {
            var runs = ImmutableArray.CreateBuilder<SlideTextRun>();
            bool emitted = false, pendingSpace = false;
            int length = 0;
            Walk(element, basis, 0);
            return runs.Count == 0 ? [new SlideTextRun("", ReadRunStyle(basis, catalog, location))] : runs.ToImmutable();

            void Walk(XElement parent, Properties style, int depth)
            {
                if (depth > 32) throw new InvalidDataException("ODP 的文字样式超出嵌套预算。");
                var format = ReadRunStyle(style, catalog, location);
                foreach (var node in parent.Nodes())
                {
                    if (node is XText raw)
                    {
                        var text = new StringBuilder();
                        foreach (char character in raw.Value)
                        {
                            if (character is ' ' or '\t' or '\r' or '\n') { pendingSpace = emitted || text.Length > 0; continue; }
                            if (pendingSpace) text.Append(' ');
                            pendingSpace = false;
                            text.Append(character);
                        }
                        Emit(text.ToString(), format);
                        continue;
                    }
                    if (node is not XElement child) continue;
                    if (child.Name == Text + "s")
                    {
                        int count = Integer(Value(child, Text + "c"), 1);
                        if (count < 1 || count > maximumCharacters - length)
                            throw new InvalidDataException("ODP 文本空格超出读取预算。");
                        Explicit(new string(' ', count), format);
                    }
                    else if (child.Name == Text + "tab") Explicit("\t", format);
                    else if (child.Name == Text + "line-break")
                    {
                        pendingSpace = false;
                        Emit("\n", format);
                        emitted = false;
                    }
                    else if (child.Name == Text + "span" || child.Name == Text + "a")
                    {
                        if (child.Name == Text + "a") TextLoss(location, "行内链接的文字可编辑，链接目标仅随原件保留。");
                        Walk(child, catalog.Get("text", Value(child, Text + "style-name"), defaults: false).Over(style), depth + 1);
                    }
                    else if (child.Name.Namespace == Text || child.Name == Presentation + "date-time" ||
                        child.Name == Presentation + "header" || child.Name == Presentation + "footer")
                    {
                        TextLoss(location, "文字字段或特殊排版将转换为当前显示文字。");
                        Walk(child, style, depth + 1);
                    }
                    else
                        TextLoss(location, "文字中的嵌入对象或批注仅随原件保留。");
                }
            }

            void Explicit(string text, SlideRunStyle format)
            {
                if (pendingSpace) Emit(" ", format);
                pendingSpace = false;
                Emit(text, format);
            }

            void Emit(string text, SlideRunStyle format)
            {
                if (text.Length == 0) return;
                length += text.Length;
                if (length > maximumCharacters || runs.Count >= SlideRichText.MaximumRuns)
                    throw new InvalidDataException("ODP 段落超出可编辑文字预算。");
                runs.Add(new(text, format == SlideRunStyle.Default ? null : format));
                emitted = true;
            }
        }

        private SlideRunStyle ReadRunStyle(Properties properties, StyleCatalog catalog, string location)
        {
            string? point = properties[Fo + "font-size"], asian = properties[Style + "font-size-asian"];
            double? size = point is null && asian is null ? null : Bounded(Length(point ?? asian, 24), 1, 400, location);
            string? weight = properties[Fo + "font-weight"] ?? properties[Style + "font-weight-asian"];
            if (properties[Style + "text-line-through-style"] is not (null or "none") ||
                properties[Style + "text-position"] is not (null or "0% 100%" or "0% 100.0%") ||
                properties[Fo + "text-transform"] is not (null or "none") ||
                Length(properties[Fo + "letter-spacing"]) != 0 ||
                size is { } points && asian is not null && Math.Abs(Length(asian, points) - points) > .05)
                TextLoss(location, "删除线、上标、脚本专用字号或高级字符排版可能简化。");

            return new(size, Color(properties[Fo + "color"]), weight is null ? null : weight == "bold" || Integer(weight) >= 600,
                (properties[Fo + "font-style"] ?? properties[Style + "font-style-asian"]) is "italic" or "oblique",
                (properties[Style + "text-underline-style"] ?? properties[Style + "text-underline-type"]) is not (null or "none"),
                catalog.Font(properties[Fo + "font-family"], properties[Style + "font-name"]),
                catalog.Font(properties[Style + "font-family-asian"], properties[Style + "font-name-asian"]));
        }

        private SlideTextBox ReadTextBox(Properties properties, StyleCatalog catalog, string location)
        {
            double Padding(string side) => Length(properties[Fo + ("padding-" + side)] ?? properties[Fo + "padding"]);
            var font = ReadRunStyle(properties, catalog, location);
            if (properties[Style + "writing-mode"] is not (null or "lr-tb" or "lr" or "page") ||
                properties[Draw + "textarea-vertical-align"] == "justify")
                TextLoss(location, "纵排、从右至左或分散对齐的文字将在当前编辑器中简化。");
            return new(Padding("left"), Padding("top"), Padding("right"), Padding("bottom"),
                properties[Draw + "textarea-vertical-align"] switch
                {
                    "middle" => SlideTextAnchor.Center, "bottom" => SlideTextAnchor.Bottom, _ => SlideTextAnchor.Top
                }, properties[Fo + "wrap-option"] != "no-wrap", properties[Draw + "fit-to-size"] switch
                {
                    "true" or "all" or "shrink-to-fit" => SlideTextFit.ShrinkText,
                    _ => True(properties[Draw + "auto-grow-height"]) ? SlideTextFit.GrowShape : SlideTextFit.None
                }, LatinFont: font.LatinFont, EastAsianFont: font.EastAsianFont,
                Columns: Math.Clamp(Integer(properties[Fo + "column-count"], 1), 1, 16),
                ColumnGap: Bounded(Length(properties[Fo + "column-gap"]), 0, 4032, location));
        }

        private string ReadNotes(XElement? notes, string location)
        {
            if (notes is null) return "";
            var frames = notes.Elements(Draw + "frame").Where(frame => frame.Element(Draw + "text-box") is not null).ToArray();
            var body = frames.Where(frame => Value(frame, Presentation + "class") == "notes").ToArray();
            if (body.Length == 0 && frames.Length == 1 && Value(frames[0], Presentation + "class") is null) body = frames;
            if (notes.Elements().Any(item => item.Name != Draw + "page-thumbnail" && !body.Contains(item) &&
                !(item.Name == Draw + "frame" && item.Descendants().Any(node => node.Name == Text + "page-number"))))
                Loss("ODP-NOTES-ARTWORK", location, "演讲者备注文字可编辑，额外的备注页对象仅随源文件保留。");
            var result = new StringBuilder();
            bool first = true;
            foreach (var paragraph in body.SelectMany(frame => frame.Element(Draw + "text-box")!.Descendants(Text + "p")))
            {
                if (!first) result.Append('\n');
                first = false;
                foreach (var run in ReadInline(paragraph, Properties.Empty, _styles, location, 100_000))
                {
                    if (run.Text.Length > 100_000 - result.Length)
                        throw new InvalidDataException("ODP 的演讲者备注超出文字预算。");
                    result.Append(run.Text);
                }
            }
            return result.ToString();
        }

        private void TextLoss(string location, string message) => Loss("ODP-TEXT", location, message);

        private double Bounded(double value, double min, double max, string location)
        {
            if (value >= min && value <= max) return value;
            TextLoss(location, "部分文字尺寸、间距或缩进超出当前编辑范围。");
            return Math.Clamp(value, min, max);
        }
    }

    private static ParagraphAlignment? Alignment(string? value) => value switch
    {
        "center" => ParagraphAlignment.Center, "end" or "right" => ParagraphAlignment.Right,
        "justify" => ParagraphAlignment.Justify, "start" or "left" => ParagraphAlignment.Left, _ => null
    };
}
