using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

internal static class WorksheetPivotExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var source = Worksheet.Create("Orders") with
        {
            Cells = new Dictionary<CellAddress, Cell>
            {
                [new(0, 0)] = new("Region"), [new(0, 1)] = new("Channel"), [new(0, 2)] = new("Amount"),
                [new(1, 0)] = new("West"), [new(1, 1)] = new("Online"), [new(1, 2)] = new("20"),
                [new(2, 0)] = new("East"), [new(2, 1)] = new("Retail"), [new(2, 2)] = new("10"),
                [new(3, 0)] = new("West"), [new(3, 1)] = new("Online"), [new(3, 2)] = new("40")
            }.ToImmutableDictionary()
        };
        var report = Worksheet.Create("Summary");
        var pivot = new WorkbookPivotDefinition(Guid.NewGuid(), "SalesSummary", new(source.Id, new(new(0, 0), new(3, 2))),
            new(0, 0), [0], [1], [new(2, WorkbookPivotAggregate.Sum)]);
        var west = new CellAddress(1, 1);
        var total = new CellAddress(3, 3);
        await using var author = ExcelSdk.FromDocument(new(Guid.NewGuid(), [source, report]));
        ExcelSdk.SetPivot(author, report.Id, pivot, expectedRevision: 0);
        foreach (var format in new[] { DocumentFormat.Xlsx, DocumentFormat.Works })
        {
            using var copy = new MemoryStream();
            await author.SaveCopyAsync(copy, format, cancellationToken: token);
            copy.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(copy, new WorksOpenOptions("Pivot" + DocumentStore.Extension(format)), token);
            var restored = ExcelSdk.GetPivotTables(reopened, report.Id).Single();
            var projection = ExcelSdk.PreviewPivot(reopened, report.Id, restored.Definition);
            var detail = ExcelSdk.DrillDownPivot(reopened, report.Id, restored.Definition.Id, west);
            if (projection.ValueAt(total).Number != 70 || detail.SourceSheetId != source.Id ||
                !detail.Records.Select(record => record.Row).SequenceEqual(new[] { 1, 3 }))
                throw new InvalidDataException("The PivotTable or its cached source rows changed after reopening.");

            reopened.ApplyCommands(new(reopened.DocumentId, 0, Guid.NewGuid(), "example.pivot",
                [new SetCells(source.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(1, 2), new("50")))]));
            if (ExcelSdk.PreviewPivot(reopened, report.Id, restored.Definition).ValueAt(total).Number != 70)
                throw new InvalidDataException("Source edits unexpectedly changed the unrefreshed PivotTable.");
            ExcelSdk.RefreshPivot(reopened, report.Id, restored.Definition.Id, expectedRevision: 1);
            if (ExcelSdk.PreviewPivot(reopened, report.Id, restored.Definition).ValueAt(total).Number != 100)
                throw new InvalidDataException("The PivotTable did not refresh to the edited source.");
        }

        Console.WriteLine("Reopened native XLSX and JWORK pivot tables with cached totals, refresh and source drill-down.");
    }
}
