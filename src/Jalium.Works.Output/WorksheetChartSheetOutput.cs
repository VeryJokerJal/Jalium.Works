using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private static readonly WorksheetPrintSettings DefaultChartSheetPrint = new() { Orientation = WorksheetPageOrientation.Landscape };

        private void RenderChartSheet(WorksheetPageTarget target, Worksheet sheet, WorkbookCalculation calculation)
        {
            var settings = sheet.PrintSettings ?? DefaultChartSheetPrint;
            var (width, height) = settings.PaperPoints();
            if (BeginWorksheet(target, width, height) is not { } drawing) return;
            var margins = settings.Margins;
            double innerWidth = width - (margins.Left + margins.Right) * 72;
            double innerHeight = height - (margins.Top + margins.Bottom) * 72;
            var layout = new WorksheetGridLayout(sheet);
            var chart = sheet.Charts.FirstOrDefault();
            var advanced = chart is null ? WorksheetAdvancedCharts.Get(sheet).FirstOrDefault() : null;
            var extent = layout.ChartBounds(chart?.Anchor ?? advanced?.Anchor ?? new WorksheetChartAnchor(default, Width: 9_144_000, Height: 5_943_600));
            if (extent.Width > 0 && extent.Height > 0)
            {
                double scale = Math.Min(innerWidth / extent.Width, innerHeight / extent.Height);
                double left = margins.Left * 72 + (innerWidth - extent.Width * scale) / 2;
                double top = margins.Top * 72 + (innerHeight - extent.Height * scale) / 2;
                var clip = new ChartRect(0, 0, extent.Width, extent.Height);
                drawing.Save();
                drawing.Translate((float)left, (float)top);
                drawing.Scale((float)scale);
                drawing.ClipRect(FixedPageRect.Create(0, 0, (float)extent.Width, (float)extent.Height));
                var objects = sheet.Drawings.Where(item => item.PrintWithSheet)
                    .Select(item => new WorksheetPrintObject(item.DrawingOrder, layout.ChartBounds(item.Anchor), Drawing: item));
                if (chart is not null) objects = objects.Append(new(chart.DrawingOrder, extent, Chart: chart));
                if (advanced is { PrintWithSheet: true } && !settings.Draft)
                    objects = objects.Append(new(advanced.DrawingOrder, extent, Advanced: advanced));
                foreach (var item in objects.OrderBy(item => item.Order))
                {
                    if (item.Chart is { } model)
                        WorksheetChartGeometry.Draw(new FixedChartDrawing(drawing, clip, settings.Monochrome),
                            calculation.CalculateChart(sheet.Id, model), extent.Width, extent.Height, culture);
                    else if (item.Advanced is { } preview)
                        DrawAdvancedWorksheetChart(drawing, preview, extent, clip, settings.Monochrome);
                    else if (item.Drawing is { } artwork)
                    {
                        drawing.Save();
                        drawing.Translate((float)(item.Bounds.X - extent.X), (float)(item.Bounds.Y - extent.Y));
                        DrawWorksheetObject(drawing, artwork, item.Bounds, settings.Monochrome);
                        drawing.Restore();
                    }
                }
                drawing.Restore();
                DrawWorksheetPageBands(drawing, sheet.Name, settings, 1, 1);
            }
            target.End();
        }
    }
}
