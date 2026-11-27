using System.Globalization;
using System.Text;
using System.Xml.Linq;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using PdfFile = PdfSharp.Pdf.PdfDocument;

namespace Jalium.Works.Output;

internal static class PdfWordTagWriter
{
    internal static byte[] Write(byte[] source, PdfWordTagPlan plan, string title, string language, CancellationToken token)
    {
        if (!plan.HasContent)
            throw new InvalidDataException("没有可供标记的文档正文。");
        using var input = new MemoryStream(source, writable: false);
        using var file = PdfReader.Open(input, PdfDocumentOpenMode.Modify);
        file.Version = 17;
        file.Info.Title = title;
        file.ViewerPreferences.DisplayDocTitle = true;
        var catalog = file.Internals.Catalog;
        catalog.Language = language;
        var markInfo = new PdfDictionary(file);
        markInfo.Elements.SetBoolean("/Marked", true);
        catalog.Elements.SetValue("/MarkInfo", markInfo);
        var structure = AddObject(file, "/StructTreeRoot");
        catalog.Elements.SetReference("/StructTreeRoot", structure);
        var parentTree = AddObject(file);
        var numbers = new PdfArray(file);
        parentTree.Elements.SetValue("/Nums", numbers);
        structure.Elements.SetReference("/ParentTree", parentTree);
        var nodes = new Dictionary<PdfTagNode, PdfDictionary>();
        structure.Elements.SetReference("/K", BuildStructure(plan.Document, structure));

        int parentKey = 0;
        var usedForms = new HashSet<PdfObjectID>();
        for (int index = 0; index < file.PageCount; index++)
        {
            token.ThrowIfCancellationRequested();
            var page = file.Pages[index];
            if (page.Elements.GetArray("/Annots") is { Elements.Count: > 0 })
                throw new NotSupportedException("当前带标签导出无法为页面批注建立可访问关系。");
            page.Elements.SetName("/Tabs", "/S");
            var fragments = plan.Fragments(index + 1);
            var xobjects = page.Resources.Elements.GetDictionary("/XObject");
            if (page.Contents.CreateSingleContent().Stream?.UnfilteredValue is not { } body)
                throw MissingFragments();
            using var lines = new StringReader(Encoding.Latin1.GetString(body));
            var expanded = new StringBuilder("/Artifact BMC\n");
            int fragmentIndex = 0;
            while (lines.ReadLine() is { } line)
            {
                var invocation = line.AsSpan().Trim();
                if (invocation.Length > 4 && invocation[0] == '/' && invocation.EndsWith(" Do", StringComparison.Ordinal) &&
                    xobjects?.Elements.GetDictionary(invocation[..^3].ToString()) is { } form && form.Elements.GetName("/Subtype") == "/Form")
                {
                    if (fragmentIndex >= fragments.Count || form.Reference is not { } reference || !usedForms.Add(reference.ObjectID))
                        throw MissingFragments();
                    var fragment = fragments[fragmentIndex++];
                    AddMarkedForm(form, page, nodes[fragment], fragment.Role, parentKey++);
                    expanded.Append("EMC\n").Append(line).Append("\n/Artifact BMC\n");
                }
                else expanded.Append(line).Append('\n');
            }
            if (fragmentIndex != fragments.Count) throw MissingFragments();
            page.Contents.Elements.Clear();
            page.Contents.AppendContent().CreateStream(Encoding.Latin1.GetBytes(expanded.Append("EMC\n").ToString()));
        }
        structure.Elements.SetInteger("/ParentTreeNextKey", parentKey);
        token.ThrowIfCancellationRequested();
        using var output = new MemoryStream();
        file.Save(output, closeStream: false);
        return AddIdentification(output.ToArray(), catalog, file.Info.Producer, title, language);

        PdfDictionary BuildStructure(PdfTagNode node, PdfDictionary parent)
        {
            token.ThrowIfCancellationRequested();
            var value = AddObject(file, "/StructElem");
            nodes.Add(node, value);
            value.Elements.SetReference("/P", parent);
            value.Elements.SetName("/S", node.Role);
            if (node.AlternateText is { } alt) value.Elements.SetString("/Alt", alt);
            if (node.Role == "/TH" || node.ColumnSpan > 1)
            {
                var table = new PdfDictionary(file);
                table.Elements.SetName("/O", "/Table");
                if (node.Role == "/TH") table.Elements.SetName("/Scope", "/Column");
                if (node.ColumnSpan > 1) table.Elements.SetInteger("/ColSpan", node.ColumnSpan);
                value.Elements.SetValue("/A", table);
            }
            if (node.ListNumbering is { } numbering)
            {
                var list = new PdfDictionary(file);
                list.Elements.SetName("/O", "/List");
                list.Elements.SetName("/ListNumbering", numbering);
                value.Elements.SetValue("/A", list);
            }
            var children = new PdfArray(file);
            value.Elements.SetValue("/K", children);
            foreach (var child in node.Children.Where(child => child.HasContent))
                children.Elements.Add(BuildStructure(child, value).Reference!);
            return value;
        }

        void AddMarkedForm(PdfDictionary form, PdfPage page, PdfDictionary node, string role, int key)
        {
            token.ThrowIfCancellationRequested();
            if (form.Stream?.UnfilteredValue is not { } content)
                throw MissingFragments();
            var prefix = Encoding.ASCII.GetBytes(role + " << /MCID 0 >> BDC\n");
            var buffer = new byte[prefix.Length + content.Length + 5];
            prefix.CopyTo(buffer, 0);
            content.CopyTo(buffer, prefix.Length);
            "\nEMC\n"u8.CopyTo(buffer.AsSpan(prefix.Length + content.Length));
            form.Elements.Remove("/Filter");
            form.Elements.Remove("/DecodeParms");
            form.Stream.Value = buffer;
            form.Elements.SetInteger("/StructParents", key);
            var item = new PdfDictionary(file);
            item.Elements.SetName("/Type", "/MCR");
            item.Elements.SetReference("/Pg", page);
            item.Elements.SetReference("/Stm", form);
            item.Elements.SetInteger("/MCID", 0);
            node.Elements.GetArray("/K")!.Elements.Add(item);
            var owners = new PdfArray(file);
            owners.Elements.Add(node.Reference!);
            numbers.Elements.Add(new PdfInteger(key));
            numbers.Elements.Add(owners);
        }
    }

    private static PdfDictionary AddObject(PdfFile file, string? type = null)
    {
        var result = new PdfDictionary(file);
        if (type is not null) result.Elements.SetName("/Type", type);
        file.Internals.AddObject(result);
        return result;
    }

    private static InvalidDataException MissingFragments() => new("无法将页面中绘制的正文与标签逐一对应。归档文件未生成。");

    private static byte[] AddIdentification(byte[] pdf, PdfDictionary catalog, string producer, string title, string language)
    {
        XNamespace dc = "http://purl.org/dc/elements/1.1/", rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
        XNamespace ua = "http://www.aiim.org/pdfua/ns/id/", metadata = "adobe:ns:meta/", info = "http://ns.adobe.com/pdf/1.3/";
        var xmp = new XDocument(new XProcessingInstruction("xpacket", "begin=\"\uFEFF\" id=\"W5M0MpCehiHzreSzNTczkc9d\""),
            new XElement(metadata + "xmpmeta", new XAttribute(XNamespace.Xmlns + "x", metadata),
                new XElement(rdf + "RDF", new XAttribute(XNamespace.Xmlns + "rdf", rdf),
                    new XElement(rdf + "Description", new XAttribute(rdf + "about", ""),
                        new XAttribute(XNamespace.Xmlns + "dc", dc), new XAttribute(XNamespace.Xmlns + "pdf", info),
                        new XAttribute(XNamespace.Xmlns + "pdfuaid", ua), new XElement(ua + "part", 1),
                        new XElement(dc + "title", new XElement(rdf + "Alt", new XElement(rdf + "li", new XAttribute(XNamespace.Xml + "lang", "x-default"), title))),
                        new XElement(dc + "language", new XElement(rdf + "Bag", new XElement(rdf + "li", language))),
                        new XElement(info + "Producer", producer)))));
        var body = Encoding.UTF8.GetBytes(xmp.ToString(SaveOptions.DisableFormatting) + "\n");
        ReadOnlySpan<byte> end = "\n<?xpacket end=\"w\"?>"u8;

        // PDFsharp 6.2 emits XMP at save time. Replace only that verified, uncompressed payload,
        // keeping its stream length, PDF object offsets and cross-reference table intact.
        var saved = catalog.Elements.GetDictionary("/Metadata");
        if (saved is not { Stream.Value: { } original } || saved.Elements.ContainsKey("/Filter") ||
            original.Length < body.Length + end.Length)
            throw new InvalidDataException("无法写入 PDF/UA-1 的文档元数据。");
        int offset = pdf.AsSpan().IndexOf(original);
        if (offset < 7 || !pdf.AsSpan(offset - 7, 7).SequenceEqual("stream\n"u8) ||
            pdf.AsSpan(offset + original.Length).IndexOf(original) >= 0)
            throw new InvalidDataException("无法确认 PDF/UA-1 元数据在文件内的位置。");
        var target = pdf.AsSpan(offset, original.Length);
        target.Fill((byte)' ');
        body.CopyTo(target);
        end.CopyTo(target[^end.Length..]);
        return pdf;
    }
}
