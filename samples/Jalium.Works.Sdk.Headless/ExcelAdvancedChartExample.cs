using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;

internal static class ExcelAdvancedChartExample
{
    internal static async Task RunAsync(CancellationToken token)
    {
        var sheet = Worksheet.Create("门店") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(new(0, 0), new("渠道")).Add(new(0, 1), new("收入"))
                .Add(new(1, 0), new("直营")).Add(new(1, 1), new("480")).Add(new(2, 0), new("线上")).Add(new(2, 1), new("960"))
                .Add(new(3, 0), new("经销")).Add(new(3, 1), new("360"))
        };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var id = Guid.NewGuid();
        CellRange range = new(new(0, 0), new(3, 1));
        ExcelSdk.InsertAdvancedChart(session, sheet.Id, id, range, WorksheetAdvancedChartKind.Pareto, "渠道收入");
        var placement = new WorksheetChartAnchor(new(new(5, 0)));
        ExcelSdk.MoveAdvancedChart(session, sheet.Id, id, placement);
        if (!session.Undo() || !session.Redo()) throw new InvalidDataException("Chart placement history missing.");
        var payload = ExcelSdk.GetDocument(session).Sheets[0].DrawingPassthrough.Single().Parts.Single().Bytes;
        foreach (var format in new[] { DocumentFormat.Xlsx, DocumentFormat.Works })
        {
            using var package = new MemoryStream();
            await session.SaveCopyAsync(package, format, cancellationToken: token);
            package.Position = 0;
            await using var loaded = await ExcelSdk.OpenAsync(package, new("demo" + DocumentStore.Extension(format)), token);
            var first = ExcelSdk.GetDocument(loaded).Sheets[0];
            var chart = ExcelSdk.GetAdvancedCharts(loaded, first.Id).Single();
            if (chart.Anchor != placement || chart.Kind != WorksheetAdvancedChartKind.Pareto ||
                chart.PreviewKind != WorksheetChartPreviewKind.CachedValues ||
                !first.DrawingPassthrough.Single().Parts.Single().Bytes.SequenceEqual(payload))
                throw new InvalidDataException("ChartEx payload or preview changed.");
            using var image = new MemoryStream();
            await DocumentOutput.RenderPagePngAsync(loaded.GetSnapshot(), image, new(1, 72), token);
            if (image.Length < 1024) throw new InvalidDataException("Missing chart page.");
        }
        Console.WriteLine("WORKS_EXCEL_ADVANCED_CHARTS_OK");
    }
}
