using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string ModelPropertiesMime = "application/vnd.openxmlformats-officedocument.customXmlProperties+xml";
    private const string NativeModelMime = "application/vnd.openxmlformats-officedocument.model+data";
    private static readonly XNamespace ModelXml = "urn:jalium:works:spreadsheet:data-model:1";
    private static readonly XNamespace ModelPropertiesXml = "http://schemas.openxmlformats.org/officeDocument/2006/customXml";

    private static WorkbookDataModel? ReadWorkbookDataModel(PackageReader package, string workbook,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (package.DrawingRelationships(workbook).Where(link => !link.External && link.Type.EndsWith("/model", StringComparison.Ordinal))
            .Select(link => link.Target).FirstOrDefault(path => package.ContentTypeOf(path) == NativeModelMime) is { } native)
            notices.Add(Loss("XLS-NATIVE-DATA-MODEL", native, "原生 Excel 数据模型在源包中保留。Works 列式模型使用独立的存储。"));

        try
        {
            var parts = FindModelParts(package, workbook).Take(2).ToArray();
            if (parts.Length == 0) return null;
            if (parts is not [var part] || part.Content.HasElements || Attr(part.Content, "version") != "1")
                throw new InvalidDataException("模型部件重复或版本无效。");
            var model = JsonSerializer.Deserialize(part.Content.Value, WorkbookModelJson.Default.WorkbookDataModel) ??
                throw new InvalidDataException("模型部件缺少内容。");
            WorkbookModels.RequireValid(WorkbookModels.Validate(model, package.Cancellation));
            package.RetainCustomXmlItem(part.Item, part.Properties);
            return model;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or ArgumentException or
            WorkbookModelException or System.Xml.XmlException)
        {
            notices.Add(Loss("XLS-WORKS-DATA-MODEL", workbook, $"模型部件无法读取。{error.Message}"));
            return null;
        }
    }

    private static IEnumerable<WorkbookModelPart> FindModelParts(PackageReader package, string workbook)
    {
        foreach (var link in package.DrawingRelationships(workbook).Where(link =>
            !link.External && IsOfficeRelationship(link.Type, "customXml")))
        {
            if (package.Related(link.Target, "customXmlProps") is not { } properties ||
                package.TryXml(properties) is not { } descriptor ||
                !descriptor.Descendants(ModelPropertiesXml + "schemaRef").Any(schema =>
                    (string?)schema.Attribute(ModelPropertiesXml + "uri") == ModelXml.NamespaceName) ||
                package.TryXml(link.Target) is not { } content || content.Name != ModelXml + "model") continue;
            yield return new(link.Id, link.Target, properties, content);
        }
    }

    private static XElement ModelElement(WorkbookDataModel model)
    {
        var payload = JsonSerializer.Serialize(model, WorkbookModelJson.Default.WorkbookDataModel);
        if (Encoding.UTF8.GetByteCount(payload) > PackageReader.MaximumPatchedPartBytes - 512)
            throw new InvalidDataException("数据模型超出 XLSX 部件容量。可将模型保存到 JWORK。");
        return new(ModelXml + "model", new XAttribute("version", 1), payload);
    }

    private static XElement ModelProperties(Guid id) => new(ModelPropertiesXml + "datastoreItem",
        new XAttribute(ModelPropertiesXml + "itemID", id.ToString("B").ToUpperInvariant()),
        new XElement(ModelPropertiesXml + "schemaRefs",
            new XElement(ModelPropertiesXml + "schemaRef", new XAttribute(ModelPropertiesXml + "uri", ModelXml.NamespaceName))));

    private static void WriteWorkbookDataModel(PackageWriter package, WorkbookDocument book,
        List<(string Id, string Type, string Target)> relationships)
    {
        if (book.DataModel is not { } model) return;
        WorkbookModels.RequireValid(WorkbookModels.Validate(model, package.Cancellation));
        string item = "customXml/itemWorksModel.xml", properties = "customXml/itemWorksModelProps.xml";
        package.Add(item, ModelElement(model), "application/xml");
        package.Add(properties, ModelProperties(book.Id), ModelPropertiesMime);
        package.Relationships(item, ("rIdProps", "customXmlProps", "itemWorksModelProps.xml"));
        relationships.Add(("rIdWorksModel", "customXml", "../" + item));
    }

    private static void PatchWorkbookDataModel(PackageReader package, string workbook, WorkbookDocument document,
        Dictionary<string, XElement> parts, HashSet<string> deleted)
    {
        var matches = FindModelParts(package, workbook).Take(2).ToArray();
        if (matches.Length > 1) throw new InvalidDataException("工作簿包含多个模型部件。");
        string relPath = WorksheetRelationshipPart(workbook);
        var relationships = PackageXml(package, parts, relPath);
        if (matches is [var existing])
        {
            if (document.DataModel is { } current)
            {
                parts[existing.Item] = ModelElement(current);
                return;
            }
            var edge = relationships.Elements(Relations + "Relationship").Single(item => Attr(item, "Id") == existing.RelationshipId);
            edge.Remove();
            var removals = new[] { existing.Item, existing.Properties, WorksheetRelationshipPart(existing.Item) };
            foreach (var removal in removals)
            {
                deleted.Add(removal);
                parts.Remove(removal);
            }
            var types = PackageXml(package, parts, "[Content_Types].xml");
            types.Elements(Types + "Override").Where(item =>
                removals.Any(name => string.Equals(Attr(item, "PartName"), "/" + name, StringComparison.OrdinalIgnoreCase))).Remove();
            return;
        }
        if (document.DataModel is not { } model) return;
        string name = "itemWorksModel";
        for (int index = 1; package.ContainsPart($"customXml/{name}.xml") ||
            package.ContainsPart($"customXml/{name}Props.xml") || package.ContainsPart($"customXml/_rels/{name}.xml.rels"); index++)
            name = $"itemWorksModel{index}";
        string itemPart = $"customXml/{name}.xml", propsPart = $"customXml/{name}Props.xml";
        string id = "rIdWorksModel";
        for (int index = 1; relationships.Elements().Any(edge => Attr(edge, "Id") == id); index++)
            id = $"rIdWorksModel{index}";
        string relationshipPrefix = package.Xml(workbook).Name.Namespace == S ? OfficeRelationship : StrictRelationship;
        relationships.Add(new XElement(Relations + "Relationship", new XAttribute("Id", id),
            new XAttribute("Type", relationshipPrefix + "customXml"), new XAttribute("Target", "/" + itemPart)));
        parts.Add(itemPart, ModelElement(model));
        parts.Add(propsPart, ModelProperties(document.Id));
        parts.Add(WorksheetRelationshipPart(itemPart), new XElement(Relations + "Relationships",
            new XElement(Relations + "Relationship", new XAttribute("Id", "rIdProps"),
                new XAttribute("Type", relationshipPrefix + "customXmlProps"), new XAttribute("Target", name + "Props.xml"))));
        var contentTypes = PackageXml(package, parts, "[Content_Types].xml");
        contentTypes.Add(new XElement(Types + "Override", new XAttribute("PartName", "/" + itemPart), new XAttribute("ContentType", "application/xml")),
            new XElement(Types + "Override", new XAttribute("PartName", "/" + propsPart), new XAttribute("ContentType", ModelPropertiesMime)));
    }

    private sealed record WorkbookModelPart(string RelationshipId, string Item, string Properties, XElement Content);
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, MaxDepth = 24, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(WorkbookDataModel))]
internal sealed partial class WorkbookModelJson : JsonSerializerContext;
