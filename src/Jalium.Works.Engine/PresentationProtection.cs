using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly XNamespace PresentationProperties =
        "http://schemas.openxmlformats.org/officeDocument/2006/custom-properties";
    private static readonly XNamespace PresentationVariants =
        "http://schemas.openxmlformats.org/officeDocument/2006/docPropsVTypes";

    private static bool HasPresentationVerifier(XElement main)
    {
        // Even an unfamiliar or incomplete verifier must not silently enable editing.
        XNamespace compatibility = "http://schemas.openxmlformats.org/markup-compatibility/2006";
        return main.Descendants().Any(element =>
            element.Name.LocalName == "modifyVerifier" && (element.Name.Namespace == P || element.Name.Namespace == main.Name.Namespace) &&
            (element.Parent == main || element.Ancestors(compatibility + "AlternateContent").Any(wrapper => wrapper.Parent == main)));
    }

    private static bool ReadPresentationFinalFlag(PackageReader package, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var part = package.Related("", "custom-properties");
        if (part is null) return false;
        var properties = package.Xml(part);
        XNamespace ns = properties.Name.Namespace;
        bool known = properties.Name.LocalName == "Properties" && (ns == PresentationProperties ||
            ns.NamespaceName == "http://purl.oclc.org/ooxml/officeDocument/customProperties");
        bool final = false, other = !known;
        foreach (var property in properties.Elements())
        {
            if (!known || property.Name != ns + "property" ||
                !string.Equals((string?)property.Attribute("name"), "_MarkAsFinal", StringComparison.OrdinalIgnoreCase))
            {
                other = true;
                continue;
            }
            var value = property.Elements().FirstOrDefault();
            if (value is null || value.Name.LocalName != "bool" || value.HasElements || value.ElementsAfterSelf().Any() ||
                value.Name.Namespace != PresentationVariants && value.Name.NamespaceName != "http://purl.oclc.org/ooxml/officeDocument/docPropsVTypes")
                throw new InvalidDataException("演示文稿的最终版标记无效。");
            final |= value.Value.Trim().ToLowerInvariant() switch
            {
                "true" or "1" => true,
                "false" or "0" => false,
                _ => throw new InvalidDataException("演示文稿的最终版标记无效。")
            };
        }
        if (other) notices.Add(Loss("OOXML-PART", part, "重建演示文稿时不能保留其他自定义属性。"));
        return final;
    }

    private static XElement PresentationFinalProperties() =>
        new(PresentationProperties + "Properties", new XAttribute(XNamespace.Xmlns + "vt", PresentationVariants),
            new XElement(PresentationProperties + "property",
                new XAttribute("fmtid", "{D5CDD505-2E9C-101B-9397-08002B2CF9AE}"),
                new XAttribute("pid", 2), new XAttribute("name", "_MarkAsFinal"),
                new XElement(PresentationVariants + "bool", true)));
}

public static partial class DocumentStore
{
    internal static SavePreview PreviewFinalPresentation(DocumentSession session, DocumentFormat format, long revision)
    {
        var capture = session.Capture();
        var final = FinalPresentation(session, capture.Snapshot, format, revision);
        return PreviewCapturedSave(final, capture.Source, session.Notices, format, capture.View, capture.Protection, false, out _);
    }

    internal static Task<WriteReceipt> WriteFinalPresentationAsync(DocumentSession session, Stream output,
        DocumentFormat format, long revision, bool allowLoss, string? password, CancellationToken token) =>
        WriteCopyAsync(session, output, format, allowLoss, revision, false, password, token, markAsFinal: true);

    private static PresentationDocument FinalPresentation(DocumentSession session, DocumentSnapshot snapshot,
        DocumentFormat format, long revision)
    {
        session.EnsureActive();
        if (snapshot.Document is not PresentationDocument deck) throw new InvalidOperationException("当前文档不是演示文稿。");
        if (format is not (DocumentFormat.Ppsx or DocumentFormat.Ppsm or DocumentFormat.Pptx or DocumentFormat.Pptm))
            throw new NotSupportedException("最终版支持 PPSX、PPSM、PPTX 和 PPTM。");
        if (session.IsReadOnly || deck.IsEditRestricted) throw new UnauthorizedAccessException("请从可编辑的原稿发布最终版。");
        if (snapshot.Revision != revision) throw new EditConflictException("演示文稿已变化，请重新核对最终版。");
        return deck with { IsMarkedAsFinal = true };
    }
}
