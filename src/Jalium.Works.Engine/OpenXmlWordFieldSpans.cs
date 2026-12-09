using System.Collections.Immutable;
using System.Text;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static string WordFieldSpanKey(int ordinal) => $"fieldSpan:{ordinal}";

    private sealed class WordFieldSpanReader
    {
        private readonly Dictionary<XElement, Boundary> _tokens = new(ReferenceEqualityComparer.Instance);
        private readonly List<NativeWordFieldSpan> _spans = [];
        private readonly HashSet<XElement> _containers = new(ReferenceEqualityComparer.Instance);

        internal WordFieldSpanReader(PackageReader package, XElement body)
        {
            foreach (var candidate in ReadWordFieldSpans(body, package.Cancellation))
            {
                candidate.Id = package.Identity(WordFieldSpanKey(_spans.Count));
                _spans.Add(candidate);
                if (candidate.First.Parent is { Parent: { } container } content && content != body)
                    _containers.Add(container);
                _tokens.Add(candidate.Begin, new(candidate, false));
                foreach (var node in candidate.Instruction) _tokens.Add(node, new(null, false));
                _tokens.Add(candidate.Separator, new(null, false));
                _tokens.Add(candidate.End, new(candidate, true));
            }
        }

        internal bool CanPatch => _spans.All(span => span.CanPatch);
        internal bool ContainsDirectory(XElement container) => _containers.Contains(container);

        internal bool Consume(XElement token, Guid paragraph, int offset)
        {
            if (!_tokens.TryGetValue(token, out var item)) return false;
            if (item.Span is { } span)
            {
                if (item.IsEnd) span.ProjectedEnd = new(paragraph, offset);
                else span.ProjectedStart = new(paragraph, offset);
            }
            return true;
        }

        internal ImmutableArray<TextFieldSpan> Complete(Action reportLoss)
        {
            var fields = ImmutableArray.CreateBuilder<TextFieldSpan>();
            foreach (var span in _spans)
            {
                if (span.ProjectedStart is not { } start || span.ProjectedEnd is not { } end || start.ParagraphId == end.ParagraphId)
                {
                    reportLoss();
                    continue;
                }

                fields.Add(new(span.Id, start, end, span.Definition));
            }
            return fields.ToImmutable();
        }

        private readonly record struct Boundary(NativeWordFieldSpan? Span, bool IsEnd);
    }

    private sealed class NativeWordFieldSpan(XElement first, XElement begin, XElement[] instruction, XElement separator,
        XElement last, XElement end, TextFieldDefinition definition)
    {
        internal Guid Id { get; set; }
        internal XElement First { get; } = first;
        internal XElement Begin { get; } = begin;
        internal XElement[] Instruction { get; } = instruction;
        internal XElement Separator { get; } = separator;
        internal XElement Last { get; } = last;
        internal XElement End { get; } = end;
        internal TextFieldDefinition Definition { get; } = definition;
        internal TextRangePoint? ProjectedStart { get; set; }
        internal TextRangePoint? ProjectedEnd { get; set; }

        internal bool CanPatch => First.Parent == Last.Parent &&
            IsMarkerRun(Begin, First) && IsMarkerRun(Separator, First) && IsMarkerRun(End, Last) &&
            CacheRows().All(row => row.All(node => IsWordGeneratedCacheRun(node, First.Name.Namespace)));

        private IEnumerable<IEnumerable<XElement>> CacheRows()
        {
            yield return Separator.Parent!.ElementsAfterSelf();
            foreach (var paragraph in First.ElementsAfterSelf().TakeWhile(paragraph => paragraph != Last))
                yield return paragraph.Elements().Where(node => node.Name.LocalName != "pPr");
            yield return End.Parent!.ElementsBeforeSelf().Where(node => node.Name.LocalName != "pPr");
        }

        private static bool IsMarkerRun(XElement marker, XElement paragraph) => marker.Parent is { } run &&
            run.Parent == paragraph && run.Name == paragraph.Name.Namespace + "r" &&
            run.Elements().Count(item => item.Name != paragraph.Name.Namespace + "rPr") == 1;
    }

    private static IEnumerable<NativeWordFieldSpan> ReadWordFieldSpans(XElement body, CancellationToken token)
    {
        var ns = body.Name.Namespace;
        if (!body.Descendants(ns + "fldChar").Any()) yield break;
        var contiguous = new List<XElement>();
        int count = 0;
        foreach (var block in body.Elements())
        {
            token.ThrowIfCancellationRequested();
            if (block.Name == ns + "p")
            {
                contiguous.Add(block);
                continue;
            }
            if (block.Name == ns + "bookmarkStart" || block.Name == ns + "bookmarkEnd") continue;
            if (WordFieldContainer(block, ns) is { } content)
            {
                foreach (var field in Scan(contiguous)) yield return field;
                contiguous.Clear();
                foreach (var field in Scan(content.Elements())) yield return field;
                continue;
            }
            foreach (var field in Scan(contiguous)) yield return field;
            contiguous.Clear();
        }
        foreach (var field in Scan(contiguous)) yield return field;

        IEnumerable<NativeWordFieldSpan> Scan(IEnumerable<XElement> paragraphs)
        {
            int depth = 0;
            XElement? first = null, begin = null, separator = null;
            bool invalid = false;
            var code = new StringBuilder();
            var instruction = new List<XElement>();
            foreach (var paragraph in paragraphs)
            {
                token.ThrowIfCancellationRequested();
                foreach (var (run, action) in WordInlines(paragraph, ns))
                {
                    if (action == WordInlineEvent.SimpleBegin)
                    {
                        if (depth > 0 && separator is null) invalid = true;
                        depth++;
                        continue;
                    }
                    if (action == WordInlineEvent.SimpleEnd)
                    {
                        if (depth > 0) depth--;
                        continue;
                    }
                    if (run.Name != ns + "r") continue;
                    foreach (var leaf in run.Elements())
                    {
                        if (leaf.Name == ns + "instrText" && depth == 1 && begin is not null && separator is null)
                        {
                            if (leaf.Value.Length > TextFields.MaximumCodeLength - code.Length ||
                                instruction.Count == TextFields.MaximumCodeLength) invalid = true;
                            else
                            {
                                code.Append(leaf.Value);
                                instruction.Add(leaf);
                            }
                        }
                        if (leaf.Name != ns + "fldChar") continue;
                        switch (Attr(leaf, "fldCharType"))
                        {
                            case "begin":
                                if (depth++ == 0)
                                {
                                    begin = leaf;
                                    first = paragraph;
                                    separator = null;
                                    invalid = leaf.HasElements;
                                    code.Clear();
                                    instruction.Clear();
                                }
                                else if (separator is null) invalid = true;
                                break;
                            case "separate" when depth == 1:
                                if (separator is not null || first != paragraph || leaf.HasElements) invalid = true;
                                separator = leaf;
                                break;
                            case "end" when depth > 0:
                                if (--depth != 0) break;
                                if (first is not null && begin is not null && separator is not null && paragraph != first &&
                                    !invalid && !leaf.HasElements && TextFieldSpans.IsDirectoryInstruction(code.ToString()) &&
                                    count++ < TextFieldSpans.Maximum)
                                    yield return new(first, begin, instruction.ToArray(), separator, paragraph, leaf,
                                        new(code.ToString(), Flag(begin, "fldLock"), Flag(begin, "dirty")));
                                first = begin = separator = null;
                                break;
                        }
                    }
                }
            }
        }

        static bool Flag(XElement marker, string name) => Attr(marker, name) is "1" or "true" or "on";
    }

    private static XElement? WordFieldContainer(XElement block, XNamespace ns) =>
        block.Name == ns + "sdt" && Child(block, "sdtPr") is { } properties &&
        (Child(properties, "docPartObj") is not null || Child(properties, "bibliography") is not null) &&
        Attr(Child(Child(block, "sdtPr"), "lock"), "val") is not ("contentLocked" or "sdtContentLocked") &&
        Child(block, "sdtContent") is { } content && content.Elements().All(element =>
            element.Name == ns + "p" && Child(Child(element, "pPr"), "sectPr") is null) ? content : null;

    private static void OpenWordFieldSpan(XElement owner, TextFieldSpan span)
    {
        owner.Add(WordFieldWriter.NativeMarker("begin", span.Definition));
        owner.Add(new XElement(W + "r", Literal(W + "instrText", span.Definition.Code)));
        owner.Add(WordFieldWriter.NativeMarker("separate"));
    }
}
