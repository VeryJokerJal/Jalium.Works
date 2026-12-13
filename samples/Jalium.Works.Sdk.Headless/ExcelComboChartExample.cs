using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

internal static class ExcelComboChartExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        await using var session = ExcelSdk.Create();
        var sheet = ExcelSdk.GetDocument(session).Sheets[0];
        string[,] rows =
        {
            { "Quarter", "Revenue", "Margin", "Plan" },
            { "Q1", "2400", "=600/B2", "2200" },
            { "Q2", "2850", "=950/B3", "2600" },
            { "Q3", "3100", "=620/B4", "3000" },
            { "Q4", "3600", "=1440/B5", "3200" }
        };
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
        for (int r = 0; r < rows.GetLength(0); r++)
        for (int c = 0; c < rows.GetLength(1); c++)
            cells.Add(new(r, c), new Cell(rows[r, c]));
        Apply(new SetCells(sheet.Id, cells.ToImmutable()));
        var chart = ExcelSdk.CreateChart(session, sheet.Id, new(new(0, 0), new(4, 3)),
            WorksheetChartKind.Column, "Quarterly results") with
        {
            Anchor = new(new(new CellAddress(6, 0))),
            Formatting = new(ValueAxis: new("Revenue", Minimum: 0, Maximum: 4000, MajorUnit: 1000))
        };
        Apply(new SetWorksheetChart(sheet.Id, chart.Id, chart));
        var mapping = new Dictionary<Guid, WorksheetComboSeries>
        {
            [chart.Series[0].Id] = new(WorksheetChartKind.Column),
            [chart.Series[1].Id] = new(WorksheetChartKind.Line, SecondaryAxis: true),
            [chart.Series[2].Id] = new(WorksheetChartKind.Area)
        };
        var right = new WorksheetChartAxis("Margin", 0, .5, .1, NumberFormat: "0%", LinkNumberFormat: false);
        ExcelSdk.SetChartCombination(session, sheet.Id, chart.Id, mapping, right, session.GetSnapshot().Revision);
        Check(session, .25);
        if (!session.Undo() || ExcelSdk.GetDocument(session).Sheets[0].Charts.Single().Kind != WorksheetChartKind.Column ||
            !session.Redo()) throw new InvalidDataException("Combination edit history failed.");
        Apply(new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(1, 1), new Cell("3000"))));
        Check(session, .2);
        foreach (var (format, file) in new[] { (Format.Xlsx, "results.xlsx"), (Format.Works, "results.jwork") })
        {
            using var bytes = new MemoryStream();
            await session.SaveCopyAsync(bytes, format, cancellationToken: token);
            bytes.Position = 0;
            await using var restored = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions(file), token);
            Check(restored, .2);
            using var pdf = new MemoryStream();
            await restored.ExportAsync(pdf, "Results", cancellationToken: token);
            if (pdf.Length == 0) throw new InvalidDataException("Empty chart export.");
        }
        Console.WriteLine("WORKS_EXCEL_COMBO_AXES_OK");

        void Apply(DocumentEdit edit) => session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision,
            Guid.NewGuid(), "combo", [edit]));

        void Check(WorksSession current, double expected)
        {
            var view = ExcelSdk.CalculateChart(current, sheet.Id, chart.Id);
            if (view.HasWarnings || view.Chart.Kind != WorksheetChartKind.Combo || !view.Chart.HasSecondaryAxis ||
                view.Chart.Formatting?.SecondaryValueAxis != right || view.Chart.Series.Length != 3 ||
                view.Chart.Series.Where((s, i) => s.Id != chart.Series[i].Id || s.Combo != mapping[s.Id]).Any() ||
                view.Series[1].Values.Points[0].Value.Number != expected)
                throw new InvalidDataException("Combination series, order, scales or live values changed.");
        }
    }
}
