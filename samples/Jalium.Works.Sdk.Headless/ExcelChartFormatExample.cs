using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;

internal static class ExcelChartFormatExample
{
    internal static async Task<int> RunAsync(string directory, CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        var number = new CellStyle(NumberFormat: CellNumberFormat.Percent);
        var cells = new Dictionary<CellAddress, Cell>
        {
            [new(0, 0)] = new("Quarter"), [new(0, 1)] = new("Margin"),
            [new(1, 0)] = new("Q1"), [new(1, 1)] = new("-.12", Style: number),
            [new(2, 0)] = new("Q2"), [new(2, 1)] = new(".08", Style: number),
            [new(3, 0)] = new("Q3"), [new(3, 1)] = new(".18", Style: number),
            [new(4, 0)] = new("Q4"), [new(4, 1)] = new(".31", Style: number)
        }.ToImmutableDictionary();
        var sheet = Worksheet.Create("Margin") with { Cells = cells };
        var workbook = new WorkbookDocument(Guid.NewGuid(), [sheet]);
        var chart = WorksheetCharts.FromSelection(workbook, sheet.Id, new(new(0, 0), new(4, 1)),
            WorksheetChartKind.Column, "Quarterly margin") with { ShowLegend = true };
        workbook = workbook with { Sheets = [sheet with { Charts = [chart] }] };
        await using var session = ExcelSdk.FromDocument(workbook);
        var axis = new WorksheetChartAxis("Margin", -.3, .45, .15, .05, MajorGridlines: true, MinorGridlines: true,
            NumberFormat: "0%", LinkNumberFormat: false);
        var labels = new WorksheetChartDataLabels(NumberFormat: "0.0%", LinkNumberFormat: false);
        var format = new WorksheetChartFormatting(ValueAxis: axis, DataLabels: labels, LegendPosition: WorksheetChartLegendPosition.Top,
            Description: "Margin improves from a first-quarter loss to 31% in the fourth quarter.");
        var analysis = new WorksheetChartSeriesFormatting("#2C7259", new WorksheetChartLinearTrend("Trend"),
            new WorksheetChartErrorBars(WorksheetChartErrorKind.Fixed, .03));
        ExcelSdk.SetChartFormatting(session, sheet.Id, chart.Id, format);
        ExcelSdk.SetChartSeriesFormatting(session, sheet.Id, chart.Id, chart.Series[0].Id, analysis);

        string xlsxPath = Path.Combine(directory, "excel-chart-format.xlsx");
        await using (var output = File.Create(xlsxPath))
            await session.SaveCopyAsync(output, DocumentFormat.Xlsx, cancellationToken: token);
        string nativePath = Path.Combine(directory, "excel-chart-format.jwork");
        await using (var output = File.Create(nativePath))
            await session.SaveCopyAsync(output, DocumentFormat.Works, cancellationToken: token);

        foreach (string path in new[] { xlsxPath, nativePath })
        {
            await using var reopened = await ExcelSdk.OpenAsync(path, token);
            var restored = ExcelSdk.GetDocument(reopened).Sheets[0].Charts.Single();
            var projection = ExcelSdk.CalculateChart(reopened, sheet.Id, chart.Id);
            if (restored.Formatting?.ValueAxis is not { Minimum: -.3, Maximum: .45, MajorUnit: .15, MinorGridlines: true } ||
                restored.Formatting.Description != format.Description || restored.Formatting.DataLabels != labels ||
                restored.Series.Single().Formatting != analysis ||
                !projection.Series[0].Values.Points.Select(point => point.Value.Number).SequenceEqual(new[] { -.12, .08, .18, .31 }))
                throw new InvalidDataException("The chart format, analysis options or source data changed on reopen.");
        }
        await using (var output = File.Create(Path.Combine(directory, "excel-chart-format.png")))
            await session.RenderPagePngAsync(output, new PngPageOptions(Dpi: 96), cancellationToken: token);
        Console.WriteLine("EXCEL_CHART_FORMAT_OK");
        return 0;
    }
}
