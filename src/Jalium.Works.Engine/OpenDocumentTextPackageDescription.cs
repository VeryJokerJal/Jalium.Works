using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentText
{
    private static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private static readonly XNamespace PackageMetadata = "http://docs.oasis-open.org/ns/office/1.2/meta/pkg#";
    private const string DocumentMetadata = "http://docs.oasis-open.org/ns/office/1.2/meta/odf#";

    private static XElement TextPackageDescription() => new(Rdf + "RDF",
        new XAttribute(XNamespace.Xmlns + "rdf", Rdf.NamespaceName),
        new XAttribute(XNamespace.Xmlns + "pkg", PackageMetadata.NamespaceName),
        Description("styles.xml", Statement(Rdf + "type", DocumentMetadata + "StylesFile")),
        Description("content.xml", Statement(Rdf + "type", DocumentMetadata + "ContentFile")),
        Description("", Statement(PackageMetadata + "hasPart", "styles.xml"),
            Statement(PackageMetadata + "hasPart", "content.xml"), Statement(Rdf + "type", PackageMetadata.NamespaceName + "Document")));

    private static XElement Description(string subject, params XElement[] statements) =>
        new(Rdf + "Description", new XAttribute(Rdf + "about", subject), statements);

    private static XElement Statement(XName predicate, string value) => new(predicate, new XAttribute(Rdf + "resource", value));

    private sealed partial class Reader
    {
        private void ReadSemanticMetadata()
        {
            try
            {
                if (package.Xml("manifest.rdf") is not { } graph || IsTextPackageDescription(graph)) return;
            }
            catch (InvalidDataException)
            {
                // A malformed optional RDF graph does not affect the editable document.
            }
            Loss("ODT-RDF", "语义元数据", "正文和样式的包关系会重建。自定义 RDF 语义记录随原件保留。");
        }
    }

    private static bool IsTextPackageDescription(XElement graph)
    {
        if (graph.Name != Rdf + "RDF" || graph.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration) ||
            !string.IsNullOrWhiteSpace(graph.Value)) return false;
        var allowed = TextPackageDescription().Elements().SelectMany(description => description.Elements()
            .Select(statement => (Attr(description, Rdf + "about"), statement.Name, Attr(statement, Rdf + "resource")))).ToHashSet();
        foreach (var description in graph.Elements())
        {
            if (description.Name != Rdf + "Description" ||
                description.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration && attribute.Name != Rdf + "about")) return false;
            foreach (var statement in description.Elements())
            {
                if (statement.HasElements || statement.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration &&
                    attribute.Name != Rdf + "resource") ||
                    !allowed.Contains((Attr(description, Rdf + "about"), statement.Name, Attr(statement, Rdf + "resource")))) return false;
            }
        }
        return true;
    }
}
