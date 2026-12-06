using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string DelimitedImportExtension = "{5E00DC9F-AF00-4E98-A561-A92EEC120E2B}";
    private const int DelimitedImportMetadataLimit = 2 * 1024 * 1024;
    private static readonly XNamespace DelimitedImportNamespace = "urn:jalium:works:spreadsheet:text-imports:1";

    private static bool IsWorkbookDelimitedImportExtension(XElement extension) =>
        Attr(extension, "uri") == DelimitedImportExtension && extension.Elements().Take(2).ToArray() is [var content] &&
        content.Name == DelimitedImportNamespace + "manifest";

    private static ImmutableArray<WorksheetDelimitedImportRecord> ReadWorkbookDelimitedImports(XElement workbook, string part,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var extensions = Items(Child(workbook, "extLst"), "ext").Where(IsWorkbookDelimitedImportExtension).Take(2).ToArray();
        if (extensions.Length == 0) return [];
        try
        {
            if (extensions is not [var extension] ||
                extension.Element(DelimitedImportNamespace + "manifest") is not { HasElements: false } manifest ||
                manifest.Value.Length > DelimitedImportMetadataLimit)
                throw new InvalidDataException("文本导入记录超出预算或重复。");
            var records = JsonSerializer.Deserialize(manifest.Value, WorkbookDelimitedImportJson.Default.ImportRecords);
            WorksheetCleanup.ValidateDelimitedHistory(records);
            return records;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or OverflowException or ArgumentException)
        {
            notices.Add(Loss("XLS-TEXT-IMPORTS", part, "文本导入记录无法读取。已导入的单元格值仍保留。"));
            return [];
        }
    }

    private static XElement WriteDelimitedImportExtension(XNamespace ns, ImmutableArray<WorksheetDelimitedImportRecord> records)
    {
        var value = JsonSerializer.Serialize(records, WorkbookDelimitedImportJson.Default.ImportRecords);
        if (value.Length > DelimitedImportMetadataLimit) throw new InvalidDataException("文本导入记录超出写入容量。");
        return new XElement(ns + "ext", new XAttribute("uri", DelimitedImportExtension),
            new XElement(DelimitedImportNamespace + "manifest", value));
    }

    private static void PatchDelimitedImportExtension(XElement workbook, ImmutableArray<WorksheetDelimitedImportRecord> records)
    {
        XNamespace ns = workbook.Name.Namespace;
        var extensions = workbook.Element(ns + "extLst");
        if (extensions is not null)
            extensions.Elements().Where(IsWorkbookDelimitedImportExtension).Remove();
        if (!records.IsEmpty)
        {
            if (extensions is null)
            {
                extensions = new XElement(ns + "extLst");
                workbook.Add(extensions);
            }
            extensions.Add(WriteDelimitedImportExtension(ns, records));
        }
        else if (extensions is { HasElements: false }) extensions.Remove();
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, MaxDepth = 16, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(ImmutableArray<WorksheetDelimitedImportRecord>), TypeInfoPropertyName = "ImportRecords")]
internal sealed partial class WorkbookDelimitedImportJson : JsonSerializerContext;
