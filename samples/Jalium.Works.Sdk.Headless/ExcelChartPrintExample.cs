using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

internal static class ExcelChartPrintExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        await using var session = ExcelSdk.Create();
        var sheet = ExcelSdk.GetDocument(session).Sheets[0];
        var series = new WorksheetChartSeries(Guid.NewGuid(), "Orders",
            new WorksheetChartSource(null) { Cache = [FormulaValue.Numeric(24), FormulaValue.Numeric(36)] });
        var chart = new WorksheetChart(Guid.NewGuid(), "Worksheet chart continuation", WorksheetChartKind.Column,
            new WorksheetChartAnchor(new WorksheetChartMarker(new CellAddress(16, 0)), Width: 3_810_000, Height: 6_191_250),
            [series], ShowLegend: false);
        var excluded = chart with
        {
            Id = Guid.NewGuid(), Title = "Hidden from sheet printing", PrintWithSheet = false,
            Anchor = new WorksheetChartAnchor(default, Absolute: new WorksheetChartPosition(95_250, 95_250))
        };
        var print = new WorksheetPrintSettings
        {
            Paper = WorksheetPaperSize.Letter, Margins = new(.5, .5, .5, .5),
            PrintArea = new CellRange(new CellAddress(0, 0), new CellAddress(42, 5))
        };
        var initial = new WorksheetGridLayout(sheet).ChartBounds(chart.Anchor);
        session.ApplyCommands(new ApplyRequest(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "sdk-sample",
            [new SetWorksheetChart(sheet.Id, chart.Id, chart), new SetWorksheetChart(sheet.Id, excluded.Id, excluded),
             new SetWorksheetRowHeight(sheet.Id, 0, 51), new SetWorksheetPrintSettings(sheet.Id, print)]));

        using var xlsx = new MemoryStream();
        await session.SaveCopyAsync(xlsx, DocumentFormat.Xlsx, cancellationToken: token);
        xlsx.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(xlsx, new WorksOpenOptions("chart-print.xlsx"), token);
        var restored = ExcelSdk.GetDocument(reopened).Sheets[0];
        var bounds = new WorksheetGridLayout(restored).ChartBounds(restored.Charts[0].Anchor);
        if (restored.RowHeights[0] != 51 || bounds.Y != initial.Y + 40 || bounds.Height != initial.Height ||
            restored.Charts[0].Anchor.Kind != WorksheetChartAnchorKind.OneCell ||
            restored.Charts[1].Anchor.Kind != WorksheetChartAnchorKind.Absolute || restored.Charts[1].PrintWithSheet)
            throw new InvalidDataException("XLSX changed the chart layout or print visibility.");

        using var output = new MemoryStream();
        var artifact = await reopened.ExportAsync(output, "Chart print", cancellationToken: token);
        var bytes = artifact.Bytes.ToImmutableArray();
        if (artifact.PageCount != 2 ||
            !(await DocumentOutput.ReadPdfTextAsync(bytes, 1, token)).Contains(chart.Title, StringComparison.Ordinal) ||
            (await DocumentOutput.ReadPdfTextAsync(bytes, 2, token)).Contains(chart.Title, StringComparison.Ordinal) ||
            (await DocumentOutput.ReadPdfTextAsync(bytes, 1, token)).Contains(excluded.Title, StringComparison.Ordinal))
            throw new InvalidDataException("The chart did not render once at its worksheet anchor across the page break.");
        Console.WriteLine("Reopened native worksheet chart anchors and rendered clipped chart continuations in PDF.");
    }
}
