using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

internal static class ExcelBubbleRadarExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        await using var session = ExcelSdk.Create();
        var sheet = ExcelSdk.GetDocument(session).Sheets[0];
        string[,] rows =
        {
            { "Price", "Units", "Revenue", "Metric", "Plan", "Actual" },
            { "12", "45", "=A2*B2", "Reach", "80", "75" },
            { "25", "32", "=A3*B3", "Retention", "62", "78" },
            { "36", "28", "=A4*B4", "Margin", "45", "52" },
            { "52", "12", "=A5*B5", "Delivery", "94", "83" },
            { "66", "18", "=A6*B6", "Service", "77", "90" }
        };
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
        for (int row = 0; row < rows.GetLength(0); row++)
        for (int column = 0; column < rows.GetLength(1); column++)
            cells.Add(new(row, column), new Cell(rows[row, column]));
        Apply(new SetCells(sheet.Id, cells.ToImmutable()));
        var bubble = ExcelSdk.CreateChart(session, sheet.Id, new(new(0, 0), new(5, 2)),
            WorksheetChartKind.Bubble, "Revenue by price and volume") with
        {
            Anchor = new(new(new CellAddress(7, 0))), Bubble = new(115),
            Formatting = new(CategoryAxis: new("Price"), ValueAxis: new("Units"),
                DataLabels: new(false) { ShowBubbleSize = true })
        };
        var radar = ExcelSdk.CreateChart(session, sheet.Id, new(new(0, 3), new(5, 5)),
            WorksheetChartKind.Radar, "Performance") with
        {
            Anchor = new(new(new CellAddress(24, 0))), RadarStyle = WorksheetRadarStyle.Filled,
            Formatting = new(ValueAxis: new(Minimum: 0, Maximum: 100, MajorUnit: 20))
        };
        Apply(new SetWorksheetChart(sheet.Id, bubble.Id, bubble), new SetWorksheetChart(sheet.Id, radar.Id, radar));
        Check(session, 540);
        Apply(new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(1, 1), new Cell("72"))));
        Check(session, 864);

        foreach (var (format, name) in new[] { (Format.Xlsx, "sales.xlsx"), (Format.Works, "sales.jwork") })
        {
            using var bytes = new MemoryStream();
            await session.SaveCopyAsync(bytes, format, cancellationToken: token);
            bytes.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions(name), token);
            Check(reopened, 864);
            if (format == Format.Xlsx)
            {
                var saved = ExcelSdk.GetDocument(reopened).Sheets[0].Charts.Single(item => item.Id == bubble.Id);
                if (saved.Series[0].BubbleSizes!.Cache[0].Number != 864)
                    throw new InvalidDataException("XLSX did not store the updated size cache.");
            }
            using var output = new MemoryStream();
            await reopened.ExportAsync(output, "Sales report", cancellationToken: token);
            if (output.Length == 0) throw new InvalidDataException("Chart export produced an empty PDF.");
        }
        Console.WriteLine("WORKS_EXCEL_BUBBLE_RADAR_OK");

        void Apply(params DocumentEdit[] commands) => session.ApplyCommands(new(session.DocumentId,
            session.GetSnapshot().Revision, Guid.NewGuid(), "charts", [.. commands]));

        void Check(WorksSession current, double revenue)
        {
            var sales = ExcelSdk.CalculateChart(current, sheet.Id, bubble.Id);
            var metrics = ExcelSdk.CalculateChart(current, sheet.Id, radar.Id);
            if (sales.HasWarnings || sales.CountBubbles() != 5 || sales.Chart.Bubble != bubble.Bubble ||
                sales.Series[0].BubbleSizes?.Points[0].Value.Number != revenue ||
                sales.Chart.Formatting?.DataLabels?.ShowBubbleSize != true ||
                metrics.HasWarnings || metrics.Chart.Kind != WorksheetChartKind.Radar ||
                metrics.Chart.RadarStyle != WorksheetRadarStyle.Filled || metrics.Series.Length != 2 ||
                metrics.Series[0].Categories?.Points[2].Value.Text != "Margin")
                throw new InvalidDataException("Chart types, live sources or styles changed.");
        }
    }
}
