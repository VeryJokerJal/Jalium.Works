using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static string NoteTag(TextNoteKind kind) => kind == TextNoteKind.Footnote ? "footnote" : "endnote";
    private static string WordNoteKey(TextNoteKind kind, int nativeId) => $"word:{NoteTag(kind)}:{nativeId.ToString(CultureInfo.InvariantCulture)}";

    private sealed class WordNoteReader(PackageReader package, string part, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        private readonly Dictionary<(TextNoteKind Kind, int Id), string> _definitions = [];
        private readonly HashSet<(TextNoteKind Kind, int Id)> _used = [];
        private readonly ImmutableArray<TextNote>.Builder _notes = ImmutableArray.CreateBuilder<TextNote>();
        private bool _unsupported, _missing, _showSeparator = true;
        private int _characters;

        internal void Load()
        {
            foreach (var kind in new[] { TextNoteKind.Footnote, TextNoteKind.Endnote })
            {
                string tag = NoteTag(kind);
                if (package.Related(part, tag + "s") is not { } name || package.TryXml(name) is not { } root) continue;
                foreach (var entry in Items(root, tag))
                {
                    package.CheckCancellation();
                    string? type = Attr(entry, "type");
                    if (type == "separator")
                    {
                        bool standard = ChildrenDeep(entry, "separator").Any();
                        if (kind == TextNoteKind.Footnote) _showSeparator = standard;
                        if (!standard && ChildrenDeep(entry, "t").Any(text => text.Value.Length > 0)) _unsupported = true;
                        continue;
                    }
                    if (type == "continuationSeparator")
                    {
                        if (!ChildrenDeep(entry, "continuationSeparator").Any() || ChildrenDeep(entry, "t").Any(text => text.Value.Length > 0)) _unsupported = true;
                        continue;
                    }
                    if (type is not (null or "normal") || !TryId(entry, out int id) || _definitions.Count >= TextNotes.MaximumNotes)
                    {
                        _unsupported = true;
                        continue;
                    }
                    if (entry.Elements().Any(node => node.Name.LocalName != "p")) _unsupported = true;
                    var content = new StringBuilder();
                    bool paragraph = false;
                    foreach (var node in ChildrenDeep(entry, "p"))
                    {
                        if (paragraph) content.Append('\n');
                        paragraph = true;
                        string style = kind == TextNoteKind.Footnote ? "FootnoteText" : "EndnoteText";
                        if (Child(node, "pPr")?.Elements().Any(property => property.Name.LocalName != "pStyle" || Attr(property, "val") != style) == true)
                            _unsupported = true;
                        foreach (var run in ChildrenDeep(node, "r"))
                        {
                            if (!ReferenceEquals(run.Ancestors().FirstOrDefault(parent => parent.Name.LocalName == "p"), node)) continue;
                            if (run.Parent != node) _unsupported = true;
                            foreach (var leaf in run.Elements())
                            {
                                switch (leaf.Name.LocalName)
                                {
                                    case "footnoteRef" or "endnoteRef": break;
                                    case "rPr":
                                        if (leaf.Elements().Any(property => !(property.Name.LocalName == "rStyle" && Attr(property, "val") is "FootnoteReference" or "EndnoteReference") &&
                                                !(property.Name.LocalName == "vertAlign" && Attr(property, "val") == "superscript")))
                                            _unsupported = true;
                                        break;
                                    case "t": content.Append(leaf.Value); break;
                                    case "tab": content.Append('\t'); break;
                                    case "br" or "cr": content.Append('\n'); break;
                                    case "noBreakHyphen": content.Append('‑'); break;
                                    default: _unsupported = true; break;
                                }
                                if (content.Length > TextNotes.MaximumBody) break;
                            }
                            if (content.Length > TextNotes.MaximumBody) break;
                        }
                        if (content.Length > TextNotes.MaximumBody) break;
                    }
                    if (content.Length > TextNotes.MaximumBody || _characters + content.Length > TextNotes.MaximumTotalCharacters)
                    {
                        _unsupported = true;
                        continue;
                    }
                    if (_definitions.TryAdd((kind, id), content.ToString())) _characters += content.Length;
                    else _unsupported = true;
                }
            }
        }

        internal void Reference(XElement reference, Guid paragraph, int offset, bool visible)
        {
            var kind = reference.Name.LocalName == "footnoteReference" ? TextNoteKind.Footnote : TextNoteKind.Endnote;
            if (!visible || Attr(reference, "customMarkFollows") is "1" or "true" || !TryId(reference, out int id) ||
                !_definitions.TryGetValue((kind, id), out var body) || !_used.Add((kind, id)))
            {
                _missing = true;
                return;
            }
            _notes.Add(new(package.Identity(WordNoteKey(kind, id)), kind, paragraph, offset, body));
        }

        internal TextNoteSettings? Settings(XElement? root)
        {
            var foot = Read(Child(root, "footnotePr"), TextNoteKind.Footnote);
            var end = Read(Child(root, "endnotePr"), TextNoteKind.Endnote);
            return foot is null && end is null && _showSeparator ? null : new(foot, end, _showSeparator);

            TextNoteNumbering? Read(XElement? node, TextNoteKind kind)
            {
                if (node is null) return null;
                string? format = Attr(Child(node, "numFmt"), "val"), restart = Attr(Child(node, "numRestart"), "val");
                string? position = Attr(Child(node, "pos"), "val");
                int start = Integer(Attr(Child(node, "numStart"), "val"), 1);
                if (restart is not (null or "continuous" or "eachSect") || start is < 1 or > 32_767 ||
                    position is not null && position != (kind == TextNoteKind.Footnote ? "pageBottom" : "docEnd") ||
                    format is not (null or "decimal" or "decimalZero" or "lowerLetter" or "upperLetter" or "lowerRoman" or "upperRoman")) _unsupported = true;
                if (format is null && restart is null && start == 1) return null;
                var parsed = format switch
                {
                    "decimalZero" => TextListFormat.DecimalZero, "lowerLetter" => TextListFormat.LowerLetter,
                    "upperLetter" => TextListFormat.UpperLetter, "lowerRoman" => TextListFormat.LowerRoman,
                    "upperRoman" => TextListFormat.UpperRoman,
                    _ => TextListFormat.Decimal
                };
                return new(restart == "eachSect" ? TextNoteRestart.EachSection : TextNoteRestart.Continuous, parsed, Math.Clamp(start, 1, 32_767));
            }
        }

        internal ImmutableArray<TextNote> Complete()
        {
            if (_missing || _used.Count != _definitions.Count)
                notices.Add(Loss("DOC-NOTE-REFERENCE", part, "手动标记、缺失或重复的脚注和尾注引用仍随原件保留。"));
            if (_unsupported)
                notices.Add(Loss("DOC-NOTE-DETAIL", part, "自定义分隔线、按页重启、专用编号或复杂注释内容以当前支持的文本和编号显示。"));
            return _notes.ToImmutable();
        }

        private static bool TryId(XElement element, out int id) => int.TryParse(Attr(element, "id"), NumberStyles.Integer, CultureInfo.InvariantCulture, out id);
    }

    private sealed class WordNoteWriter
    {
        private readonly ILookup<Guid, (TextNote Note, int Id)> _anchors;
        private readonly bool[] _hasKind = new bool[2];

        internal WordNoteWriter(PackageWriter package, TextDocument document, List<(string Id, string Type, string Target)> relationships)
        {
            var entries = TextNotes.Resolve(document);
            var nativeIds = new Dictionary<Guid, int>(entries.Length);
            foreach (var group in entries.GroupBy(entry => entry.Note.Kind))
            {
                var kind = group.Key;
                string tag = NoteTag(kind), name = tag + "s";
                _hasKind[(int)kind] = true;
                bool separator = kind != TextNoteKind.Footnote || document.NoteSettings?.ShowFootnoteSeparator != false;
                var root = new XElement(W + name,
                    Special(tag, "separator", -1, separator), Special(tag, "continuationSeparator", 0, true));
                int id = 0;
                foreach (var item in group)
                {
                    package.CheckCancellation();
                    package.Identity(WordNoteKey(kind, ++id), item.Note.Id);
                    nativeIds.Add(item.Note.Id, id);
                    root.Add(new XElement(W + tag, new XAttribute(W + "id", id),
                        item.Note.Body.ReplaceLineEndings("\n").Split('\n').Select((line, index) => new XElement(W + "p",
                            new XElement(W + "pPr", new XElement(W + "pStyle", new XAttribute(W + "val", NoteTextStyle(kind)))),
                            index == 0 ? new XElement(W + "r", Superscript(), new XElement(W + (tag + "Ref"))) : null,
                            WriteRun(new TextRun(line))))));
                }
                string target = name + ".xml";
                package.Add("word/" + target, root, WordMime + name + "+xml");
                relationships.Add(("rId" + name, name, target));
            }
            _anchors = entries.Select(entry => (entry.Note, nativeIds[entry.Note.Id])).ToLookup(anchor => anchor.Note.ParagraphId);
        }

        internal bool HasNotes(Guid paragraph) => _anchors.Contains(paragraph);
        internal IEnumerable<int> Cuts(Guid paragraph) => _anchors[paragraph].Select(anchor => anchor.Note.Offset);

        internal IEnumerable<XElement> Styles()
        {
            foreach (var kind in new[] { TextNoteKind.Footnote, TextNoteKind.Endnote })
                if (_hasKind[(int)kind])
                    yield return new XElement(W + "style", new XAttribute(W + "type", "paragraph"), new XAttribute(W + "styleId", NoteTextStyle(kind)),
                        new XElement(W + "name", new XAttribute(W + "val", kind == TextNoteKind.Footnote ? "footnote text" : "endnote text")),
                        new XElement(W + "basedOn", new XAttribute(W + "val", "Normal")),
                        new XElement(W + "rPr", new XElement(W + "sz", new XAttribute(W + "val", 19))));
        }

        private static string NoteTextStyle(TextNoteKind kind) => kind == TextNoteKind.Footnote ? "FootnoteText" : "EndnoteText";

        internal void Append(XElement parent, Guid paragraph, int offset)
        {
            foreach (var (note, id) in _anchors[paragraph])
                if (note.Offset == offset)
                    parent.Add(new XElement(W + "r", Superscript(), new XElement(W + (NoteTag(note.Kind) + "Reference"), new XAttribute(W + "id", id))));
        }

        internal XElement? Properties(TextNoteKind kind, TextNoteSettings? settings)
        {
            var numbering = kind == TextNoteKind.Footnote ? settings?.FootnoteNumbering : settings?.EndnoteNumbering;
            bool hasNotes = _hasKind[(int)kind];
            if (!hasNotes && numbering is null) return null;
            string tag = NoteTag(kind);
            return new XElement(W + (tag + "Pr"),
                numbering is not null ? new XElement(W + "numFmt", new XAttribute(W + "val", numbering.Format switch
                {
                    TextListFormat.DecimalZero => "decimalZero", TextListFormat.UpperLetter => "upperLetter", TextListFormat.LowerLetter => "lowerLetter",
                    TextListFormat.UpperRoman => "upperRoman", TextListFormat.LowerRoman => "lowerRoman", _ => "decimal"
                })) : null,
                numbering is not null ? new XElement(W + "numStart", new XAttribute(W + "val", numbering.Start)) : null,
                numbering is not null ? new XElement(W + "numRestart", new XAttribute(W + "val", numbering.Restart == TextNoteRestart.EachSection ? "eachSect" : "continuous")) : null,
                hasNotes ? new XElement(W + tag, new XAttribute(W + "id", -1)) : null,
                hasNotes ? new XElement(W + tag, new XAttribute(W + "id", 0)) : null);
        }

        private static XElement Superscript() => new(W + "rPr", new XElement(W + "vertAlign", new XAttribute(W + "val", "superscript")));

        private static XElement Special(string tag, string type, int id, bool draw) => new(W + tag, new XAttribute(W + "type", type), new XAttribute(W + "id", id),
            new XElement(W + "p", draw ? new XElement(W + "r", new XElement(W + type)) : null));
    }
}
