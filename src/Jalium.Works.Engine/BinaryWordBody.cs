using System.Collections.Immutable;
using System.Text;

namespace Jalium.Works.Engine;

internal static partial class BinaryWord
{
    private sealed partial class Reader
    {
        private const int MaximumParagraphs = 100_000;
        private readonly Dictionary<int, Guid> _sectionAnchors = [];
        private readonly List<(string Name, int Start, int End)> _sourceBookmarks = [];
        private readonly HashSet<int> _bookmarkEndpoints = [];
        private readonly Dictionary<int, TextRangePoint> _bookmarkPoints = [];

        private void ReadBody()
        {
            var fields = new FieldStory();
            int count = 0;
            int start = 0;
            for (int cp = 0; cp < _fib.Body; cp++)
            {
                if ((cp & 4095) == 0) _token.ThrowIfCancellationRequested();
                bool sectionMark = _text[cp] == 12 && _sectionStarts.Contains(cp + 1);
                bool terminator = _text[cp] is '\r' or '\a' || sectionMark;
                if (!terminator && cp + 1 < _fib.Body) continue;
                if (++count > MaximumParagraphs) throw Invalid("段落数量");
                var formatting = ParagraphAt(cp);
                int depth = TableDepth(formatting.Properties);
                if (depth > 0 && (Flag(formatting.Properties, 0x2417) || Flag(formatting.Properties, 0x244c)))
                    EndTableRow(depth, formatting.Properties);
                else
                {
                    var paragraph = ReadParagraph(start, terminator ? cp : cp + 1, formatting, fields, body: true);
                    if (depth == 0)
                    {
                        FinishTables(0);
                        _paragraphs.Add(paragraph);
                    }
                    else AddCellParagraph(depth, paragraph, _text[cp] == '\a' || depth > 1 && Flag(formatting.Properties, 0x244b));
                    if (sectionMark && depth == 0) _sectionAnchors.Add(cp + 1, paragraph.Id);
                }
                start = cp + 1;
            }
            FinishTables(0);
            if (_paragraphs.Count == 0) _paragraphs.Add(EmptyParagraph("empty-body", 0));
            if (fields.Open.Count != 0) Loss("DOC-FIELD", "正文", "未完整结束的域只保留其显示内容。");
        }

        private TextParagraph EmptyParagraph(string part, int id) => new(Id(part, id), [new TextRun("")]);

        private TextParagraph ReadParagraph(int start, int end, FilePropertyRun paragraphRun, FieldStory story, bool body)
        {
            var properties = paragraphRun.Properties;
            string? style = StyleAt(paragraphRun.Style, 1)?.Id;
            var alignment = ReadAlignment(properties);
            var paragraph = new TextParagraph(Id("paragraph", start), [], TextStyleResolver.RoleFor(style),
                alignment ?? ParagraphAlignment.Left)
            {
                StyleId = style, ExplicitAlignment = alignment == ParagraphAlignment.Left,
                Layout = ReadParagraphLayout(properties), Pagination = ReadPagination(properties), OutlineLevel = ReadOutline(properties),
                SuppressLineNumbering = Flag(properties, 0x240c),
                Numbering = body ? ReadNumbering(paragraphRun.Style, properties) : null
            };
            var paragraphStyle = _styleResolver.ForParagraph(paragraph);
            var inlines = new ParagraphInlines();
            CharacterState character = default;
            for (int cp = start; cp < end; cp++)
            {
                if ((cp & 4095) == 0) _token.ThrowIfCancellationRequested();
                char value = _text[cp];
                if (body) CaptureBookmark(cp, paragraph.Id, inlines.Length);
                if (value is '\u0013' or '\u0014' or '\u0015')
                {
                    ReadFieldMark(story, inlines, paragraph.Id, cp, value);
                    continue;
                }
                if (story.Instructions != 0)
                {
                    if (story.Open.TryPeek(out var field) && !field.HasResult && (value == '\t' || value >= ' '))
                    {
                        if (field.Code.Length < TextFields.MaximumCodeLength) field.Code.Append(value);
                        else field.Complex = true;
                    }
                    continue;
                }

                if (cp >= character.Limit) character = ReadCharacter(cp, paragraphStyle);
                if (character.Hidden || character.Deleted) continue;
                if (value == '\u0001')
                {
                    if (character.PictureOffset is { } picture && body && TryReadPicture(cp, picture) is { } inline)
                        inlines.AddPicture(inline);
                    else Loss("DOC-OBJECT", body ? "正文" : "页眉页脚", "无法映射的嵌入对象随 DOC 原件保留。");
                    continue;
                }
                if (value is '\u0002' or '\u0003' or '\u0004' or '\u0005' or '\u0008')
                {
                    if (value == '\u0008') Loss("DOC-DRAWING", "图形", "浮动图形随 DOC 原件保留。");
                    continue;
                }
                if (char.IsHighSurrogate(value) && cp + 1 < end && char.IsLowSurrogate(_text[cp + 1]))
                {
                    if (body) CaptureBookmark(cp + 1, paragraph.Id, inlines.Length);
                    inlines.Add(value, character.Format);
                    inlines.Add(_text[++cp], character.Format);
                    continue;
                }
                value = value switch
                {
                    '\u000b' => '\n', '\u000c' => TextParagraphPagination.PageBreak, '\u000e' => TextColumnLayout.Break,
                    '\u001e' => '\u2011', '\u001f' => '\u00ad', '\ufffe' or '\uffff' => '\ufffd', _ => value
                };
                if (value is '\t' or '\n' or TextParagraphPagination.PageBreak or TextColumnLayout.Break || !char.IsControl(value))
                    inlines.Add(value, character.Format);
                else Loss("DOC-CONTROL", "正文", "无法映射的旧版控制标记随 DOC 原件保留。");
            }
            if (body) CaptureBookmark(end, paragraph.Id, inlines.Length);
            return paragraph with { Runs = inlines.Runs(), Links = inlines.Links.ToImmutable(), Fields = inlines.Fields.ToImmutable() };
        }

        private CharacterState ReadCharacter(int cp, TextStyleProperties paragraphStyle)
        {
            var piece = PieceAt(cp);
            int fc = piece.Position(cp);
            var run = At(_characterFormatting, fc);
            int limit = cp + Math.Min(piece.End - cp, (run.Limit - fc - 1) / piece.Stride + 1);
            var properties = piece.Properties.IsEmpty ? run.Properties :
                run.Properties.AddRange(piece.Properties.Where(property => Group(property.Code) == 2));
            var characterStyle = Find(properties, 0x4a30);
            var definition = characterStyle.Code != 0 ? StyleAt(characterStyle.Word, 2) : null;
            var inherited = definition is null ? paragraphStyle : _styleResolver.ResolveCharacter(definition.Id, paragraphStyle);
            bool? bold = ReadToggle(Find(properties, 0x0835), inherited.Bold == true);
            bool? italic = ReadToggle(Find(properties, 0x0836), inherited.Italic == true);
            var line = Find(properties, 0x2a3e);
            bool? underline = line.Code != 0 ? line.Byte != 0 : null;
            if (line.Code != 0 && line.Byte > 1 || Flag(properties, 0x0837) || Flag(properties, 0x2a48))
                Loss("DOC-CHARACTER", "字符格式", "部分字符装饰的细节随 DOC 原件保留。");
            bool hidden = ReadToggle(Find(properties, 0x083c), false) == true ||
                definition is not null && Flag(definition.Character, 0x083c) && Find(properties, 0x083c).Code == 0;
            bool deleted = Flag(properties, 0x0800);
            if (hidden) Loss("DOC-HIDDEN", "正文", "隐藏文字随 DOC 原件保留。");
            if (deleted || Flag(properties, 0x0801)) Loss("DOC-REVIEW", "审阅", "修订记录随 DOC 原件保留。");
            var picture = Find(properties, 0x6a03);
            return new(limit,
                new TextFormat(PointSize: PointSize(properties), Color: ReadColor(properties),
                    Bold: bold == true, Italic: italic == true, Underline: underline == true)
                {
                    Fonts = ReadScriptFonts(properties), CharacterStyleId = definition?.Id,
                    ExplicitOverrides = (bold == false ? TextFormatOverride.Bold : 0) |
                        (italic == false ? TextFormatOverride.Italic : 0) | (underline == false ? TextFormatOverride.Underline : 0)
                }, hidden, deleted,
                picture.Code != 0 && !Flag(properties, 0x0806) && !Flag(properties, 0x0856) ? picture.Signed : null);
        }

        private void ReadFieldMark(FieldStory story, ParagraphInlines paragraph, Guid paragraphId, int cp, char mark)
        {
            if (mark == '\u0013')
            {
                if (story.Open.Count >= TextFields.MaximumDepth) throw Invalid("域嵌套层级");
                if (story.Open.TryPeek(out var parent)) parent.Complex = true;
                story.Open.Push(new(paragraphId, cp, Complex: story.Open.Count != 0));
                story.Instructions++;
                return;
            }
            if (!story.Open.TryPeek(out var field)) return;
            if (mark == '\u0014')
            {
                if (field.HasResult) return;
                field.HasResult = true;
                field.Start = paragraph.Length;
                field.PictureCount = paragraph.PictureCount;
                story.Instructions--;
                return;
            }
            story.Open.Pop();
            if (!field.HasResult) story.Instructions--;
            if (story.Open.Count != 0) return;
            string code = field.Code.ToString().Trim();
            var tokens = TextFields.InstructionTokens(code);
            string? command = tokens.FirstOrDefault()?.ToUpperInvariant();
            int offset = field.HasResult ? field.Start : paragraph.Length;
            int length = paragraph.Length - offset;
            if (!field.Complex && field.ParagraphId == paragraphId && length >= 0)
            {
                if (command == "HYPERLINK" && paragraph.Links.Count < TextNavigation.MaximumPerParagraph &&
                    TextFields.ImportHyperlink(tokens, Id("link", field.Cp), offset, length) is { } link)
                {
                    paragraph.Links.Add(link);
                    return;
                }
                if ((!field.HasResult || field.PictureCount == paragraph.PictureCount) && paragraph.Fields.Count < TextFields.MaximumPerParagraph &&
                    TextFields.SafeInstruction(code, command))
                {
                    paragraph.Fields.Add(new(Id("field", field.Cp), offset, length, new(code, HasResult: field.HasResult)));
                    return;
                }
            }
            Loss(command == "HYPERLINK" ? "DOC-LINK" : "DOC-FIELD", "链接与域", "无法迁移的链接或域只保留显示内容。");
        }

        private void ReadBookmarkSources()
        {
            var names = Contents(FibEntry.BookmarkNames);
            if (names.IsEmpty) return;
            bool extended = U16(names.Span, 0) == 0xffff;
            int header = extended ? 2 : 0;
            int count = U16(names.Span, header), extra = U16(names.Span, header + 2);
            if (count == 0) return;
            var starts = Contents(FibEntry.BookmarkStarts).Span;
            var ends = Contents(FibEntry.BookmarkEnds).Span;
            if (count > TextNavigation.MaximumBookmarkCount || starts.Length != 4 + count * 8 ||
                ends.Length < 4 || ends.Length % 4 != 0)
                throw Invalid("书签目录");
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int cursor = header + 4;
            for (int index = 0; index < count; index++)
            {
                int nameLength = extended ? U16(names.Span, cursor) * 2 : Slice(names, cursor, 1, "书签名称").Span[0];
                cursor += extended ? 2 : 1;
                var chars = Slice(names, cursor, nameLength, "书签名称").Span;
                string name = extended ? Encoding.Unicode.GetString(chars) : WindowsLatin.GetString(chars);
                cursor += nameLength + extra;
                int endIndex = I16(starts, (count + 1 + index) * 4);
                int start = I32(starts, index * 4);
                if (endIndex < 0 || endIndex >= ends.Length / 4 - 1) throw Invalid("书签结束位置");
                int end = I32(ends, endIndex * 4);
                if (start < 0 || end < start || end > _fib.Body || !TextNavigation.IsBookmarkName(name) || !used.Add(name))
                {
                    Loss("DOC-BOOKMARK", "书签", "无法映射的书签随 DOC 原件保留。");
                    continue;
                }
                _sourceBookmarks.Add((name, start, end));
                _bookmarkEndpoints.Add(start);
                _bookmarkEndpoints.Add(end);
            }
        }

        private void CaptureBookmark(int cp, Guid paragraph, int offset)
        {
            if (_bookmarkEndpoints.Contains(cp) && _bookmarkPoints.TryAdd(cp, new(paragraph, offset)))
                _bookmarkedParagraphs.Add(paragraph);
        }

        private TextDocument AddBookmarks(TextDocument document)
        {
            if (_sourceBookmarks.Count == 0) return document;
            var visible = TextNavigation.Story(document).Select(paragraph => paragraph.Id).ToHashSet();
            var assignments = new Dictionary<Guid, List<ParagraphBookmark>>();
            for (int index = 0; index < _sourceBookmarks.Count; index++)
            {
                var item = _sourceBookmarks[index];
                if (!_bookmarkPoints.TryGetValue(item.Start, out var start) || !_bookmarkPoints.TryGetValue(item.End, out var end) ||
                    !visible.Contains(start.ParagraphId) || !visible.Contains(end.ParagraphId))
                {
                    Loss("DOC-BOOKMARK", "书签", "无法映射的书签随 DOC 原件保留。");
                    continue;
                }
                if (!assignments.TryGetValue(start.ParagraphId, out var bookmarks))
                    assignments.Add(start.ParagraphId, bookmarks = []);
                if (bookmarks.Count == TextNavigation.MaximumPerParagraph)
                {
                    Loss("DOC-BOOKMARK", "书签", "超出段落容量的书签随 DOC 原件保留。");
                    continue;
                }
                bool same = start.ParagraphId == end.ParagraphId;
                bookmarks.Add(new(Id("bookmark", index), item.Name, start.Offset, same ? end.Offset - start.Offset : 0)
                { End = same ? null : end });
            }
            return TextNavigation.RewriteParagraphs(document, paragraph => assignments.TryGetValue(paragraph.Id, out var bookmarks)
                ? paragraph with { Bookmarks = [.. bookmarks.OrderBy(bookmark => bookmark.Start)] } : paragraph);
        }

        private readonly record struct CharacterState(int Limit, TextFormat Format, bool Hidden, bool Deleted, int? PictureOffset);

        private sealed class ParagraphInlines
        {
            private readonly ImmutableArray<TextRun>.Builder _runs = ImmutableArray.CreateBuilder<TextRun>();
            private readonly StringBuilder _text = new();
            private TextFormat _format = new();
            internal int Length { get; private set; }
            internal int PictureCount { get; private set; }
            internal ImmutableArray<ParagraphLink>.Builder Links { get; } = ImmutableArray.CreateBuilder<ParagraphLink>();
            internal ImmutableArray<TextField>.Builder Fields { get; } = ImmutableArray.CreateBuilder<TextField>();

            internal void Add(char value, TextFormat format)
            {
                if (_format != format) Flush();
                _format = format;
                _text.Append(value);
                Length++;
            }

            internal void AddPicture(TextPicture picture)
            {
                Flush();
                _runs.Add(TextRun.FromPicture(picture));
                PictureCount++;
            }

            internal ImmutableArray<TextRun> Runs()
            {
                Flush();
                return _runs.Count == 0 ? [new TextRun("")] : _runs.ToImmutable();
            }

            private void Flush()
            {
                if (_text.Length == 0) return;
                _runs.Add(new(_text.ToString(), _format));
                _text.Clear();
            }
        }

        private sealed class FieldStory
        {
            internal int Instructions { get; set; }
            internal Stack<LegacyField> Open { get; } = new();
        }

        private sealed record LegacyField(Guid ParagraphId, int Cp, bool Complex)
        {
            public bool Complex { get; set; } = Complex;
            internal StringBuilder Code { get; } = new();
            internal bool HasResult { get; set; }
            internal int Start { get; set; }
            internal int PictureCount { get; set; }
        }
    }
}
