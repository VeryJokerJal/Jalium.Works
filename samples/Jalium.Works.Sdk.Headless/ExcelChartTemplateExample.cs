using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

internal static class ExcelChartTemplateExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        await using var session = ExcelSdk.Create();
        var sheet = ExcelSdk.GetDocument(session).Sheets[0];
        string[,] data =
        {
            { "Month", "Orders", "Shipped" }, { "Jan", "180", "=B2-15" },
            { "Feb", "200", "182" }, { "Mar", "240", "220" }
        };
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
        for (int row = 0; row < data.GetLength(0); row++)
        for (int col = 0; col < data.GetLength(1); col++)
            cells.Add(new(row, col), new Cell(data[row, col]));
        Apply(new SetCells(sheet.Id, cells.ToImmutable()));
        var range = new CellRange(new(0, 0), new(3, 2));
        var original = ExcelSdk.CreateChart(session, sheet.Id, range, WorksheetChartKind.Column, "Volume") with
            { Anchor = new(new(new CellAddress(5, 0))) };
        var copy = ExcelSdk.CreateChart(session, sheet.Id, range, WorksheetChartKind.Line, "New report") with
            { Anchor = new(new(new CellAddress(22, 0))), Formatting = new(Description: "Target description") };
        Apply(new SetWorksheetChart(sheet.Id, original.Id, original), new SetWorksheetChart(sheet.Id, copy.Id, copy));
        ExcelSdk.SetChartPalette(session, sheet.Id, original.Id, WorksheetChartPalette.Ocean);
        var table = new WorksheetChartDataTable(VerticalBorders: false);
        ExcelSdk.SetChartDataTable(session, sheet.Id, original.Id, table);
        byte[] file = ExcelSdk.CaptureChartTemplate(session, sheet.Id, original.Id).ToCrtx(token);
        var template = WorksheetChartTemplate.FromCrtx(file, token);
        ExcelSdk.ApplyChartTemplate(session, sheet.Id, copy.Id, template, session.GetSnapshot().Revision);
        Verify(session, "165");
        if (!session.Undo() || ExcelSdk.CalculateChart(session, sheet.Id, copy.Id).Chart.Kind != WorksheetChartKind.Line ||
            !session.Redo()) throw new InvalidDataException("Chart design history failed.");
        Apply(new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(1, 1), new Cell("225"))));
        Verify(session, "210");
        foreach (var (format, name) in new[] { (Format.Xlsx, "orders.xlsx"), (Format.Works, "orders.jwork") })
        {
            using var output = new MemoryStream();
            await session.SaveCopyAsync(output, format, cancellationToken: token);
            output.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(output, new WorksOpenOptions(name), token);
            Verify(reopened, "210");
            using var pdf = new MemoryStream();
            await reopened.ExportAsync(pdf, "Orders", cancellationToken: token);
            if (pdf.Length == 0) throw new InvalidDataException("Empty report.");
        }
        Console.WriteLine("WORKS_EXCEL_TEMPLATE_TABLE_OK");

        void Apply(params DocumentEdit[] edits) => session.ApplyCommands(new(session.DocumentId,
            session.GetSnapshot().Revision, Guid.NewGuid(), "template", [.. edits]));

        void Verify(WorksSession current, string shipped)
        {
            var projection = ExcelSdk.CalculateChart(current, sheet.Id, copy.Id);
            var values = projection.GetDataTable(CultureInfo.InvariantCulture);
            var chart = projection.Chart;
            if (projection.HasWarnings || chart.Kind != original.Kind || chart.Title != copy.Title ||
                chart.Series[1].Id != copy.Series[1].Id || chart.Formatting?.Description != copy.Formatting!.Description ||
                chart.Formatting?.DataTable != table || chart.Series[1].Formatting?.Color != "#009890" ||
                values.Category(0) != "Jan" || values.SeriesName(1) != "Shipped" || values.Value(1, 0) != shipped)
                throw new InvalidDataException("Live chart data, template styles or target identity changed.");
        }
    }
}
