using System.Collections.Immutable;
using System.Text;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static void RememberWordParagraph(Dictionary<XElement, Guid>? editable, XElement paragraph, Guid id)
    {
        editable?.Add(paragraph, id);
    }

    private static ImmutableDictionary<Guid, WordSourceParagraph> IndexWordParagraphs(XElement body,
        Dictionary<XElement, Guid> editable, ImmutableHashSet<string> characterStyles, CancellationToken token)
    {
        var positions = ImmutableDictionary.CreateBuilder<Guid, WordSourceParagraph>();
        int position = 0;
        foreach (var paragraph in body.Descendants(body.Name.Namespace + "p"))
        {
            token.ThrowIfCancellationRequested();
            if (editable.TryGetValue(paragraph, out Guid id))
            {
                var ns = paragraph.Name.Namespace;
                bool figureAnchor = ns == W && paragraph.Parent == body;
                bool knownStyles = paragraph.Elements(ns + "r").All(run =>
                    Attr(Child(Child(run, "rPr"), "rStyle"), "val") is not { } style || characterStyles.Contains(style));
                bool canPatchTypography = CanPatchWordParagraphTypography(paragraph);
                if (knownStyles)
                {
                    bool literal = ReadWordLiteralTextNodes(paragraph, null);
                    bool rewritable = paragraph.Parent == body && CanRewriteWordRuns(paragraph);
                    bool directoryCache = !literal && !rewritable && paragraph.Parent == body && CanRewriteWordDirectoryCache(paragraph);
                    bool directoryMarks = literal || rewritable || !directoryCache && ReadNativeDirectoryMarks(paragraph) is not null;
                    bool citations = !literal && !rewritable && CanPatchWordCitations(paragraph);
                    positions.Add(id, new(position, literal, rewritable, directoryMarks, directoryCache, citations, canPatchTypography)
                    {
                        CanAnchorFigure = figureAnchor,
                        CanPatchFigureText = !literal && figureAnchor && ReadWordLiteralTextNodes(paragraph, null, allowFigureRuns: true)
                    });
                }
                else positions.Add(id, new(position, false, false, false, false, CanPatchTypography: canPatchTypography)
                    { CanAnchorFigure = figureAnchor });
            }
            position++;
        }
        return positions.ToImmutable();
    }

    private static XElement[]? WordLiteralTextNodes(XElement paragraph)
    {
        var texts = new List<XElement>();
        return ReadWordLiteralTextNodes(paragraph, texts, allowFigureRuns: true) ? texts.ToArray() : null;
    }

    private static bool ReadWordLiteralTextNodes(XElement paragraph, List<XElement>? texts, bool allowFigureRuns = false)
    {
        var ns = paragraph.Name.Namespace;
        if (paragraph.Name != ns + "p") return false;
        bool first = true;
        foreach (var element in paragraph.Elements())
        {
            if (first && element.Name == ns + "pPr") { first = false; continue; }
            first = false;
            if (element.Name != ns + "r") return false;
            if (allowFigureRuns && element.Element(ns + "drawing") is { } drawing && FigureContent(drawing) is not null &&
                element.Elements().All(child => child == drawing || child.Name == ns + "rPr" && child.Element(ns + "rPrChange") is null))
                continue;
            bool opening = true;
            foreach (var text in element.Elements())
            {
                if (opening && text.Name == ns + "rPr" && text.Element(ns + "rPrChange") is null) { opening = false; continue; }
                opening = false;
                if (text.Name != ns + "t" || text.Nodes().Any(node => node is not XText) ||
                    text.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration && attribute.Name != XNamespace.Xml + "space")) return false;
                if (texts is not null && text.Value.Length != 0) texts.Add(text);
            }
        }
        return true;
    }

    private static WordSourceBodyBlock DescribeWordBodyBlock(XElement element, XNamespace ns, int paragraphs, bool last)
    {
        var properties = element.Element(ns + "pPr");
        bool removable = element.Name == ns + "p" && paragraphs == 1 &&
            element.Attributes().All(attribute => IsWordRevisionId(attribute, ns) ||
                attribute.Name.Namespace == Word14 && attribute.Name.LocalName is "paraId" or "textId") &&
            (properties is null || properties.DescendantsAndSelf().All(node => node.Name.Namespace == ns &&
                node.Name.LocalName is not ("sectPr" or "pPrChange" or "rPrChange") &&
                node.Attributes().All(attribute => attribute.IsNamespaceDeclaration || attribute.Name.Namespace == ns)));
        bool fieldContainer = WordFieldContainer(element, ns) is { } content && content.Elements().Count() == paragraphs;
        return new(paragraphs, removable, last && element.Name == ns + "sectPr", fieldContainer);
    }

    private static bool IsWordRevisionId(XAttribute attribute, XNamespace ns)
        => attribute.IsNamespaceDeclaration || attribute.Name.Namespace == ns &&
            attribute.Name.LocalName is "rsidR" or "rsidRPr" or "rsidRDefault" or "rsidP" or "rsidDel";

    private static bool CanRewriteWordRuns(XElement paragraph)
    {
        var ns = paragraph.Name.Namespace;
        int spelling = 0, grammar = 0;
        var elements = paragraph.Elements();
        if (elements.FirstOrDefault()?.Name == ns + "pPr") elements = elements.Skip(1);
        foreach (var element in elements)
        {
            if (element.Name == ns + "proofErr" && element.IsEmpty &&
                element.Attributes().Count(attribute => !attribute.IsNamespaceDeclaration) == 1)
            {
                switch ((string?)element.Attribute(ns + "type"))
                {
                    case "spellStart": spelling++; break;
                    case "spellEnd" when spelling > 0: spelling--; break;
                    case "gramStart": grammar++; break;
                    case "gramEnd" when grammar > 0: grammar--; break;
                    default: return false;
                }
                continue;
            }
            if (element.Name != ns + "r" || !element.Attributes().All(attribute => IsWordRevisionId(attribute, ns)))
                return false;
            var properties = element.Element(ns + "rPr");
            if (properties is not null && (properties != element.Elements().First() || !CanRewriteWordRunProperties(properties)))
                return false;
            foreach (var child in element.Elements().Where(child => child != properties))
            {
                if (child.Name == ns + "t" && child.Nodes().All(node => node is XText) &&
                    child.Attributes().All(attribute => attribute.IsNamespaceDeclaration || attribute.Name == XNamespace.Xml + "space"))
                    continue;
                if (!child.IsEmpty || child.Name.Namespace != ns) return false;
                if ((child.Name.LocalName is "tab" or "lastRenderedPageBreak") &&
                    child.Attributes().All(attribute => attribute.IsNamespaceDeclaration)) continue;
                if (child.Name == ns + "br" && child.Attributes().All(attribute => attribute.IsNamespaceDeclaration ||
                    attribute.Name == ns + "type" && attribute.Value is "textWrapping" or "page" or "column")) continue;
                return false;
            }
        }
        return spelling == 0 && grammar == 0;
    }

    private static bool CanRewriteWordRunProperties(XElement properties)
    {
        if (properties.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration)) return false;
        if (!properties.HasElements) return true;
        var equivalents = InWordNamespace(WriteWordRunFormat(ReadWordRunFormat(properties)), properties.Name.Namespace);
        var seen = new HashSet<XName>();
        foreach (var property in properties.Elements())
        {
            if (!seen.Add(property.Name) || equivalents.Element(property.Name) is not { } copy ||
                !XNode.DeepEquals(property, copy) && !(property.Name.LocalName is "b" or "i" or "snapToGrid" &&
                    property.IsEmpty && property.Attributes().All(attribute => attribute.IsNamespaceDeclaration ||
                        attribute.Name == property.Name.Namespace + "val" && attribute.Value is "0" or "1" or "true" or "false" or "on" or "off")))
                return false;
        }
        return true;
    }

    internal static (byte[] Bytes, WordPackageLayout? Layout) PatchWordBody(byte[] bytes, WordBodySave edit,
        WordPackageLayout layout, DocumentFormat format, CancellationToken token)
    {
        bool bodyChanged = !edit.Paragraphs.IsEmpty || !edit.RunChanges.IsEmpty || !edit.DirectoryChanges.IsEmpty || !edit.Typography.IsEmpty ||
            !edit.Citations.IsEmpty || !edit.FigureAppends.IsEmpty || edit.Structure is not null || edit.Spans is { } spanPlan &&
                (spanPlan.Paragraphs.Count > 0 || !spanPlan.Before.SequenceEqual(spanPlan.After));
        if (!bodyChanged && edit.Bibliography is null && edit.Settings is null && edit.ChartEdits.IsEmpty) return (bytes, null);
        using var package = new PackageReader(bytes, token);
        if (package.HasPackageSignatures || package.IdentityPart is not null && !package.IdentityIsReadable)
            throw new InvalidDataException("原生 Word 包的签名或标识无法在正文编辑后保留。");
        string part = package.Related("", "officeDocument") ?? throw new InvalidDataException("Word 包缺少主文档关系。");
        if (WordPackageFormat.Identify(package.ContentTypeOf(part)) != format)
            throw new InvalidDataException("Word 包类型已变化。");
        var root = package.Xml(part, mainDocument: true);
        var body = root.Element(root.Name.Namespace + "body") ??
            throw new InvalidDataException("Word 包缺少原生正文。");
        var paragraphs = body.Descendants(body.Name.Namespace + "p").ToArray();
        foreach (var change in edit.Paragraphs)
        {
            token.ThrowIfCancellationRequested();
            if ((uint)change.Position >= paragraphs.Length || WordLiteralTextNodes(paragraphs[change.Position]) is not { } text)
                throw InvalidParagraph();
            PatchWordParagraph(paragraphs[change.Position], text, change, token);
        }
        foreach (var change in edit.RunChanges)
        {
            token.ThrowIfCancellationRequested();
            if ((uint)change.Position >= paragraphs.Length || paragraphs[change.Position].Parent != body ||
                !CanRewriteWordRuns(paragraphs[change.Position])) throw InvalidParagraph();
            var paragraph = paragraphs[change.Position];
            var ns = paragraph.Name.Namespace;
            paragraph.Elements().Where(child => child.Name == ns + "r" || child.Name == ns + "proofErr").Remove();
            paragraph.Add(change.Paragraph.Runs.Select(run => InWordNamespace(WriteProofedRun(run, change.Paragraph.Proofing), ns)));
        }
        foreach (var change in edit.Typography)
        {
            token.ThrowIfCancellationRequested();
            if ((uint)change.Position >= paragraphs.Length) throw InvalidParagraph();
            PatchWordParagraphTypography(paragraphs[change.Position], change);
        }
        var parts = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
        var binaries = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var binaryEdits = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        if (bodyChanged) parts.Add(part, root);
        if (edit.Bibliography is { } bibliography) PatchWordBibliographyStore(package, part, root.Name.Namespace, parts, bibliography);
        if (edit.Settings is { } settings) PatchWordEditingSettings(package, part, root.Name.Namespace, parts, settings);
        foreach (var chart in edit.ChartEdits.Values)
        {
            token.ThrowIfCancellationRequested();
            PatchOfficeChart(package, chart, parts, binaryEdits);
        }
        string identities = PreservePackageIdentityScope(package, parts, "jalium/word-identities");
        var identityMap = PackageXml(package, parts, identities);
        Dictionary<string, XElement>? keys = null;
        HashSet<int>? usedBookmarks = null, usedControls = null;
        int nextBookmark = 0, nextControl = -1;
        foreach (var change in edit.DirectoryChanges)
        {
            token.ThrowIfCancellationRequested();
            if ((uint)change.Position >= paragraphs.Length) throw InvalidParagraph();
            PatchWordDirectoryParagraph(paragraphs[change.Position], change, Identify, BookmarkNumber, token);
        }
        foreach (var change in edit.Citations)
        {
            token.ThrowIfCancellationRequested();
            if ((uint)change.Position >= paragraphs.Length) throw InvalidParagraph();
            PatchWordCitations(paragraphs[change.Position], change, Identify, ControlNumber);
        }
        if (edit.Spans is { } spans)
            PatchWordFieldSpans(body, paragraphs, spans, Identify, BookmarkNumber, token);
        WordPackageLayout? saved = null;
        var chartSources = layout.ChartSources;
        if (edit.Structure is not null || !edit.RunChanges.IsEmpty || !edit.DirectoryChanges.IsEmpty ||
            !edit.Citations.IsEmpty || !edit.FigureAppends.IsEmpty || edit.Spans?.Paragraphs.Count > 0)
        {
            var editable = new Dictionary<XElement, Guid>(layout.TextParagraphs.Count, ReferenceEqualityComparer.Instance);
            foreach (var (id, source) in layout.TextParagraphs) editable.Add(paragraphs[source.Position], id);
            if (edit.Structure is { } structure)
            {
                RewriteWordBody(body, structure, editable, Identify, edit.Spans, token);
                identityMap.Elements(Id + "object").Where(element => Attr(element, "key") is { } key &&
                    key.StartsWith("paragraph:", StringComparison.Ordinal) && int.TryParse(key.AsSpan("paragraph:".Length), out _)).Remove();
                for (int i = 0; i < structure.ParagraphIds.Length; i++)
                    identityMap.Add(new XElement(Id + "object", new XAttribute("key", $"paragraph:{i}"), new XAttribute("id", structure.ParagraphIds[i])));
            }
            if (!edit.FigureAppends.IsEmpty)
            {
                if (body.Name != W + "body" || !layout.CanAppendFigures) throw InvalidParagraph();
                var byId = editable.ToDictionary(pair => pair.Value, pair => pair.Key);
                var used = WordDrawingIds(package, part, root);
                int nextId = 500_001;
                var addedCharts = chartSources.ToBuilder();
                var writer = new WordFigureWriter(Identify, (_, id, chart) =>
                    {
                        string relationship = AppendOfficeChart(package, part, "word", id, chart, parts, binaries, out var source);
                        addedCharts.Add(id, source);
                        return relationship;
                    },
                    () =>
                    {
                        while (!used.Add(nextId)) nextId++;
                        return nextId++;
                    });
                foreach (var append in edit.FigureAppends)
                {
                    token.ThrowIfCancellationRequested();
                    if (!byId.TryGetValue(append.Figure.AnchorParagraphId, out var destination) || destination.Parent != body ||
                        destination.Name != W + "p") throw InvalidParagraph();
                    destination.Add(writer.WriteAt(append.Figure, append.Index));
                }
                chartSources = addedCharts.ToImmutable();
            }
            var elements = body.Elements().ToArray();
            var counts = edit.Structure?.SavedParagraphCounts;
            if (elements.Length != (counts?.Length ?? layout.Body.Length)) throw InvalidParagraph();
            var blocks = ImmutableArray.CreateBuilder<WordSourceBodyBlock>(elements.Length);
            for (int i = 0; i < elements.Length; i++)
                blocks.Add(DescribeWordBodyBlock(elements[i], body.Name.Namespace, counts?[i] ?? layout.Body[i].ParagraphCount, i == elements.Length - 1));
            saved = layout with
            {
                TextParagraphs = IndexWordParagraphs(body, editable, layout.CharacterStyles, token),
                Body = blocks.MoveToImmutable(),
                ChartSources = chartSources
            };
        }
        return (WritePatchedPackage(bytes, parts, new HashSet<string>(StringComparer.OrdinalIgnoreCase), token,
            binaryEdits: binaryEdits, binaryAdditions: binaries), saved);

        void Identify(string key, Guid id)
        {
            keys ??= identityMap.Elements(Id + "object").Where(node => Attr(node, "key") is not null)
                .ToDictionary(node => Attr(node, "key")!, StringComparer.Ordinal);
            if (keys.TryGetValue(key, out var previous)) previous.SetAttributeValue("id", id);
            else
            {
                var entry = new XElement(Id + "object", new XAttribute("key", key), new XAttribute("id", id));
                identityMap.Add(entry);
                keys.Add(key, entry);
            }
        }

        int ControlNumber()
        {
            var ns = body.Name.Namespace;
            usedControls ??= body.Descendants(ns + "sdtPr").Select(node => Integer(Attr(node.Element(ns + "id"), "val"), 0)).ToHashSet();
            while (!usedControls.Add(nextControl)) nextControl--;
            return nextControl--;
        }

        int BookmarkNumber()
        {
            usedBookmarks ??= body.Descendants(body.Name.Namespace + "bookmarkStart")
                .Select(node => Integer(Attr(node, "id"), -1)).ToHashSet();
            while (!usedBookmarks.Add(nextBookmark)) nextBookmark++;
            return nextBookmark++;
        }
    }

    private static HashSet<int> WordDrawingIds(PackageReader package, string mainPart, XElement main)
    {
        var storyParts = new[] { "header", "footer", "footnotes", "endnotes", "comments" }
            .SelectMany(type => package.RelatedParts(mainPart, type)).Distinct(StringComparer.OrdinalIgnoreCase);
        return storyParts.Select(path => package.TryXml(path)).OfType<XElement>().Prepend(main).SelectMany(root => root.Descendants())
            .Where(node => node.Name == WordDrawing + "docPr" || node.Name.LocalName == "cNvPr")
            .Select(node => Integer(Attr(node, "id"), 0)).ToHashSet();
    }

    private static void RewriteWordBody(XElement body, WordBodyStructureSave structure,
        Dictionary<XElement, Guid> editable, Action<string, Guid> identity, WordFieldSpanSave? spans, CancellationToken token)
    {
        var original = body.Elements().ToArray();
        var containers = new Dictionary<int, XElement[]>();
        foreach (var insertion in structure.Insertions)
        {
            token.ThrowIfCancellationRequested();
            var model = insertion.Paragraph;
            var style = insertion.Style is { } name ? StyleProperty("pStyle", name) : null;
            var numbering = insertion.NativeListId is { } list ? WordNumberingWriter.WriteNumbering(list, model.Numbering?.Level) : null;
            var properties = WriteWordParagraphProperties(model, style, numbering);
            var paragraph = InWordNamespace(new XElement(W + "p", properties.HasElements ? properties : null), body.Name.Namespace);
            if (CanWriteWordDirectory(model)) AppendWordDirectoryResult(paragraph, model, identity);
            else if (spans?.CanInsert(model) == true)
            {
                var result = new XElement(W + "p");
                AppendWordSpanResult(result, model, 0, model.Text.Length, identity);
                paragraph.Add(InWordNamespace(result, body.Name.Namespace).Elements());
            }
            else paragraph.Add(model.Runs.Select(run => InWordNamespace(WriteProofedRun(run, model.Proofing), body.Name.Namespace)));
            if (insertion.WrappedOffset is { } offset) Wrapped(insertion.BeforeBlock, offset).AddBeforeSelf(paragraph);
            else if (insertion.BeforeBlock == original.Length) body.Add(paragraph);
            else original[insertion.BeforeBlock].AddBeforeSelf(paragraph);
            editable.Add(paragraph, model.Id);
        }
        foreach (int index in structure.Removals)
        {
            token.ThrowIfCancellationRequested();
            if (original[index].Name != body.Name.Namespace + "p") throw InvalidParagraph();
            original[index].Remove();
        }
        foreach (var removal in structure.WrappedRemovals)
        {
            token.ThrowIfCancellationRequested();
            Wrapped(removal.Block, removal.Paragraph).Remove();
        }

        XElement Wrapped(int index, int offset)
        {
            if (!containers.TryGetValue(index, out var paragraphs))
            {
                var content = WordFieldContainer(original[index], body.Name.Namespace) ?? throw InvalidParagraph();
                containers.Add(index, paragraphs = content.Elements().ToArray());
            }
            return (uint)offset < paragraphs.Length ? paragraphs[offset] : throw InvalidParagraph();
        }
    }

    private static void PatchWordParagraph(XElement paragraph, XElement[] texts, WordParagraphTextChange change, CancellationToken token)
    {
        if (change.Before.IsEmpty)
        {
            if (texts.Length != 0) throw InvalidParagraph();
            foreach (var group in change.After)
            {
                token.ThrowIfCancellationRequested();
                paragraph.Add(WriteWordLiteralRun(group, paragraph.Name.Namespace));
            }
            return;
        }
        var formats = texts.Select(text => ReadWordRunFormat(Child(text.Parent!, "rPr"))).ToArray();
        int index = 0;
        for (int groupIndex = 0; groupIndex < change.Before.Length; groupIndex++)
        {
            token.ThrowIfCancellationRequested();
            var group = change.Before[groupIndex];
            int first = index;
            var content = new StringBuilder();
            for (; index < texts.Length && formats[index] == group.Format; index++) content.Append(texts[index].Value);
            if (first == index || group.Text != content.ToString()) throw InvalidParagraph();
            string updated = change.After.IsEmpty ? "" : change.After[groupIndex].Text;
            if (updated != group.Text) ReplacePackageTextRuns(texts.AsSpan(first, index - first), group.Text, updated, preserveXmlSpace: true);
        }
        if (index != texts.Length) throw InvalidParagraph();
    }

    private static XElement WriteWordLiteralRun(WordTextGroup group, XNamespace target)
        => InWordNamespace(WriteRun(new(group.Text, group.Format)), target);

    private static XElement InWordNamespace(XElement root, XNamespace target)
    {
        if (target == W) return root;
        foreach (var element in root.DescendantsAndSelf())
        {
            if (element.Name.Namespace == W) element.Name = target + element.Name.LocalName;
            foreach (var attribute in element.Attributes().Where(item => item.Name.Namespace == W).ToArray())
            {
                element.SetAttributeValue(target + attribute.Name.LocalName, attribute.Value);
                attribute.Remove();
            }
        }
        return root;
    }

    private static void ReplacePackageTextRuns(ReadOnlySpan<XElement> texts, string before, string after, bool preserveXmlSpace = false)
    {
        // Leave the common prefix and suffix in their original runs with the original formatting XML.
        int begin = 0, tail = 0, shortest = Math.Min(before.Length, after.Length);
        while (begin < shortest && before[begin] == after[begin]) begin++;
        if (begin > 0 && begin < before.Length && char.IsLowSurrogate(before[begin])) begin--;
        while (tail < shortest - begin && before[^(tail + 1)] == after[^(tail + 1)]) tail++;
        if (tail > 0 && char.IsLowSurrogate(before[^tail])) tail--;
        int end = before.Length - tail;
        string insert = after[begin..(after.Length - tail)];
        int offset = 0;
        for (int index = 0; index < texts.Length; index++)
        {
            var text = texts[index];
            string old = text.Value;
            int next = offset + old.Length;
            bool startsHere = begin >= offset && (begin < next || index == texts.Length - 1);
            if (startsHere || next > begin && offset < end)
            {
                string leading = old[..Math.Clamp(begin - offset, 0, old.Length)];
                string trailing = old[Math.Clamp(end - offset, 0, old.Length)..];
                string value = leading + (startsHere ? insert : "") + trailing;
                if (value != old)
                {
                    text.Value = value;
                    if (preserveXmlSpace && value.Length != 0 && (char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1])))
                        text.SetAttributeValue(XNamespace.Xml + "space", "preserve");
                }
            }
            offset = next;
        }
    }

    private static InvalidDataException InvalidParagraph() => new("原生 Word 段落与保存预览不一致。");
}
