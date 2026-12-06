using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static string RevisionKey(string id) => $"word:revision:{id}";
    private static string MoveKey(string name) => $"word:move:{name}";

    private static TextFormat ReadWordRunFormat(XElement? properties)
    {
        double size = Number(Attr(Child(properties, "sz"), "val")) / 2;
        string? font = ReadWordFonts(Child(properties, "rFonts"), out var fonts);
        bool? bold = StyleFlag(properties, "b"), italic = StyleFlag(properties, "i"), underline = StyleFlag(properties, "u");
        var color = Child(properties, "color");
        return new(font, size is >= 1 and <= 400 ? size : null, HexColor(Attr(color, "val")),
            bold == true, italic == true, underline == true)
        {
            CharacterStyleId = Attr(Child(properties, "rStyle"), "val"),
            Fonts = fonts,
            ThemeColor = ReadWordThemeColor(color),
            Highlight = ReadWordHighlight(Attr(Child(properties, "highlight"), "val")),
            CharacterSpacing = OptionalInt(Attr(Child(properties, "spacing"), "val")) / 20d,
            Baseline = ReadWordBaseline(Attr(Child(properties, "vertAlign"), "val")),
            Hidden = StyleFlag(properties, "vanish"),
            SnapToGrid = StyleFlag(properties, "snapToGrid"),
            ExplicitOverrides = (bold == false ? TextFormatOverride.Bold : TextFormatOverride.None) |
                (italic == false ? TextFormatOverride.Italic : TextFormatOverride.None) |
                (underline == false ? TextFormatOverride.Underline : TextFormatOverride.None)
        };
    }

    private static bool UnsupportedWordRunFormat(XElement? properties) => properties?.Elements().Any(item => item.Name.LocalName switch
    {
        "rStyle" or "rFonts" or "sz" or "szCs" or "color" or "b" or "bCs" or "i" or "iCs" or "u" or
            "lang" or "noProof" or "rPrChange" or "snapToGrid" or "vanish" => false,
        "highlight" => ReadWordHighlight(Attr(item, "val")) is null,
        "spacing" => OptionalInt(Attr(item, "val")) is null,
        "vertAlign" => ReadWordBaseline(Attr(item, "val")) is null,
        _ => true
    }) == true;

    private static TextHighlightColor? ReadWordHighlight(string? value) =>
        value is { Length: > 0 } && char.IsAsciiLetter(value[0]) &&
        Enum.TryParse<TextHighlightColor>(value, ignoreCase: true, out var color) && Enum.IsDefined(color) ? color : null;

    private static TextBaseline? ReadWordBaseline(string? value) => value switch
    {
        "baseline" => TextBaseline.Normal,
        "superscript" => TextBaseline.Superscript,
        "subscript" => TextBaseline.Subscript,
        _ => null
    };

    private static XElement WriteWordHighlight(TextHighlightColor highlight)
    {
        string name = highlight.ToString();
        return StyleProperty("highlight", char.ToLowerInvariant(name[0]) + name[1..]);
    }

    private static XElement WriteWordRunFormat(TextFormat format) => new(W + "rPr",
        format.CharacterStyleId is { } style ? StyleProperty("rStyle", style) : null,
        WriteWordFonts(format),
        format.Bold ? new XElement(W + "b") : format.ExplicitOverrides.HasFlag(TextFormatOverride.Bold) ? StyleProperty("b", "0") : null,
        format.Italic ? new XElement(W + "i") : format.ExplicitOverrides.HasFlag(TextFormatOverride.Italic) ? StyleProperty("i", "0") : null,
        format.SnapToGrid is { } snap ? new XElement(W + "snapToGrid", new XAttribute(W + "val", snap ? "1" : "0")) : null,
        format.Hidden is { } hidden ? StyleProperty("vanish", hidden ? "1" : "0") : null,
        WriteWordColor(format),
        format.CharacterSpacing is { } spacing ? StyleProperty("spacing", (int)Math.Round(spacing * 20, MidpointRounding.AwayFromZero)) : null,
        format.PointSize is { } size ? new XElement(W + "sz", new XAttribute(W + "val", (int)Math.Round(size * 2))) : null,
        format.Highlight is { } highlight ? WriteWordHighlight(highlight) : null,
        format.Underline ? StyleProperty("u", "single") :
            format.ExplicitOverrides.HasFlag(TextFormatOverride.Underline) ? StyleProperty("u", "none") : null,
        format.Baseline is { } baseline ? StyleProperty("vertAlign", baseline switch
        {
            TextBaseline.Superscript => "superscript",
            TextBaseline.Subscript => "subscript",
            _ => "baseline"
        }) : null);

    private sealed class WordRevisionReader(PackageReader package, string part, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        private readonly List<TextRevision> _items = [];
        private readonly Dictionary<Guid, int> _indices = [];
        private bool _loss;
        private int _stored;

        internal ParagraphReader StartParagraph(Guid id) => new(this, id);

        internal void Loss() => _loss = true;

        internal ImmutableArray<TextRevision> Complete()
        {
            var validMoves = _items.Where(item => item.MoveId.HasValue).GroupBy(item => item.MoveId!.Value)
                .Where(group => group.Count() == 2 && group.Select(item => item.Kind).Distinct().Count() == 2)
                .Select(group => group.Key).ToHashSet();
            var items = _items.Select(item => item.MoveId is { } move && !validMoves.Contains(move) ? Unmatched(item) : item).ToImmutableArray();
            if (_loss) notices.Add(OpenXmlFormat.Loss("DOC-REVISION", part, "跨段、嵌套或复杂对象修订以可提取的文字显示。请保留源文件。"));
            return items;
        }

        private TextRevision Unmatched(TextRevision item)
        {
            Loss();
            return item with { MoveId = null, Kind = item.Kind == TextRevisionKind.MoveFrom ? TextRevisionKind.Deletion : TextRevisionKind.Insertion };
        }

        private void Add(XElement revision, Guid paragraph, int at, int length, TextRevisionKind kind, ImmutableArray<TextRun> before, string? moveName)
        {
            if (Attr(revision, "id") is not { Length: > 0 and <= 64 } nativeId || !TextRevisions.IsAuthor(Attr(revision, "author")))
            {
                Loss();
                return;
            }
            var id = package.Identity(RevisionKey(nativeId));
            string author = Attr(revision, "author")!;
            DateTimeOffset? time = DateTimeOffset.TryParse(Attr(revision, "date"), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var parsed) ? parsed.ToUniversalTime() : null;
            if ((kind is TextRevisionKind.MoveFrom or TextRevisionKind.MoveTo) && moveName is not { Length: > 0 and <= 255 })
            {
                Loss();
                kind = kind == TextRevisionKind.MoveFrom ? TextRevisionKind.Deletion : TextRevisionKind.Insertion;
            }
            Guid? move = moveName is { Length: > 0 and <= 255 } ? package.Identity(MoveKey(moveName)) : null;
            int stored = before.Sum(run => run.Text.Length);
            if (_stored + (long)stored > 2_000_000) { Loss(); return; }
            if (_indices.TryGetValue(id, out int index))
            {
                var current = _items[index];
                if (length <= 0 || current.ParagraphId != paragraph || current.Start + current.Length != at ||
                    current.Kind != kind || current.Author != author || current.At != time || current.MoveId != move)
                {
                    Loss();
                    return;
                }
                _items[index] = current with { Length = current.Length + length, PreviousRuns = current.PreviousRuns.AddRange(before) };
            }
            else
            {
                if (_items.Count >= TextRevisions.Maximum) { Loss(); return; }
                _indices.Add(id, _items.Count);
                _items.Add(new(id, kind, paragraph, at, length, author, time, before, move));
            }
            _stored += stored;
        }

        internal sealed class ParagraphReader(WordRevisionReader owner, Guid paragraph)
        {
            private XElement? _from, _to;
            private Dictionary<XElement, bool>? _unsupported;

            internal void MoveBoundary(XElement mark)
            {
                ref XElement? active = ref (mark.Name.LocalName.StartsWith("moveFrom", StringComparison.Ordinal) ? ref _from : ref _to);
                if (mark.Name.LocalName.EndsWith("Start", StringComparison.Ordinal))
                {
                    if (active is not null) owner.Loss();
                    active = mark;
                }
                else
                {
                    if (active is null || Attr(active, "id") != Attr(mark, "id")) owner.Loss();
                    active = null;
                }
            }

            internal void Complete()
            {
                if (_from is not null || _to is not null) owner.Loss();
            }

            internal void Hidden(XElement change, int offset)
            {
                if (change.Elements().Any(node => node.Name.LocalName != "r") || change.Ancestors().Any(IsRevision))
                {
                    owner.Loss();
                    return;
                }
                var runs = ImmutableArray.CreateBuilder<TextRun>();
                foreach (var run in change.Elements())
                {
                    var format = Child(run, "rPr");
                    if (UnsupportedWordRunFormat(format) || Child(format, "rPrChange") is not null || run.Elements().Any(node =>
                            node.Name.LocalName is not ("rPr" or "t" or "delText" or "tab" or "br" or "cr" or "noBreakHyphen" or "lastRenderedPageBreak")))
                    {
                        owner.Loss();
                        return;
                    }
                    string text = string.Concat(run.Elements().Select(node => node.Name.LocalName switch
                    {
                        "t" or "delText" => node.Value, "tab" => "\t", "br" => ReadWordBreak(node).ToString(),
                        "cr" => "\n", "noBreakHyphen" => "‑", _ => ""
                    }));
                    if (text.Length > 0) runs.Add(new(text, ReadWordRunFormat(format)));
                }
                if (runs.Count == 0) return;
                bool move = change.Name.LocalName == "moveFrom";
                owner.Add(change, paragraph, offset, 0, move ? TextRevisionKind.MoveFrom : TextRevisionKind.Deletion,
                    runs.ToImmutable(), move ? Attr(_from, "name") : null);
            }

            internal void Visible(XElement run, int offset, string text, XElement? formatting)
            {
                var wrapper = run.Ancestors().FirstOrDefault(IsRevision);
                if (wrapper is not null)
                {
                    _unsupported ??= [];
                    if (!_unsupported.TryGetValue(wrapper, out bool complex))
                    {
                        complex = wrapper.Descendants().Any(node => node.Name.LocalName is "drawing" or "object" or "pict" or
                            "fldSimple" or "fldChar" or "instrText" or "sdt" or "del" or "moveFrom" or "moveTo" or "ins");
                        _unsupported.Add(wrapper, complex);
                    }
                    if (complex) { owner.Loss(); return; }
                    if (formatting is not null || wrapper.Ancestors().Any(IsRevision)) owner.Loss();
                    bool move = wrapper.Name.LocalName == "moveTo";
                    owner.Add(wrapper, paragraph, offset, text.Length, move ? TextRevisionKind.MoveTo : TextRevisionKind.Insertion,
                        [], move ? Attr(_to, "name") : null);
                }
                else if (formatting is not null)
                {
                    var previous = Child(formatting, "rPr");
                    if (previous is null || UnsupportedWordRunFormat(previous)) { owner.Loss(); return; }
                    owner.Add(formatting, paragraph, offset, text.Length, TextRevisionKind.Formatting,
                        [new(text, ReadWordRunFormat(previous))], null);
                }
            }

            private static bool IsRevision(XElement node) => node.Name.LocalName is "ins" or "del" or "moveFrom" or "moveTo";
        }
    }

    private sealed class WordRevisionWriter(PackageWriter package, TextDocument document)
    {
        private readonly PackageWriter _package = package;
        private readonly ILookup<Guid, TextRevision> _items = document.Revisions.ToLookup(item => item.ParagraphId);
        private int _nextId;
        internal bool HasRevisions(Guid paragraph) => _items.Contains(paragraph);
        internal ParagraphWriter At(Guid paragraph) => new(this, _items[paragraph]);

        private XElement Mark(string name, TextRevision revision)
        {
            string id = NewId();
            _package.Identity(RevisionKey(id), revision.Id);
            return Change(name, id, revision);
        }

        private string NewId() => (++_nextId).ToString(CultureInfo.InvariantCulture);

        private static XElement Change(string name, string id, TextRevision revision) => new(W + name,
            new XAttribute(W + "id", id), new XAttribute(W + "author", revision.Author),
            revision.At is { } at ? new XAttribute(W + "date", at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)) : null);

        internal sealed class ParagraphWriter(WordRevisionWriter owner, IEnumerable<TextRevision> revisions)
        {
            private readonly TextRevision[] _visible = revisions.Where(item => item.Length > 0).OrderBy(item => item.Start).ToArray();
            private readonly ILookup<int, TextRevision> _removed = revisions.Where(item => item.Length == 0).ToLookup(item => item.Start);
            private int _span;
            private XElement? _current, _moveEnd;
            private Guid? _currentId;

            internal IEnumerable<int> Cuts => _visible.SelectMany(item => item.Kind == TextRevisionKind.Formatting
                ? FormatCuts(item) : new[] { item.Start, item.Start + item.Length }).Concat(_removed.Select(items => items.Key));

            internal void Removed(XElement parent, int at)
            {
                foreach (var revision in _removed[at])
                {
                    var item = owner.Mark(revision.Kind == TextRevisionKind.Deletion ? "del" : "moveFrom", revision);
                    foreach (var run in revision.PreviousRuns)
                    {
                        var element = WriteRun(run);
                        if (revision.Kind == TextRevisionKind.Deletion)
                            foreach (var text in element.Elements(W + "t")) text.Name = W + "delText";
                        item.Add(element);
                    }
                    if (revision.MoveId is null) parent.Add(item);
                    else
                    {
                        var (start, end) = MoveMarks(revision, "moveFrom");
                        parent.Add(start, item, end);
                    }
                }
            }

            internal void Visible(XElement parent, int at, TextRun run, XElement element)
            {
                while (_span < _visible.Length && _visible[_span].Start + _visible[_span].Length <= at) _span++;
                if (run.Picture is not null || _span == _visible.Length || _visible[_span].Start > at)
                {
                    parent.Add(element);
                    return;
                }
                var revision = _visible[_span];
                if (revision.Kind == TextRevisionKind.Formatting)
                {
                    var properties = Child(element, "rPr");
                    if (properties is null)
                    {
                        properties = new XElement(W + "rPr");
                        element.AddFirst(properties);
                    }
                    var change = owner.Mark("rPrChange", revision);
                    change.Add(WriteWordRunFormat(PreviousFormat(revision, at)));
                    properties.Add(change);
                    parent.Add(element);
                }
                else if (revision.Kind == TextRevisionKind.MoveTo)
                {
                    if (_currentId != revision.Id)
                    {
                        var marks = MoveMarks(revision, "moveTo");
                        _currentId = revision.Id;
                        _moveEnd = marks.End;
                        parent.Add(marks.Start);
                        _current = null;
                    }
                    if (_current is null || parent.LastNode != _current)
                    {
                        _current = owner.Mark("moveTo", revision);
                        parent.Add(_current);
                    }
                    _current!.Add(element);
                    if (at + run.Text.Length == revision.Start + revision.Length) parent.Add(_moveEnd);
                }
                else
                {
                    if (_currentId != revision.Id || parent.LastNode != _current)
                    {
                        _currentId = revision.Id;
                        _current = owner.Mark("ins", revision);
                        parent.Add(_current);
                    }
                    _current!.Add(element);
                }
            }

            private (XElement Start, XElement End) MoveMarks(TextRevision revision, string tag)
            {
                string id = owner.NewId(), name = $"move{revision.MoveId:N}";
                owner._package.Identity(MoveKey(name), revision.MoveId!.Value);
                var start = Change(tag + "RangeStart", id, revision);
                start.Add(new XAttribute(W + "name", name));
                return (start, new XElement(W + (tag + "RangeEnd"), new XAttribute(W + "id", id)));
            }

            private static IEnumerable<int> FormatCuts(TextRevision revision)
            {
                int offset = revision.Start;
                yield return offset;
                foreach (var run in revision.PreviousRuns) { offset += run.Text.Length; yield return offset; }
            }

            private static TextFormat PreviousFormat(TextRevision revision, int at)
            {
                int offset = at - revision.Start;
                foreach (var run in revision.PreviousRuns)
                {
                    if (offset < run.Text.Length) return run.Format;
                    offset -= run.Text.Length;
                }
                throw new InvalidDataException("修订的原始格式与持续范围不一致。");
            }
        }
    }
}
