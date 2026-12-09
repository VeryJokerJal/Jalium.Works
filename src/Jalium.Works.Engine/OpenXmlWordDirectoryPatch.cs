using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    internal static bool CanWriteWordDirectory(TextParagraph paragraph) =>
        paragraph.Fields is [var field] && field.Start == 0 && field.Length == paragraph.Text.Length &&
        field.Definition.Arguments.IsEmpty && field.ResultFields.IsEmpty && DirectoryOperation(field.Definition.Code) is ("INDEX" or "TOA") &&
        paragraph.Bookmarks.IsEmpty && paragraph.Links.All(link => link.Kind == TextLinkKind.Bookmark) &&
        WordBodySave.CanWriteRuns(paragraph.Runs);

    internal static bool IsWordDirectoryMark(TextField field) =>
        !field.Definition.HasResult && field.Length == 0 && field.Definition.Arguments.IsEmpty &&
        DirectoryOperation(field.Definition.Code) is "XE" or "TA" or "TC";

    private static string? DirectoryOperation(string code) =>
        TextFields.InstructionTokens(code).FirstOrDefault()?.ToUpperInvariant();

    private static bool CanRewriteWordDirectoryCache(XElement paragraph)
    {
        var ns = paragraph.Name.Namespace;
        var children = paragraph.Elements().Where(node => node.Name != ns + "pPr").ToArray();
        if (children.Any(node => node.Name != ns + "r" &&
            (node.Name != ns + "hyperlink" || node.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration &&
                attribute.Name != ns + "anchor" && attribute.Name != ns + "tooltip") ||
                node.Elements().Any(run => run.Name != ns + "r"))))
            return false;
        var runs = children.SelectMany(node => node.Name == ns + "r" ? [node] : node.Elements()).ToArray();
        var tokens = runs.SelectMany(run => run.Elements().Where(node => node.Name != ns + "rPr")).ToArray();
        var markers = tokens.Where(node => node.Name == ns + "fldChar").ToArray();
        return markers.Select(marker => Attr(marker, "fldCharType")).SequenceEqual(["begin", "separate", "end"]) &&
            markers.All(marker => marker.IsEmpty && marker.Attributes().All(attribute => attribute.IsNamespaceDeclaration ||
                attribute.Name.Namespace == ns && attribute.Name.LocalName is "fldCharType" or "fldLock" or "dirty")) &&
            DirectoryOperation(string.Concat(tokens.Where(node => node.Name == ns + "instrText").Select(node => node.Value))) is ("INDEX" or "TOA") &&
            tokens.All(node => node.Name.Namespace == ns && node.Name.LocalName is "t" or "tab" or "br" or "lastRenderedPageBreak" or "instrText" or "fldChar") &&
            runs.All(run => run.Attributes().All(attribute => IsWordRevisionId(attribute, ns)) &&
                (Child(run, "rPr") is not { } properties || CanRewriteWordRunProperties(properties)));
    }

    private sealed record NativeDirectoryMark(int Offset, string Code, XElement[] Runs);
    private sealed record NativeDirectoryRun(int Start, int End, XElement Run);
    private sealed record NativeDirectoryParagraph(string Text, List<NativeDirectoryMark> Marks, List<NativeDirectoryRun> Runs);

    private static NativeDirectoryParagraph? ReadNativeDirectoryMarks(XElement paragraph, IEnumerable<XElement>? fragment = null)
    {
        var ns = paragraph.Name.Namespace;
        var text = new StringBuilder();
        var marks = new List<NativeDirectoryMark>();
        var visible = new List<NativeDirectoryRun>();
        List<XElement>? field = null;
        var code = new StringBuilder();
        foreach (var node in fragment ?? paragraph.Elements())
        {
            if (node.Name.Namespace == ns && node.Name.LocalName is "pPr" or "bookmarkStart" or "bookmarkEnd" or "proofErr" && field is null)
                continue;
            if (node.Name != ns + "r") return null;
            var content = node.Elements().Where(child => child.Name != ns + "rPr").ToArray();
            if (content is [var marker] && marker.Name == ns + "fldChar")
            {
                if (Attr(marker, "fldCharType") == "begin" && field is null)
                {
                    field = [node];
                    code.Clear();
                }
                else if (Attr(marker, "fldCharType") == "end" && field is not null &&
                    DirectoryOperation(code.ToString()) is "XE" or "TA" or "TC")
                {
                    field.Add(node);
                    marks.Add(new(text.Length, code.ToString(), field.ToArray()));
                    field = null;
                }
                else return null;
                continue;
            }
            if (field is not null)
            {
                if (content.Any(child => child.Name != ns + "instrText")) return null;
                foreach (var instruction in content)
                {
                    if (instruction.Value.Length > TextFields.MaximumCodeLength - code.Length) return null;
                    code.Append(instruction.Value);
                }
                field.Add(node);
                continue;
            }

            int offset = text.Length;
            foreach (var child in content)
            {
                if (WordDirectoryText(child, ns) is not { } value) return null;
                text.Append(value);
            }
            if (text.Length > offset) visible.Add(new(offset, text.Length, node));
        }
        return field is null ? new(text.ToString(), marks, visible) : null;
    }

    private static string? WordDirectoryText(XElement child, XNamespace word)
    {
        if (child.Name.Namespace != word) return null;
        return child.Name.LocalName switch
        {
            "t" => child.Value,
            "tab" => "\t",
            "cr" => "\n",
            "br" => Attr(child, "type") switch
            {
                "page" => TextParagraphPagination.PageBreak.ToString(),
                "column" => TextColumnLayout.Break.ToString(),
                _ => "\n"
            },
            "lastRenderedPageBreak" => "",
            _ => null
        };
    }

    private static void PatchWordDirectoryParagraph(XElement paragraph, WordDirectoryParagraphChange change,
        Action<string, Guid> identity, Func<int> bookmarkNumber, CancellationToken token)
    {
        var old = change.Before;
        var current = change.After;
        var ns = paragraph.Name.Namespace;
        if (change.RebuildResult)
        {
            if (!CanRewriteWordDirectoryCache(paragraph)) throw InvalidParagraph();
            paragraph.Elements().Where(node => node.Name != ns + "pPr").Remove();
            AppendWordDirectoryResult(paragraph, current, identity);
            return;
        }
        var source = ReadNativeDirectoryMarks(paragraph);
        if (source is null || source.Text != old.Text || source.Marks.Count != old.Fields.Length ||
            !source.Marks.Select(mark => (mark.Offset, mark.Code)).SequenceEqual(old.Fields.Select(field => (field.Start, field.Definition.Code))))
            throw InvalidParagraph();

        var emitted = new Dictionary<int, List<XElement>>();
        foreach (var bookmark in current.Bookmarks.Where(mark => !old.Bookmarks.Contains(mark)))
        {
            token.ThrowIfCancellationRequested();
            string id = bookmarkNumber().ToString(CultureInfo.InvariantCulture);
            identity(BookmarkKey(current.Id, bookmark.Name), bookmark.Id);
            At(bookmark.Start).Add(new XElement(ns + "bookmarkStart", new XAttribute(ns + "id", id), new XAttribute(ns + "name", bookmark.Name)));
            At(bookmark.Start).Add(new XElement(ns + "bookmarkEnd", new XAttribute(ns + "id", id)));
        }
        if (!old.Fields.SequenceEqual(current.Fields))
        {
            var original = old.Fields.Zip(source.Marks).ToDictionary(pair => pair.First.Id);
            foreach (var mark in source.Marks)
                foreach (var run in mark.Runs) run.Remove();
            for (int index = 0; index < current.Fields.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var mark = current.Fields[index];
                string key = FieldKey(current.Id, index);
                identity(key, mark.Id);
                if (original.TryGetValue(mark.Id, out var pair) && pair.First.Definition == mark.Definition)
                    At(mark.Start).AddRange(pair.Second.Runs);
                else
                {
                    var raw = new XElement(W + "p");
                    var writer = new WordFieldWriter(static (_, _) => { }, current.Id, [mark]);
                    writer.Prepare();
                    writer.Append(raw, mark.Start);
                    At(mark.Start).AddRange(raw.Elements().Select(run => InWordNamespace(run, ns)));
                }
            }
        }

        foreach (var (offset, nodes) in emitted.OrderByDescending(pair => pair.Key))
        {
            token.ThrowIfCancellationRequested();
            InsertDirectoryAt(paragraph, source, offset, nodes);
        }

        List<XElement> At(int offset)
        {
            if (!emitted.TryGetValue(offset, out var nodes)) emitted.Add(offset, nodes = []);
            return nodes;
        }
    }

    private static void InsertDirectoryAt(XElement paragraph, NativeDirectoryParagraph source, int offset, List<XElement> nodes,
        XElement? boundary = null)
    {
        if (offset < 0 || offset > source.Text.Length) throw InvalidParagraph();
        var spot = source.Runs.FirstOrDefault(run => offset < run.End);
        if (spot is null)
        {
            if (boundary is null) paragraph.Add(nodes);
            else boundary.AddBeforeSelf(nodes);
            return;
        }
        if (offset == spot.Start) { spot.Run.AddBeforeSelf(nodes); return; }

        var ns = paragraph.Name.Namespace;
        int at = spot.Start;
        // Keep the original run and its formatting for earlier offsets when several marks split it.
        var tail = new XElement(spot.Run.Name, spot.Run.Attributes());
        if (Child(spot.Run, "rPr") is { } format) tail.Add(new XElement(format));
        foreach (var part in spot.Run.Elements().Where(node => node.Name != ns + "rPr").ToArray())
        {
            string visible = WordDirectoryText(part, ns)!;
            int next = at + visible.Length;
            if (offset <= at)
            {
                part.Remove();
                tail.Add(part);
            }
            else if (offset < next)
            {
                if (part.Name != ns + "t") throw InvalidParagraph();
                var remainder = new XElement(part) { Value = visible[(offset - at)..] };
                part.Value = visible[..(offset - at)];
                if (remainder.Value.Length > 0) remainder.SetAttributeValue(XNamespace.Xml + "space", "preserve");
                if (part.Value.Length > 0) part.SetAttributeValue(XNamespace.Xml + "space", "preserve");
                tail.Add(remainder);
            }
            at = next;
        }
        spot.Run.AddAfterSelf(nodes, tail);
    }

    private static void AppendWordDirectoryResult(XElement paragraph, TextParagraph value, Action<string, Guid> identity)
    {
        var ns = paragraph.Name.Namespace;
        var element = new XElement(W + "p");
        var writer = new WordFieldWriter(identity, value.Id, value.Fields);
        writer.Prepare();
        // Keep the directory's opening markers outside its first result hyperlink.
        writer.Append(element, 0);
        ParagraphLink? previous = null;
        XElement current = element;
        int offset = 0, links = 0;
        foreach (var segment in TextNavigation.Segments(value))
        {
            if (previous != segment.Link)
            {
                previous = segment.Link;
                current = element;
                if (previous is { } link)
                {
                    identity(LinkKey(value.Id, links++), link.Id);
                    current = new XElement(W + "hyperlink", new XAttribute(W + "anchor", link.Target),
                        link.ScreenTip is { } tip ? new XAttribute(W + "tooltip", tip) : null);
                    element.Add(current);
                }
            }
            writer.Append(current, segment.Offset);
            current.Add(WriteProofedRun(segment.Run, value.Proofing));
            offset = segment.Offset + segment.Run.Text.Length;
        }
        writer.Append(element, offset);
        paragraph.Add(InWordNamespace(element, ns).Elements());
    }
}
