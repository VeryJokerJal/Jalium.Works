using System.Buffers;
using System.Text;

namespace Jalium.Works.Output;

internal sealed partial class NativePdfStructure
{
    private const int TaggedPdfByteLimit = 256 * 1024 * 1024;
    private const int TaggedObjectLimit = 262_144;
    private const int TaggedDecodedByteLimit = 128 * 1024 * 1024;

    internal static byte[] WriteTaggedWord(ReadOnlyMemory<byte> input, PdfWordTagPlan plan, string title,
        string language, byte[] metadata, CancellationToken token)
    {
        if (input.Length is < 20 or > TaggedPdfByteLimit) throw Invalid();
        var (index, marker) = ReadTail(input.Span);
        if (!input.Span[index..marker].StartsWith("xref"u8)) throw Invalid();
        var source = new NativePdfStructure(input, token, TaggedObjectLimit, maximumSteps: 8_000_000);
        _ = source.Read();
        var trailer = source._trailer!;
        if (trailer.Keys.Any(key => key is not ("Size" or "Root" or "Info")) ||
            source._entries.Values.Any(entry => entry.InUse && entry.Generation != 0))
            throw Invalid();
        var catalog = source.GetPageObject(source.ReadReference(Required(trailer, "Root")));
        if (catalog.Keys.Any(key => key is not ("Type" or "Pages" or "Names" or "Outlines")) ||
            catalog.TryGetValue("Names", out var names) && source.ReadDictionary(names).Keys.Any(key => key != "Dests"))
            throw Invalid();
        return new TaggedWordObjects(source, plan, token).Write(title, language, metadata, catalog);
    }

    private sealed class TaggedWordObjects(NativePdfStructure source, PdfWordTagPlan plan, CancellationToken token)
    {
        private static readonly HashSet<string> PageReplacementKeys = new(StringComparer.Ordinal) { "Contents", "StructParents", "Tabs" };
        private static readonly HashSet<string> FormReplacementKeys = new(StringComparer.Ordinal) { "Length", "DL", "Filter", "DecodeParms" };
        private static readonly HashSet<string> InfoReplacementKeys = new(StringComparer.Ordinal) { "Title", "Producer" };
        private static readonly HashSet<string> LinkReplacementKeys = new(StringComparer.Ordinal) { "Contents" };
        private readonly Dictionary<PdfTagNode, Tag> _nodes = [];
        private readonly List<ParentEntry> _parents = [];
        private readonly HashSet<int> _written = [];
        private readonly HashSet<int> _pageContentStreams = [];
        private readonly ArrayBufferWriter<byte> _dictionary = new();
        private NativePdfObjects _writer = null!;
        private int _lastId;

        internal byte[] Write(string title, string language, byte[] metadata, Dictionary<string, NativePdfValueRange> catalog)
        {
            using var output = new MemoryStream();
            _writer = new(output, token, TaggedPdfByteLimit);
            var trailer = source._trailer!;
            int size = source.ReadInteger(Required(trailer, "Size"));
            for (int index = 1; index < size; index++) Reserve();
            int root = source.ReadReference(Required(trailer, "Root")).Object;
            int structure = Reserve(), parentTree = Reserve(), xmp = Reserve(), preferences = Reserve();
            int document = Bind(plan.Document, structure).Id;
            _writer.Begin();

            for (int index = 0; index < source._pageReferences.Count; index++)
                WritePage(source._pageReferences[index], plan.Fragments(index + 1), plan.Links(index + 1));
            int forms = _parents.Count(parent => parent.IsForm);
            if (forms == 0 || forms != _nodes.Keys.Sum(node => node.FragmentCount) ||
                _parents.Count - forms != _nodes.Keys.Sum(node => node.AnnotationCount))
                throw PdfWordTagWriter.MissingFragments();

            WriteStructureNodes();
            var numbers = new StringBuilder("<< /Nums [");
            for (int key = 0; key < _parents.Count; key++)
            {
                var parent = _parents[key];
                numbers.Append(key).Append(' ');
                if (parent.IsForm) numbers.Append('[');
                numbers.Append(parent.Id).Append(" 0 R");
                if (parent.IsForm) numbers.Append(']');
                numbers.Append(' ');
            }
            _writer.Object(parentTree, numbers.Append("] >>").ToString());
            _writer.Object(structure,
                $"<< /Type /StructTreeRoot /K {document} 0 R /ParentTree {parentTree} 0 R /ParentTreeNextKey {_parents.Count} >>");
            _writer.RawObject(xmp, Encoding.ASCII.GetBytes($"<< /Type /Metadata /Subtype /XML /Length {metadata.Length} >>"), metadata, stream: true);
            _writer.Object(preferences, "<< /DisplayDocTitle true >>");
            WriteDictionary(root, catalog, excluded: null,
                $" /Lang {NativePdfSyntax.UnicodeString(language)} /ViewerPreferences {preferences} 0 R " +
                $"/MarkInfo << /Marked true >> /StructTreeRoot {structure} 0 R /Metadata {xmp} 0 R");
            int info = WriteInformation(title, trailer);
            foreach (var entry in source._entries.Values.Where(entry => entry.InUse && !_written.Contains(entry.Number)))
                CopyOriginal(entry);
            _writer.Finish(root, info, allowFreeEntries: true);
            return output.ToArray();
        }

        private int WriteInformation(string title, Dictionary<string, NativePdfValueRange> trailer)
        {
            int info;
            Dictionary<string, NativePdfValueRange> fields;
            if (trailer.TryGetValue("Info", out var value))
            {
                var reference = source.ReadReference(value);
                var node = source.ReadObject(reference);
                if (node.Stream is not null) throw Invalid();
                info = reference.Object;
                fields = node.Fields;
            }
            else
            {
                info = Reserve();
                fields = new(StringComparer.Ordinal);
            }
            WriteDictionary(info, fields, InfoReplacementKeys,
                $" /Title {NativePdfSyntax.UnicodeString(title)} /Producer ({PdfWordTagWriter.Producer})");
            return info;
        }

        private void WritePage(NativePdfReference page, IReadOnlyList<PdfTagNode> fragments, IReadOnlyList<PdfTagNode> links)
        {
            token.ThrowIfCancellationRequested();
            var fields = source.GetPageObject(page);
            if (fields.TryGetValue("Annots", out var annotations)) WriteLinks(page, annotations, links);
            else if (links.Count != 0) throw PdfWordTagWriter.MissingFragments();
            var forms = PageXObjects(fields);
            var content = new StringBuilder("/Artifact BMC\n");
            List<NativePdfReference> streams = fields.TryGetValue("Contents", out var contentValue) ? ReadContentReferences(contentValue) : [];
            int fragmentIndex = 0;
            foreach (var stream in streams)
            {
                if (!_pageContentStreams.Add(stream.Object)) throw PdfWordTagWriter.MissingFragments();
                var data = source.ReadObject(stream);
                if (data.Stream is not { } payload) throw Invalid();
                using var decoded = source.ReadStructuralStream(data.Fields, payload, maximumDecodedBytes: TaggedDecodedByteLimit);
                using var lines = new StringReader(Encoding.Latin1.GetString(decoded.GetBuffer(), 0, (int)decoded.Length));
                while (lines.ReadLine() is { } line)
                {
                    source._budget.Read();
                    if (ReadInvokedForm(line, forms) is { } form)
                    {
                        if (fragmentIndex >= fragments.Count) throw PdfWordTagWriter.MissingFragments();
                        WriteMarkedForm(form.Reference, form.Fields, form.Stream, page, fragments[fragmentIndex++]);
                        content.Append("EMC\n").Append(line).Append("\n/Artifact BMC\n");
                    }
                    else content.Append(line).Append('\n');
                }
            }
            if (fragmentIndex != fragments.Count) throw PdfWordTagWriter.MissingFragments();
            int contents = streams.Count == 1 ? streams[0].Object : Reserve();
            MarkWritten(contents);
            _writer.Stream(contents, ReadOnlySpan<byte>.Empty, Encoding.Latin1.GetBytes(content.Append("EMC\n").ToString()));
            // The producer's page StructParents values are placeholders. Only the marked Forms own MCIDs.
            WriteDictionary(page.Object, fields, PageReplacementKeys, $" /Contents {contents} 0 R /Tabs /S");
        }

        private (NativePdfReference Reference, Dictionary<string, NativePdfValueRange> Fields, NativePdfValueRange? Stream)?
            ReadInvokedForm(string line, Dictionary<string, NativePdfValueRange> forms)
        {
            var invocation = line.AsSpan().Trim();
            if (invocation.Length <= 4 || invocation[0] != '/' || !invocation.EndsWith(" Do", StringComparison.Ordinal) ||
                !forms.TryGetValue(invocation[1..^3].ToString(), out var value))
                return null;
            var reference = source.ReadReference(value);
            var definition = source.ReadObject(reference);
            return definition.Fields.TryGetValue("Subtype", out var subtype) && source.ReadName(subtype) == "Form"
                ? (reference, definition.Fields, definition.Stream) : null;
        }

        private void WriteLinks(NativePdfReference page, NativePdfValueRange value, IReadOnlyList<PdfTagNode> links)
        {
            var cursor = source.CursorFor(value);
            bool indirect = cursor.Next != '[';
            if (indirect) cursor = source.OpenEntry(source.GetEntry(source.ReadReference(value)));
            cursor.OpenArray();
            foreach (var node in links)
            {
                token.ThrowIfCancellationRequested();
                if (cursor.Next == ']' || node.LinkName is not { } name) throw PdfWordTagWriter.MissingFragments();
                var reference = cursor.ReadReference();
                var annotation = source.ReadObject(reference);
                var fields = annotation.Fields;
                if (annotation.Stream is not null ||
                    fields.Keys.Any(key => key is not ("Type" or "Subtype" or "Rect" or "QuadPoints" or "Border" or "P" or "Contents" or "Dest" or "A")) ||
                    source.ReadName(Required(fields, "Type")) != "Annot" ||
                    source.ReadName(Required(fields, "Subtype")) != "Link" ||
                    source.ReadReference(Required(fields, "P")) != page ||
                    fields.ContainsKey("Dest") == fields.ContainsKey("A"))
                    throw Invalid();
                if (fields.TryGetValue("A", out var action))
                {
                    var uri = source.ReadDictionary(action);
                    if (uri.Count != 2 || !uri.ContainsKey("URI") || source.ReadName(Required(uri, "S")) != "URI")
                        throw Invalid();
                }

                int key = _parents.Count;
                var tag = _nodes[node];
                tag.Annotations.Add((page.Object, reference.Object));
                _parents.Add(new(tag.Id, IsForm: false));
                WriteDictionary(reference.Object, fields, LinkReplacementKeys,
                    $" /Contents {NativePdfSyntax.UnicodeString(name)} /StructParent {key}");
            }
            if (!cursor.TryCloseArray())
                throw PdfWordTagWriter.MissingFragments();
            if (indirect) cursor.ExpectKeyword("endobj"u8);
            if (!cursor.AtEnd) throw Invalid();
        }

        private Dictionary<string, NativePdfValueRange> PageXObjects(Dictionary<string, NativePdfValueRange> page)
        {
            while (!page.ContainsKey("Resources"))
            {
                if (!page.TryGetValue("Parent", out var parent)) return new(StringComparer.Ordinal);
                page = source.GetPageObject(source.ReadReference(parent));
            }
            var resources = source.ReadDictionary(page["Resources"]);
            return resources.TryGetValue("XObject", out var objects) ? source.ReadDictionary(objects) : new(StringComparer.Ordinal);
        }

        private List<NativePdfReference> ReadContentReferences(NativePdfValueRange value)
        {
            var cursor = source.CursorFor(value);
            bool indirect = cursor.Next != '[';
            if (indirect)
            {
                var reference = source.ReadReference(value);
                cursor = source.OpenEntry(source.GetEntry(reference));
                if (cursor.AtDictionary) return [reference];
            }
            var references = new List<NativePdfReference>();
            cursor.OpenArray();
            while (!cursor.TryCloseArray()) references.Add(cursor.ReadReference());
            if (indirect) cursor.ExpectKeyword("endobj"u8);
            return cursor.AtEnd ? references : throw Invalid();
        }

        private void WriteMarkedForm(NativePdfReference form, Dictionary<string, NativePdfValueRange> fields,
            NativePdfValueRange? stream, NativePdfReference page, PdfTagNode node)
        {
            if (stream is not { } payload || fields.ContainsKey("StructParents") || fields.ContainsKey("StructParent"))
                throw PdfWordTagWriter.MissingFragments();
            MarkWritten(form.Object);
            using var decoded = source.ReadStructuralStream(fields, payload, maximumDecodedBytes: TaggedDecodedByteLimit);
            byte[] prefix = Encoding.ASCII.GetBytes(node.RenderedRole + " << /MCID 0 >> BDC\n");
            ReadOnlySpan<byte> suffix = "\nEMC\n"u8;
            int length = (int)decoded.Length;
            var bytes = GC.AllocateUninitializedArray<byte>(prefix.Length + length + suffix.Length);
            prefix.CopyTo(bytes, 0);
            decoded.GetBuffer().AsSpan(0, length).CopyTo(bytes.AsSpan(prefix.Length));
            suffix.CopyTo(bytes.AsSpan(prefix.Length + length));

            int key = _parents.Count;
            var tag = _nodes[node];
            tag.Forms.Add((page.Object, form.Object));
            _parents.Add(new(tag.Id, IsForm: true));
            _dictionary.Clear();
            AppendFields(fields, FormReplacementKeys);
            Ascii($" /StructParents {key}");
            _writer.Stream(form.Object, _dictionary.WrittenSpan, bytes);
        }

        private Tag Bind(PdfTagNode node, int parent)
        {
            token.ThrowIfCancellationRequested();
            var tag = new Tag(Reserve(), parent);
            _nodes.Add(node, tag);
            foreach (var child in node.Children)
                if (child.HasContent) tag.Children.Add(Bind(child, tag.Id).Id);
            return tag;
        }

        private void WriteStructureNodes()
        {
            foreach (var (node, tag) in _nodes)
            {
                var body = new StringBuilder("<< /Type /StructElem /S ").Append(node.RenderedRole).Append(" /P ").Append(tag.Parent).Append(" 0 R");
                if (node.AlternateText is { } alt) body.Append(" /Alt ").Append(NativePdfSyntax.UnicodeString(alt));
                if (node.Role == "/TH" || node.ColumnSpan > 1 || node.RowSpan > 1)
                {
                    body.Append(" /A << /O /Table");
                    if (node.Role == "/TH") body.Append(" /Scope /Column");
                    if (node.ColumnSpan > 1) body.Append(" /ColSpan ").Append(node.ColumnSpan);
                    if (node.RowSpan > 1) body.Append(" /RowSpan ").Append(node.RowSpan);
                    body.Append(" >>");
                }
                if (node.ListNumbering is { } numbering)
                    body.Append(" /A << /O /List /ListNumbering ").Append(numbering).Append(" >>");
                body.Append(" /K [");
                foreach (int child in tag.Children) body.Append(child).Append(" 0 R ");
                foreach (var (page, form) in tag.Forms)
                    body.Append("<< /Type /MCR /Pg ").Append(page).Append(" 0 R /Stm ").Append(form).Append(" 0 R /MCID 0 >> ");
                foreach (var (page, annotation) in tag.Annotations)
                    body.Append("<< /Type /OBJR /Pg ").Append(page).Append(" 0 R /Obj ").Append(annotation).Append(" 0 R >> ");
                _writer.Object(tag.Id, body.Append("] >>").ToString());
            }
        }

        private void WriteDictionary(int id, Dictionary<string, NativePdfValueRange> fields, HashSet<string>? excluded, string additions)
        {
            MarkWritten(id);
            _dictionary.Clear();
            _dictionary.Write("<<"u8);
            AppendFields(fields, excluded);
            Ascii(additions);
            _dictionary.Write(" >>"u8);
            _writer.RawObject(id, _dictionary.WrittenSpan);
        }

        private void AppendFields(Dictionary<string, NativePdfValueRange> fields, HashSet<string>? excluded)
        {
            foreach (var (name, value) in fields)
            {
                if (excluded?.Contains(name) == true) continue;
                Ascii(" /" + NativePdfSyntax.EncodeName(name) + " ");
                _dictionary.Write(source._input.Span[value.Start..value.End]);
            }
        }

        private void CopyOriginal(XrefEntry entry)
        {
            var cursor = source.OpenEntry(entry);
            cursor.SkipTrivia();
            int start = cursor.Position;
            if (cursor.AtDictionary)
            {
                var fields = cursor.ReadDictionary();
                if (cursor.TryKeyword("stream"u8))
                    cursor.SkipStream(source.ReadStreamLength(Required(fields, "Length")));
            }
            else cursor.SkipValue();
            _writer.RawObject(entry.Number, source._input.Span[start..cursor.Position]);
        }

        private void MarkWritten(int id)
        {
            if (!_written.Add(id)) throw PdfWordTagWriter.MissingFragments();
        }

        private int Reserve()
        {
            if (++_lastId >= TaggedObjectLimit) throw Invalid();
            return _writer.Reserve();
        }

        private void Ascii(string text) => _dictionary.Write(Encoding.ASCII.GetBytes(text));

        private sealed record Tag(int Id, int Parent)
        {
            internal List<int> Children { get; } = [];
            internal List<(int Page, int Form)> Forms { get; } = [];
            internal List<(int Page, int Annotation)> Annotations { get; } = [];
        }

        private readonly record struct ParentEntry(int Id, bool IsForm);
    }
}
