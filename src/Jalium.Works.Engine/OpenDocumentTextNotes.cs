using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentText
{
    private const string NoteRestartsName = "Jalium.Works.NoteRestarts";

    private static string NoteClass(TextNoteKind kind) => kind == TextNoteKind.Footnote ? "footnote" : "endnote";

    private sealed partial class Reader
    {
        private readonly ImmutableArray<TextNote>.Builder _notes = ImmutableArray.CreateBuilder<TextNote>();
        private readonly HashSet<Guid> _noteIds = [];
        private readonly Dictionary<TextNoteKind, string> _firstNoteCitations = [];
        private int _noteCharacters;
        private bool _differentNoteSeparators;

        private bool ReadNote(XElement note, Guid paragraphId, int offset)
        {
            var kind = Attr(note, Text + "note-class") switch
            {
                "footnote" => (TextNoteKind?)TextNoteKind.Footnote,
                "endnote" => TextNoteKind.Endnote,
                _ => null
            };
            if (kind is null || note.Element(Text + "note-body") is not { } body)
            {
                Loss("ODT-NOTE", "脚注与尾注", "部分注释缺少可用的类型或正文，完整内容随原件保留。");
                return false;
            }
            if (_notes.Count >= TextNotes.MaximumNotes)
                throw new InvalidDataException("ODT 脚注或尾注超出数量预算。");
            var citation = note.Element(Text + "note-citation");
            if (Attr(citation, Text + "label") is not null)
                Loss("ODT-NOTE-LABEL", "脚注与尾注", "自定义注释标记会改用文档的自动编号。");
            else if (citation?.FirstNode is XText { Value.Length: <= 32 } cached)
                _firstNoteCitations.TryAdd(kind.Value, cached.Value);

            string text = ReadNoteBody(body);
            _noteCharacters += text.Length;
            _notes.Add(new(Id(Attr(note, Text + "id"), $"note:{_notes.Count}", _noteIds), kind.Value, paragraphId, offset, text));
            return true;
        }

        private string ReadNoteBody(XElement body)
        {
            var value = new StringBuilder();
            int limit = Math.Min(TextNotes.MaximumBody, TextNotes.MaximumTotalCharacters - _noteCharacters);
            bool hasParagraph = false, written = false, space = false;
            ReadBlocks(body, 0);
            return value.ToString();

            void ReadBlocks(XElement scope, int depth)
            {
                CheckDepth(depth);
                foreach (var block in scope.Elements())
                {
                    token.ThrowIfCancellationRequested();
                    if (block.Name == Text + "soft-page-break") continue;
                    if (block.Name == Text + "p" || block.Name == Text + "h")
                    {
                        if (hasParagraph) Append("\n");
                        if (block.Name == Text + "h") NoteBodyLoss();
                        hasParagraph = true;
                        written = space = false;
                        ReadText(block, 0);
                        continue;
                    }
                    NoteBodyLoss();
                    if (block.Name.Namespace == Table || block.Name.Namespace == Text &&
                        block.Name.LocalName is "section" or "list" or "list-item" or "list-header" or "numbered-paragraph")
                        ReadBlocks(block, depth + 1);
                }
            }

            void ReadText(XElement scope, int depth)
            {
                CheckDepth(depth);
                foreach (var node in scope.Nodes())
                {
                    token.ThrowIfCancellationRequested();
                    if (node is XText raw)
                    {
                        ReadLiteral(raw.Value);
                        continue;
                    }
                    if (node is not XElement item || item.Name == Text + "soft-page-break") continue;
                    if (item.Name == Text + "s")
                    {
                        FlushSpace();
                        value.Append(' ', Repeat(item, Text + "c", limit - value.Length));
                        written = true;
                    }
                    else if (item.Name == Text + "tab" || item.Name == Text + "line-break")
                    {
                        space = false;
                        written = item.Name == Text + "tab";
                        Append(written ? "\t" : "\n");
                    }
                    else if (item.Name == Text + "span")
                    {
                        if (Attr(item, Text + "style-name") is not null) NoteBodyLoss();
                        ReadText(item, depth + 1);
                    }
                    else
                    {
                        NoteBodyLoss();
                        if (item.Name.Namespace == Text && item.Name.LocalName is not ("note" or "change" or "change-start" or "change-end"))
                            ReadText(item, depth + 1);
                    }
                }
            }

            void ReadLiteral(string text)
            {
                int index = 0;
                while (index < text.Length)
                {
                    if (White(text[index]))
                    {
                        space |= written;
                        index++;
                        continue;
                    }
                    FlushSpace();
                    int start = index++;
                    while (index < text.Length && !White(text[index])) index++;
                    Append(text.AsSpan(start, index - start));
                    written = true;
                }
            }

            void FlushSpace()
            {
                if (space) Append(" ");
                space = false;
            }

            void Append(ReadOnlySpan<char> text)
            {
                if (text.Length > limit - value.Length)
                    throw new InvalidDataException("ODT 脚注或尾注超出文字预算。");
                value.Append(text);
            }

            static void CheckDepth(int depth)
            {
                if (depth > 48) throw new InvalidDataException("ODT 脚注或尾注超出嵌套预算。");
            }
        }

        private void NoteBodyLoss() =>
            Loss("ODT-NOTE-BODY", "脚注与尾注", "部分注释格式、链接或对象会简化为可编辑文字。");

        private TextNoteSettings? ReadNoteSettings(XElement? metadata)
        {
            var configurations = styles?.Element(Office + "styles")?.Elements(Text + "notes-configuration") ?? [];
            string? restarts = metadata?.Elements(Meta + "user-defined")
                .FirstOrDefault(item => Attr(item, Meta + "name") == NoteRestartsName)?.Value;
            var footnote = ReadNumbering(TextNoteKind.Footnote, restarts is "footnote" or "footnote,endnote");
            var endnote = ReadNumbering(TextNoteKind.Endnote, restarts is "endnote" or "footnote,endnote");
            bool separator = _sections.Count == 0 || _sections[0].Page.ShowNoteSeparator;
            if (_notes.Any(note => note.Kind == TextNoteKind.Footnote) &&
                (_differentNoteSeparators || _sections.Any(section => section.Page.ShowNoteSeparator != separator)))
                Loss("ODT-NOTE-SEPARATOR", "脚注分隔线", "不同页样式的脚注分隔线统一使用首节的显示设置。");
            return footnote is null && endnote is null && separator ? null : new(footnote, endnote, separator);

            TextNoteNumbering? ReadNumbering(TextNoteKind kind, bool restartAfterSection)
            {
                string name = NoteClass(kind);
                var config = configurations.FirstOrDefault(item => Attr(item, Text + "note-class") == name);
                if (config is null) return null;
                string? numbering = Attr(config, Text + "start-numbering-at");
                string? position = Attr(config, Text + "footnotes-position");
                string? nativeFormat = Attr(config, Style + "num-format");
                var format = nativeFormat switch
                {
                    "01" => TextListFormat.DecimalZero,
                    "a" => TextListFormat.LowerLetter,
                    "A" => TextListFormat.UpperLetter,
                    "i" => TextListFormat.LowerRoman,
                    "I" => TextListFormat.UpperRoman,
                    _ => TextListFormat.Decimal
                };
                string? rawStart = Attr(config, Text + "start-value");
                int offset = rawStart is null ? 0 : Integer(rawStart, -1);
                // Word and LibreOffice write the zero-based offset. Read a literal start when the first citation matches it.
                bool literalStart = offset is >= 1 and <= 32_767 && _firstNoteCitations.TryGetValue(kind, out var citation) &&
                    citation == TextNumbering.Format(offset, format);
                long start = literalStart ? offset : (long)offset + 1;
                if (start is < 1 or > 32_767 || nativeFormat is not (null or "1" or "01" or "a" or "A" or "i" or "I") ||
                    numbering is not (null or "document") || position is not null && position != (kind == TextNoteKind.Footnote ? "page" : "document") ||
                    config.HasElements || !string.IsNullOrEmpty(Attr(config, Style + "num-prefix")) ||
                    !string.IsNullOrEmpty(Attr(config, Style + "num-suffix")) ||
                    (format is TextListFormat.LowerLetter or TextListFormat.UpperLetter && !True(Attr(config, Style + "num-letter-sync")) &&
                        (long)offset + _notes.Count(note => note.Kind == kind) > 26))
                    Loss("ODT-NOTE-NUMBERING", "脚注与尾注", "按页或按章重启、特殊编号与位置以及续排提示使用当前支持的设置。");
                var restart = restartAfterSection && numbering is (null or "document") ? TextNoteRestart.EachSection : TextNoteRestart.Continuous;
                var result = new TextNoteNumbering(restart, format, (int)Math.Clamp(start, 1, 32_767));
                return result == new TextNoteNumbering() ? null : result;
            }
        }
    }

    private sealed partial class Writer
    {
        private readonly ILookup<Guid, TextNoteEntry> _noteAnchors = TextNotes.Resolve(document).ToLookup(item => item.Note.ParagraphId);

        private static XElement WriteNote(TextNoteEntry entry) => new(Text + "note",
            Attribute(Text + "note-class", NoteClass(entry.Note.Kind)),
            Attribute(Text + "id", IdentityPrefix + entry.Note.Id.ToString("N")),
            new XElement(Text + "note-citation", entry.Label),
            new XElement(Text + "note-body", entry.Note.Body.ReplaceLineEndings("\n").Split('\n')
                .Select(line => new XElement(Text + "p", WhiteText(line)))));

        private IEnumerable<XElement> NoteConfigurations()
        {
            foreach (var kind in new[] { TextNoteKind.Footnote, TextNoteKind.Endnote })
            {
                var configured = kind == TextNoteKind.Footnote ? document.NoteSettings?.FootnoteNumbering : document.NoteSettings?.EndnoteNumbering;
                if (configured is null && !document.Notes.Any(note => note.Kind == kind)) continue;
                var numbering = configured ?? new();
                string format = numbering.Format switch
                {
                    TextListFormat.DecimalZero => "01", TextListFormat.LowerLetter => "a", TextListFormat.UpperLetter => "A",
                    TextListFormat.LowerRoman => "i", TextListFormat.UpperRoman => "I", _ => "1"
                };
                yield return new XElement(Text + "notes-configuration", Attribute(Text + "note-class", NoteClass(kind)),
                    Attribute(Style + "num-format", format), Attribute(Style + "num-letter-sync", format is "a" or "A" ? "true" : null),
                    Attribute(Text + "start-value", numbering.Start - 1), Attribute(Text + "start-numbering-at", "document"),
                    Attribute(Text + "footnotes-position", kind == TextNoteKind.Footnote ? "page" : "document"));
            }
        }

        private XElement? NoteRestartMetadata()
        {
            bool foot = document.NoteSettings?.FootnoteNumbering?.Restart == TextNoteRestart.EachSection;
            bool end = document.NoteSettings?.EndnoteNumbering?.Restart == TextNoteRestart.EachSection;
            return !foot && !end ? null : new XElement(Meta + "user-defined", Attribute(Meta + "name", NoteRestartsName),
                Attribute(Meta + "value-type", "string"), foot && end ? "footnote,endnote" : foot ? "footnote" : "endnote");
        }

        private XElement? WriteNoteSeparator()
        {
            bool visible = document.NoteSettings?.ShowFootnoteSeparator != false;
            if (visible && !document.Notes.Any(note => note.Kind == TextNoteKind.Footnote)) return null;
            return new XElement(Style + "footnote-sep", Attribute(Style + "width", visible ? "0.5pt" : "0pt"),
                Attribute(Style + "rel-width", visible ? "33%" : "0%"), Attribute(Style + "color", "#000000"),
                Attribute(Style + "adjustment", "left"), Attribute(Style + "line-style", visible ? "solid" : "none"));
        }
    }
}
