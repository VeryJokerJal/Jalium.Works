using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

internal static class SpreadsheetProtectionExample
{
    private const string SyntheticPassword = "local-example-protection";

    internal static async Task VerifyAsync(CancellationToken token)
    {
        var book = Create();
        await using var workbook = ExcelSdk.FromDocument(book);
        using var copy = new MemoryStream();
        await workbook.SaveCopyAsync(copy, DocumentFormat.Xlsx, cancellationToken: token);
        copy.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(copy, new WorksOpenOptions("protected.xlsx"), token);
        var sheet = book.Sheets[0];
        try
        {
            reopened.ApplyCommands(new(reopened.DocumentId, 0, Guid.NewGuid(), "sdk-sample", [ReplaceProtectedCell(sheet.Id)]));
            throw new InvalidDataException("The XLSX protection did not reject an edit to a locked cell.");
        }
        catch (WorksSdkException error) when (error.Diagnostic.Code == "WORKSHEET_PROTECTED")
        {
        }
        if (reopened.GetSnapshot().Revision != 0 ||
            !(await ExcelSdk.RemoveWorksheetProtectionAsync(reopened, sheet.Id, SyntheticPassword, token)).Changed)
            throw new InvalidDataException("The worksheet guard could not be removed by the matching password.");
        reopened.ApplyCommands(new(reopened.DocumentId, 1, Guid.NewGuid(), "sdk-sample", [ReplaceProtectedCell(sheet.Id)]));
        Console.WriteLine("Reopened a protected XLSX, rejected a locked edit and unlocked it with verification.");
    }

    internal static async Task VerifyRemoteAsync(WorksDocumentClient client, CancellationToken token)
    {
        var book = Create();
        await using var local = ExcelSdk.FromDocument(book);
        using var copy = new MemoryStream();
        await local.SaveCopyAsync(copy, DocumentFormat.Xlsx, cancellationToken: token);
        copy.Position = 0;
        var document = await client.ImportAsync(copy, "guarded.xlsx", Guid.NewGuid(), token);
        try
        {
            await client.ApplyCommandsAsync(document.Id, new(document.CurrentVersion.Revision, Guid.NewGuid(),
                [ReplaceProtectedCell(book.Sheets[0].Id)]), token);
            throw new InvalidDataException("The document service accepted an edit to a locked workbook cell.");
        }
        catch (WorksSdkException error) when (error.Diagnostic.Code == "WORKSHEET_PROTECTED")
        {
            Console.WriteLine("Rejected a protected worksheet edit through the revision API.");
        }
    }

    private static SetCells ReplaceProtectedCell(Guid id) => new(id,
        ImmutableDictionary<CellAddress, Cell?>.Empty.Add(default, new Cell("Changed")));

    private static WorkbookDocument Create()
    {
        var sheet = Worksheet.Create("Protected") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(default, new("Original")),
            Protection = new(SpreadsheetProtectionKey.Create(SyntheticPassword))
        };
        return new WorkbookDocument(Guid.NewGuid(), [sheet]);
    }
}
