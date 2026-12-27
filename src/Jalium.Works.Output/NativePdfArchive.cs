using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Jalium.Works.Output;

internal static class NativePdfArchive
{
    private static readonly Lazy<byte[]> SrgbProfile = new(() =>
    {
        using var profile = typeof(NativePdfArchive).Assembly.GetManifestResourceStream("Jalium.Works.Output.sRGB2014.icc")
            ?? throw new InvalidOperationException("The PDF/A color profile resource is missing.");
        var bytes = new byte[checked((int)profile.Length)];
        profile.ReadExactly(bytes);
        return bytes;
    });

    internal static byte[]? CreateMetadata(string title, string? subject)
    {
        try
        {
            XmlConvert.VerifyXmlChars(title);
            if (subject is not null) XmlConvert.VerifyXmlChars(subject);
        }
        catch (XmlException) { return null; }

        XNamespace dc = "http://purl.org/dc/elements/1.1/", rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
        XNamespace identification = "http://www.aiim.org/pdfa/ns/id/", meta = "adobe:ns:meta/";
        XNamespace pdf = "http://ns.adobe.com/pdf/1.3/", xmp = "http://ns.adobe.com/xap/1.0/";
        var packet = new XDocument(new XProcessingInstruction("xpacket", "begin=\"\uFEFF\" id=\"W5M0MpCehiHzreSzNTczkc9d\""),
            new XElement(meta + "xmpmeta", new XAttribute(XNamespace.Xmlns + "x", meta),
                new XElement(rdf + "RDF", new XAttribute(XNamespace.Xmlns + "rdf", rdf),
                    new XElement(rdf + "Description", new XAttribute(rdf + "about", ""),
                        new XAttribute(XNamespace.Xmlns + "dc", dc), new XAttribute(XNamespace.Xmlns + "pdf", pdf),
                        new XAttribute(XNamespace.Xmlns + "xmp", xmp), new XAttribute(XNamespace.Xmlns + "pdfaid", identification),
                        new XElement(identification + "part", 2), new XElement(identification + "conformance", "B"),
                        new XElement(dc + "format", "application/pdf"), Alternate(dc + "title", title),
                        subject is null ? null : Alternate(dc + "description", subject),
                        new XElement(pdf + "Producer", "Jalium Works"), new XElement(xmp + "CreatorTool", "Jalium Works")))),
            new XProcessingInstruction("xpacket", "end=\"w\""));
        return Encoding.UTF8.GetBytes(packet.ToString(SaveOptions.DisableFormatting) + "\n");

        XElement Alternate(XName name, string value) => new(name, new XElement(rdf + "Alt",
            new XElement(rdf + "li", new XAttribute(XNamespace.Xml + "lang", "x-default"), value)));
    }

    internal static void WriteSrgbProfile(NativePdfObjects pdf, int profile) =>
        pdf.Stream(profile, "/N 3", SrgbProfile.Value);

    internal static string WriteCatalogEntries(NativePdfObjects pdf, byte[] metadata)
    {
        int xml = pdf.Reserve(), intent = pdf.Reserve(), profile = pdf.Reserve();
        pdf.RawObject(xml, Encoding.ASCII.GetBytes($"<< /Type /Metadata /Subtype /XML /Length {metadata.Length} >>"),
            metadata, stream: true);
        WriteSrgbProfile(pdf, profile);
        pdf.Object(intent, $"<< /Type /OutputIntent /S /GTS_PDFA1 /OutputConditionIdentifier (sRGB IEC61966-2.1) " +
            $"/DestOutputProfile {profile} 0 R >>");
        return $" /Metadata {xml} 0 R /OutputIntents [{intent} 0 R]";
    }
}
