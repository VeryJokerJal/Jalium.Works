using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Jalium.Works.Engine;

internal static partial class BinaryWord
{
    private sealed partial class Reader
    {
        private static readonly string[] IndexedColors =
        [
            "#000000", "#000000", "#0000FF", "#00FFFF", "#00FF00", "#FF00FF", "#FF0000", "#FFFF00",
            "#FFFFFF", "#000080", "#008080", "#008000", "#800080", "#800000", "#808000", "#808080", "#C0C0C0"
        ];

        private string?[] _fonts = [];
        private LegacyStyle?[] _styleSlots = [];
        private TextStyleSheet? _styles;
        private TextStyleResolver _styleResolver = new(null);

        private void ReadStyles()
        {
            ReadFonts();
            var table = Contents(FibEntry.Styles);
            if (table.IsEmpty) return;
            int headerLength = U16(table.Span, 0);
            var header = Slice(table, 2, headerLength, "样式表头").Span;
            int count = U16(header, 0);
            int baseSize = U16(header, 2);
            if (count >= 0x0ffe || baseSize is not (10 or 18)) throw Invalid("样式表容量");
            _styleSlots = new LegacyStyle?[count];
            int cursor = headerLength + 2;
            var ids = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 0; index < count; index++)
            {
                int size = U16(table.Span, cursor);
                cursor += 2;
                if (size == 0) continue;
                var entry = Slice(table, cursor, size, "样式记录");
                cursor += size;
                int invariant = U16(entry.Span, 0) & 0xfff;
                int kind = U16(entry.Span, 2) & 15;
                if (kind is not (1 or 2)) continue;
                int parent = U16(entry.Span, 2) >> 4;
                int linked = baseSize == 18 ? U16(entry.Span, 10) & 0xfff : -1;
                int upxCount = U16(entry.Span, 4) & 15;
                int position = baseSize;
                int nameLength = U16(entry.Span, position) * 2;
                string name = Encoding.Unicode.GetString(Slice(entry, position + 2, nameLength, "样式名称").Span);
                int alternate = name.IndexOf(',');
                if (alternate >= 0) name = name[..alternate];
                position += 4 + nameLength;
                string id = StyleName(invariant, kind) ?? "docStyle" + index.ToString(CultureInfo.InvariantCulture);
                if (!ids.Add(id)) throw Invalid("样式标识");
                if (!TextStyleResolver.ValidName(name)) name = id;
                var paragraph = ImmutableArray<Property>.Empty;
                var character = ImmutableArray<Property>.Empty;
                for (int part = 0; part < Math.Min(upxCount, kind == 1 ? 2 : 1); part++)
                {
                    int length = U16(entry.Span, position);
                    var block = Slice(entry, position + 2, length, "样式属性");
                    position += 2 + length + (length & 1);
                    if (kind == 1 && part == 0)
                        paragraph = block.IsEmpty ? [] : ReadProperties(Slice(block, 2, length - 2, "段落样式属性"));
                    else character = ReadProperties(block);
                }
                _styleSlots[index] = new(id, name, kind, parent, linked, paragraph, character);
            }

            var paragraphs = ImmutableArray.CreateBuilder<TextParagraphStyle>();
            var characters = ImmutableArray.CreateBuilder<TextCharacterStyle>();
            var claimedLinks = new HashSet<string>(StringComparer.Ordinal);
            foreach (var style in _styleSlots.OfType<LegacyStyle>())
            {
                string? parent = StyleAt(style.Parent, style.Kind)?.Id;
                var properties = StyleProperties(style.Paragraph, style.Character);
                if (style.Kind == 2)
                {
                    characters.Add(new(style.Id, style.Name, parent, properties));
                    continue;
                }
                string? linked = StyleAt(style.Linked, 2)?.Id;
                paragraphs.Add(new(style.Id, style.Name, parent, properties)
                {
                    LinkedCharacterStyleId = linked is not null && claimedLinks.Add(linked) ? linked : null
                });
            }
            var fontDefaults = header.Length >= 18
                ? new TextScriptFonts(Font(U16(header, 12)), Font(U16(header, 14)), HighAnsi: Font(U16(header, 16))) : null;
            _styles = new(paragraphs.ToImmutable(), StyleAt(0, 1)?.Id, new(PointSize: 10) { Fonts = fontDefaults })
            {
                CharacterStyles = characters.ToImmutable(),
                DefaultCharacterStyleId = characters.Any(style => style.Id == "DefaultParagraphFont") ? "DefaultParagraphFont" : null
            };
            TextStyleResolver.ValidateSheet(_styles);
            _styleResolver = new(_styles);
        }

        private static string? StyleName(int invariant, int kind) => (kind, invariant) switch
        {
            (1, 0) => "Normal",
            (1, >= 1 and <= 9) => "Heading" + invariant.ToString(CultureInfo.InvariantCulture),
            (1, 34) => "Caption", (1, 62) => "Title", (1, 74) => "Subtitle",
            (2, 65) => "DefaultParagraphFont", (2, 85) => "Hyperlink", (2, 86) => "FollowedHyperlink",
            _ => null
        };

        private LegacyStyle? StyleAt(int index, int kind) =>
            (uint)index < _styleSlots.Length && _styleSlots[index] is { } style && style.Kind == kind ? style : null;

        private void ReadFonts()
        {
            var table = Contents(FibEntry.Fonts);
            if (table.IsEmpty) return;
            int count = U16(table.Span, 0);
            if (count > 0x7ff0 || U16(table.Span, 2) != 0) throw Invalid("字体目录");
            _fonts = new string?[count];
            int cursor = 4;
            for (int index = 0; index < count; index++)
            {
                int size = Slice(table, cursor, 1, "字体记录").Span[0];
                var font = Slice(table, cursor + 1, size, "字体记录").Span;
                cursor += size + 1;
                if (font.Length < 39) throw Invalid("字体名称");
                int end = 39;
                while (end + 1 < font.Length && U16(font, end) != 0) end += 2;
                string name = Encoding.Unicode.GetString(font[39..end]);
                if (TextStyleResolver.ValidName(name)) _fonts[index] = name;
            }
        }

        private TextFontReference? Font(int index) =>
            (uint)index < _fonts.Length && _fonts[index] is { } name ? new(name) : null;

        private TextStyleProperties StyleProperties(ImmutableArray<Property> paragraph, ImmutableArray<Property> character)
        {
            var layout = ReadParagraphLayout(paragraph);
            return new(PointSize: PointSize(character), Color: ReadColor(character, style: true),
                Bold: StyleToggle(Find(character, 0x0835)), Italic: StyleToggle(Find(character, 0x0836)),
                Underline: Find(character, 0x2a3e) is { Code: not 0 } underline ? underline.Byte != 0 : null,
                Alignment: ReadAlignment(paragraph), OutlineLevel: ReadOutline(paragraph))
            {
                Fonts = ReadScriptFonts(character), Pagination = ReadPagination(paragraph), ParagraphLayout = layout
            };
        }

        private static bool? StyleToggle(Property property) => property.Code == 0 ? null : property.Byte switch
        {
            0 or 0x80 => false, 1 or 0x81 => true, _ => null
        };

        private TextScriptFonts? ReadScriptFonts(ImmutableArray<Property> properties)
        {
            var fonts = new TextScriptFonts(Get(0x4a4f), Get(0x4a50), Get(0x4a5e), Get(0x4a51));
            return fonts == new TextScriptFonts() ? null : fonts;

            TextFontReference? Get(ushort code) => Find(properties, code) is { Code: not 0 } property ? Font(property.Word) : null;
        }

        private static double? PointSize(ImmutableArray<Property> properties) =>
            Find(properties, 0x4a43) is { Code: not 0 } size && size.Word is >= 2 and <= 800 ? size.Word * .5 : null;

        private static string? ReadColor(ImmutableArray<Property> properties, bool style = false)
        {
            for (int i = properties.Length - 1; i >= 0; i--)
            {
                var property = properties[i];
                if (property.Code == 0x6870)
                {
                    var color = property.Data.Span;
                    return color[3] == 0xff && style ? null : Color(color);
                }
                if (property.Code == 0x2a42 && property.Byte < IndexedColors.Length)
                    return property.Byte == 0 && style ? null : IndexedColors[property.Byte];
            }
            return null;
        }

        private static string Color(ReadOnlySpan<byte> rgb) =>
            FormattableString.Invariant($"#{rgb[0]:X2}{rgb[1]:X2}{rgb[2]:X2}");

        private static bool? ReadToggle(Property property, bool inherited) => property.Code == 0 ? null : property.Byte switch
        {
            0 => false, 1 => true, 0x81 => !inherited, _ => null
        };

        private static ParagraphAlignment? ReadAlignment(ImmutableArray<Property> properties)
        {
            var property = Find(properties, 0x2461);
            if (property.Code == 0) property = Find(properties, 0x2403);
            return property.Code == 0 ? null : property.Byte switch
            {
                0 => ParagraphAlignment.Left, 1 => ParagraphAlignment.Center, 2 => ParagraphAlignment.Right,
                >= 3 and <= 9 => ParagraphAlignment.Justify, _ => null
            };
        }

        private static int? ReadOutline(ImmutableArray<Property> properties) =>
            Find(properties, 0x2640) is { Code: not 0 } level && level.Byte <= 9 ? (level.Byte + 1) % 10 : null;

        private static TextParagraphPagination? ReadPagination(ImmutableArray<Property> properties)
        {
            var result = new TextParagraphPagination(Get(0x2431), Get(0x2406), Get(0x2405), Get(0x2407));
            return result == TextParagraphPagination.Empty ? null : result;

            bool? Get(ushort code) => Find(properties, code) is { Code: not 0 } property ? property.Byte != 0 : null;
        }

        private TextParagraphLayout? ReadParagraphLayout(ImmutableArray<Property> properties)
        {
            TextLineSpacing? line = null;
            if (Find(properties, 0x6412) is { Code: not 0 } spacing)
            {
                int height = I16(spacing.Data.Span, 0);
                if (height != 0)
                {
                    line = I16(spacing.Data.Span, 2) != 0
                        ? new(TextLineSpacingRule.Multiple, Math.Abs(height) / 240d)
                        : new(height < 0 ? TextLineSpacingRule.Exact : TextLineSpacingRule.AtLeast, Math.Abs(height) / 20d);
                    if (!TextParagraphLayout.ValidLeading(line)) line = null;
                }
            }
            var result = new TextParagraphLayout(Indent(0x845e, 0x840f), Indent(0x845d, 0x840e),
                Indent(0x8460, 0x8411), Space(0xa413), Space(0xa414), line);
            var stops = new SortedDictionary<double, TextTabStop>();
            foreach (var property in properties)
                if (property.Code is 0xc60d or 0xc615) ReadTabs(property, stops);
            if (stops.Count != 0) result = result with { Tabs = stops.Values.Take(TextParagraphLayout.TabLimit).ToImmutableArray() };
            if (stops.Count > TextParagraphLayout.TabLimit)
                Loss("DOC-TABS", "制表位", "超出容量的旧版制表位随 DOC 原件保留。");
            return result == TextParagraphLayout.Empty ? null : result;

            double? Indent(ushort current, ushort old)
            {
                var property = Find(properties, current);
                if (property.Code == 0) property = Find(properties, old);
                return property.Code != 0 && TextParagraphLayout.ValidIndent(property.Signed / 20d) ? property.Signed / 20d : null;
            }

            double? Space(ushort code)
            {
                var property = Find(properties, code);
                return property.Code != 0 && TextParagraphLayout.ValidSpace(property.Word / 20d) ? property.Word / 20d : null;
            }
        }

        private void ReadTabs(Property property, SortedDictionary<double, TextTabStop> stops)
        {
            var data = property.Data.Span;
            if (data.Length < 2) throw Invalid("制表位记录");
            int remove = data[0];
            int next = 1 + remove * (property.Code == 0xc615 ? 4 : 2);
            if (next >= data.Length) throw Invalid("制表位删除记录");
            for (int i = 0; i < remove; i++)
            {
                double position = I16(data, 1 + i * 2) / 20d;
                if (TextParagraphLayout.ValidIndent(position)) stops[position] = new(position, TextTabAlignment.Clear);
            }

            int add = data[next++];
            if (next + add * 3 > data.Length) throw Invalid("制表位设置");
            for (int i = 0; i < add; i++)
            {
                double position = I16(data, next + i * 2) / 20d;
                int flags = data[next + add * 2 + i];
                var alignment = (flags & 7) switch
                {
                    1 => TextTabAlignment.Center, 2 => TextTabAlignment.Right, 3 => TextTabAlignment.Decimal,
                    4 => TextTabAlignment.Bar, 6 => TextTabAlignment.Number, _ => TextTabAlignment.Left
                };
                var leader = ((flags >> 3) & 7) switch
                {
                    1 => TextTabLeader.Dot, 2 => TextTabLeader.Hyphen, 3 => TextTabLeader.Underline,
                    4 => TextTabLeader.Heavy, 5 => TextTabLeader.MiddleDot, _ => TextTabLeader.None
                };
                if (TextParagraphLayout.ValidIndent(position)) stops[position] = new(position, alignment, leader);
            }
        }

        private sealed record LegacyStyle(string Id, string Name, int Kind, int Parent, int Linked,
            ImmutableArray<Property> Paragraph, ImmutableArray<Property> Character);
    }
}
