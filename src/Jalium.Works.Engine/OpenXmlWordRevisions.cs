using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static string RevisionKey(string id) => $"word:revision:{id}";
    private static string MoveKey(string name) => $"word:move:{name}";
    private static readonly Guid RetainedSectionStart = new("78ca8ea3-f965-43a1-bb62-adcae9a74517");
    private static string RetainedSectionStartKey(string id) => $"word:revision:{id}:retainSectionStart";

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
            Emphasis = ReadWordEmphasis(Attr(Child(properties, "em"), "val")),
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
        "em" => ReadWordEmphasis(Attr(item, "val")) is null,
        _ => true
    }) == true;

    private static TextHighlightColor? ReadWordHighlight(string? value) =>
        value is { Length: > 0 } && char.IsAsciiLetter(value[0]) &&
        Enum.TryParse<TextHighlightColor>(value, ignoreCase: true, out var color) && Enum.IsDefined(color) ? color : null;

    private static TextEmphasisMark? ReadWordEmphasis(string? value) => value switch
    {
        "none" => TextEmphasisMark.None,
        "dot" => TextEmphasisMark.Dot,
        "comma" => TextEmphasisMark.Comma,
        "circle" => TextEmphasisMark.Circle,
        "underDot" => TextEmphasisMark.UnderDot,
        _ => null
    };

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
        }) : null,
        format.Emphasis is { } emphasis ? StyleProperty("em", emphasis switch
        {
            TextEmphasisMark.Dot => "dot",
            TextEmphasisMark.Comma => "comma",
            TextEmphasisMark.Circle => "circle",
            TextEmphasisMark.UnderDot => "underDot",
            _ => "none"
        }) : null);

    private sealed class WordRevisionReader(PackageReader package, string part, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        private readonly List<TextRevision> _items = [];
        private readonly Dictionary<Guid, int> _indices = [];
        private readonly Dictionary<Guid, TextStructureRevision> _structure = [];
        private readonly Dictionary<Guid, PhysicalParagraphMark> _boundaries = [];
        private bool _loss;
        private int _stored;

        internal ParagraphReader StartParagraph(Guid id) => new(this, id);
        internal ImmutableArray<TextStructureRevision> Structure => [.. _structure.Values];

        internal void Loss() => _loss = true;

        internal ImmutableArray<TextRevision> Complete()
        {
            var validMoves = _items.Where(item => item.MoveId.HasValue).GroupBy(item => item.MoveId!.Value)
                .Where(group => group.Count() == 2 && group.Select(item => item.Kind).Distinct().Count() == 2)
                .Select(group => group.Key).ToHashSet();
            var items = _items.Select(item => item.MoveId is { } move && !validMoves.Contains(move) ? Unmatched(item) : item).ToImmutableArray();
            return items;
        }

        internal TextDocument ProjectParagraphMarks(TextDocument document)
        {
            if (_boundaries.Count != 0)
            {
                try
                {
                    var projected = TextParagraphBoundaryProjection.Collapse(document, _boundaries.Values, Loss);
                    TextStructureRevisions.Validate(projected);
                    document = projected;
                }
                catch (Exception error) when (error is InvalidDataException or InvalidOperationException)
                {
                    Loss();
                }
            }
            if (_loss) notices.Add(OpenXmlFormat.Loss("DOC-REVISION", part, "部分段落标记、复杂表格、分节或嵌套修订以可提取的内容显示。请保留源文件。"));
            return document;
        }

        private TextRevision Unmatched(TextRevision item)
        {
            Loss();
            return item with { MoveId = null, Kind = item.Kind == TextRevisionKind.MoveFrom ? TextRevisionKind.Deletion : TextRevisionKind.Insertion };
        }

        private void Add(XElement revision, Guid paragraph, int at, int length, TextRevisionKind kind, ImmutableArray<TextRun> before, string? moveName)
        {
            if (Metadata(revision) is not { } meta || _structure.ContainsKey(meta.Id) || _boundaries.ContainsKey(meta.Id))
            {
                Loss();
                return;
            }
            var (id, author, time) = meta;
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

        private (Guid Id, string Author, DateTimeOffset? At)? Metadata(XElement revision)
        {
            if (Attr(revision, "id") is not { Length: > 0 and <= 64 } nativeId || Attr(revision, "author") is not { } author ||
                !TextRevisions.IsAuthor(author)) return null;
            DateTimeOffset? time = DateTimeOffset.TryParse(Attr(revision, "dateUtc") ?? Attr(revision, "date"), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var parsed) ? parsed.ToUniversalTime() : null;
            return (package.Identity(RevisionKey(nativeId)), author, time);
        }

        internal bool AddStructure(XElement revision, Func<Guid, string, DateTimeOffset?, TextStructureRevision> create)
        {
            if (Metadata(revision) is not { } meta || !AvailableStructureId(meta.Id)) return false;
            _structure.Add(meta.Id, create(meta.Id, meta.Author, meta.At));
            return true;
        }

        internal bool ReadSeparateSectionMark(XElement paragraph, Guid anchor)
        {
            var properties = Child(paragraph, "pPr");
            if (properties is null || paragraph.Elements().Any(item => item != properties) ||
                properties.Elements().Any(item => item.Name.LocalName is not ("rPr" or "sectPr")) ||
                Child(properties, "rPr") is not { } run || run.Elements().ToArray() is not [var change] ||
                change.Name.LocalName is not ("ins" or "del") || Metadata(change) is not { } meta || !AvailableStructureId(meta.Id))
                return false;

            var preceding = paragraph.ElementsBeforeSelf().LastOrDefault();
            if (preceding?.Name != paragraph.Name || Child(Child(Child(preceding, "pPr"), "rPr"), "del") is not null)
                return false;
            _boundaries.Add(meta.Id, new(meta.Id, meta.Author, meta.At, anchor, change.Name.LocalName == "del", Kind: TextBoundaryKind.Section,
                AdoptFollowingStart: AdoptStart(change)));
            return true;
        }

        internal bool ReadParagraphMark(XElement paragraph, XElement? properties, Guid paragraphId)
        {
            var paragraphMark = Child(properties, "rPr");
            var changes = paragraphMark?.Elements().Where(item => item.Name.LocalName is "ins" or "del" or "moveFrom" or "moveTo").ToArray() ?? [];
            if (changes.Length == 0) return false;
            bool section = Child(properties, "sectPr") is not null;
            if (changes is not [var change] || change.Name.LocalName is not ("ins" or "del") ||
                paragraph.Parent?.Name.LocalName is not ("body" or "tc") ||
                section && paragraph.Parent.Name.LocalName != "body" ||
                paragraph.ElementsAfterSelf().FirstOrDefault()?.Name != paragraph.Name ||
                Metadata(change) is not { } meta || !AvailableStructureId(meta.Id))
            {
                Loss();
                return false;
            }
            var kind = section ? TextBoundaryKind.SectionAndParagraph : TextBoundaryKind.Paragraph;
            _boundaries.Add(meta.Id, new(meta.Id, meta.Author, meta.At, paragraphId, change.Name.LocalName == "del", Kind: kind,
                AdoptFollowingStart: section && AdoptStart(change)));
            return true;
        }

        private bool AdoptStart(XElement change) =>
            Attr(change, "id") is not { } id || package.Identity(RetainedSectionStartKey(id)) != RetainedSectionStart;

        private bool AvailableStructureId(Guid id) => !_indices.ContainsKey(id) && !_structure.ContainsKey(id) && !_boundaries.ContainsKey(id) &&
            _structure.Count + _boundaries.Count < TextRevisions.Maximum;

        internal ImmutableArray<TextTableRow> ProjectRows(Guid table, ImmutableArray<TextTableRow> rows,
            List<(int Index, XElement Element)> marks)
        {
            if (marks.Count == 0) return rows;
            var pending = new Dictionary<Guid, TextTableRowRevision>();
            foreach (var (index, element) in marks)
            {
                var row = rows[index];
                if (Metadata(element) is not { } meta || !AvailableStructureId(meta.Id) ||
                    pending.ContainsKey(meta.Id) || !TextStructureRevisions.Independent(row) ||
                    _structure.Count + _boundaries.Count + pending.Count >= TextRevisions.Maximum)
                {
                    Loss();
                    return rows;
                }
                bool removed = element.Name.LocalName == "del";
                pending.Add(meta.Id, new(meta.Id, meta.Author, meta.At, table, row.Id, removed ? row : null, removed ? index : null));
            }
            var deleted = pending.Values.Where(mark => mark.Removed is not null).Select(mark => mark.RowId).ToHashSet();
            if (deleted.Count == rows.Length) { Loss(); return rows; }
            foreach (var item in pending) _structure.Add(item.Key, item.Value);
            return deleted.Count == 0 ? rows : [.. rows.Where(row => !deleted.Contains(row.Id))];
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

    private sealed class WordRevisionWriter(PackageWriter package, TextDocument document, ImmutableArray<PhysicalParagraphMark> marks)
    {
        private readonly PackageWriter _package = package;
        private readonly ILookup<Guid, TextRevision> _items = document.Revisions.ToLookup(item => item.ParagraphId);
        private readonly Dictionary<Guid, TextParagraphFormatRevision> _formats = document.StructureRevisions
            .OfType<TextParagraphFormatRevision>().ToDictionary(item => item.ParagraphId);
        private readonly ILookup<Guid, TextTableRowRevision> _rows = document.StructureRevisions
            .OfType<TextTableRowRevision>().ToLookup(item => item.TableId);
        private readonly Dictionary<Guid, PhysicalParagraphMark> _marks = marks.Where(item => item.HasParagraph).ToDictionary(item => item.ParagraphId);
        private readonly Dictionary<Guid, PhysicalParagraphMark> _sectionMarks = marks.Where(item => !item.HasParagraph).ToDictionary(item => item.ParagraphId);
        private int _nextId;
        internal bool HasRevisions(Guid paragraph) => _items.Contains(paragraph);
        internal bool HasParagraphFormat(Guid paragraph) => _formats.ContainsKey(paragraph);
        internal bool HasParagraphMark(Guid paragraph) => _marks.ContainsKey(paragraph);
        internal ParagraphWriter At(Guid paragraph) => new(this, _items[paragraph]);

        internal XElement? ParagraphFormat(Guid paragraph, WordNumberingWriter numbering)
        {
            if (!_formats.TryGetValue(paragraph, out var format)) return null;
            var prior = format.Previous;
            var change = Mark("pPrChange", format.Id, format.Author, format.At);
            change.Add(WriteWordParagraphProperties(prior, numbering.WriteParagraphStyle(prior), numbering.WriteNumbering(prior)));
            return change;
        }

        internal XElement SectionFormat(TextSectionFormatRevision format, XElement previous)
        {
            var change = Mark("sectPrChange", format.Id, format.Author, format.At);
            string id = Attr(change, "id")!;
            Remember("page", format.Previous.Page is null);
            Remember("columns", format.Previous.Columns is null);
            Remember("bands", format.Previous.BandProperties is null);
            change.Add(previous);
            return change;

            void Remember(string property, bool inherits) =>
                _package.Identity(InheritedPreviousSectionKey(id, property), inherits ? InheritedSectionProperty : ExplicitSectionProperty);
        }

        internal bool HasSeparateSectionMark(Guid paragraph) => _sectionMarks.ContainsKey(paragraph);

        internal XElement WriteSeparateSectionMark(Guid paragraph, XElement section)
        {
            var mark = _sectionMarks[paragraph];
            return new XElement(W + "p", new XElement(W + "pPr",
                new XElement(W + "rPr", BoundaryMark(mark)), section));
        }

        internal void WriteParagraphMark(Guid paragraph, XElement properties)
        {
            if (!_marks.TryGetValue(paragraph, out var mark)) return;
            var marker = Child(properties, "rPr");
            if (marker is null)
            {
                marker = new XElement(W + "rPr");
                properties.Add(marker);
            }
            marker.Add(BoundaryMark(mark));
        }

        private XElement BoundaryMark(PhysicalParagraphMark mark)
        {
            var element = Mark(mark.Removed ? "del" : "ins", mark.Id, mark.Author, mark.At);
            if (mark.HasSection && !mark.AdoptFollowingStart)
                _package.Identity(RetainedSectionStartKey(Attr(element, "id")!), RetainedSectionStart);
            return element;
        }

        internal IEnumerable<TextTableRowRevision> TableRows(Guid table) => _rows[table];
        internal XElement RowMark(TextTableRowRevision mark) =>
            Mark(mark.Removed is null ? "ins" : "del", mark.Id, mark.Author, mark.At);

        private XElement Mark(string name, TextRevision revision)
            => Mark(name, revision.Id, revision.Author, revision.At);

        private XElement Mark(string name, Guid revision, string author, DateTimeOffset? at)
        {
            string id = NewId();
            _package.Identity(RevisionKey(id), revision);
            return Change(name, id, author, at);
        }

        private string NewId() => (++_nextId).ToString(CultureInfo.InvariantCulture);

        private static XElement Change(string name, string id, string author, DateTimeOffset? at) => new(W + name,
            new XAttribute(W + "id", id), new XAttribute(W + "author", author),
            at is { } time ? new XAttribute(W + "date", time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)) : null);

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
                var start = Change(tag + "RangeStart", id, revision.Author, revision.At);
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
