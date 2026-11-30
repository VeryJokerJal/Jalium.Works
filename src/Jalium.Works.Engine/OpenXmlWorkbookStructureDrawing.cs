using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static Worksheet ReadStructureGrid(XElement sheet, XElement data, Worksheet model)
    {
        var heights = ImmutableDictionary.CreateBuilder<int, double>();
        var widths = ImmutableDictionary.CreateBuilder<int, double>();
        foreach (var row in data.Elements(data.Name.Namespace + "row"))
        {
            double value = Number(Attr(row, "ht"), -1);
            if (value > 0) heights[Integer(Attr(row, "r")) - 1] = value;
        }
        foreach (var column in NativeWorksheetColumns(sheet))
        {
            double value = Number(Attr(column, "width"), -1);
            if (value <= 0) continue;
            int first = Integer(Attr(column, "min")) - 1, last = Integer(Attr(column, "max")) - 1;
            for (int index = first; index <= last; index++) widths[index] = value;
        }
        return new Worksheet(model.Id, model.Name, ImmutableDictionary<CellAddress, Cell>.Empty)
        {
            RowHeights = heights.ToImmutable(), ColumnWidths = widths.ToImmutable(), DefaultRowHeight = model.DefaultRowHeight
        };
    }

    private static bool PatchStructureDrawing(IReadOnlyList<XElement> anchors, WorksheetStructureChange change,
        Worksheet? nativeBefore, NativeGridVisibility? visibilityBefore, (int Digit, double Width) metrics,
        XElement sheet, XElement data, CancellationToken token)
    {
        WorksheetGridLayout? oldGrid = null, newGrid = null;
        bool changed = false;
        foreach (var target in anchors)
        {
            token.ThrowIfCancellationRequested();
            if (!TryReadChartAnchor(target, out var original))
                throw new InvalidDataException("无法读取需要移动的原生绘图锚点。");
            if (original.Absolute is not null) continue;
            var revised = original with { From = original.Behavior == WorksheetChartAnchorBehavior.Fixed ? original.From : Move(original.From) };
            if (original.To is { } last)
            {
                if (original.Behavior == WorksheetChartAnchorBehavior.MoveAndResize)
                    revised = revised with { To = Move(last) };
                bool crossesMove = change.Reorder is { } move &&
                    !move.IsTranslation(change.Coordinate(original.From.Cell), change.Coordinate(last.Cell));
                if (original.Behavior != WorksheetChartAnchorBehavior.MoveAndResize || crossesMove || !WorkbookCharts.ValidAnchor(revised))
                {
                    if (nativeBefore is null || visibilityBefore is null)
                        throw new InvalidDataException("无法测量需要移动的绘图。");
                    if (newGrid is null)
                    {
                        var nativeAfter = ReadStructureGrid(sheet, data, nativeBefore);
                        var visibilityAfter = ReadNativeGridVisibility(sheet, data, nativeAfter);
                        oldGrid = new WorksheetGridLayout(nativeBefore, visibilityBefore.Rows, visibilityBefore.Columns, null, metrics.Digit, metrics.Width);
                        newGrid = new WorksheetGridLayout(nativeAfter, visibilityAfter.Rows, visibilityAfter.Columns, null, metrics.Digit, metrics.Width);
                    }
                    if (original.Behavior != WorksheetChartAnchorBehavior.MoveAndResize)
                        revised = WorkbookCharts.ResizeAnchor(original, revised, oldGrid!, newGrid);
                    else
                    {
                        var bounds = oldGrid!.ChartBounds(original);
                        revised = WorkbookCharts.WithMeasuredExtent(revised, newGrid, bounds.Width, bounds.Height);
                    }
                }
            }
            if (revised == original) continue;
            if (!WorkbookCharts.ValidAnchor(revised)) throw new InvalidDataException("行列编辑使绘图超出锚点范围。");
            var ns = target.Name.Namespace;
            if (original.From != revised.From) SetNativeDrawingMarker(target.Element(ns + "from")!, revised.From);
            if (original.To != revised.To && target.Element(ns + "to") is { } end)
            {
                if (revised.To is { } marker) SetNativeDrawingMarker(end, marker);
                else
                {
                    target.Name = ns + "oneCellAnchor";
                    target.SetAttributeValue("editAs", null);
                    end.ReplaceWith(new XElement(ns + "ext", new XAttribute("cx", revised.Width), new XAttribute("cy", revised.Height)));
                }
            }
            changed = true;
        }
        return changed;

        WorksheetChartMarker Move(WorksheetChartMarker marker)
        {
            int? position = change.MoveCoordinate(change.Coordinate(marker.Cell));
            if (position is null && change.Insert) throw new InvalidDataException("插入将绘图锚点移出工作表。");
            return marker with { Cell = change.At(marker.Cell, position ?? change.Index) };
        }
    }
}
