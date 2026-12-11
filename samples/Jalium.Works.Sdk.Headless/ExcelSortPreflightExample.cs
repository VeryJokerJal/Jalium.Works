using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

internal static class ExcelSortPreflightExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var a2 = new CellAddress(1, 0);
        var b2 = new CellAddress(1, 1);
        var a3 = new CellAddress(2, 0);
        var b3 = new CellAddress(2, 1);
        var first = new CellStyle(Fill: "#CCEEAA") { Locked = false };
        var second = new CellStyle(Fill: "#AACCFF") { Locked = false };
        var sheet = Worksheet.Create("Orders") with
        {
            Protection = new(AllowSort: true),
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(new(0, 0), new("Region")).Add(new(0, 1), new("Units"))
                .Add(a2, new("Zulu", Style: first)).Add(b2, new("3", CellValueKind.Number, first))
                .Add(a3, new("Alpha", Style: second)).Add(b3, new("9", CellValueKind.Number, second))
        };
        var workbook = new WorkbookDocument(Guid.NewGuid(), [sheet]);
        await using var session = ExcelSdk.FromDocument(workbook);
        var initial = session.GetSnapshot();
        var sort = new SortRows(sheet.Id, new(new(0, 0), b3), [new(0)], FirstRowIsHeader: true);
        var approval = await ExcelSdk.PreflightSortAsync(session, sort, cancellationToken: token);
        if (!approval.IsReady || approval.Status != WorksheetSortPreflightStatus.Ready ||
            approval.DataRange != new CellRange(a2, b3) || !ReferenceEquals(initial, session.GetSnapshot()) || session.Undo())
            throw new InvalidDataException("Sort preflight changed the worksheet or reported the wrong approved range.");

        var operation = Guid.NewGuid();
        var applied = ExcelSdk.ApplySortWithPreflight(session, approval, operation);
        if (!applied.Changed || applied.Revision != initial.Revision + 1 ||
            ExcelSdk.ApplySortWithPreflight(session, approval, operation) != applied)
            throw new InvalidDataException("The approved sort did not commit exactly once.");

        var sorted = ExcelSdk.GetDocument(session).Sheets[0];
        if (sorted.Cells[a2].Input != "Alpha" || sorted.Cells[b2].Input != "9" || sorted.Cells[a2].Style != first ||
            sorted.Cells[a3].Input != "Zulu" || sorted.Cells[b3].Input != "3" || sorted.Cells[a3].Style != second)
            throw new InvalidDataException("The approved sort moved records without retaining the protected formatting.");

        var restrictedSheet = sheet with { Cells = sheet.Cells.SetItem(b3, sheet.Cells[b3] with { Style = second with { Locked = true } }) };
        await using var restricted = ExcelSdk.FromDocument(workbook with { Sheets = [restrictedSheet] });
        var blocked = await ExcelSdk.PreflightSortAsync(restricted, sort, cancellationToken: token);
        if (blocked.Status != WorksheetSortPreflightStatus.Blocked || blocked.Diagnostic is not { Code: "WORKSHEET_PROTECTED", Location: "B3" })
            throw new InvalidDataException("Sort preflight did not report the locked cell before editing.");
        try
        {
            ExcelSdk.ApplySortWithPreflight(restricted, blocked);
            throw new InvalidDataException("A blocked sort unexpectedly applied.");
        }
        catch (WorksSdkException error) when (error.Diagnostic.Code == "WORKSHEET_PROTECTED")
        {
            if (restricted.GetSnapshot().Revision != blocked.Revision || restricted.Undo())
                throw new InvalidDataException("The blocked sort changed the protected worksheet.");
        }

        Console.WriteLine("WORKS_EXCEL_SORT_PREFLIGHT_OK");
    }
}
