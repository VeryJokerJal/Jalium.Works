using System.Collections.Immutable;
using System.Text;

namespace Jalium.Works.Engine;

internal static partial class BinaryPresentation
{
    private const ushort TextChars = 4000, TextStyle = 4001, MasterTextStyle = 4003, TextBytes = 4008, FontEntity = 4023,
        OutlineTextReference = 3998;

    private sealed record TextBlock(uint Kind, string Text, PptRecord Style, bool Extended, bool IsPlaceholder = false);
    private sealed record TextDefaults(ParagraphStyle Paragraph, SlideRunStyle Font);
    private sealed record ParagraphStyle(ParagraphAlignment? Alignment = null, bool HasBullet = false, string Bullet = "•",
        double Left = 0, double Indent = 0, short? Spacing = null, short? Before = null, short? After = null);
    private readonly record struct ParagraphRange(int End, TextDefaults Style);
    private readonly record struct CharacterRange(int End, int StyleOffset);

    private sealed partial class Reader
    {
        private readonly Dictionary<ushort, string> _fonts = [];
        private Dictionary<(uint Kind, int Level), TextDefaults> _environmentStyles = [];

        private void ReadFontCatalog()
        {
            var environment = _document.Child(1010);
            foreach (var font in environment.Child(2005).Children.Where(node => node.Type == FontEntity))
            {
                if (font.Data.Length < 64 || _fonts.Count >= 4_096) throw PptRecord.Invalid("字体目录");
                string name = Encoding.Unicode.GetString(font.Data.Span[..64]).Split('\0')[0];
                if (!string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl)) _fonts.TryAdd(font.Instance, name);
            }
            _environmentStyles = ReadTextDefaults(environment, DefaultScheme, "演示文稿文字样式");
        }

        private Dictionary<(uint Kind, int Level), TextDefaults> ReadTextDefaults(PptRecord parent, uint[] palette, string location,
            MasterSource? inherited = null)
        {
            var styles = new Dictionary<(uint, int), TextDefaults>();
            foreach (var atom in parent.Children.Where(item => item.Type == MasterTextStyle && item.Instance < 32))
            {
                var input = new TextCursor(atom);
                try
                {
                    int count = input.U16();
                    if (count > 5) throw PptRecord.Invalid("母版文字层级");
                    var basis = GetTextDefault(atom.Instance, 0, inherited, palette);
                    for (int index = 0; index < count; index++)
                    {
                        int level = atom.Instance >= 5 ? input.U16() : index;
                        if ((uint)level >= 5) throw PptRecord.Invalid("母版文字层级");
                        var paragraph = ReadParagraphStyle(ref input, basis.Paragraph, location);
                        var font = ReadCharacterStyle(ref input, basis.Font, palette, location);
                        basis = new(paragraph, font);
                        styles[(atom.Instance, level)] = basis;
                    }
                }
                catch (InvalidDataException) { TextLoss(location); }
            }
            return styles;
        }

        private TextDefaults GetTextDefault(uint kind, int level, MasterSource? master, uint[] palette)
        {
            uint parent = kind switch { 6 => 0, 5 or 7 or 8 => 1, _ => kind };
            return master?.Styles.GetValueOrDefault((kind, level)) ?? master?.Styles.GetValueOrDefault((parent, level)) ??
                master?.Styles.GetValueOrDefault((kind, 0)) ?? master?.Styles.GetValueOrDefault((parent, 0)) ??
                _environmentStyles.GetValueOrDefault((kind, level)) ?? _environmentStyles.GetValueOrDefault((parent, 0)) ??
                _environmentStyles.GetValueOrDefault((4u, 0)) ?? new(new(),
                    new(kind switch { 0 or 6 => 40, 1 or 5 or 7 or 8 => 28, 2 => 14, _ => 24 }, Color(palette[kind is 0 or 6 ? 3 : 1])));
        }

        private static ImmutableArray<TextBlock> ReadOutline(ImmutableArray<PptRecord> records)
        {
            var result = ImmutableArray.CreateBuilder<TextBlock>();
            int start = 0;
            while (start < records.Length)
            {
                if (records[start].Type != TextHeader) { start++; continue; }
                int end = start + 1;
                while (end < records.Length && records[end].Type != TextHeader) end++;
                if (result.Count == SlideObjectTree.MaximumObjects) throw PptRecord.Invalid("文字占位符数量");
                if (ReadBlock(records.AsSpan(start, end - start)) is { } block) result.Add(block with { IsPlaceholder = true });
                start = end;
            }
            return result.ToImmutable();
        }

        private static TextBlock? ReadBlock(ReadOnlySpan<PptRecord> records)
        {
            uint? kind = null;
            string? text = null;
            PptRecord style = default;
            bool extended = false;
            foreach (var node in records)
            {
                switch (node.Type)
                {
                    case TextHeader:
                        kind ??= node.UInt32(0);
                        break;
                    case TextBytes or TextChars when text is null:
                        if (node.Data.Length > SlideRichText.MaximumCharacters * (node.Type == TextChars ? 2 : 1))
                            throw PptRecord.Invalid("文字框容量");
                        text = node.Type == TextChars ? Unicode(node.Data) : Encoding.Latin1.GetString(node.Data.Span).TrimEnd('\0');
                        break;
                    case TextStyle:
                        style = node;
                        break;
                    case 0x0fac or 0x0fb1:
                        extended = true;
                        break;
                }
            }
            return kind is { } value ? new(value, text ?? "", style, extended) : null;
        }

        private TextBlock? ShapeText(PptRecord shape, DrawingContext context)
        {
            var textbox = shape.Child(0xf00d);
            var records = textbox.Children.Take(10_001).ToArray();
            if (records.Length > 10_000) throw PptRecord.Invalid("文字框记录数量");
            var reference = records.FirstOrDefault(item => item.Type == OutlineTextReference);
            if (reference.Type == 0) return ReadLocalBlock();
            uint index = reference.UInt32(0);
            if (index >= context.Outline.Length)
            {
                TextLoss(context.Location);
                return ReadLocalBlock();
            }
            context.UsedOutline.Add((int)index);
            return context.Outline[(int)index];

            TextBlock? ReadLocalBlock()
            {
                var block = ReadBlock(records);
                return block is not null && shape.Child(ArtClientData).Child(Placeholder).Type != 0
                    ? block with { IsPlaceholder = true }
                    : block;
            }
        }

        private ImmutableArray<SlideObject> RecoverOutline(DrawingContext context, uint slideId)
        {
            var result = ImmutableArray.CreateBuilder<SlideObject>();
            for (int index = 0; index < context.Outline.Length; index++)
            {
                var block = context.Outline[index];
                if (context.UsedOutline.Contains(index) || string.IsNullOrWhiteSpace(block.Text)) continue;
                var rich = ReadRichText(block, context);
                var font = rich.Paragraphs[0].Runs.First().Style;
                var bounds = new LogicalBounds(36, Math.Min(_slideFrame.Height - 66, 30 + result.Count * 80),
                    Math.Max(36, _slideFrame.Width - 72), 68);
                var item = new SlideObject(StableIds.From(_identity, $"outline:{slideId}:{index}"), SlideObjectKind.Text, bounds,
                    PointSize: font?.PointSize ?? 24, Color: font?.Color ?? "#172A24");
                result.Add(item.WithRichText(rich));
            }
            if (result.Count != 0)
                Loss("PPT-BINARY-TEXT-PLACEMENT", context.Location, "部分文字缺少可读取的绘图定位，已保留为可编辑文本框。");
            return result.ToImmutable();
        }

        private SlideRichText ReadRichText(TextBlock block, DrawingContext context)
        {
            // Standalone text boxes inherit the document defaults. Only placeholders inherit slide master text styles.
            var master = block.IsPlaceholder ? context.Master : null;
            var fallback = GetTextDefault(block.Kind, 0, master, context.Palette);
            var paragraphRanges = new List<ParagraphRange>();
            var characterRanges = new List<CharacterRange>();
            if (block.Extended) TextLoss(context.Location);
            if (block.Style.Type != 0)
            {
                try
                {
                    var cursor = new TextCursor(block.Style);
                    int limit = block.Text.Length + 1;
                    int offset = 0;
                    while (offset < limit)
                    {
                        if (paragraphRanges.Count >= SlideRichText.MaximumParagraphs + 1) throw PptRecord.Invalid("段落样式数量");
                        offset += cursor.Count(limit - offset);
                        int level = Math.Min(4, (int)cursor.U16());
                        var basis = GetTextDefault(block.Kind, level, master, context.Palette);
                        var para = ReadParagraphStyle(ref cursor, basis.Paragraph, context.Location);
                        paragraphRanges.Add(new(offset, basis with { Paragraph = para }));
                    }
                    offset = 0;
                    while (offset < limit)
                    {
                        if (characterRanges.Count == SlideRichText.MaximumRuns) throw PptRecord.Invalid("字符样式数量");
                        offset += cursor.Count(limit - offset);
                        characterRanges.Add(new(offset, cursor.Offset));
                        _ = ReadCharacterStyle(ref cursor, fallback.Font, context.Palette, context.Location);
                    }
                    if (cursor.Offset != block.Style.Data.Length) TextLoss(context.Location);
                }
                catch (InvalidDataException)
                {
                    paragraphRanges.Clear();
                    characterRanges.Clear();
                    TextLoss(context.Location);
                }
            }

            var result = ImmutableArray.CreateBuilder<SlideRichParagraph>();
            var text = block.Text;
            int start = 0, paraIndex = 0, charIndex = 0, fragments = 0;
            while (start <= text.Length)
            {
                _token.ThrowIfCancellationRequested();
                if (result.Count == SlideRichText.MaximumParagraphs) throw PptRecord.Invalid("文字段落数量");
                int end = text.IndexOf('\r', start);
                if (end == -1) end = text.Length;
                while (paraIndex < paragraphRanges.Count && paragraphRanges[paraIndex].End <= start) paraIndex++;
                var basis = paraIndex < paragraphRanges.Count ? paragraphRanges[paraIndex].Style : fallback;
                var runs = ImmutableArray.CreateBuilder<SlideTextRun>();
                int at = start;
                do
                {
                    while (charIndex < characterRanges.Count && characterRanges[charIndex].End <= at) charIndex++;
                    var font = basis.Font;
                    int next = end;
                    if (charIndex < characterRanges.Count)
                    {
                        var segment = characterRanges[charIndex];
                        next = Math.Min(end, segment.End);
                        // A formatting boundary may not split a UTF-16 surrogate pair.
                        if (next > at && next < end && char.IsHighSurrogate(text[next - 1]) && char.IsLowSurrogate(text[next])) next++;
                        var cursor = new TextCursor(block.Style, segment.StyleOffset);
                        font = ReadCharacterStyle(ref cursor, font, context.Palette, context.Location);
                    }
                    if (++fragments > SlideRichText.MaximumRuns) throw PptRecord.Invalid("可编辑字符段数量");
                    runs.Add(new(CleanText(text[at..next]), font));
                    at = next;
                } while (at < end);
                var style = basis.Paragraph;
                double size = runs[0].Style?.PointSize ?? 24;
                result.Add(new(runs.ToImmutable(), style.Alignment, style.Left,
                    0, style.Indent, Space(style.Before, size), Space(style.After, size),
                    style.Spacing is < 0 ? Math.Min(1_584, -style.Spacing.Value / 8d) : null,
                    style.Spacing is >= 0 ? style.Spacing.Value / 100d : null,
                    style.HasBullet ? SlideBulletKind.Character : SlideBulletKind.None, style.Bullet));
                if (end == text.Length) break;
                start = end + 1;
            }
            return new(result.ToImmutable());

            static double Space(short? value, double size) => value switch
            {
                < 0 => Math.Min(1_584, -value.Value / 8d),
                > 0 => Math.Min(1_584, size * value.Value / 100d),
                _ => 0
            };
        }

        private ParagraphStyle ReadParagraphStyle(ref TextCursor cursor, ParagraphStyle basis, string location)
        {
            uint flags = cursor.U32();
            ushort bulletFlags = (flags & 15) != 0 ? cursor.U16() : (ushort)0;
            char bullet = Flag(flags, 7) ? (char)cursor.U16() : '\0';
            if (Flag(flags, 4)) _ = cursor.U16();
            if (Flag(flags, 6)) _ = cursor.U16();
            if (Flag(flags, 5)) _ = cursor.U32();
            if ((bulletFlags & 7) != 0 && (flags & 0x70) != 0) TextLoss(location);
            var align = basis.Alignment;
            if (Flag(flags, 11))
            {
                ushort value = cursor.U16();
                align = value switch
                {
                    0 => ParagraphAlignment.Left, 1 => ParagraphAlignment.Center,
                    2 => ParagraphAlignment.Right, _ => ParagraphAlignment.Justify
                };
                if (value > 3) TextLoss(location);
            }
            short? spacing = Flag(flags, 12) ? cursor.I16() : basis.Spacing;
            short? before = Flag(flags, 13) ? cursor.I16() : basis.Before;
            short? after = Flag(flags, 14) ? cursor.I16() : basis.After;
            double left = Flag(flags, 8) ? Math.Clamp(cursor.I16() / 8d, 0, 4_032) : basis.Left;
            double indent = Flag(flags, 10) ? Math.Clamp(cursor.I16() / 8d - left, -4_032, 4_032) : basis.Indent;
            if (Flag(flags, 15)) _ = cursor.U16();
            if (Flag(flags, 20))
            {
                int tabs = cursor.U16();
                if (tabs > 64) throw PptRecord.Invalid("文字制表位数量");
                cursor.Skip(tabs * 4);
                if (tabs != 0) TextLoss(location);
            }
            if (Flag(flags, 16)) _ = cursor.U16();
            if ((flags & 0x000e_0000) != 0) _ = cursor.U16();
            if (Flag(flags, 21) && cursor.U16() != 0) TextLoss(location);
            if (spacing > 13_200) { spacing = 13_200; TextLoss(location); }
            string character = bullet != 0 && !char.IsControl(bullet) && !char.IsSurrogate(bullet) ? bullet.ToString() : basis.Bullet;
            return new(align, Flag(flags, 0) ? (bulletFlags & 1) != 0 : basis.HasBullet, character, left, indent, spacing, before, after);
        }

        private SlideRunStyle ReadCharacterStyle(ref TextCursor cursor, SlideRunStyle basis, uint[] palette, string location)
        {
            uint flags = cursor.U32();
            ushort style = (flags & 0x3eb7) != 0 ? cursor.U16() : (ushort)0;
            string? latin = Flag(flags, 16) ? Font(cursor.U16()) : basis.LatinFont;
            string? eastAsian = Flag(flags, 21) ? Font(cursor.U16()) : basis.EastAsianFont;
            if (Flag(flags, 22)) latin = Font(cursor.U16()) ?? latin;
            if (Flag(flags, 23)) _ = cursor.U16();
            double? size = Flag(flags, 17) ? Math.Clamp(cursor.I16(), (short)1, (short)400) : basis.PointSize;
            string? paint = Flag(flags, 18) ? TextColor(cursor.U32(), palette) ?? basis.Color : basis.Color;
            if ((style & 0x0290) != 0 || Flag(flags, 23)) TextLoss(location);
            if (Flag(flags, 19) && cursor.I16() != 0) TextLoss(location);
            return new(size, paint, Flag(flags, 0) ? (style & 1) != 0 : basis.Bold,
                Flag(flags, 1) ? (style & 2) != 0 : basis.Italic,
                Flag(flags, 2) ? (style & 4) != 0 : basis.Underline, latin, eastAsian);
        }

        private string? Font(ushort id) => _fonts.GetValueOrDefault(id);
        private void TextLoss(string location) => Loss("PPT-BINARY-TEXT", location,
            "部分旧版文字效果、字符样式或项目符号设置无法等价转换。可编辑文字仍会保留。");
    }

    private static bool Flag(uint value, int bit) => (value & (1u << bit)) != 0;
    private static string? TextColor(uint color, uint[] palette) => (color >> 24) switch
    {
        < 8 => Color(palette[color >> 24]), 0xfe => Color(color), _ => null
    };

    private static string CleanText(string value) => string.Create(value.Length, value, static (span, text) =>
    {
        for (int i = 0; i < text.Length; i++)
            span[i] = text[i] switch { '\v' or '\r' => '\n', < ' ' and not ('\n' or '\t') => '\ufffd', var character => character };
    });

    private struct TextCursor(PptRecord atom, int position = 0)
    {
        internal int Offset { get; private set; } = position;
        internal ushort U16() { ushort value = atom.UInt16(Offset); Offset += 2; return value; }
        internal short I16() => unchecked((short)U16());
        internal uint U32() { uint value = atom.UInt32(Offset); Offset += 4; return value; }
        internal void Skip(int length)
        {
            if (length < 0 || Offset > atom.Data.Length - length) throw PptRecord.Invalid("文字属性长度");
            Offset += length;
        }
        internal int Count(int capacity)
        {
            uint count = U32();
            if (count == 0 || count > capacity) throw PptRecord.Invalid("文字属性范围");
            return (int)count;
        }
    }
}
