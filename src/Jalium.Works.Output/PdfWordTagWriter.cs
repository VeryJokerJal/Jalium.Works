using System.Text;
using System.Xml.Linq;

namespace Jalium.Works.Output;

internal static class PdfWordTagWriter
{
    internal const string Producer = "Jalium Works";

    internal static byte[] Write(byte[] source, PdfWordTagPlan plan, string title, string language, CancellationToken token)
    {
        if (!plan.HasContent)
            throw new InvalidDataException("没有可供标记的文档正文。");
        token.ThrowIfCancellationRequested();
        return NativePdfStructure.WriteTaggedWord(source, plan, title, language, Identification(title, language), token);
    }

    internal static InvalidDataException MissingFragments() => new("无法将页面中绘制的正文与标签逐一对应。归档文件未生成。");

    private static byte[] Identification(string title, string language)
    {
        XNamespace dc = "http://purl.org/dc/elements/1.1/", rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
        XNamespace ua = "http://www.aiim.org/pdfua/ns/id/", metadata = "adobe:ns:meta/", info = "http://ns.adobe.com/pdf/1.3/";
        var packet = new XDocument(new XProcessingInstruction("xpacket", "begin=\"\uFEFF\" id=\"W5M0MpCehiHzreSzNTczkc9d\""),
            new XElement(metadata + "xmpmeta", new XAttribute(XNamespace.Xmlns + "x", metadata),
                new XElement(rdf + "RDF", new XAttribute(XNamespace.Xmlns + "rdf", rdf),
                    new XElement(rdf + "Description", new XAttribute(rdf + "about", ""),
                        new XAttribute(XNamespace.Xmlns + "dc", dc), new XAttribute(XNamespace.Xmlns + "pdf", info),
                        new XAttribute(XNamespace.Xmlns + "pdfuaid", ua), new XElement(ua + "part", 1),
                        new XElement(dc + "title", new XElement(rdf + "Alt", new XElement(rdf + "li", new XAttribute(XNamespace.Xml + "lang", "x-default"), title))),
                        new XElement(dc + "language", new XElement(rdf + "Bag", new XElement(rdf + "li", language))),
                        new XElement(info + "Producer", Producer)))),
            new XProcessingInstruction("xpacket", "end=\"w\""));
        return Encoding.UTF8.GetBytes(packet.ToString(SaveOptions.DisableFormatting) + "\n");
    }
}
