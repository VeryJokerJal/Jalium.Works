using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

internal static class WorksheetOutlineExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var cells = new Dictionary<CellAddress, Cell>
        {
            [new(0, 0)] = new("Group"), [new(0, 1)] = new("Total"),
            [new(1, 0)] = new("East"), [new(1, 1)] = new("10"),
            [new(2, 0)] = new("East"), [new(2, 1)] = new("15"),
            [new(3, 0)] = new("West"), [new(3, 1)] = new("30"),
            [new(1, 2)] = new("Internal detail")
        }.ToImmutableDictionary();
        var sheet = Worksheet.Create("Outline") with { Cells = cells };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var source = new CellRange(new(0, 0), new(3, 1));
        ExcelSdk.InsertSubtotals(session, new(sheet.Id, source, 0, [1]));
        var outline = ExcelSdk.GetOutline(session, sheet.Id).Group(WorksheetAxis.Column, 2, 3);
        outline = outline.SetCollapsed(outline.Groups[0], true).SetCollapsed(outline.Groups[^1], true);
        ExcelSdk.SetOutline(session, sheet.Id, outline);

        using var copy = new MemoryStream();
        await session.SaveCopyAsync(copy, DocumentFormat.Xlsx, cancellationToken: token);
        copy.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(copy, new WorksOpenOptions("Outline.xlsx"), token);
        var actual = ExcelSdk.GetDocument(reopened);
        Guid sheetId = actual.Sheets[0].Id;
        var selection = ExcelSdk.GetVisibleSelection(reopened, sheetId, new(new(0, 0), new(5, 4)));
        var audit = await ExcelSdk.AuditFormulaAsync(reopened, sheetId, new(3, 1), cancellationToken: token);
        if (!ExcelSdk.GetOutline(reopened, sheetId).Groups.SequenceEqual(outline.Groups) ||
            !selection.Rows.SequenceEqual(new[] { 0, 3, 4, 5 }) || !selection.Columns.SequenceEqual(new[] { 0, 1, 4 }) ||
            audit.Value.Number != 25 || !audit.Precedents.Any(link => link.Range == new CellRange(new(1, 1), new(2, 1))))
            throw new InvalidDataException("The workbook outline, visible positions or native subtotal did not round-trip.");
        Console.WriteLine("Reopened native XLSX row and column outlines with traceable subtotal formulas and visible selection.");
    }
}
