using System.Collections.Immutable;
using System.Text;

namespace Jalium.Works.Engine;

internal static partial class BinaryWord
{
    private sealed partial class Reader
    {
        private readonly List<LegacySection> _sections = [];
        private readonly HashSet<int> _sectionStarts = [];
        private TextPageBinding _binding;
        private bool _evenPages, _trackRevisions;
        private double? _defaultTabWidth;

        private void ReadSections()
        {
            var document = Contents(FibEntry.Properties).Span;
            if (document.Length >= 12)
            {
                uint flags = U32(document, 4);
                _binding = (flags & (1 << 21)) != 0 ? TextPageBinding.Mirrored : TextPageBinding.Standard;
                _evenPages = (document[0] & 1) != 0;
                _trackRevisions = (flags & (1 << 15)) != 0;
                if ((flags & ((1 << 20) | (1 << 25) | (1 << 30))) != 0)
                    Loss("DOC-PROTECTION", "文档保护", "旧版编辑限制随 DOC 原件保留。");
                double tab = U16(document, 10) / 20d;
                if (TextParagraphLayout.ValidDefaultTab(tab)) _defaultTabWidth = tab;
            }
            var sections = Contents(FibEntry.Sections).Span;
            var headers = Contents(FibEntry.Headers).Span;
            if (sections.IsEmpty)
            {
                _sections.Add(ReadSection(0, 0, [], headers));
                return;
            }
            if (sections.Length < 20 || (sections.Length - 4) % 16 != 0 || I32(sections, 0) != 0)
                throw Invalid("分节目录");
            int count = (sections.Length - 4) / 16;
            if (count > TextSections.MaximumBreaks + 1 || I32(sections, count * 4) < _fib.Body)
                throw Invalid("分节数量");
            for (int index = 0; index < count; index++)
            {
                _token.ThrowIfCancellationRequested();
                int cp = I32(sections, index * 4);
                if (index != 0 && (cp <= _sections[^1].Position || cp >= _fib.Body)) throw Invalid("分节位置");
                int offset = I32(sections, (count + 1) * 4 + index * 12 + 2);
                var properties = offset == -1 ? [] :
                    ReadProperties(Slice(_word, offset + 2, U16(_word.Span, offset), "分节属性"));
                _sections.Add(ReadSection(index, cp, properties, headers));
                if (index != 0) _sectionStarts.Add(cp);
            }
        }

        private LegacySection ReadSection(int index, int cp, ImmutableArray<Property> properties, ReadOnlySpan<byte> headers)
        {
            double top = Signed(0x9023, Letter.Top), bottom = Signed(0x9024, Letter.Bottom);
            if (top < 0 || bottom < 0)
                Loss("DOC-PAGE-BANDS", "页眉页脚", "固定位置的旧版页眉页脚按普通页眉页脚迁移。");
            var page = new PageSetup(Measure(0xb01f, Letter.Width), Measure(0xb020, Letter.Height), Measure(0xb021, Letter.Left),
                Math.Abs(top), Measure(0xb022, Letter.Right), Math.Abs(bottom))
            {
                Gutter = Measure(0xb025, 0), GutterOnRight = Flag(properties, 0x322a)
            };
            PageSetup usable;
            try { usable = DocumentValidation.TextPage(page, _binding); }
            catch (InvalidDataException)
            {
                Loss("DOC-PAGE-LAYOUT", "页面", "超出编辑器范围的纸型或页边距使用标准页面。");
                usable = page = Letter;
            }

            bool first = Flag(properties, 0x300a);
            int baseStory = 6 + index * 6;
            if (!headers.IsEmpty && (headers.Length % 4 != 0 || headers.Length < (baseStory + 7) * 4))
                throw Invalid("页眉页脚目录");
            var bands = new PageHeaderFooter(Band(headers, baseStory + 1), Band(headers, baseStory + 3),
                Band(headers, baseStory + 4), Band(headers, baseStory + 5), Band(headers, baseStory), Band(headers, baseStory + 2),
                first, index == 0 && _evenPages, Measure(0xb017, 36), Measure(0xb018, 36));
            var start = Find(properties, 0x3009) is { Code: not 0 } type ? type.Byte switch
            {
                0 => TextSectionStart.Continuous, 1 => TextSectionStart.NextColumn, 3 => TextSectionStart.EvenPage,
                4 => TextSectionStart.OddPage, _ => TextSectionStart.NextPage
            } : TextSectionStart.NextPage;
            int? pageNumber = null;
            if (Flag(properties, 0x3011))
            {
                var number = Find(properties, 0x7044);
                if (number.Code == 0) number = Find(properties, 0x501c);
                int value = number.Code == 0 ? 0 : number.Data.Length == 4 ? number.Signed : number.Word;
                if (value is >= 0 and <= 32767) pageNumber = value;
                else Loss("DOC-PAGE-NUMBER", "页码", "超出范围的起始页码在迁移后重新编号。");
            }
            if (Find(properties, 0x300e) is { Code: not 0, Byte: not 0 })
                Loss("DOC-PAGE-NUMBER", "页码", "部分页码编号样式在迁移后使用阿拉伯数字。");
            return new(cp, start, page, bands, pageNumber, ReadColumns(properties, usable), ReadLineNumbers(properties));

            double Measure(ushort code, double fallback) =>
                Find(properties, code) is { Code: not 0 } property ? property.Word / 20d : fallback;
            double Signed(ushort code, double fallback) =>
                Find(properties, code) is { Code: not 0 } property ? property.Signed / 20d : fallback;
        }

        private TextColumnLayout ReadColumns(ImmutableArray<Property> properties, PageSetup page)
        {
            int count = Find(properties, 0x500b) is { Code: not 0 } columns ? columns.Word + 1 : 1;
            if (count == 1) return new();
            double gap = Find(properties, 0x900c) is { Code: not 0 } width ? width.Word / 20d : 36;
            bool separator = Flag(properties, 0x3019);
            if (count <= TextColumnLayout.MaximumCount)
            {
                var result = new TextColumnLayout(count, gap, separator);
                if (Find(properties, 0x3005) is { Code: not 0, Byte: 0 })
                {
                    var sizes = new double[count];
                    var gaps = new double[count];
                    foreach (var property in properties)
                    {
                        if (property.Code is not (0xf203 or 0xf204)) continue;
                        int index = property.Byte;
                        if (index < count)
                        {
                            double measurement = U16(property.Data.Span, 1) / 20d;
                            if (property.Code == 0xf203) sizes[index] = measurement;
                            else if (index < count - 1) gaps[index] = measurement;
                        }
                    }
                    result = result with { CustomColumns = [.. sizes.Zip(gaps, (size, spacing) => new TextColumn(size, spacing))] };
                }
                try
                {
                    _ = result.GetColumns(page);
                    return result;
                }
                catch (InvalidDataException) { }
            }
            Loss("DOC-COLUMNS", "分栏", "超出编辑器范围的分栏使用单栏页面。");
            return new();
        }

        private TextLineNumbering? ReadLineNumbers(ImmutableArray<Property> properties)
        {
            var interval = Find(properties, 0x5015);
            if (interval.Code == 0 || interval.Word is not (>= 1 and <= 32767)) return null;
            if (interval.Word > 100)
            {
                Loss("DOC-LINE-NUMBERS", "行号", "超出编辑器范围的行号间隔随 DOC 原件保留。");
                return null;
            }
            var start = Find(properties, 0x501b);
            var distance = Find(properties, 0x9016);
            var restart = Find(properties, 0x3013);
            return new(start.Code != 0 ? Math.Min(32767, start.Word + 1) : 1, interval.Word,
                distance.Code != 0 && distance.Word > 0 ? distance.Word / 20d : null,
                restart.Code == 0 ? TextLineNumberRestart.Page : restart.Byte switch
                {
                    1 => TextLineNumberRestart.Section, 2 => TextLineNumberRestart.Continuous, _ => TextLineNumberRestart.Page
                });
        }

        private RunningPageText? Band(ReadOnlySpan<byte> stories, int index)
        {
            if (stories.IsEmpty || _fib.Headers == 0) return null;
            int start = I32(stories, index * 4), end = I32(stories, (index + 1) * 4);
            if (start < 0 || end < start || end >= _fib.Headers) throw Invalid("页眉页脚位置");
            if (start == end) return null;
            int baseCp = _fib.Body + _fib.Footnotes;
            start += baseCp;
            end += baseCp;
            if (_text[end - 1] == '\r') end--; // Ignore the separate story terminator.
            var story = new FieldStory();
            var template = new StringBuilder();
            ParagraphAlignment? alignment = null;
            while (start < end)
            {
                int mark = start;
                while (mark < end && _text[mark] is not ('\r' or '\a')) mark++;
                var paragraph = ReadParagraph(start, mark, ParagraphAt(Math.Min(mark, end - 1)), story, body: false);
                if (alignment is not null) template.Append('\n');
                alignment ??= TextStyleResolver.Alignment(paragraph, _styleResolver.ForParagraph(paragraph));
                if (!paragraph.Links.IsEmpty)
                    Loss("DOC-BAND-LINK", "页眉页脚", "页眉页脚中的链接保留显示文字。");
                string text = paragraph.Text;
                int copied = 0;
                foreach (var field in paragraph.Fields)
                {
                    string? command = TextFields.InstructionTokens(field.Definition.Code).FirstOrDefault()?.ToUpperInvariant();
                    if (command is not ("PAGE" or "NUMPAGES")) continue;
                    template.Append(RunningPageText.Escape(text[copied..field.Start])).Append('{').Append(command).Append('}');
                    copied = field.Start + field.Length;
                }
                template.Append(RunningPageText.Escape(text[copied..]));
                if (template.Length > RunningPageText.MaximumLength)
                {
                    int max = RunningPageText.MaximumLength;
                    if (char.IsHighSurrogate(template[max - 1])) max--;
                    template.Length = max;
                    Loss("DOC-BAND-LENGTH", "页眉页脚", "超出编辑器容量的页眉页脚内容随 DOC 原件保留。");
                    break;
                }
                start = mark + 1;
            }
            return new(template.ToString(), alignment is ParagraphAlignment.Center or ParagraphAlignment.Right ? alignment.Value : ParagraphAlignment.Left);
        }

        private ImmutableArray<TextSectionBreak> BuildSectionBreaks()
        {
            var result = ImmutableArray.CreateBuilder<TextSectionBreak>();
            foreach (var section in _sections.Skip(1))
            {
                if (_sectionAnchors.TryGetValue(section.Position, out var after))
                {
                    result.Add(new(after, section.Start, section.Page, section.Bands, section.FirstPage)
                    { Columns = section.Columns, LineNumbering = section.LineNumbers });
                }
                else Loss("DOC-SECTION", "分节", "无法对应到正文段落的分节随 DOC 原件保留。");
            }
            return result.ToImmutable();
        }

        private sealed record LegacySection(int Position, TextSectionStart Start, PageSetup Page, PageHeaderFooter Bands,
            int? FirstPage, TextColumnLayout Columns, TextLineNumbering? LineNumbers);
    }
}
