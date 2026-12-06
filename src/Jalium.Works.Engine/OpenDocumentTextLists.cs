using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentText
{
    private sealed partial class Reader
    {
        private readonly Dictionary<string, TextListStyle> _listStyles = new(StringComparer.Ordinal);
        private readonly Dictionary<Guid, TextListInstance> _listInstances = [];
        private readonly Dictionary<string, Guid> _listXmlIds = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Guid> _lastListByStyle = new(StringComparer.Ordinal);
        private int _listId;

        private void ReadList(XElement source, ImmutableArray<TextParagraph>.Builder paragraphs, Guid? cell, int depth,
            string? inherited = null, Guid? parentList = null, int level = 0)
        {
            if (depth > TextTableHierarchy.MaximumDepth || level >= TextNumbering.LevelLimit)
                throw new InvalidDataException("ODT 列表超出嵌套预算。");
            string name = Attr(source, Text + "style-name") ?? inherited ?? "";
            var style = ListStyle(name);
            Guid instance;
            string? link = Attr(source, Text + "continue-list")?.TrimStart('#');
            if (parentList is { } parent && inherited == name)
                instance = parent;
            else if (link is not null && _listXmlIds.TryGetValue(link, out Guid previous) && _listInstances[previous].StyleId == style.Id)
                instance = previous;
            else if (True(Attr(source, Text + "continue-numbering")) && _lastListByStyle.TryGetValue(name, out Guid continuation))
                instance = continuation;
            else instance = CreateList(source, style, level, null);
            if (Attr(source, XNamespace.Xml + "id") is { } xmlId) _listXmlIds.TryAdd(xmlId, instance);

            if (!style.Levels.Any(item => item.Level == level))
            {
                Loss("ODT-LIST-LEVEL", "列表", "缺少编号格式的层级按通用样式显示。");
                var definition = TextListStyle.Create(TextListFormat.Bullet).Levels[level];
                style = style with { Levels = [.. style.Levels.Add(definition).OrderBy(item => item.Level)] };
                _listStyles[name] = style;
            }

            foreach (var item in source.Elements())
            {
                token.ThrowIfCancellationRequested();
                if (item.Name != Text + "list-item" && item.Name != Text + "list-header")
                {
                    Loss("ODT-LIST-ITEM", "列表", "未知的列表项结构需要随原件保留。");
                    continue;
                }
                bool numbered = item.Name == Text + "list-item";
                if (numbered && Attr(item, Text + "start-value") is { } raw)
                {
                    int start = Integer(raw, -1);
                    if (!TextNumbering.ValidStart(start)) throw new InvalidDataException("ODT 列表起始编号无效。");
                    instance = CreateList(item, style, level, start);
                    if (Attr(source, XNamespace.Xml + "id") is { } referenced) _listXmlIds[referenced] = instance;
                }
                bool continuationParagraph = false;
                foreach (var block in item.Elements())
                {
                    if (block.Name == Text + "p" || block.Name == Text + "h")
                    {
                        if (continuationParagraph)
                            Loss("ODT-LIST-PARAGRAPH", "列表", "同一列表项内的续段以独立段落保留。");
                        paragraphs.Add(ReadParagraph(block, numbered ? new(instance, level) : null, allowFloatingPictures: cell is null));
                        numbered = false;
                        continuationParagraph = item.Name == Text + "list-item";
                    }
                    else if (block.Name == Text + "list")
                        ReadList(block, paragraphs, cell, depth + 1, name, instance, level + 1);
                    else if (block.Name == Table + "table")
                        ReadTable(block, paragraphs.Count == 0 ? null : paragraphs[^1].Id, cell, depth + 1);
                    else Loss("ODT-LIST-ITEM", "列表", "部分列表项内容需要随原件保留。");
                }
            }
            if (parentList is null) _lastListByStyle[name] = instance;
        }

        private Guid CreateList(XElement source, TextListStyle style, int level, int? start)
        {
            if (_listInstances.Count >= TextNumbering.DefinitionLimit) throw new InvalidDataException("ODT 列表实例超出预算。");
            var instance = new TextListInstance(Id(source, $"list:{_listId++}"), style.Id,
                start is { } value ? [new(level, value)] : []);
            _listInstances.Add(instance.Id, instance);
            return instance.Id;
        }

        private TextListStyle ListStyle(string name)
        {
            if (_listStyles.TryGetValue(name, out var known)) return known;
            if (_listStyles.Count >= TextNumbering.DefinitionLimit) throw new InvalidDataException("ODT 列表样式超出预算。");
            var levels = new Dictionary<int, TextListLevel>();
            foreach (var element in _styles.ListDefinition(name)?.Elements() ?? [])
            {
                int level = Integer(Attr(element, Text + "level"), 1) - 1;
                if (level is < 0 or >= TextNumbering.LevelLimit || levels.ContainsKey(level))
                {
                    Loss("ODT-LIST-LEVEL", "列表", "部分列表样式包含无效或重复的层级。");
                    continue;
                }
                var picture = element.Name == Text + "list-level-style-image" ? ReadListPicture(element) : null;
                if (picture is null && element.Name != Text + "list-level-style-number" && element.Name != Text + "list-level-style-bullet")
                    Loss("ODT-LIST-MARKER", "列表", "找不到可用的列表图片资源，使用文字项目符号。");
                var format = element.Name != Text + "list-level-style-number" ? TextListFormat.Bullet :
                    Attr(element, Style + "num-format") switch
                    {
                        "a" => TextListFormat.LowerLetter, "A" => TextListFormat.UpperLetter,
                        "i" => TextListFormat.LowerRoman, "I" => TextListFormat.UpperRoman,
                        "01" => TextListFormat.DecimalZero, "" => TextListFormat.None, _ => TextListFormat.Decimal
                    };
                int width = Math.Clamp(Integer(Attr(element, Text + "display-levels"), 1), 1, level + 1);
                string pattern = format == TextListFormat.Bullet ? Attr(element, Text + "bullet-char") ?? "•" :
                    (Attr(element, Style + "num-prefix") ?? "") +
                    string.Join(".", Enumerable.Range(level + 2 - width, width).Select(i => $"%{i}")) +
                    (Attr(element, Style + "num-suffix") ?? "");
                if (pattern.Length > 120 || pattern.Any(char.IsControl))
                {
                    Loss("ODT-LIST-MARKER", "列表", "部分编号前后缀无法保留。");
                    pattern = format == TextListFormat.Bullet ? "•" : $"%{level + 1}.";
                }
                int start = Integer(Attr(element, Text + "start-value"), 1);
                var layout = element.Element(Style + "list-level-properties");
                var label = layout?.Element(Style + "list-level-label-alignment");
                double hang = label is null ? Length(Attr(layout, Text + "min-label-width"), 18) :
                    -Length(Attr(label, Fo + "text-indent"), -18);
                double indent = label is null ? Length(Attr(layout, Text + "space-before"), 18) + hang :
                    Length(Attr(label, Fo + "margin-left"), 36);
                levels.Add(level, new(level, format, pattern, TextNumbering.ValidStart(start) ? start : 1,
                    TextIndent: Math.Clamp(indent, 0, 14_400), HangingIndent: Math.Clamp(hang, 0, 14_400),
                    Suffix: Attr(label, Text + "label-followed-by") switch
                    {
                        "space" => TextListSuffix.Space, "nothing" => TextListSuffix.None, _ => TextListSuffix.Tab
                    }, MarkerAlignment: Attr(layout, Fo + "text-align") switch
                    {
                        "right" or "end" => TextListAlignment.Right, "center" => TextListAlignment.Center, _ => TextListAlignment.Left
                    }, MarkerFont: _styles.Font(null, Attr(element.Element(Style + "text-properties"), Style + "font-name")))
                { PictureBullet = picture });
            }
            var listId = name.StartsWith(IdentityPrefix, StringComparison.Ordinal) &&
                Guid.TryParseExact(name.AsSpan(IdentityPrefix.Length), "N", out var own) && own != Guid.Empty
                ? own : StableIds.From(identity, $"list-style:{name}");
            var resolved = new TextListStyle(listId, levels.Count != 0 ? [.. levels.Values.OrderBy(item => item.Level)] :
                TextListStyle.Create(TextListFormat.Bullet).Levels);
            _listStyles.Add(name, resolved);
            return resolved;
        }

        private TextPictureBullet? ReadListPicture(XElement element)
        {
            if (Attr(element, Link + "href") is not { } href || OpenDocumentPackage.ResourcePath(href) is not { } path ||
                ReadPictureAsset(path) is not { } asset) return null;
            AddPictureAsset(asset);
            var layout = element.Element(Style + "list-level-properties");
            return new(asset.Id, Math.Clamp(Length(Attr(layout, Fo + "width"), asset.PixelWidth * .75), .01, 14_400),
                Math.Clamp(Length(Attr(layout, Fo + "height"), asset.PixelHeight * .75), .01, 14_400));
        }
    }
}
