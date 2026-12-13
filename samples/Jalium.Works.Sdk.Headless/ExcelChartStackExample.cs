using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

internal static class ExcelChartStackExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        await using var session = ExcelSdk.Create();
        var sheet = ExcelSdk.GetDocument(session).Sheets[0];
        string[,] sales =
        {
            { "Period", "Online", "Store", "Plan" },
            { "Q1", "60", "=B2/2", "100" },
            { "Q2", "-12", "48", "90" },
            { "Q3", "0", "0", "80" }
        };
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
        for (int row = 0; row < sales.GetLength(0); row++)
        for (int col = 0; col < sales.GetLength(1); col++)
            cells.Add(new(row, col), new Cell(sales[row, col]));
        Apply(new SetCells(sheet.Id, cells.ToImmutable()));
        var chart = ExcelSdk.CreateChart(session, sheet.Id, new(new(0, 0), new(3, 3)), WorksheetChartKind.Column, "Sales");
        Apply(new SetWorksheetChart(sheet.Id, chart.Id, chart));
        ExcelSdk.SetChartGrouping(session, sheet.Id, chart.Id, WorksheetChartGrouping.Stacked);
        var copy = ExcelSdk.CopyChart(session, sheet.Id, chart.Id);
        if (copy.Chart.Grouping != WorksheetChartGrouping.Stacked ||
            ExcelSdk.CalculateChart(session, sheet.Id, chart.Id).GetStackedPoints(2)[0]?.End != 190)
            throw new InvalidDataException("The editable copy lost its stack.");
        var group = new WorksheetComboSeries(WorksheetChartKind.Column) { Grouping = WorksheetChartGrouping.PercentStacked };
        ExcelSdk.SetChartCombination(session, sheet.Id, chart.Id, new Dictionary<Guid, WorksheetComboSeries>
        {
            [chart.Series[0].Id] = group, [chart.Series[1].Id] = group,
            [chart.Series[2].Id] = new(WorksheetChartKind.Line, SecondaryAxis: true)
        }, expectedRevision: session.GetSnapshot().Revision);
        var template = ExcelSdk.CaptureChartTemplate(session, sheet.Id, chart.Id);
        var restored = WorksheetChartTemplate.FromCrtx(template.ToCrtx(token), token);
        if (restored.ApplyTo(chart).Series[0].Combo != group || !session.Undo() || !session.Redo())
            throw new InvalidDataException("Chart grouping history or CRTX layout changed.");
        Apply(new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(1, 1), new Cell("120"))));
        foreach (var (format, name) in new[] { (Format.Xlsx, "sales.xlsx"), (Format.Works, "sales.jwork") })
        {
            using var output = new MemoryStream();
            await session.SaveCopyAsync(output, format, cancellationToken: token);
            output.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(output, new WorksOpenOptions(name), token);
            var view = ExcelSdk.CalculateChart(reopened, sheet.Id, chart.Id);
            var online = view.GetStackedPoints(0);
            var store = view.GetStackedPoints(1);
            if (view.HasWarnings || view.Chart.Series[0].Combo != group || view.Series[1].Values.Points[0].Value.Number != 60 ||
                store[0]?.End != 1 || online[1]?.End != -.2 || store[1]?.Start != 0 || store[1]?.End != .8 ||
                store[2]?.End != 0 || view.Chart.Series[2].Combo?.SecondaryAxis != true)
                throw new InvalidDataException("Stacked chart totals, sources or axes changed.");
        }
        Console.WriteLine("WORKS_EXCEL_STACK_OK");

        void Apply(DocumentEdit edit) => session.ApplyCommands(new(session.DocumentId,
            session.GetSnapshot().Revision, Guid.NewGuid(), "sales", [edit]));
    }
}
