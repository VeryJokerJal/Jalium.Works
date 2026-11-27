using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

internal static class WorksheetLambdaExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        const string definition = "=LAMBDA(height,LET(rate,4,MAP(SEQUENCE(height),LAMBDA(value,rate*value))))";
        var sheet = Worksheet.Create("Running total") with
        {
            Cells = new Dictionary<CellAddress, Cell>
            {
                [new(0, 0)] = new("=RowsAtRate(3)"),
                [new(0, 2)] = new("=REDUCE(0,A1#,LAMBDA(total,item,total+item))"),
                [new(0, 4)] = new("=SCAN(0,A1#,LAMBDA(total,item,total+item))")
            }.ToImmutableDictionary()
        };
        var workbook = new WorkbookDocument(Guid.NewGuid(), [sheet])
        {
            DefinedNames = [new(Guid.NewGuid(), "RowsAtRate", null, definition)]
        };
        await using var author = ExcelSdk.FromDocument(workbook);
        foreach (var format in new[] { DocumentFormat.Xlsx, DocumentFormat.Works })
        {
            using var copy = new MemoryStream();
            await author.SaveCopyAsync(copy, format, cancellationToken: token);
            copy.Position = 0;
            await using var restored = await ExcelSdk.OpenAsync(copy, new WorksOpenOptions("Lambda" + DocumentStore.Extension(format)), token);
            var opened = ExcelSdk.GetDocument(restored);
            var reopenedSheet = opened.Sheets.Single();
            var calculation = new WorkbookCalculation(opened);
            var last = new CellAddress(2, 0);
            if (opened.DefinedNames.Single().Formula != definition || reopenedSheet.Cells.ContainsKey(last) ||
                ExcelSdk.GetSpill(restored, reopenedSheet.Id, last) is not { Rows: 3, Columns: 1 } ||
                calculation.Value(reopenedSheet.Id, last).Number != 12 ||
                calculation.Value(reopenedSheet.Id, new(0, 2)).Number != 24 ||
                calculation.Value(reopenedSheet.Id, new(1, 4)).Number != 12 ||
                calculation.Value(reopenedSheet.Id, new(2, 4)).Number != 24)
                throw new InvalidDataException("A named formula or its array callback changed after reopening.");
        }

        Console.WriteLine("Reopened named LAMBDA, LET, MAP, REDUCE and SCAN formulas in native XLSX and JWORK.");
    }
}
