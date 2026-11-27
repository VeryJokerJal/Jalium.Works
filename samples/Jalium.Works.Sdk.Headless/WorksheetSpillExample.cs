using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

internal static class WorksheetSpillExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var anchor = new CellAddress(0, 3);
        var obstruction = new CellAddress(1, 3);
        var sum = new CellAddress(0, 4);
        var sheet = Worksheet.Create("Dynamic sales") with
        {
            Cells = new Dictionary<CellAddress, Cell>
            {
                [new(0, 0)] = new("8"), [new(0, 1)] = new("1"),
                [new(1, 0)] = new("2"), [new(1, 1)] = new("0"),
                [new(2, 0)] = new("6"), [new(2, 1)] = new("1"),
                [anchor] = new("=SORT(FILTER(A1:A3,B1:B3>0))"), [obstruction] = new("Pending"),
                [sum] = new("=SUM(D1#)")
            }.ToImmutableDictionary()
        };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        if (ExcelSdk.GetSpill(session, sheet.Id, anchor) is not { Blockage: WorksheetSpillBlockage.OccupiedCell } blocked ||
            blocked.Obstruction != obstruction || blocked.Range != new CellRange(anchor, obstruction))
            throw new InvalidDataException("The workbook did not report its blocked spill.");
        Write(session, sheet.Id, obstruction, null);

        foreach (var format in new[] { DocumentFormat.Xlsx, DocumentFormat.Works })
        {
            using var copy = new MemoryStream();
            await session.SaveCopyAsync(copy, format, cancellationToken: token);
            copy.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(copy, new WorksOpenOptions("Dynamic" + DocumentStore.Extension(format)), token);
            var workbook = ExcelSdk.GetDocument(reopened);
            var reopenedSheet = workbook.Sheets[0];
            var calculation = new WorkbookCalculation(workbook);
            if (reopenedSheet.Cells.ContainsKey(obstruction) || !calculation.IsSpillDestination(reopenedSheet.Id, obstruction) ||
                calculation.Value(reopenedSheet.Id, obstruction).Number != 8 || calculation.Value(reopenedSheet.Id, sum).Number != 14)
                throw new InvalidDataException("The spill and its dependent formula did not round-trip.");
            try
            {
                Write(reopened, reopenedSheet.Id, obstruction, new("Rejected"));
            }
            catch (WorksSdkException error) when (error.Diagnostic.Code == "SPILL_DESTINATION_READ_ONLY")
            {
                continue;
            }
            throw new InvalidDataException("A projected spill destination unexpectedly accepted input.");
        }

        Console.WriteLine("Reopened native XLSX and JWORK spills with read-only projections, blockage recovery and exact spill references.");
    }

    private static void Write(WorksSession session, Guid sheetId, CellAddress address, Cell? value) =>
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "example.spill",
            [new SetCells(sheetId, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(address, value))]));
}
