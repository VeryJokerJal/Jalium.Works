using System.Collections.Immutable;
using System.Text;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static void RememberWordParagraph(Dictionary<XElement, Guid>? editable, XElement paragraph, Guid id)
    {
        if (editable is not null && WordLiteralTextNodes(paragraph) is not null) editable.Add(paragraph, id);
    }

    private static WordPackageLayout IndexWordParagraphs(XElement body, Dictionary<XElement, Guid> editable, CancellationToken token)
    {
        var positions = ImmutableDictionary.CreateBuilder<Guid, int>();
        int position = 0;
        foreach (var paragraph in body.Descendants(body.Name.Namespace + "p"))
        {
            token.ThrowIfCancellationRequested();
            if (editable.TryGetValue(paragraph, out Guid id)) positions.Add(id, position);
            position++;
        }
        return new(positions.ToImmutable());
    }

    private static XElement[]? WordLiteralTextNodes(XElement paragraph)
    {
        var ns = paragraph.Name.Namespace;
        if (paragraph.Name != ns + "p") return null;
        var texts = new List<XElement>();
        bool first = true;
        foreach (var element in paragraph.Elements())
        {
            if (first && element.Name == ns + "pPr") { first = false; continue; }
            first = false;
            if (element.Name != ns + "r") return null;
            bool opening = true;
            foreach (var text in element.Elements())
            {
                if (opening && text.Name == ns + "rPr" && text.Element(ns + "rPrChange") is null) { opening = false; continue; }
                opening = false;
                if (text.Name != ns + "t" || text.Nodes().Any(node => node is not XText) ||
                    text.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration && attribute.Name != XNamespace.Xml + "space")) return null;
                if (text.Value.Length != 0) texts.Add(text);
            }
        }
        return texts.ToArray();
    }

    internal static byte[] PatchWordBody(byte[] bytes, WordBodySave edit, DocumentFormat format, CancellationToken token)
    {
        if (edit.Paragraphs.IsEmpty) return bytes;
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
        var parts = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase) { [part] = root };
        PreservePackageIdentityScope(package, parts, "jalium/word-identities");
        return WritePatchedPackage(bytes, parts, new HashSet<string>(StringComparer.OrdinalIgnoreCase), token);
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
            if (updated != group.Text) ReplaceWordText(texts.AsSpan(first, index - first), group.Text, updated);
        }
        if (index != texts.Length) throw InvalidParagraph();
    }

    private static XElement WriteWordLiteralRun(WordTextGroup group, XNamespace target)
    {
        var run = WriteRun(new(group.Text, group.Format));
        if (target == W) return run;
        foreach (var element in run.DescendantsAndSelf())
        {
            if (element.Name.Namespace == W) element.Name = target + element.Name.LocalName;
            foreach (var attribute in element.Attributes().Where(item => item.Name.Namespace == W).ToArray())
            {
                element.SetAttributeValue(target + attribute.Name.LocalName, attribute.Value);
                attribute.Remove();
            }
        }
        return run;
    }

    private static void ReplaceWordText(ReadOnlySpan<XElement> texts, string before, string after)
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
                    if (value.Length != 0 && (char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1])))
                        text.SetAttributeValue(XNamespace.Xml + "space", "preserve");
                }
            }
            offset = next;
        }
    }

    private static InvalidDataException InvalidParagraph() => new("原生 Word 段落与保存预览不一致。");
}
