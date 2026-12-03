using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private sealed class WordNumberingReader
    {
        private readonly record struct StyleLink(string? Parent, int? List);
        private readonly Dictionary<int, TextListStyle> _styles = [];
        private readonly Dictionary<Guid, TextListStyle> _sharedStyles = [];
        private readonly Dictionary<int, TextListInstance> _lists = [];
        private readonly Dictionary<int, TextListLevel?[]> _effective = [];
        private readonly Dictionary<string, StyleLink> _paragraphStyles = new(StringComparer.Ordinal);
        private readonly ImmutableArray<CompatibilityNotice>.Builder _notices;
        private readonly string _location;
        private string? _defaultStyle;
        private bool _warned;

        internal WordNumberingReader(PackageReader package, string documentPart, ImmutableArray<CompatibilityNotice>.Builder notices)
        {
            _notices = notices;
            string? part = package.Related(documentPart, "numbering");
            _location = part ?? documentPart;
            if (part is null || package.TryXml(part) is not { } root)
                return;

            if (package.Related(documentPart, "styles") is { } styles && package.TryXml(styles) is { } styleRoot)
                foreach (var style in Items(styleRoot, "style").Where(style => Attr(style, "type") == "paragraph"))
                {
                    package.CheckCancellation();
                    if (Attr(style, "styleId") is not { Length: > 0 and <= 253 } id) continue;
                    var numbering = Child(Child(style, "pPr"), "numPr");
                    _paragraphStyles.TryAdd(id, new(Attr(Child(style, "basedOn"), "val"), OptionalInt(Attr(Child(numbering, "numId"), "val"))));
                    if (Attr(style, "default") is "1" or "true") _defaultStyle ??= id;
                }

            // A shared Works style can have one native definition per list instance.
            int nativeLimit = TextNumbering.DefinitionLimit * 2;
            var definitions = Items(root, "abstractNum").Take(nativeLimit + 1).ToArray();
            var instances = Items(root, "num").Take(TextNumbering.DefinitionLimit + 1).ToArray();
            if (definitions.Length > nativeLimit || instances.Length > TextNumbering.DefinitionLimit)
                throw new InvalidDataException("DOCX 编号定义超出文档预算。");
            if (Items(root, "numPicBullet").Any()) Warn();
            foreach (var definition in definitions)
            {
                package.CheckCancellation();
                if (OptionalInt(Attr(definition, "abstractNumId")) is not { } id || id < 0 || _styles.ContainsKey(id))
                {
                    Warn();
                    continue;
                }
                if (Child(definition, "numStyleLink") is not null || Child(definition, "styleLink") is not null)
                    Warn();
                var levels = new Dictionary<int, TextListLevel>();
                foreach (var item in Items(definition, "lvl"))
                    if (ReadLevel(item) is not { } level || !levels.TryAdd(level.Level, level))
                        Warn();
                if (levels.Count == 0) continue;
                var name = Limit(Attr(Child(definition, "name"), "val"), 253);
                var style = new TextListStyle(package.Identity($"wordListStyle:{id}"),
                    levels.Values.OrderBy(level => level.Level).ToImmutableArray(), name);
                if (_sharedStyles.TryGetValue(style.Id, out var shared))
                {
                    if (SameDefinition(shared, style))
                    {
                        _styles.Add(id, shared);
                        continue;
                    }
                    // An external editor can change one native definition without changing its stored identity.
                    style = style with { Id = StableIds.From(package.Identity("document").ToString("N"), $"wordListStyleNative:{id}") };
                }
                if (_sharedStyles.Count >= TextNumbering.DefinitionLimit || !_sharedStyles.TryAdd(style.Id, style))
                    throw new InvalidDataException("编号样式定义超出文档预算或标识重复。");
                _styles.Add(id, style);
            }
            foreach (var instance in instances)
            {
                package.CheckCancellation();
                if (OptionalInt(Attr(instance, "numId")) is not { } id || id <= 0 || _lists.ContainsKey(id) ||
                    OptionalInt(Attr(Child(instance, "abstractNumId"), "val")) is not { } styleId || !_styles.TryGetValue(styleId, out var style))
                {
                    Warn();
                    continue;
                }
                var overrides = new Dictionary<int, TextListLevelOverride>();
                var effective = new TextListLevel?[TextNumbering.LevelLimit];
                foreach (var level in style.Levels) effective[level.Level] = level;
                foreach (var item in Items(instance, "lvlOverride"))
                {
                    if (OptionalInt(Attr(item, "ilvl")) is not { } index || index is < 0 or >= TextNumbering.LevelLimit || overrides.ContainsKey(index))
                    {
                        Warn();
                        continue;
                    }
                    var definition = Child(item, "lvl") is { } element ? ReadLevel(element, index) : null;
                    var start = OptionalInt(Attr(Child(item, "startOverride"), "val"));
                    if (!TextNumbering.ValidStart(start) || definition is null && (effective[index] is null || start is null))
                    {
                        Warn();
                        continue;
                    }
                    overrides.Add(index, new(index, start, definition));
                    var parsed = definition ?? effective[index]!;
                    effective[index] = start is { } value ? parsed with { Start = value } : parsed;
                }
                _lists.Add(id, new(package.Identity($"wordList:{id}"), style.Id, overrides.Values.OrderBy(item => item.Level).ToImmutableArray()));
                _effective.Add(id, effective);
            }
        }

        internal ImmutableArray<TextListStyle> Styles => _sharedStyles.Values.ToImmutableArray();
        internal ImmutableArray<TextListInstance> Lists => _lists.Values.ToImmutableArray();
        internal ImmutableDictionary<Guid, int> NativeListIds => _lists.GroupBy(pair => pair.Value.Id)
            .Where(group => group.Count() == 1).ToImmutableDictionary(group => group.Key, group => group.Single().Key);

        private static bool SameDefinition(TextListStyle left, TextListStyle right)
        {
            if (left.Name != right.Name || left.Levels.Length != right.Levels.Length) return false;
            for (int index = 0; index < left.Levels.Length; index++)
            {
                var a = left.Levels[index];
                var b = right.Levels[index];
                if ((a with { Layout = b.Layout }) != b) return false;
                if (a.Layout == b.Layout) continue;
                if (a.Layout is not { } first || b.Layout is not { } second ||
                    (first with { Tabs = second.Tabs }) != second || !first.Tabs.SequenceEqual(second.Tabs))
                    return false;
            }
            return true;
        }

        internal TextListAssignment? Read(XElement? properties)
        {
            var direct = Child(properties, "numPr");
            if (direct is null && _lists.Count == 0) return null;
            var style = Limit(Attr(Child(properties, "pStyle"), "val"), 253);
            var lineage = StyleLineage(style ?? _defaultStyle).ToArray();
            var directId = OptionalInt(Attr(Child(direct, "numId"), "val"));
            int? id = directId ?? lineage.Select(key => _paragraphStyles[key].List).FirstOrDefault(value => value.HasValue);
            if (id == 0 || id is null && direct is null)
                return null;
            if (id is not { } number || !_lists.TryGetValue(number, out var list))
            {
                Warn();
                return null;
            }

            var levels = _effective[number];
            var resolvedByStyle = lineage.Select(key => levels.FirstOrDefault(level => level?.ParagraphStyleId == key))
                .FirstOrDefault(level => level is not null);
            if (direct?.Elements().Any(item => item.Name.LocalName is not ("ilvl" or "numId")) == true) Warn();
            int index = OptionalInt(Attr(Child(direct, "ilvl"), "val")) ?? resolvedByStyle?.Level ?? 0;
            if (index < 0 || index >= levels.Length || levels[index] is not { } definition)
            {
                Warn();
                return null;
            }
            var ind = Child(properties, "ind");
            double? textIndent = LegacyIndent(Attr(ind, "start") ?? Attr(ind, "left"));
            double? hanging = LegacyIndent(Attr(ind, "hanging"));
            return new(list.Id, index, textIndent, hanging, style);

            static double? LegacyIndent(string? value) => OptionalInt(value) is { } twips && TextNumbering.ValidIndent(twips / 20d)
                ? twips / 20d : null;
        }

        private IEnumerable<string> StyleLineage(string? current)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (current is { } style && seen.Count < 32 && seen.Add(style) && _paragraphStyles.TryGetValue(style, out var link))
            {
                yield return style;
                current = link.Parent;
            }
        }

        private TextListLevel? ReadLevel(XElement node, int? forcedLevel = null)
        {
            if (OptionalInt(Attr(node, "ilvl")) is not { } parsed || parsed is < 0 or >= TextNumbering.LevelLimit ||
                forcedLevel is { } expected && parsed != expected)
            {
                Warn();
                return null;
            }
            string? format = Attr(Child(node, "numFmt"), "val");
            var kind = format switch
            {
                null or "decimal" => TextListFormat.Decimal,
                "decimalZero" => TextListFormat.DecimalZero,
                "upperLetter" => TextListFormat.UpperLetter, "lowerLetter" => TextListFormat.LowerLetter,
                "upperRoman" => TextListFormat.UpperRoman, "lowerRoman" => TextListFormat.LowerRoman,
                "bullet" => TextListFormat.Bullet, "none" => TextListFormat.None,
                _ => TextListFormat.Decimal
            };
            if (format is not (null or "decimal" or "decimalZero" or "upperLetter" or "lowerLetter" or "upperRoman" or "lowerRoman" or "bullet" or "none"))
                Warn();
            if (node.Elements().Any(item => item.Name.LocalName is not
                ("start" or "numFmt" or "lvlRestart" or "pStyle" or "isLgl" or "suff" or "lvlText" or "lvlJc" or "pPr" or "rPr"))) Warn();
            var props = Child(node, "pPr");
            bool unsupported = false;
            var layout = ReadWordParagraphLayout(props, ref unsupported, numberingLevel: true) ?? TextParagraphLayout.Empty;
            string? rawAlignment = Attr(Child(props, "jc"), "val");
            var alignment = ReadWordAlignment(rawAlignment);
            if (unsupported || rawAlignment is not null && alignment is null ||
                props?.Elements().Any(item => item.Name.LocalName != "jc" && !IsWordParagraphLayout(item.Name.LocalName)) == true) Warn();
            var run = Child(node, "rPr");
            var font = Child(run, "rFonts");
            if (run?.Elements().Any(item => item.Name.LocalName != "rFonts") == true) Warn();
            var patternNode = Child(node, "lvlText");
            var pattern = Attr(patternNode, "null") is "1" or "true" ? "" :
                Attr(patternNode, "val") ?? (kind == TextListFormat.Bullet ? "•" : "");
            if (pattern.Length > 120 || pattern.Any(char.IsControl))
            {
                Warn();
                pattern = kind == TextListFormat.Bullet ? "•" : $"%{parsed + 1}.";
            }
            int start = OptionalInt(Attr(Child(node, "start"), "val")) ?? 0;
            if (!TextNumbering.ValidStart(start))
            {
                Warn();
                start = 1;
            }
            var restart = OptionalInt(Attr(Child(node, "lvlRestart"), "val"));
            if (restart is < 0 || restart > parsed)
                restart = null;
            return new(parsed, kind, pattern, start, restart - 1,
                layout.LeftIndent is double left && left >= 0 ? left : TextNumbering.DefaultTextIndent(parsed),
                layout.FirstLineIndent is double first && first <= 0 ? -first : 18,
                Attr(Child(node, "suff"), "val") switch { "space" => TextListSuffix.Space, "nothing" => TextListSuffix.None, _ => TextListSuffix.Tab },
                Attr(Child(node, "lvlJc"), "val") switch { "right" or "end" => TextListAlignment.Right, "center" => TextListAlignment.Center, _ => TextListAlignment.Left },
                Limit(Attr(font, "ascii") ?? Attr(font, "hAnsi"), 128), Limit(Attr(Child(node, "pStyle"), "val"), 253),
                Child(node, "isLgl") is { } legal && Attr(legal, "val") is not ("0" or "false" or "off"))
            {
                Layout = layout,
                ParagraphAlignment = alignment
            };
        }

        private string? Limit(string? value, int limit)
        {
            if (value is null || value.Length <= limit) return value;
            Warn();
            return null;
        }

        private void Warn()
        {
            if (_warned) return;
            _warned = true;
            _notices.Add(Loss("DOC-NUMBERING", _location, "部分列表字形、关联样式或编号属性无法按当前模型重建。"));
        }
    }

    private static int? OptionalInt(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result) ? result : null;

    private sealed class WordNumberingWriter
    {
        private readonly Dictionary<Guid, int> _listIds;
        private readonly Dictionary<string, ParagraphRole> _paragraphStyles = new(StringComparer.Ordinal);

        internal WordNumberingWriter(PackageWriter package, TextDocument document)
        {
            _listIds = document.Lists.Select((item, index) => (item.Id, Number: index + 1)).ToDictionary(item => item.Id, item => item.Number);
            if (_listIds.Count == 0) return;
            var styleIds = document.ListStyles.Select((item, index) => (item.Id, Number: index)).ToDictionary(item => item.Id, item => item.Number);
            var root = new XElement(W + "numbering", new XAttribute(XNamespace.Xmlns + "w", W));
            uint idBase = BinaryPrimitives.ReadUInt32LittleEndian(document.Id.ToByteArray());
            foreach (var style in document.ListStyles) WriteStyle(style, styleIds[style.Id]);
            var styles = document.ListStyles.ToDictionary(style => style.Id);
            var seen = new HashSet<Guid>();
            var instances = new List<XElement>(document.Lists.Length);
            int nextStyleId = styleIds.Count;
            foreach (var list in document.Lists)
            {
                int id = _listIds[list.Id];
                package.Identity($"wordList:{id}", list.Id);
                int styleId = styleIds[list.StyleId];
                // Word groups counters by abstract definition, even across separate numbering instances.
                if (!seen.Add(list.StyleId))
                {
                    styleId = nextStyleId++;
                    WriteStyle(styles[list.StyleId], styleId);
                }
                instances.Add(new XElement(W + "num", new XAttribute(W + "numId", id), Property("abstractNumId", styleId),
                    list.Overrides.OrderBy(item => item.Level).Select(WriteLevelOverride)));
            }
            root.Add(instances);
            package.Add("word/numbering.xml", root, "application/vnd.openxmlformats-officedocument.wordprocessingml.numbering+xml");

            void WriteStyle(TextListStyle style, int id)
            {
                package.Identity($"wordListStyle:{id}", style.Id);
                root.Add(new XElement(W + "abstractNum", new XAttribute(W + "abstractNumId", id),
                    Property("nsid", unchecked(idBase + (uint)id).ToString("X8", CultureInfo.InvariantCulture)),
                    Property("multiLevelType", style.Levels.Length == 1 && style.Levels[0].Level == 0 ? "singleLevel" : "multilevel"),
                    style.Name is { Length: > 0 } name ? Property("name", name) : null,
                    style.Levels.OrderBy(level => level.Level).Select(WriteLevel)));
            }
        }

        internal bool HasLists => _listIds.Count != 0;

        internal XElement? WriteParagraphStyle(TextParagraph paragraph)
        {
            string? style = WordParagraphStyleName(paragraph);
            if (paragraph.StyleId is null && paragraph.Numbering?.ParagraphStyleId is { Length: > 0 } listStyle)
                _paragraphStyles.TryAdd(listStyle, paragraph.Role);
            return style is null ? null : Property("pStyle", style);
        }

        internal XElement? WriteNumbering(TextListAssignment? value) => value is null ? null :
            new(W + "numPr", Property("ilvl", value.Level), Property("numId", _listIds[value.ListId]));

        internal IEnumerable<XElement> WriteAdditionalStyles(TextStyleSheet? sheet)
        {
            var builtIns = (sheet is null ? Enum.GetValues<ParagraphRole>().Select(RoleName) : sheet.ParagraphStyles.Select(style => style.Id))
                .ToHashSet(StringComparer.Ordinal);
            foreach (var (style, role) in _paragraphStyles)
            {
                if (builtIns.Contains(style) || style == "Hyperlink") continue;
                string? baseStyle = builtIns.Contains(RoleName(role)) ? RoleName(role) : sheet?.DefaultStyleId;
                yield return new XElement(W + "style", new XAttribute(W + "type", "paragraph"), new XAttribute(W + "styleId", style),
                    Property("name", style), baseStyle is not null ? Property("basedOn", baseStyle) : null,
                    sheet?.DefaultStyleId is { } next ? Property("next", next) : sheet is null ? Property("next", "Normal") : null);
            }
        }

        private static XElement WriteLevelOverride(TextListLevelOverride item)
        {
            var definition = item.Definition;
            // Word reads the start in a full level definition when both elements are present.
            if (definition is not null && item.Start is { } start) definition = definition with { Start = start };
            return new(W + "lvlOverride", new XAttribute(W + "ilvl", item.Level),
                item.Start is { } value ? Property("startOverride", value) : null,
                definition is null ? null : WriteLevel(definition));
        }

        private static XElement WriteLevel(TextListLevel level)
        {
            var layout = TextNumbering.LevelLayout(level);
            return new(W + "lvl", new XAttribute(W + "ilvl", level.Level),
            Property("start", level.Start), Property("numFmt", level.Format switch
            {
                TextListFormat.DecimalZero => "decimalZero", TextListFormat.UpperLetter => "upperLetter", TextListFormat.LowerLetter => "lowerLetter",
                TextListFormat.UpperRoman => "upperRoman", TextListFormat.LowerRoman => "lowerRoman", TextListFormat.Bullet => "bullet",
                TextListFormat.None => "none", _ => "decimal"
            }),
            level.RestartAfterLevel is { } restart ? Property("lvlRestart", restart + 1) : null,
            level.ParagraphStyleId is { Length: > 0 } style ? Property("pStyle", style) : null,
            level.UseLegalNumbers ? new XElement(W + "isLgl") : null,
            Property("suff", level.Suffix switch { TextListSuffix.Space => "space", TextListSuffix.None => "nothing", _ => "tab" }),
            Property("lvlText", level.Pattern),
            Property("lvlJc", level.MarkerAlignment switch { TextListAlignment.Right => "right", TextListAlignment.Center => "center", _ => "left" }),
            new XElement(W + "pPr", WriteWordTabs(layout), WriteWordSpacing(layout), WriteWordParagraphIndent(layout),
                WriteWordStyleAlignment(level.ParagraphAlignment)),
            level.MarkerFont is { Length: > 0 } font ? new XElement(W + "rPr",
                new XElement(W + "rFonts", new XAttribute(W + "ascii", font), new XAttribute(W + "hAnsi", font))) : null);
        }

        private static XElement Property(string name, object value) => new(W + name, new XAttribute(W + "val", value));
    }
}
