using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

internal static class ExcelNotesExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        await using var workbook = ExcelSdk.Create();
        var sheet = ExcelSdk.GetDocument(workbook).Sheets[0];
        var note = new WorksheetNote(Guid.NewGuid(), "Project review", "Confirm this source before publishing.", IsPinned: true);
        var original = new CellAddress(3, 2);
        var moved = new CellAddress(5, 3);
        Apply(new SetWorksheetNote(sheet.Id, original, note));
        Apply(new InsertWorksheetAxis(sheet.Id, WorksheetAxis.Row, 1, 2),
            new InsertWorksheetAxis(sheet.Id, WorksheetAxis.Column, 1, 1));
        if (ExcelSdk.GetNotes(workbook, sheet.Id).GetValueOrDefault(moved) != note)
            throw new InvalidDataException("Worksheet note did not move with its original cell.");
        Apply(new SetWorksheetNote(sheet.Id, moved, null));
        if (ExcelSdk.GetNotes(workbook, sheet.Id).ContainsKey(moved) || !workbook.Undo())
            throw new InvalidDataException("The note could not be removed and restored.");

        foreach (var (format, name) in new[] { (DocumentFormat.Xlsx, "notes.xlsx"), (DocumentFormat.Works, "notes.jwork") })
        {
            using var output = new MemoryStream();
            await workbook.SaveCopyAsync(output, format, cancellationToken: token);
            output.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(output, new WorksOpenOptions(name), token);
            if (ExcelSdk.GetNotes(reopened, sheet.Id).GetValueOrDefault(moved) != note)
                throw new InvalidDataException("The workbook note or its anchor changed on reopen.");
        }
        Console.WriteLine("Reopened native XLSX worksheet notes after row and column edits and undo.");

        void Apply(params DocumentEdit[] edits) => workbook.ApplyCommands(new ApplyRequest(workbook.DocumentId,
            workbook.GetSnapshot().Revision, Guid.NewGuid(), "sdk-notes", [.. edits]));
    }
}
