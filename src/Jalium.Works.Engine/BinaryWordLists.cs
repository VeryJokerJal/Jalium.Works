using System.Collections.Immutable;
using System.Text;

namespace Jalium.Works.Engine;

internal static partial class BinaryWord
{
    private sealed partial class Reader
    {
        private const int MaximumLists = 4096;
        private readonly ImmutableArray<TextListStyle>.Builder _listStyles = ImmutableArray.CreateBuilder<TextListStyle>();
        private readonly ImmutableArray<TextListInstance>.Builder _lists = ImmutableArray.CreateBuilder<TextListInstance>();
        private readonly Dictionary<int, (TextListInstance Instance, TextListStyle Style)> _listAssignments = [];

        private void ReadLists()
        {
            var (offset, length) = Directory(FibEntry.ListStyles);
            if (length == 0) return;
            var definitions = Slice(_table, offset, length, "编号定义");
            int count = I16(definitions.Span, 0);
            if (count is < 0 or > MaximumLists || 2 + count * 28 > length) throw Invalid("列表定义数量");
            var styles = new Dictionary<int, TextListStyle>();
            int cursor = offset + 2 + count * 28;
            for (int index = 0; index < count; index++)
            {
                _token.ThrowIfCancellationRequested();
                var descriptor = definitions.Span.Slice(2 + index * 28, 28);
                int listId = I32(descriptor, 0);
                int levels = (descriptor[26] & 1) != 0 ? 1 : TextNumbering.LevelLimit;
                var items = ImmutableArray.CreateBuilder<TextListLevel>(levels);
                for (int level = 0; level < levels; level++)
                {
                    string? styleId = StyleAt(U16(descriptor, 8 + level * 2), 1)?.Id;
                    items.Add(ReadListLevel(_table, ref cursor, level, styleId));
                }
                var style = new TextListStyle(Id("list-definition", index), items.MoveToImmutable());
                if (!styles.TryAdd(listId, style)) throw Invalid("列表定义标识");
                _listStyles.Add(style);
            }
            ReadListOverrides(styles);
        }

        private void ReadListOverrides(Dictionary<int, TextListStyle> styles)
        {
            var overrides = Contents(FibEntry.ListOverrides);
            if (overrides.IsEmpty) return;
            int count = BoundedLength(U32(overrides.Span, 0), MaximumLists, "编号实例数量");
            int cursor = 4 + count * 16;
            if (cursor > overrides.Length) throw Invalid("编号实例目录");
            for (int index = 0; index < count; index++)
            {
                _token.ThrowIfCancellationRequested();
                int descriptor = 4 + index * 16;
                int styleId = I32(overrides.Span, descriptor);
                int levelCount = overrides.Span[descriptor + 12];
                if (levelCount > TextNumbering.LevelLimit) throw Invalid("编号覆盖数量");
                cursor += 4; // The CP is a locator, not an additional numbering value.
                var levels = ImmutableArray.CreateBuilder<TextListLevelOverride>();
                int seen = 0;
                for (int i = 0; i < levelCount; i++)
                {
                    var entry = Slice(overrides, cursor, 8, "编号覆盖").Span;
                    cursor += 8;
                    int flags = entry[4];
                    int level = flags & 15;
                    if (level >= TextNumbering.LevelLimit || (seen & (1 << level)) != 0) throw Invalid("编号覆盖层级");
                    seen |= 1 << level;
                    int? start = (flags & 0x10) != 0 && (flags & 0x20) == 0 ? ListStart(I32(entry, 0)) : null;
                    var format = (flags & 0x20) != 0 ? ReadListLevel(overrides, ref cursor, level, null) : null;
                    levels.Add(new(level, start, format));
                }
                if (cursor > overrides.Length || !styles.TryGetValue(styleId, out var style)) throw Invalid("编号定义引用");
                var instance = new TextListInstance(Id("list", index + 1), style.Id, levels.ToImmutable());
                _listAssignments.Add(index + 1, (instance, style));
                _lists.Add(instance);
            }
        }

        private TextListLevel ReadListLevel(ReadOnlyMemory<byte> records, ref int cursor, int level, string? styleId)
        {
            var descriptor = Slice(records, cursor, 28, "编号层级").Span;
            cursor += 28;
            int paragraphLength = descriptor[25], characterLength = descriptor[24];
            var paragraph = ReadProperties(Slice(records, cursor, paragraphLength, "编号段落属性"));
            cursor += paragraphLength;
            var character = ReadProperties(Slice(records, cursor, characterLength, "编号字符属性"));
            cursor += characterLength;
            int count = U16(records.Span, cursor);
            cursor += 2;
            var marker = Slice(records, cursor, count * 2, "编号标记").Span;
            cursor += count * 2;
            var format = descriptor[4] switch
            {
                0 => TextListFormat.Decimal, 1 => TextListFormat.UpperRoman, 2 => TextListFormat.LowerRoman,
                3 => TextListFormat.UpperLetter, 4 => TextListFormat.LowerLetter, 0x16 => TextListFormat.DecimalZero,
                0x17 => TextListFormat.Bullet, 0xff => TextListFormat.None, _ => TextListFormat.Decimal
            };
            if (descriptor[4] is not (<= 4 or 0x16 or 0x17 or 0xff))
                Loss("DOC-NUMBER-FORMAT", "编号", "部分旧版数字样式以阿拉伯数字显示，原编号随 DOC 原件保留。");

            var markerFonts = ReadScriptFonts(character);
            string? markerFont = markerFonts?.Latin?.Family ?? markerFonts?.HighAnsi?.Family;
            if (markerFont?.Length > 128) markerFont = null;
            string pattern = ReadListPattern(descriptor, marker, format, level, ref markerFont);
            var layout = ReadParagraphLayout(paragraph);
            return new(level, format, pattern, ListStart(I32(descriptor, 0)),
                (descriptor[5] & 8) == 0 ? null : Math.Clamp(descriptor[26] - 1, -1, level - 1),
                Math.Max(0, layout?.LeftIndent ?? 36), Math.Max(0, -(layout?.FirstLineIndent ?? -18)),
                descriptor[15] switch { 1 => TextListSuffix.Space, 2 => TextListSuffix.None, _ => TextListSuffix.Tab },
                (descriptor[5] & 3) switch { 1 => TextListAlignment.Center, 2 => TextListAlignment.Right, _ => TextListAlignment.Left },
                markerFont, styleId, (descriptor[5] & 4) != 0)
            { Layout = layout, ParagraphAlignment = ReadAlignment(paragraph) };
        }

        private string ReadListPattern(ReadOnlySpan<byte> descriptor, ReadOnlySpan<byte> marker, TextListFormat format,
            int level, ref string? markerFont)
        {
            var pattern = new StringBuilder();
            for (int index = 0; index < marker.Length / 2 && pattern.Length < 120; index++)
            {
                char character = (char)U16(marker, index * 2);
                if (format is not (TextListFormat.Bullet or TextListFormat.None) && character <= level &&
                    index < byte.MaxValue && descriptor.Slice(6, 9).Contains((byte)(index + 1)))
                {
                    if (pattern.Length <= 118) pattern.Append('%').Append((char)('1' + character));
                }
                else if (!char.IsControl(character)) pattern.Append(character);
            }
            if (format == TextListFormat.None) return "";
            if (format == TextListFormat.Bullet && (pattern.Length == 0 || pattern[0] is >= '\uf000' and <= '\uf0ff'))
            {
                var bullet = pattern.Length != 0 ? pattern[0] : '\uf0b7';
                markerFont = null;
                return bullet switch { '\uf0a7' => "▪", '\uf0a8' => "▫", _ => "•" };
            }
            if (pattern.Length > 0)
            {
                if (char.IsHighSurrogate(pattern[^1])) pattern.Length--;
                return pattern.ToString();
            }
            Loss("DOC-NUMBER-PATTERN", "编号", "无法识别的编号标记使用当前层级编号。");
            return $"%{level + 1}.";
        }

        private static int ListStart(int value) => Math.Clamp(value, 0, 0x7fff);

        private TextListAssignment? ReadNumbering(int style, ImmutableArray<Property> properties)
        {
            var index = ParagraphProperty(style, properties, 0x460b);
            if (index.Code == 0 || index.Word == 0) return null;
            int instance = index.Word;
            if (instance > 0x8000) instance = 0x10000 - instance; // A negative ilfo retains the referenced instance.
            var value = ParagraphProperty(style, properties, 0x260a);
            int level = value.Code != 0 ? value.Byte : 0;
            if (_listAssignments.TryGetValue(instance, out var list) &&
                (list.Style.Levels.Any(item => item.Level == level) || list.Instance.Overrides.Any(item => item.Level == level && item.Definition is not null)))
                return new(list.Instance.Id, level);
            Loss("DOC-LIST", "编号", "无法映射的旧式编号定义随 DOC 原件保留。");
            return null;
        }

        private Property ParagraphProperty(int style, ImmutableArray<Property> direct, ushort code)
        {
            var property = Find(direct, code);
            for (int depth = 0; property.Code == 0 && depth < _styleSlots.Length && StyleAt(style, 1) is { } definition; depth++)
            {
                property = Find(definition.Paragraph, code);
                style = definition.Parent;
            }
            return property;
        }
    }
}
