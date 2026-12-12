using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

internal static class WorksheetCharactersExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var sheet = Worksheet.Create("Text") with
        {
            Cells = new Dictionary<CellAddress, Cell>
            {
                [new(0, 0)] = new("单🧭007"),
                [new(1, 0)] = new("单🚀012"),
                [new(0, 1)] = new("=MID(A1:A2,3,3)"),
                [new(0, 2)] = new("""=TEXT(NUMBERVALUE(B1),"00000")"""),
                [new(1, 2)] = new("""=MIDB("京A",3,1)"""),
                [new(2, 2)] = new("=UNICHAR(UNICODE(MID(A1,2,1)))"),
                [new(3, 2)] = new("""=SEARCH("单?0",A1)""")
            }.ToImmutableDictionary()
        };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        const string draft = "=MID(A1,";
        if (ExcelSdk.GetFormulaHint(session, sheet.Id, draft, draft.Length) is not { ArgumentIndex: 1, Parameter: "start_num" })
            throw new InvalidDataException("Parameter help did not identify the position argument.");
        using var copy = new MemoryStream();
        await session.SaveCopyAsync(copy, DocumentFormat.Xlsx, cancellationToken: token);
        copy.Position = 0;
        await using var restored = await ExcelSdk.OpenAsync(copy, new WorksOpenOptions("Text.xlsx"), token);
        var workbook = ExcelSdk.GetDocument(restored);
        var calculation = new WorkbookCalculation(workbook);
        Guid id = workbook.Sheets.Single().Id;
        if (calculation.Value(id, new(0, 1)) != FormulaValue.String("007") ||
            calculation.Value(id, new(1, 1)) != FormulaValue.String("012") ||
            calculation.Value(id, new(0, 2)) != FormulaValue.String("00007") ||
            calculation.Value(id, new(1, 2)) != FormulaValue.String("A") ||
            calculation.Value(id, new(2, 2)) != FormulaValue.String("🧭") ||
            calculation.Value(id, new(3, 2)) != FormulaValue.Numeric(1))
            throw new InvalidDataException("Text, byte positions or formula types changed after reopening.");
        Console.WriteLine("Verified Excel text functions, Unicode, DBCS, spilling and parameter help.");
    }
}
