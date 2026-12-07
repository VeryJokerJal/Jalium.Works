using Jalium.Works.Engine;
using Jalium.Works.Excel;

internal static class ExcelDataConnectionExample
{
    internal static async Task<int> RunAsync(string directory, CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        string original = "Item,Qty,Approved\n001,12,TRUE\n002,8,FALSE";
        string update = "Item,Qty,Approved\n001,pending,TRUE";
        string sourcePath = Path.Combine(directory, "data-connection-source.csv");
        string updatePath = Path.Combine(directory, "data-connection-update.csv");
        await File.WriteAllTextAsync(sourcePath, original, token);
        await File.WriteAllTextAsync(updatePath, update, token);

        var sheet = Worksheet.Create("Inventory");
        var workbook = new WorkbookDocument(Guid.NewGuid(), [sheet]);
        await using var session = ExcelSdk.FromDocument(workbook);
        await using (var output = File.Create(Path.Combine(directory, "data-connection-empty.xlsx")))
            await session.SaveCopyAsync(output, DocumentFormat.Xlsx, cancellationToken: token);
        var definition = new WorkbookDataConnectionDefinition(Guid.NewGuid(), "Inventory report",
            new(WorkbookDataConnector.Csv, Path.GetFileName(sourcePath)), sheet.Id, new(1, 1),
            [
                new(WorkbookDataStepKind.ConvertColumn, ["Item"], WorkbookDataType.Text),
                new(WorkbookDataStepKind.SelectColumns, ["Item", "Qty"])
            ]);
        long baseline = session.GetSnapshot().Revision;
        var preview = await ExcelSdk.PreviewBoundDataConnectionAsync(session, definition, new WorkbookFileDataInput(sourcePath),
            cancellationToken: token);
        if (!preview.CanApply || preview.RowCount != 2 || preview.OutputSchema is not
            [{ Name: "Item", Type: WorkbookDataType.Text }, { Name: "Qty", Type: WorkbookDataType.Number }] ||
            preview.Steps.Length != 2 || session.GetSnapshot().Revision != baseline)
            throw new InvalidDataException("The initial local source preview changed the workbook or lost its typed schema.");
        ExcelSdk.ApplyDataConnection(session, preview);

        foreach (var format in new[] { DocumentFormat.Xlsx, DocumentFormat.Works })
        {
            string path = Path.Combine(directory, "data-connection-loaded" + DocumentStore.Extension(format));
            await using (var output = File.Create(path))
                await session.SaveCopyAsync(output, format, cancellationToken: token);
            await using var reopened = await ExcelSdk.OpenAsync(path, token);
            var connection = ExcelSdk.GetDataConnections(reopened).Single();
            var loaded = ExcelSdk.GetDocument(reopened);
            if (connection.Definition.Id != definition.Id || connection.SourceSha256 != preview.SourceSha256 ||
                loaded.Sheets[0].Cells[new(2, 1)].Input != "001")
                throw new InvalidDataException("The connection metadata or text field changed on reopen.");
            var refresh = await ExcelSdk.PreviewBoundDataConnectionAsync(reopened,
                connection.Definition with { Source = connection.Definition.Source with { Label = Path.GetFileName(updatePath) } },
                new WorkbookFileDataInput(updatePath), cancellationToken: token);
            if (!refresh.CanApply || refresh.SchemaChanges is not [{ Column: "Qty", Previous: WorkbookDataType.Number, Current: WorkbookDataType.Text }])
                throw new InvalidDataException("The refresh preview did not report the changed quantity type.");
            ExcelSdk.ApplyDataConnection(reopened, refresh, acceptSchemaChange: true);
            var updated = ExcelSdk.GetDocument(reopened).Sheets[0];
            if (updated.Cells[new(2, 2)].Input != "pending" || updated.Cells.ContainsKey(new(3, 1)) ||
                !reopened.Undo() || !ExcelSdk.GetDocument(reopened).Sheets[0].Cells.ContainsKey(new(3, 1)))
                throw new InvalidDataException("The refresh did not atomically replace the rows or restore them on undo.");
        }
        Console.WriteLine("EXCEL_DATA_CONNECTION_OK");
        return 0;
    }
}
