using System.Buffers;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Jalium.Works.Engine;

internal static partial class RichTextFormat
{
    private sealed partial class Reader
    {
        private void ReadFonts(Group? table)
        {
            if (table is null) return;
            foreach (var font in table.Groups)
            {
                if (font.Value("f") is not { } id) continue;
                int? page = font.Value("cpg") ?? Charset(font.Value("fcharset"));
                string name = Plain(font, CharacterState.Empty with { CodePage = page }, limit: 8192).Trim().TrimEnd(';').Trim();
                if (name is { Length: > 0 and <= 127 } && !name.Any(char.IsControl))
                    _fonts.TryAdd(id, new(name, page, font.Value("fcharset") == 2));
            }
            // Older writers can place the font definitions directly in the destination.
            if (_fonts.Count == 0 && table.Value("f") is { } first)
            {
                string name = Plain(table, CharacterState.Empty).Split(';')[0].Trim();
                if (name.Length is > 0 and <= 127 && !name.Any(char.IsControl))
                    _fonts.Add(first, new(name, Charset(table.Value("fcharset")), false));
            }

            static int? Charset(int? charset) => charset switch
            {
                77 => 10000, 128 => 932, 129 => 949, 130 => 1361, 134 => 936, 136 => 950,
                161 => 1253, 162 => 1254, 163 => 1258, 177 => 1255, 178 => 1256, 186 => 1257,
                204 => 1251, 222 => 874, 238 => 1250, 254 => 850, 255 => 437, _ => null
            };
        }

        private void ReadColors(Group? table)
        {
            if (table is null) return;
            int r = 0, g = 0, b = 0;
            bool present = false;
            foreach (var item in table.Entries)
            {
                switch (item.Word)
                {
                    case "red": r = Math.Clamp(item.Number ?? 0, 0, 255); present = true; break;
                    case "green": g = Math.Clamp(item.Number ?? 0, 0, 255); present = true; break;
                    case "blue": b = Math.Clamp(item.Number ?? 0, 0, 255); present = true; break;
                }
                if (item.Kind != TokenKind.Text) continue;
                foreach (byte character in item.Bytes.Span)
                    if (character == ';')
                    {
                        if (_colors.Count >= 8192) throw Invalid("颜色数量");
                        _colors.Add(present ? $"#{r:X2}{g:X2}{b:X2}" : null);
                        (r, g, b, present) = (0, 0, 0, false);
                    }
            }
        }

        private string? Color(int? index) => index is >= 0 and var row && row < _colors.Count ? _colors[row] : null;

        private TextStyleSheet? ReadStyles(Group? table)
        {
            var paragraphs = new Dictionary<int, (string Name, int? Base, TextStyleProperties Properties)>();
            var characters = new Dictionary<int, (string Name, int? Base, TextStyleProperties Properties)>();
            foreach (var style in table?.Groups ?? [])
            {
                bool character = style.Value("cs") is not null;
                int? number = style.Value(character ? "cs" : "s");
                if (number is null || style.Value("ts") is not null || style.Value("ds") is not null) continue;
                string name = Plain(style, CharacterState.Empty).Trim().TrimEnd(';').Trim();
                if (name is not { Length: > 0 and <= 253 } || name.Any(char.IsControl))
                    name = (character ? "字符样式 " : "段落样式 ") + Number(number);
                var values = character ? characters : paragraphs;
                if (values.Count >= 512) throw Invalid("命名样式数量");
                values.TryAdd(number.Value, (name, style.Value("sbasedon"), Properties(style, character)));
            }
            foreach (var (id, (name, basis, properties)) in paragraphs)
                _paragraphStyles.Add(id, new(ParagraphStyleId(id), name, Parent(id, basis, paragraphs, false), properties));
            foreach (var (id, (name, basis, properties)) in characters)
                _characterStyles.Add(id, new(CharacterStyleId(id), name, Parent(id, basis, characters, true), properties));
            foreach (var style in table?.Groups ?? [])
                if (style.Value("s") is { } paragraphId && _paragraphStyles.TryGetValue(paragraphId, out var paragraph) &&
                    style.Value("slink") is { } characterId && _characterStyles.TryGetValue(characterId, out var character))
                    _paragraphStyles[paragraphId] = paragraph with { LinkedCharacterStyleId = character.Id };
            var defaults = root.Find("defchp") is { } runs ? Properties(runs, true) : new TextStyleProperties();
            if (_fonts.GetValueOrDefault(_defaultFont) is { } font && defaults.Font is null)
                defaults = defaults with { Font = font.Family };
            if (root.Find("defpap") is { } layouts)
            {
                var paragraph = Properties(layouts, false);
                defaults = defaults with
                {
                    ParagraphLayout = paragraph.ParagraphLayout, Pagination = paragraph.Pagination, Alignment = paragraph.Alignment
                };
            }
            if (_paragraphStyles.Count == 0 && _characterStyles.Count == 0 && defaults == new TextStyleProperties())
                return null;
            return new TextStyleSheet(_paragraphStyles.Values.ToImmutableArray(),
                _paragraphStyles.GetValueOrDefault(0)?.Id, defaults)
            {
                CharacterStyles = _characterStyles.Values.ToImmutableArray()
            };

            string? Parent(int id, int? basis, Dictionary<int, (string Name, int? Base, TextStyleProperties Properties)> definitions,
                bool character)
            {
                if (basis is not { } number || number == id || !definitions.ContainsKey(number)) return null;
                var seen = new HashSet<int> { id };
                var next = basis;
                while (next is { } index && definitions.TryGetValue(index, out var item) && item.Base != index)
                {
                    if (!seen.Add(index) || seen.Count > 64)
                    {
                        Loss("RTF-STYLE", "命名样式", "源样式继承包含循环或超出层级，编辑器使用直接格式。");
                        return null;
                    }
                    next = item.Base;
                }
                return character ? CharacterStyleId(number) : ParagraphStyleId(number);
            }
        }

        private static string ParagraphStyleId(int id) => "rtfp" + id.ToString(Invariant);
        private static string CharacterStyleId(int id) => "rtfc" + id.ToString(Invariant);

        private TextStyleProperties Properties(Group group, bool characterOnly)
        {
            var state = new State(CharacterState.Empty, new());
            foreach (var item in group.Entries)
            {
                if (item.Kind != TokenKind.Word) continue;
                if (!CharacterControl(item, ref state) && !characterOnly) ParagraphControl(item, ref state);
            }
            var format = state.Character.Format;
            var block = state.Paragraph;
            return new TextStyleProperties(format.Font, format.PointSize, format.Color, Flag(format.Bold, TextFormatOverride.Bold),
                Flag(format.Italic, TextFormatOverride.Italic), Flag(format.Underline, TextFormatOverride.Underline),
                block.Alignment, OutlineLevel: block.Outline)
            {
                ParagraphLayout = block.Layout, Pagination = block.Pagination
            };

            bool? Flag(bool flag, TextFormatOverride off) => flag ? true : format.ExplicitOverrides.HasFlag(off) ? false : null;
        }

        private bool CharacterControl(Token item, ref State state)
        {
            var character = state.Character;
            var format = character.Format;
            bool yes = Enabled(item);
            switch (item.Word)
            {
                case "plain": character = CharacterState.Empty; break;
                case "f" when item.Number is { } id:
                    character = character with { Font = id, Format = format with { Font = _fonts.GetValueOrDefault(id)?.Family } };
                    break;
                case "cpg": character = character with { CodePage = item.Number }; break;
                case "fs" when item.Number is >= 2 and <= 800 and var size:
                    character = character with { Format = format with { PointSize = size / 2d } };
                    break;
                case "cf": character = character with { Format = format with { Color = Color(item.Number) } }; break;
                case "cs" when item.Number is { } style:
                    character = character with { Format = format with { CharacterStyleId = _characterStyles.GetValueOrDefault(style)?.Id } };
                    break;
                case "b": character = character with { Format = format with { Bold = yes, ExplicitOverrides = Flag(TextFormatOverride.Bold, yes) } }; break;
                case "i": character = character with { Format = format with { Italic = yes, ExplicitOverrides = Flag(TextFormatOverride.Italic, yes) } }; break;
                case "ul" or "ulnone":
                    yes &= item.Word == "ul";
                    character = character with { Format = format with { Underline = yes, ExplicitOverrides = Flag(TextFormatOverride.Underline, yes) } };
                    break;
                case "v": character = character with { Hidden = yes }; break;
                default: return false;
            }
            state = state with { Character = character };
            return true;

            TextFormatOverride Flag(TextFormatOverride mark, bool enabled) => enabled
                ? format.ExplicitOverrides & ~mark : format.ExplicitOverrides | mark;
        }

        private bool ParagraphControl(Token item, ref State state)
        {
            var paragraph = state.Paragraph;
            var layout = paragraph.Layout ?? TextParagraphLayout.Empty;
            var pagination = paragraph.Pagination ?? TextParagraphPagination.Empty;
            bool yes = Enabled(item);
            double? measure = item.Number is { } count ? Points(count) : null;
            switch (item.Word)
            {
                case "pard": paragraph = new(); break;
                case "s": paragraph = paragraph with { Style = item.Number }; break;
                case "intbl": paragraph = paragraph with { Depth = yes ? Math.Max(1, paragraph.Depth) : 0 }; break;
                case "itap":
                    if (item.Number is not (>= 0 and <= TextTableHierarchy.MaximumDepth)) throw Invalid("表格嵌套");
                    paragraph = paragraph with { Depth = item.Number.Value };
                    break;
                case "ls": paragraph = paragraph with { List = item.Number is > 0 ? item.Number : null }; break;
                case "ilvl": paragraph = paragraph with { Level = Math.Clamp(item.Number ?? 0, 0, TextNumbering.LevelLimit - 1) }; break;
                case "outlinelevel":
                    paragraph = paragraph with { Outline = item.Number is >= 0 and <= 8 ? item.Number + 1 : 0 };
                    break;
                case "ql" or "qr" or "qc" or "qj": paragraph = paragraph with { Alignment = Alignment(item.Word) }; break;
                case "fi" when measure is { } first && TextParagraphLayout.ValidIndent(first): paragraph = paragraph with { Layout = layout with { FirstLineIndent = first } }; break;
                case "li" when measure is { } left && TextParagraphLayout.ValidIndent(left): paragraph = paragraph with { Layout = layout with { LeftIndent = left } }; break;
                case "ri" when measure is { } right && TextParagraphLayout.ValidIndent(right): paragraph = paragraph with { Layout = layout with { RightIndent = right } }; break;
                case "sb" when measure is { } before && TextParagraphLayout.ValidSpace(before): paragraph = paragraph with { Layout = layout with { SpaceBefore = before } }; break;
                case "sa" when measure is { } after && TextParagraphLayout.ValidSpace(after): paragraph = paragraph with { Layout = layout with { SpaceAfter = after } }; break;
                case "sl":
                    paragraph = paragraph with { Leading = item.Number };
                    paragraph = paragraph with { Layout = layout with { LineSpacing = Leading(paragraph) } };
                    break;
                case "slmult":
                    paragraph = paragraph with { Multiple = yes };
                    paragraph = paragraph with { Layout = layout with { LineSpacing = Leading(paragraph) } };
                    break;
                case "keep": paragraph = paragraph with { Pagination = pagination with { KeepTogether = yes } }; break;
                case "keepn": paragraph = paragraph with { Pagination = pagination with { KeepWithNext = yes } }; break;
                case "widctlpar" or "nowidctlpar":
                    paragraph = paragraph with { Pagination = pagination with { WidowControl = yes && item.Word == "widctlpar" } };
                    break;
                case "pagebb": paragraph = paragraph with { Pagination = pagination with { PageBreakBefore = yes } }; break;
                case "tqr" or "tqc" or "tqdec" or "jclisttab":
                    paragraph = paragraph with { TabAlignment = item.Word switch
                    {
                        "tqr" => TextTabAlignment.Right, "tqc" => TextTabAlignment.Center,
                        "jclisttab" => TextTabAlignment.Number, _ => TextTabAlignment.Decimal
                    } };
                    break;
                case "tldot" or "tlhyph" or "tlul" or "tlth" or "tleq":
                    paragraph = paragraph with { TabLeader = item.Word switch
                    {
                        "tldot" => TextTabLeader.Dot, "tlhyph" => TextTabLeader.Hyphen, "tlul" => TextTabLeader.Underline,
                        "tlth" => TextTabLeader.Heavy, _ => TextTabLeader.MiddleDot
                    } };
                    break;
                case "tx" or "tb" when measure is { } position && TextParagraphLayout.ValidIndent(position):
                    var stop = new TextTabStop(position, item.Word == "tb" ? TextTabAlignment.Bar : paragraph.TabAlignment, paragraph.TabLeader);
                    var tabs = layout.Tabs.Where(prior => prior.Position != position).Append(stop).OrderBy(item => item.Position);
                    paragraph = paragraph with
                    {
                        Layout = layout with { Tabs = tabs.Take(TextParagraphLayout.TabLimit).ToImmutableArray() },
                        TabAlignment = TextTabAlignment.Left, TabLeader = TextTabLeader.None
                    };
                    break;
                default: return false;
            }
            state = state with { Paragraph = paragraph };
            return true;

            static TextLineSpacing? Leading(ParagraphState state)
            {
                if (state.Leading is not { } value || value == 0) return null;
                var spacing = state.Multiple ? new TextLineSpacing(TextLineSpacingRule.Multiple, Math.Abs((double)value) / 240) :
                    new TextLineSpacing(value < 0 ? TextLineSpacingRule.Exact : TextLineSpacingRule.AtLeast, Math.Abs(value / 20d));
                return TextParagraphLayout.ValidLeading(spacing) ? spacing : null;
            }
        }

        private string Plain(Group group, CharacterState initial, bool pageFields = false, int limit = MaximumControlText,
            int? unicodeFallback = null)
        {
            var text = new StringBuilder();
            var bytes = new ArrayBufferWriter<byte>();
            int skip = 0;
            Walk(group, initial, Math.Clamp(unicodeFallback ?? root.Value("uc") ?? 1, 0, 64));
            return text.ToString();

            void Walk(Group container, CharacterState format, int uc)
            {
                foreach (var item in container.Entries)
                {
                    if (item.Kind is TokenKind.Text or TokenKind.Hex)
                    {
                        if (item.Kind == TokenKind.Hex)
                        {
                            if (skip > 0) skip--;
                            else { bytes.GetSpan(1)[0] = (byte)item.Number!.Value; bytes.Advance(1); }
                        }
                        else
                        {
                            var data = item.Bytes.Span;
                            int removed = Math.Min(skip, data.Length);
                            skip -= removed;
                            data = data[removed..];
                            if (bytes.WrittenCount + data.Length > limit * 4) throw Invalid("目标文字");
                            data.CopyTo(bytes.GetSpan(data.Length));
                            bytes.Advance(data.Length);
                        }
                        continue;
                    }
                    Flush(format);
                    if (item.Kind == TokenKind.Group)
                    {
                        skip = 0;
                        var child = item.Child!;
                        if (pageFields && child.Destination == "field")
                        {
                            string name = child.Find("fldinst") is { } code ? Plain(code, format).Trim() : "";
                            if (name.StartsWith("PAGE", StringComparison.OrdinalIgnoreCase)) text.Append("{PAGE}");
                            else if (name.StartsWith("NUMPAGES", StringComparison.OrdinalIgnoreCase)) text.Append("{NUMPAGES}");
                            else if (child.Find("fldrslt") is { } result)
                            {
                                Loss("RTF-BAND", "页眉页脚", "未识别的域按源文件的显示文字读取。");
                                Walk(result, format, uc);
                            }
                        }
                        else if (child.Destination == "upr" && (child.Find("ud") ?? child.Groups.FirstOrDefault()) is { } unicode)
                            Walk(unicode, format, uc);
                        else if (!child.IsIgnorable) Walk(child, format, uc);
                        skip = 0;
                    }
                    else if (skip > 0) skip--;
                    else if (item.Kind == TokenKind.Symbol && Symbol(item.Number) is { } symbol) Add(symbol);
                    else if (item.Word == "uc") uc = Math.Clamp(item.Number ?? 1, 0, 64);
                    else if (item.Word == "u" && item.Number is >= short.MinValue and <= ushort.MaxValue)
                    {
                        Add(((char)(ushort)item.Number.Value).ToString());
                        skip = uc;
                    }
                    else if (item.Word == "f") format = format with { Font = item.Number };
                    else if (item.Word == "cpg") format = format with { CodePage = item.Number };
                    else if (item.Word == "par") Add("\n");
                    else if (pageFields && item.Word == "chpgn") text.Append("{PAGE}");
                    else if (Character(item.Word) is { } literal) Add(literal);
                }
                Flush(format);
            }

            void Flush(CharacterState format)
            {
                if (bytes.WrittenCount == 0) return;
                Add(Decode(bytes.WrittenSpan, format));
                bytes.Clear();
            }

            void Add(string value)
            {
                text.Append(pageFields ? RunningPageText.Escape(value) : value);
                if (text.Length > limit) throw Invalid("目标文字");
            }
        }
    }
}
