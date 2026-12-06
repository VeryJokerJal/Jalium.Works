using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string DataConnectionExtension = "{A87FDDA1-2FDC-4D6D-BA62-6C027BFB5F65}";
    private const int DataConnectionMetadataLimit = 2 * 1024 * 1024;
    private static readonly XNamespace DataConnectionNamespace = "urn:jalium:works:spreadsheet:data-connections:1";

    private static bool IsWorkbookDataConnectionExtension(XElement extension) =>
        Attr(extension, "uri") == DataConnectionExtension && extension.Elements().Take(2).ToArray() is [var content] &&
        content.Name == DataConnectionNamespace + "manifest";

    private static ImmutableArray<WorkbookDataConnection> ReadWorkbookDataConnections(WorkbookDocument workbook, XElement xml, string part,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var extensions = Items(Child(xml, "extLst"), "ext").Where(IsWorkbookDataConnectionExtension).Take(2).ToArray();
        if (extensions.Length == 0) return [];
        try
        {
            if (extensions is not [var extension] ||
                extension.Element(DataConnectionNamespace + "manifest") is not { HasElements: false } manifest ||
                manifest.Value.Length > DataConnectionMetadataLimit)
                throw new InvalidDataException("工作簿连接元数据超出预算或重复。");
            var connections = JsonSerializer.Deserialize(manifest.Value, WorkbookDataConnectionJson.Default.ConnectionArray);
            WorkbookDataConnections.ValidateConnections(workbook, connections);
            return connections;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or OverflowException or ArgumentException)
        {
            notices.Add(Loss("XLS-DATA-CONNECTIONS", part, "本地数据连接元数据无法读取。已加载的单元格值仍保留。"));
            return [];
        }
    }

    private static XElement? WriteWorkbookExtensions(WorkbookDocument workbook)
    {
        var extensions = WriteLegacyFormulaMode(workbook.LegacyImplicitIntersection);
        if (!workbook.DataConnections.IsEmpty)
        {
            var text = JsonSerializer.Serialize(workbook.DataConnections, WorkbookDataConnectionJson.Default.ConnectionArray);
            if (text.Length > DataConnectionMetadataLimit) throw new InvalidDataException("数据连接元数据超出写入预算。");
            extensions ??= new XElement(S + "extLst");
            extensions.Add(new XElement(S + "ext", new XAttribute("uri", DataConnectionExtension),
                new XElement(DataConnectionNamespace + "manifest", text)));
        }
        if (!workbook.DelimitedImports.IsEmpty)
        {
            extensions ??= new XElement(S + "extLst");
            extensions.Add(WriteDelimitedImportExtension(S, workbook.DelimitedImports));
        }
        return extensions;
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, MaxDepth = 16, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(ImmutableArray<WorkbookDataConnection>), TypeInfoPropertyName = "ConnectionArray")]
internal sealed partial class WorkbookDataConnectionJson : JsonSerializerContext;
