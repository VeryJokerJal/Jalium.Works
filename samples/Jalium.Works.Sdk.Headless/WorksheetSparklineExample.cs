using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

internal static class WorksheetSparklineExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var data = Worksheet.Create("Trend data") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(new(0, 0), new("5")).Add(new(0, 1), new("-4"))
                .Add(new(0, 2), new("12")).Add(new(1, 0), new("3")).Add(new(1, 2), new("6"))
        };
        var output = Worksheet.Create("Trends") with
        {
            PrintSettings = new WorksheetPrintSettings { PrintArea = new(new(1, 3), new(2, 3)) }
        };
        var group = new WorksheetSparklineGroup(Guid.NewGuid(), WorksheetSparklineKind.Column,
            [new(new(1, 3), data.Id, new(new(0, 0), new(0, 2))), new(new(2, 3), data.Id, new(new(1, 0), new(1, 2)))])
        {
            Blanks = WorksheetSparklineBlanks.Gap, ShowAxis = true, Points = WorksheetSparklinePoints.Negative,
            Minimum = new(WorksheetSparklineAxisMode.Group), Maximum = new(WorksheetSparklineAxisMode.Group)
        };
        await using var original = ExcelSdk.FromDocument(new(Guid.NewGuid(), [output, data]));
        ExcelSdk.SetSparklineGroup(original, output.Id, group, expectedRevision: 0);
        foreach (var format in new[] { DocumentFormat.Xlsx, DocumentFormat.Works })
        {
            using var bytes = new MemoryStream();
            await original.SaveCopyAsync(bytes, format, cancellationToken: token);
            bytes.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("Trends" + DocumentStore.Extension(format)), token);
            if (ExcelSdk.GetSparklineGroups(reopened, output.Id).Single().Id != group.Id ||
                ExcelSdk.GetSparkline(reopened, output.Id, new(1, 3)) is not { Bars.Length: 3, Minimum: -4, Maximum: 12 } ||
                ExcelSdk.GetSparkline(reopened, output.Id, new(2, 3)) is not { Bars.Length: 2, Minimum: -4, Maximum: 12 })
                throw new InvalidDataException("The workbook did not preserve the sparkline group or its axis.");
            using var print = new MemoryStream();
            await DocumentOutput.RenderPagePngAsync(new(0, ExcelSdk.GetDocument(reopened)), print, new(1, 96), token);
            if (print.Length < 100)
                throw new InvalidDataException("The sparkline sheet could not be rendered for print.");
            ExcelSdk.DeleteSparkline(reopened, output.Id, group.Id, new(1, 3));
            if (ExcelSdk.GetSparkline(reopened, output.Id, new(1, 3)) is not null || !reopened.Undo())
                throw new InvalidDataException("The single-cell deletion or undo failed.");
        }
        Console.WriteLine("Reopened native Excel sparkline groups and rendered a cell-local trend in print.");
    }
}
