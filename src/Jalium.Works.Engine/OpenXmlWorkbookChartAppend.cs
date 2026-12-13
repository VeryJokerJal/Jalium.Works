using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string AppendedChartPartPrefix = "works-sheet-chart-";

    private static Dictionary<Guid, WorksheetStructureSource> PatchWorkbookDrawingAppends(PackageReader package, WorkbookDocument book,
        ImmutableDictionary<Guid, WorkbookDrawingAppends> appends, WorkbookPackageLayout layout, XElement identities,
        Dictionary<string, XElement> parts)
    {
        var changes = new Dictionary<Guid, WorksheetStructureSource>();
        WorkbookCalculation? calculation = null;
        for (int index = 0; index < book.Sheets.Length; index++)
        {
            var sheet = book.Sheets[index];
            if (!appends.TryGetValue(sheet.Id, out var appended)) continue;
            var native = layout.Worksheets[sheet.Id];
            var structure = native.Structure;
            var worksheet = parts.GetValueOrDefault(native.Part) ?? package.Xml(native.Part);
            string drawingPart;
            XElement drawing;
            if (structure.DrawingPart is { } existingPart)
            {
                drawingPart = existingPart;
                drawing = PackageXml(package, parts, existingPart);
            }
            else
            {
                drawingPart = AttachLocalXmlPart(package, native.Part, $"works-sheet-drawing-{sheet.Id:N}",
                    OfficeRelationship + "drawing", DrawingMime, "rIdWorksDrawing", parts, out string relation);
                drawing = new XElement(WorksheetDrawing + "wsDr");
                parts.Add(drawingPart, drawing);
                var link = new XElement(S + "drawing", new XAttribute(R + "id", relation));
                var following = worksheet.Elements().FirstOrDefault(node => node.Name.Namespace == S && node.Name.LocalName is
                    "legacyDrawing" or "legacyDrawingHF" or "drawingHF" or "picture" or "oleObjects" or "controls" or "webPublishItems" or "tableParts" or "extLst");
                if (following is null) worksheet.Add(link);
                else following.AddBeforeSelf(link);
                parts[native.Part] = worksheet;
            }
            int order = drawing.Elements().Count();
            if (worksheet.Name != S + "worksheet" || drawing.Name != WorksheetDrawing + "wsDr" || order != structure.DrawingAppendOrder)
                throw new InvalidDataException("工作表原有绘图与保存预检不一致。");
            var usedIds = drawing.Descendants(WorksheetDrawing + "cNvPr").Select(node =>
                uint.TryParse(Attr(node, "id"), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0u).ToHashSet();
            uint nextId = 1;
            var chartParts = structure.ChartParts.ToBuilder();
            int lastRow = structure.LastDrawingRow, lastColumn = structure.LastDrawingColumn;
            var grid = new WorksheetGridLayout(sheet);
            var ordered = appended.Charts.Select(chart => (chart.DrawingOrder, Chart: (WorksheetChart?)chart, Shape: (WorksheetDrawing?)null))
                .Concat(appended.Shapes.Select(shape => (shape.DrawingOrder, Chart: (WorksheetChart?)null, Shape: (WorksheetDrawing?)shape)))
                .OrderBy(entry => entry.DrawingOrder);
            foreach (var entry in ordered)
            {
                package.CheckCancellation();
                while (!usedIds.Add(nextId)) nextId++;
                WorksheetChartAnchor anchor;
                if (entry.Chart is { } chart)
                {
                    string part = AttachLocalXmlPart(package, drawingPart, $"{AppendedChartPartPrefix}{chart.Id:N}",
                        OfficeRelationship + "chart", ChartMime, "rIdWorksChart", parts, out string relation);
                    calculation ??= new WorkbookCalculation(book);
                    parts.Add(part, WriteWorksheetChart(calculation.CalculateChart(sheet.Id, chart)));
                    chartParts.Add(part);
                    anchor = chart.Anchor;
                    drawing.Add(CreateWorksheetAnchor(anchor,
                        WriteWorksheetChartFrame(nextId++, relation, chart.Formatting?.Description), chart.PrintWithSheet));
                    string identity = ChartIdentity(index, order);
                    AddIdentity(identity, chart.Id);
                    for (int series = 0; series < chart.Series.Length; series++)
                        AddIdentity($"{identity}:series:{series}", chart.Series[series].Id);
                }
                else
                {
                    var shape = entry.Shape!;
                    anchor = shape.Anchor;
                    drawing.Add(CreateWorksheetAnchor(anchor, WriteWorksheetObject(grid, shape, nextId++), shape.PrintWithSheet));
                    AddIdentity(DrawingIdentity(index, order), shape.Id);
                }
                order++;
                if (anchor.Absolute is null && anchor.Behavior != WorksheetChartAnchorBehavior.Fixed)
                {
                    lastRow = Math.Max(lastRow, Math.Max(anchor.From.Cell.Row, anchor.To?.Cell.Row ?? -1));
                    lastColumn = Math.Max(lastColumn, Math.Max(anchor.From.Cell.Column, anchor.To?.Cell.Column ?? -1));
                }
            }
            changes.Add(sheet.Id, structure with
            {
                DrawingPart = drawingPart, ChartParts = chartParts.ToImmutable(), DrawingAppendOrder = order,
                LastDrawingRow = lastRow, LastDrawingColumn = lastColumn
            });
        }
        return changes;

        void AddIdentity(string key, Guid id) =>
            identities.Add(new XElement(Id + "object", new XAttribute("key", key), new XAttribute("id", id)));
    }

    private static void RefreshPastedChartCaches(PackageReader package, WorkbookDocument book, WorkbookPackageLayout layout,
        Dictionary<string, XElement> parts)
    {
        WorkbookCalculation? calculation = null;
        HashSet<string>? uniqueCharts = null;
        foreach (var sheet in book.Sheets)
        {
            if (!layout.Worksheets.TryGetValue(sheet.Id, out var native) || native.Structure.ChartParts.IsEmpty) continue;
            foreach (var chart in sheet.Charts)
            {
                string prefix = $"{AppendedChartPartPrefix}{chart.Id:N}";
                string? part = native.Structure.ChartParts.FirstOrDefault(path =>
                {
                    string name = Path.GetFileNameWithoutExtension(path);
                    return name.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith(prefix + "-", StringComparison.OrdinalIgnoreCase);
                });
                if (part is null || !(uniqueCharts ??= package.UniqueRelatedParts("chart")).Contains(part)) continue;
                package.CheckCancellation();
                var nativeChart = parts.GetValueOrDefault(part) ?? package.Xml(part);
                calculation ??= new WorkbookCalculation(book);
                var currentChart = WriteWorksheetChart(calculation.CalculateChart(sheet.Id, chart));
                var references = currentChart.Descendants().Where(IsChartReference).ToLookup(ReferenceKey);
                bool changed = false;
                foreach (var reference in nativeChart.Descendants().Where(IsChartReference).ToArray())
                {
                    var cacheName = ChartXml + (reference.Name.LocalName == "numRef" ? "numCache" : "strCache");
                    var fresh = references[ReferenceKey(reference)].FirstOrDefault()?.Element(cacheName);
                    var previous = reference.Element(cacheName);
                    if (fresh is null || previous is not null && (!CanReplaceCache(previous) || XNode.DeepEquals(previous, fresh))) continue;
                    if (previous is not null) previous.ReplaceWith(new XElement(fresh));
                    else reference.Element(ChartXml + "f")!.AddAfterSelf(new XElement(fresh));
                    changed = true;
                }
                if (changed) parts[part] = nativeChart;
            }
        }

        static bool IsChartReference(XElement element) =>
            (element.Name == ChartXml + "numRef" || element.Name == ChartXml + "strRef") && element.Element(ChartXml + "f") is not null;

        static (XName Kind, XName? Container, string Formula) ReferenceKey(XElement element) =>
            (element.Name, element.Parent?.Name, element.Element(ChartXml + "f")!.Value);

        static bool CanReplaceCache(XElement cache) => cache.Elements().All(item =>
            item.Name == ChartXml + "pt" ? item.Elements().Count() == 1 && item.Element(ChartXml + "v") is { HasElements: false } :
            !item.HasElements && (item.Name == ChartXml + "ptCount" || item.Name == ChartXml + "formatCode"));
    }

    private static WorkbookPackageLayout UpdatedWorkbookDrawingLayout(byte[] bytes, WorkbookDocument book, WorkbookPackageLayout layout,
        IReadOnlyDictionary<Guid, WorksheetStructureSource> structures, CancellationToken token)
    {
        using var package = new PackageReader(bytes, token);
        var sheets = layout.Worksheets.ToBuilder();
        var copies = layout.CopySources.ToBuilder();
        var reserved = layout.ReservedWorksheetParts.ToBuilder();
        foreach (var sheet in book.Sheets)
        {
            if (!structures.TryGetValue(sheet.Id, out var structure)) continue;
            var native = sheets[sheet.Id];
            sheets[sheet.Id] = native with { Structure = structure };
            copies[sheet.Id] = ReadWorksheetCopySource(package, native.Part, chart: false, sheet.Cells.Values.Count(cell => cell.IsFormula));
            reserved.Add(structure.DrawingPart!);
            reserved.UnionWith(structure.ChartParts);
        }
        var copySources = copies.ToImmutable();
        return layout with
        {
            Worksheets = sheets.ToImmutable(), CopySources = copySources, ReservedWorksheetParts = reserved.ToImmutable(),
            WorksheetIdentities = package.WorksheetIdentities,
            WorksheetRemovalDependencies = ReadWorksheetRemovalDependencies(package, layout.WorkbookPart,
                package.Xml(layout.WorkbookPart, mainDocument: true), copySources)
        };
    }
}
