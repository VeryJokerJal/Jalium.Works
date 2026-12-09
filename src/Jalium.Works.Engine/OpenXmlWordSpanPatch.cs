using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static void PatchWordFieldSpans(XElement body, XElement[] paragraphs, WordFieldSpanSave plan,
        Action<string, Guid> identity, Func<int> bookmarkNumber, CancellationToken token)
    {
        if (plan.Paragraphs.Count == 0 && plan.Before.SequenceEqual(plan.After)) return;
        var source = ReadWordFieldSpans(body, token).ToArray();
        if (source.Length != plan.Before.Length || source.Any(field => !field.CanPatch)) throw InvalidParagraph();
        var map = new Dictionary<Guid, NativeWordFieldSpan>(source.Length);
        for (int index = 0; index < source.Length; index++)
        {
            var before = plan.Before[index];
            var after = plan.After[index];
            var native = source[index];
            if (native.Definition != before.Definition) throw InvalidParagraph();
            map.Add(before.Id, native);
            identity(WordFieldSpanKey(index), before.Id);
            if (before.Definition.Dirty != after.Definition.Dirty)
                native.Begin.SetAttributeValue(native.Begin.Name.Namespace + "dirty", after.Definition.Dirty ? "1" : null);
        }
        foreach (var row in plan.Paragraphs)
        {
            token.ThrowIfCancellationRequested();
            if ((uint)row.Position >= paragraphs.Length) throw InvalidParagraph();
            PatchWordSpanParagraph(paragraphs[row.Position], row, map, identity, bookmarkNumber);
        }
    }

    private static void PatchWordSpanParagraph(XElement paragraph, WordFieldSpanParagraphChange row,
        IReadOnlyDictionary<Guid, NativeWordFieldSpan> fields, Action<string, Guid> identity, Func<int> bookmarkNumber)
    {
        var ns = paragraph.Name.Namespace;
        var nodes = paragraph.Elements().Where(node => node.Name != ns + "pPr").ToArray();
        var parts = new (XElement[] Nodes, XElement? Boundary)[row.OldSlices.Length * 2 + 1];
        int cursor = 0;
        for (int index = 0; index < row.OldSlices.Length; index++)
        {
            var slice = row.OldSlices[index];
            var field = fields[slice.Field.Id];
            bool opens = slice.Field.Start.ParagraphId == row.Before.Id;
            bool closes = slice.Field.End.ParagraphId == row.Before.Id;
            var begin = opens ? field.Begin.Parent : null;
            int gapEnd = opens ? Find(begin) : cursor;
            int start = opens ? Find(field.Separator.Parent) + 1 : cursor;
            int end = closes ? Find(field.End.Parent) : nodes.Length;
            if (gapEnd < cursor || start < gapEnd || end < start) throw InvalidParagraph();
            parts[index * 2] = (nodes[cursor..gapEnd], begin ?? (cursor < nodes.Length ? nodes[cursor] : null));
            parts[index * 2 + 1] = (nodes[start..end], closes ? field.End.Parent : null);
            cursor = closes ? end + 1 : end;
        }
        parts[^1] = (nodes[cursor..], null);

        var beforeGaps = WordFieldSpanSave.Gaps(row.Before.Text.Length, row.OldSlices);
        var afterGaps = WordFieldSpanSave.Gaps(row.After.Text.Length, row.CurrentSlices);
        // A field ending at the start of a body paragraph shares its visible offset with that paragraph.
        var incoming = row.After.Bookmarks.Where(bookmark => !row.Before.Bookmarks.Any(old => old.Id == bookmark.Id))
            .ToLookup(bookmark => Array.FindLastIndex(afterGaps, gap => bookmark.Start >= gap.Start && bookmark.Start <= gap.End));
        if (incoming.Contains(-1)) throw InvalidParagraph();
        for (int index = 0; index < beforeGaps.Length; index++)
        {
            var (beforeStart, beforeEnd) = beforeGaps[index];
            var (afterStart, afterEnd) = afterGaps[index];
            var gap = parts[index * 2];
            string old = row.Before.Text[beforeStart..beforeEnd];
            string current = row.After.Text[afterStart..afterEnd];
            if (old == current && !incoming.Contains(index)) continue;
            var native = ReadNativeDirectoryMarks(paragraph, gap.Nodes);
            if (native is null || native.Text != old) throw InvalidParagraph();
            if (old != current)
            {
                var textNodes = native.Runs.SelectMany(run => run.Run.Elements(ns + "t")).Where(node => node.Value.Length != 0).ToArray();
                if (string.Concat(textNodes.Select(node => node.Value)) != old) throw InvalidParagraph();
                ReplacePackageTextRuns(textNodes, old, current, preserveXmlSpace: true);
                native = ReadNativeDirectoryMarks(paragraph, gap.Nodes);
                if (native is null || native.Text != current) throw InvalidParagraph();
            }
            foreach (var group in incoming[index].GroupBy(bookmark => bookmark.Start).OrderByDescending(group => group.Key))
            {
                var markup = new List<XElement>();
                foreach (var bookmark in group)
                {
                    string number = bookmarkNumber().ToString(CultureInfo.InvariantCulture);
                    identity(BookmarkKey(row.After.Id, bookmark.Name), bookmark.Id);
                    markup.Add(new XElement(ns + "bookmarkStart", new XAttribute(ns + "id", number), new XAttribute(ns + "name", bookmark.Name)));
                    markup.Add(new XElement(ns + "bookmarkEnd", new XAttribute(ns + "id", number)));
                }
                InsertDirectoryAt(paragraph, native, group.Key - afterStart, markup, gap.Boundary);
            }
        }

        var all = new WordFieldWriter(identity, row.After.Id, row.After.Fields);
        all.Prepare();
        for (int index = 0; index < row.After.Links.Length; index++)
            identity(LinkKey(row.After.Id, index), row.After.Links[index].Id);

        for (int index = 0; index < row.CurrentSlices.Length; index++)
        {
            var piece = row.CurrentSlices[index];
            var raw = parts[index * 2 + 1];
            if (raw.Nodes.Any(node => !IsWordGeneratedCacheRun(node, ns))) throw InvalidParagraph();
            var fragment = new XElement(W + "p");
            AppendWordSpanResult(fragment, row.After, piece.Start, piece.End);
            var updated = InWordNamespace(fragment, ns).Elements().ToArray();
            foreach (var node in raw.Nodes) node.Remove();
            if (raw.Boundary is { } section) section.AddBeforeSelf(updated);
            else paragraph.Add(updated);
        }

        int Find(XElement? element)
        {
            int index = Array.IndexOf(nodes, element);
            return index >= 0 ? index : throw InvalidParagraph();
        }
    }

    private static bool IsWordGeneratedCacheRun(XElement node, XNamespace ns)
    {
        if (node.Name == ns + "proofErr") return node.IsEmpty;
        if (node.Name == ns + "hyperlink")
            return RelationshipId(node) is null && node.Elements().All(child => child.Name == ns + "r" && IsWordGeneratedCacheRun(child, ns));
        return node.Name == ns + "r" && node.Elements().All(child => child.Name.Namespace == ns &&
            child.Name.LocalName is "rPr" or "t" or "tab" or "br" or "cr" or "noBreakHyphen" or "lastRenderedPageBreak" or "fldChar" or "instrText");
    }

    private static void AppendWordSpanResult(XElement paragraph, TextParagraph model, int start, int end,
        Action<string, Guid>? identity = null)
    {
        var fields = model.Fields.Where(field => TextFieldSpans.ContainsResult(field, start, end)).ToImmutableArray();
        var writer = new WordFieldWriter(identity ?? (static (_, _) => { }), model.Id, fields);
        writer.Prepare();
        ParagraphLink? previous = null;
        XElement current = paragraph;
        foreach (var (offset, run, link) in TextNavigation.Segments(model, [start, end]))
        {
            if (offset < start || offset >= end) continue;
            if (link != previous)
            {
                previous = link;
                current = paragraph;
                if (link is not null)
                {
                    if (link.Kind != TextLinkKind.Bookmark) throw InvalidParagraph();
                    identity?.Invoke(LinkKey(model.Id, model.Links.IndexOf(link)), link.Id);
                    current = new XElement(W + "hyperlink", new XAttribute(W + "anchor", link.Target),
                        link.ScreenTip is { } tip ? new XAttribute(W + "tooltip", tip) : null);
                    paragraph.Add(current);
                }
            }
            writer.Append(current, offset);
            current.Add(WriteProofedRun(run, model.Proofing));
        }
        writer.Append(paragraph, end);
    }
}
