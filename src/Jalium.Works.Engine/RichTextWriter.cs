using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Jalium.Works.Engine;

internal static partial class RichTextFormat
{
    internal static byte[] Write(TextDocument document, CancellationToken token, byte[]? metadataSource = null) =>
        new Writer(document, token).Write(metadataSource);

    private sealed partial class Writer
    {
        private const int OutputLimit = 96 * 1024 * 1024;
        private readonly TextDocument _document;
        private readonly CancellationToken _token;
        private readonly TextTableHierarchy _hierarchy;
        private readonly TextStyleSheet _sheet;
        private readonly TextStyleResolver _resolver;
        private readonly Dictionary<string, int> _paragraphStyles = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _characterStyles = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _fonts = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _colors = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<Guid, int> _listStyles;
        private readonly Dictionary<Guid, int> _lists;
        private readonly ImmutableDictionary<Guid, TextListMarker> _markers;
        private readonly ILookup<Guid, (int Offset, ParagraphBookmark Bookmark)> _bookmarkEnds;
        private readonly StringBuilder _identities = new();
        private StringBuilder _output = new();
        private int _identityCount, _paragraphIndex, _tableIndex, _pictureIndex, _linkIndex, _fieldIndex;

        internal Writer(TextDocument document, CancellationToken token)
        {
            _document = document;
            _token = token;
            _hierarchy = new(document.Tables);
            _sheet = document.Styles ?? TextStyleResolver.BuiltIn;
            _resolver = new(_sheet);
            int paragraphStyle = 1;
            foreach (var style in _sheet.ParagraphStyles)
                _paragraphStyles.Add(style.Id, style.Id == _sheet.DefaultStyleId ? 0 : paragraphStyle++);
            for (int index = 0; index < _sheet.CharacterStyles.Length; index++)
                _characterStyles.Add(_sheet.CharacterStyles[index].Id, 1024 + index);
            _listStyles = document.ListStyles.Select((style, index) => (style.Id, Number: index + 1))
                .ToDictionary(item => item.Id, item => item.Number);
            _lists = document.Lists.Take(MaximumNativeLists).Select((list, index) => (list.Id, Number: index + 1))
                .ToDictionary(item => item.Id, item => item.Number);
            _markers = TextNumbering.Resolve(document);
            _bookmarkEnds = _hierarchy.BodyParagraphs(document.Paragraphs).SelectMany(paragraph =>
                paragraph.Bookmarks.Select(bookmark => (Id: bookmark.End?.ParagraphId ?? paragraph.Id,
                    Offset: bookmark.End?.Offset ?? bookmark.Start + bookmark.Length, Bookmark: bookmark)))
                .ToLookup(item => item.Id, item => (item.Offset, item.Bookmark));
            Font(_resolver.ApplyTheme(_sheet.Defaults ?? new()).Font ?? "Calibri");
        }

        internal byte[] Write(byte[]? metadataSource)
        {
            Identity("document", _document.Id);
            WriteFlow(_document.Paragraphs, null, depth: 0);
            var body = _output;
            _output = new();
            WriteStyles();
            WriteLists();
            var definitions = _output;
            _output = new();
            WritePage();
            var page = _output;
            _output = new();
            _output.Append(@"{\rtf1\ansi\ansicpg1252\deff0\uc1").AppendLine();
            WriteFontsAndColors();
            _output.Append(definitions);
            if (metadataSource is { } original)
            {
                var source = new Reader(Parse(original, _token), "", _token);
                source.WriteSourceProperties(_output);
            }
            _output.Append(@"{\*\" + IdentityDestination + " ").Append(_identities).Append('}').AppendLine();
            if ((long)_output.Length + page.Length + body.Length + 1 > OutputLimit) throw Invalid("输出文件大小");
            _output.Append(page).Append(body).Append('}');
            return Encoding.ASCII.GetBytes(_output.ToString());
        }

        private void WriteFlow(ImmutableArray<TextParagraph> paragraphs, Guid? cell, int depth)
        {
            foreach (var child in _hierarchy.At(cell, null)) WriteTable(child, depth + 1);
            for (int index = 0; index < paragraphs.Length; index++)
            {
                _token.ThrowIfCancellationRequested();
                var paragraph = paragraphs[index];
                var children = _hierarchy.At(cell, paragraph.Id);
                bool lastInCell = depth > 0 && index == paragraphs.Length - 1 && !children.Any();
                WriteParagraph(paragraph, depth);
                if (!lastInCell) Word(_output, "par");
                foreach (var table in children) WriteTable(table, depth + 1);
                CheckSize();
            }
        }

        private void WriteParagraph(TextParagraph paragraph, int depth)
        {
            Identity("paragraph:" + ++_paragraphIndex, paragraph.Id);
            Word(_output, "pard");
            Word(_output, "plain");
            if (depth > 0) InTable(depth);
            if (_resolver.StyleFor(paragraph) is { } name && _paragraphStyles.TryGetValue(name, out int style))
                Word(_output, "s", style);
            if (paragraph.ExplicitAlignment || paragraph.Alignment != ParagraphAlignment.Left)
                Word(_output, AlignmentCode(paragraph.Alignment));
            int? outline = paragraph.OutlineLevel ?? paragraph.Role switch
            {
                ParagraphRole.Heading => 1, ParagraphRole.Subheading => 2, _ => null
            };
            Outline(outline);
            var layout = paragraph.Layout;
            if (paragraph.Numbering is { } list)
            {
                if (_lists.TryGetValue(list.ListId, out int id))
                {
                    Word(_output, "ls", id);
                    Word(_output, "ilvl", list.Level);
                    if (list.TextIndent is not null || list.HangingIndent is not null)
                        layout = (layout ?? new()) with
                        {
                            LeftIndent = list.TextIndent ?? layout?.LeftIndent,
                            FirstLineIndent = list.HangingIndent is { } hanging ? -hanging : layout?.FirstLineIndent
                        };
                }
            }
            WriteLayout(layout, paragraph.Pagination);
            if (paragraph.Numbering is { } numbered && _markers.GetValueOrDefault(paragraph.Id) is { } marker)
            {
                bool native = _lists.ContainsKey(numbered.ListId);
                if (native) _output.Append(@"{\listtext ");
                if (native && marker.Font is { Length: > 0 } font) Word(_output, "f", Font(font));
                Text(_output, marker.Text);
                if (marker.Suffix == TextListSuffix.Tab) Word(_output, "tab");
                else if (marker.Suffix == TextListSuffix.Space) _output.Append(' ');
                if (native) _output.Append('}');
            }
            WriteInlines(paragraph);
        }

        private void WriteStyles()
        {
            if (_sheet.Defaults is { } defaults)
            {
                _output.Append(@"{\*\defchp ");
                WriteStyleRun(defaults);
                _output.Append(@"}{\*\defpap ");
                WriteStyleLayout(defaults);
                _output.AppendLine("}");
            }
            if (_paragraphStyles.Count == 0 && _characterStyles.Count == 0) return;
            _output.AppendLine(@"{\stylesheet");
            foreach (var style in _sheet.ParagraphStyles)
            {
                _output.Append('{');
                Word(_output, "s", _paragraphStyles[style.Id]);
                if (style.BasedOn is { } name && _paragraphStyles.TryGetValue(name, out int parent))
                    Word(_output, "sbasedon", parent);
                if (style.LinkedCharacterStyleId is { } linked && _characterStyles.TryGetValue(linked, out int counterpart))
                    Word(_output, "slink", counterpart);
                if (style.Properties is { } properties)
                {
                    WriteStyleRun(properties);
                    WriteStyleLayout(properties);
                }
                Text(_output, style.Name);
                _output.AppendLine(";}");
            }
            foreach (var style in _sheet.CharacterStyles)
            {
                _output.Append(@"{\*");
                Word(_output, "cs", _characterStyles[style.Id]);
                Word(_output, "additive");
                if (style.BasedOn is { } name && _characterStyles.TryGetValue(name, out int parent))
                    Word(_output, "sbasedon", parent);
                if (style.Properties is { } properties) WriteStyleRun(properties);
                Text(_output, style.Name);
                _output.AppendLine(";}");
            }
            _output.AppendLine("}");
        }

        private void WriteStyleRun(TextStyleProperties source)
        {
            var style = _resolver.ApplyTheme(source);
            WriteFormat(new(style.Font, style.PointSize, style.Color, style.Bold == true, style.Italic == true, style.Underline == true)
            {
                ExplicitOverrides = (style.Bold == false ? TextFormatOverride.Bold : 0) |
                    (style.Italic == false ? TextFormatOverride.Italic : 0) |
                    (style.Underline == false ? TextFormatOverride.Underline : 0), Fonts = style.Fonts
            });
        }

        private void WriteStyleLayout(TextStyleProperties properties)
        {
            if (properties.Alignment is { } alignment) Word(_output, AlignmentCode(alignment));
            Outline(properties.OutlineLevel);
            WriteLayout((properties.ParagraphLayout ?? new()) with
            {
                SpaceBefore = properties.ParagraphLayout?.SpaceBefore ?? properties.SpaceBefore,
                SpaceAfter = properties.ParagraphLayout?.SpaceAfter ?? properties.SpaceAfter
            }, properties.Pagination);
        }

        private void WriteLayout(TextParagraphLayout? layout, TextParagraphPagination? pagination)
        {
            if (layout is not null)
            {
                Measure("li", layout.LeftIndent);
                Measure("ri", layout.RightIndent);
                Measure("fi", layout.FirstLineIndent);
                Measure("sb", layout.SpaceBefore);
                Measure("sa", layout.SpaceAfter);
                if (layout.LineSpacing is { } spacing)
                {
                    int amount = spacing.Rule == TextLineSpacingRule.Multiple
                        ? (int)Math.Round(spacing.Value * 240, MidpointRounding.AwayFromZero)
                        : (spacing.Rule == TextLineSpacingRule.Exact ? -1 : 1) * Twips(spacing.Value);
                    Word(_output, "sl", amount);
                    Word(_output, "slmult", spacing.Rule == TextLineSpacingRule.Multiple ? 1 : 0);
                }
                foreach (var tab in layout.Tabs)
                {
                    if (tab.Alignment == TextTabAlignment.Clear) continue;
                    string? alignment = tab.Alignment switch
                    {
                        TextTabAlignment.Right => "tqr", TextTabAlignment.Center => "tqc", TextTabAlignment.Decimal => "tqdec",
                        TextTabAlignment.Number => "jclisttab", _ => null
                    };
                    string? leader = tab.Leader switch
                    {
                        TextTabLeader.Dot => "tldot", TextTabLeader.Hyphen => "tlhyph", TextTabLeader.Underline => "tlul",
                        TextTabLeader.Heavy => "tlth", TextTabLeader.MiddleDot => "tleq", _ => null
                    };
                    if (alignment is not null) Word(_output, alignment);
                    if (leader is not null) Word(_output, leader);
                    Measure(tab.Alignment == TextTabAlignment.Bar ? "tb" : "tx", tab.Position);
                }
            }
            if (pagination is null) return;
            Flag("keep", pagination.KeepTogether);
            Flag("keepn", pagination.KeepWithNext);
            Flag("pagebb", pagination.PageBreakBefore);
            if (pagination.WidowControl is { } widow) Word(_output, widow ? "widctlpar" : "nowidctlpar");
        }

        private void WriteFormat(TextFormat format)
        {
            if (format.CharacterStyleId is { } name && _characterStyles.TryGetValue(name, out int number))
                Word(_output, "cs", number);
            if ((format.Font ?? format.Fonts?.Latin?.Family) is { Length: > 0 } font) Word(_output, "f", Font(font));
            if (format.PointSize is { } size) Word(_output, "fs", (int)Math.Round(size * 2, MidpointRounding.AwayFromZero));
            if (ColorIndex(format.Color) is { } color) Word(_output, "cf", color);
            Flag("b", Direct(format.Bold, TextFormatOverride.Bold));
            Flag("i", Direct(format.Italic, TextFormatOverride.Italic));
            Flag("ul", Direct(format.Underline, TextFormatOverride.Underline));

            bool? Direct(bool value, TextFormatOverride flag) => value ? true : format.ExplicitOverrides.HasFlag(flag) ? false : null;
        }

        private void WriteFontsAndColors()
        {
            _output.Append(@"{\fonttbl");
            foreach (var (name, index) in _fonts)
            {
                _output.Append('{');
                Word(_output, "f", index);
                Word(_output, "fnil");
                Text(_output, name);
                _output.Append(";}");
            }
            _output.AppendLine("}");
            _output.Append(@"{\colortbl;");
            foreach (var color in _colors.Keys)
            {
                Word(_output, "red", Channel(1));
                Word(_output, "green", Channel(3));
                Word(_output, "blue", Channel(5));
                _output.Append(';');

                int Channel(int offset) => int.Parse(color.AsSpan(offset, 2), NumberStyles.HexNumber, Invariant);
            }
            _output.AppendLine("}");
        }

        private void WritePage()
        {
            var page = _document.Page;
            Measure("paperw", page.Width);
            Measure("paperh", page.Height);
            Measure("margl", page.Left);
            Measure("margr", page.Right);
            Measure("margt", page.Top);
            Measure("margb", page.Bottom);
            if (page.Width > page.Height) Word(_output, "landscape");
            if (page.Gutter > 0) Measure("gutter", page.Gutter);
            if (page.GutterOnRight) Word(_output, "rtlgutter");
            if (_document.PageBinding == TextPageBinding.Mirrored) Word(_output, "margmirror");
            if (_document.PageBinding == TextPageBinding.Top) Word(_output, "gutterprl");
            Measure("deftab", _document.DefaultTabWidth);
            var bands = _document.HeaderFooter;
            if (bands?.DifferentEvenPages == true) Word(_output, "facingp");
            if (_document.FirstPageNumber is { } start) Word(_output, "pgnstart", start);
            Word(_output, "sectd");
            if (_document.FirstPageNumber is { } first)
            {
                Word(_output, "pgnrestart");
                Word(_output, "pgnstarts", first);
            }
            if (bands is null) return;
            Measure("headery", bands.HeaderDistance);
            Measure("footery", bands.FooterDistance);
            if (bands.DifferentFirstPage) Word(_output, "titlepg");
            WriteBand(bands.DifferentEvenPages ? "headerr" : "header", bands.Header);
            WriteBand(bands.DifferentEvenPages ? "footerr" : "footer", bands.Footer);
            if (bands.DifferentFirstPage)
            {
                WriteBand("headerf", bands.FirstHeader);
                WriteBand("footerf", bands.FirstFooter);
            }
            if (bands.DifferentEvenPages)
            {
                WriteBand("headerl", bands.EvenHeader);
                WriteBand("footerl", bands.EvenFooter);
            }
        }

        private void WriteBand(string destination, RunningPageText? text)
        {
            if (text is null) return;
            _output.Append('{');
            Word(_output, destination);
            foreach (var paragraph in text.ParagraphsForEditing())
            {
                _token.ThrowIfCancellationRequested();
                Word(_output, "pard");
                Word(_output, "plain");
                if (paragraph.StyleId is { } name && _paragraphStyles.TryGetValue(name, out int style))
                    Word(_output, "s", style);
                if (paragraph.Alignment is { } alignment) Word(_output, AlignmentCode(alignment));
                WriteLayout(paragraph.Layout, null);
                var inherited = _resolver.ForParagraph(new TextParagraph(Guid.Empty, []) { StyleId = paragraph.StyleId });
                foreach (var part in paragraph.Parts)
                {
                    bool field = part.Kind != RunningField.Text;
                    if (field) BeginField(part.Kind == RunningField.PageNumber ? "PAGE" : "NUMPAGES", dirty: true);
                    _output.Append('{');
                    if (part.Format is { } format)
                    {
                        if (format.ThemeColor is not null || format.Fonts is not null)
                        {
                            var resolved = _resolver.EffectiveRun(format, inherited);
                            format = format with { Color = format.Color ?? resolved.Color, Font = format.Font ?? resolved.Font };
                        }
                        WriteFormat(format);
                        Flag("v", format.Hidden);
                    }
                    Text(_output, field ? "1" : part.Literal ?? "");
                    _output.Append('}');
                    if (field) _output.Append("}}");
                }
                Word(_output, "par");
            }
            _output.AppendLine("}");
        }

        private void Outline(int? outline)
        {
            if (outline is { } level) Word(_output, "outlinelevel", level > 0 ? level - 1 : 9);
        }

        private void InTable(int depth)
        {
            Word(_output, "intbl");
            Word(_output, "itap", depth);
        }

        private void Identity(string key, Guid id)
        {
            _identities.Append(id.ToString("N")).Append(':').Append(key).Append(' ');
            if ((++_identityCount & 1023) == 0) _identities.AppendLine();
        }

        private int Font(string name)
        {
            if (name.Contains(';', StringComparison.Ordinal)) name = name.Replace(';', ' ');
            if (_fonts.TryGetValue(name, out int number)) return number;
            _fonts.Add(name, _fonts.Count);
            return _fonts[name];
        }

        private int? ColorIndex(string? color)
        {
            if (color is not { Length: 7 } || color[0] != '#' ||
                !uint.TryParse(color.AsSpan(1), NumberStyles.HexNumber, Invariant, out _)) return null;
            if (_colors.TryGetValue(color, out int number)) return number;
            _colors.Add(color, _colors.Count + 1);
            return _colors[color];
        }

        private void Measure(string word, double? value)
        {
            if (value is { } points) Word(_output, word, Twips(points));
        }

        private void Flag(string word, bool? value)
        {
            if (value is { } flag) Word(_output, word, flag ? null : 0);
        }

        private void CheckSize(long next = 0)
        {
            if (_output.Length + next + _identities.Length > OutputLimit) throw Invalid("输出文件大小");
        }
    }

    private static string AlignmentCode(ParagraphAlignment alignment) => alignment switch
    {
        ParagraphAlignment.Right => "qr", ParagraphAlignment.Center => "qc", ParagraphAlignment.Justify => "qj", _ => "ql"
    };

    private static void Word(StringBuilder output, string word, int? parameter = null)
    {
        output.Append('\\').Append(word);
        if (parameter is { } value) output.Append(value.ToString(Invariant));
        output.Append(' ');
    }

    private static void Text(StringBuilder output, ReadOnlySpan<char> text)
    {
        bool carriageReturn = false;
        foreach (char character in text)
        {
            bool duplicateLine = character == '\n' && carriageReturn;
            carriageReturn = character == '\r';
            if (duplicateLine) continue;
            switch (character)
            {
                case '\\' or '{' or '}': output.Append('\\').Append(character); break;
                case '\t': Word(output, "tab"); break;
                case '\r' or '\n': Word(output, "line"); break;
                case TextParagraphPagination.PageBreak: Word(output, "page"); break;
                case TextColumnLayout.Break: Word(output, "column"); break;
                case >= ' ' and <= '~': output.Append(character); break;
                default: output.Append(@"\u").Append(unchecked((short)character).ToString(Invariant)).Append('?'); break;
            }
        }
    }
}
