using System.Collections.Immutable;
using System.Xml;

namespace Jalium.Works.Engine;

internal enum WorksheetCopyPartKind
{
    Worksheet, ChartSheet, Drawing, Chart, Table, PivotTable, PivotCache, Xml, Binary
}

internal sealed record WorksheetCopyPart(string Path, string ContentType, WorksheetCopyPartKind Kind,
    ImmutableArray<WorksheetDrawingRelationship> Relationships, string? NativeName = null);

internal sealed record WorksheetCopySource(string Root, ImmutableArray<WorksheetCopyPart> Parts, int Formulas, string? Blocked)
{
    internal WorksheetCopySource Relocate(IReadOnlyDictionary<string, string> locations, WorkbookWorksheetCopy copy)
    {
        var tableNames = copy.NamesOf(WorksheetCopyNameKind.Table);
        var pivotNames = copy.NamesOf(WorksheetCopyNameKind.PivotTable);
        return this with
        {
            Root = locations[Root],
            Parts = [.. Parts.Select(part => part with
            {
                Path = locations[part.Path],
                Relationships = [.. part.Relationships.Select(edge =>
                    !edge.External && locations.TryGetValue(edge.Target, out var target) ? edge with { Target = target } : edge)],
                NativeName = part.NativeName is not { } name ? null :
                    part.Kind == WorksheetCopyPartKind.Table ? tableNames[name] : pivotNames[name]
            })]
        };
    }
}

internal static partial class OpenXmlFormat
{
    private static WorksheetCopySource ReadWorksheetCopySource(PackageReader package, string root, bool chart, int formulas)
    {
        try
        {
            var parts = ImmutableArray.CreateBuilder<WorksheetCopyPart>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pending = new Queue<(string Path, WorksheetCopyPartKind Kind)>();
            pending.Enqueue((root, chart ? WorksheetCopyPartKind.ChartSheet : WorksheetCopyPartKind.Worksheet));
            while (pending.TryDequeue(out var entry))
            {
                if (!visited.Add(entry.Path)) continue;
                package.CheckCancellation();
                if (!package.ContainsPart(entry.Path) || package.ContentTypeOf(entry.Path) is not { } contentType)
                    return Failed("复制所需的源部件或内容类型缺失。");
                var edges = package.DrawingRelationships(entry.Path);
                if (entry.Kind == WorksheetCopyPartKind.Binary && !edges.IsEmpty)
                    return Failed("嵌入文件包含独立的外部包关系。");
                string? name = entry.Kind switch
                {
                    WorksheetCopyPartKind.Table => Attr(package.Xml(entry.Path), "displayName"),
                    WorksheetCopyPartKind.PivotTable => Attr(package.Xml(entry.Path), "name"),
                    _ => null
                };
                if (entry.Kind is (WorksheetCopyPartKind.Table or WorksheetCopyPartKind.PivotTable) && string.IsNullOrWhiteSpace(name))
                    return Failed("复制所需的原生表格或数据透视表缺少名称。");
                parts.Add(new(entry.Path, contentType, entry.Kind, edges, name));
                foreach (var edge in edges)
                {
                    if (edge.External) continue;
                    if (!package.ContainsPart(edge.Target)) return Failed("复制所需的源关系指向缺失部件。");
                    if (WorksheetOwnedCopyPart(edge.Type) is { } kind) pending.Enqueue((edge.Target, kind));
                    else if (!IsSharedWorksheetCopyResource(edge.Type, entry.Kind))
                        return Failed($"复制需要单独处理 {edge.Type.Split('/')[^1]} 关系。");
                }
            }
            return new(root, parts.ToImmutable(), formulas, null);
        }
        catch (Exception error) when (error is InvalidDataException or XmlException)
        {
            return Failed("复制所需的源关系无法确定。");
        }

        WorksheetCopySource Failed(string message) => new(root, [], formulas, message);
    }

    private static WorksheetCopyPartKind? WorksheetOwnedCopyPart(string relationship)
    {
        if (relationship == ThreadedCommentRelationship || relationship == OutlineManualVisibilityRelationship)
            return WorksheetCopyPartKind.Xml;
        if (relationship == "http://schemas.microsoft.com/office/2014/relationships/chartEx")
            return WorksheetCopyPartKind.Chart;
        var type = WorksheetOfficeRelationshipName(relationship);
        return type switch
        {
            "drawing" or "vmlDrawing" => WorksheetCopyPartKind.Drawing,
            "chart" => WorksheetCopyPartKind.Chart,
            "table" => WorksheetCopyPartKind.Table,
            "pivotTable" => WorksheetCopyPartKind.PivotTable,
            "pivotCacheDefinition" => WorksheetCopyPartKind.PivotCache,
            "comments" or "pivotCacheRecords" => WorksheetCopyPartKind.Xml,
            "printerSettings" or "package" => WorksheetCopyPartKind.Binary,
            _ => null
        };
    }

    private static bool IsSharedWorksheetCopyResource(string relationship, WorksheetCopyPartKind owner) =>
        WorksheetOfficeRelationshipName(relationship) is "image" or "theme" or "themeOverride" or "audio" or "video" ||
        WorksheetOfficeRelationshipName(relationship) == "worksheet" && owner == WorksheetCopyPartKind.PivotCache ||
        relationship is "http://schemas.microsoft.com/office/2011/relationships/chartStyle" or
            "http://schemas.microsoft.com/office/2011/relationships/chartColorStyle";

    private static string? WorksheetOfficeRelationshipName(string relationship) =>
        relationship.StartsWith(OfficeRelationship, StringComparison.Ordinal) ? relationship[OfficeRelationship.Length..] :
        relationship.StartsWith(StrictRelationship, StringComparison.Ordinal) ? relationship[StrictRelationship.Length..] : null;
}
