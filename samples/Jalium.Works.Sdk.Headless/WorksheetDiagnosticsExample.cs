using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

internal static class WorksheetDiagnosticsExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        const string draft = "=SUMME(Z[-1]S;1,25;*3)";
        var diagnostic = ExcelSdk.DiagnoseFormula(draft, WorksheetFormulaLocale.DeDe, WorkbookReferenceStyle.R1C1, new(4, 2));
        if (diagnostic is not { Code: WorksheetFormulaIssue.ExpectedOperand, Length: 1 } ||
            draft[diagnostic.Start] != '*' || ExcelSdk.DiagnoseFormula("=SUM(1,2") is not { Start: 8, Length: 0 })
            throw new InvalidDataException("The diagnostic range did not match the original draft.");

        var sheet = Worksheet.Create("Errors") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(default, new("=IFNA({#N/A,2,#DIV/0!},7)"))
        };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, DocumentFormat.Xlsx, cancellationToken: token);
        stream.Position = 0;
        await using var copy = await ExcelSdk.OpenAsync(stream, new WorksOpenOptions("Errors.xlsx"), token);
        var workbook = ExcelSdk.GetDocument(copy);
        var calculation = new WorkbookCalculation(workbook);
        var id = workbook.Sheets[0].Id;
        if (calculation.Value(id, default) != FormulaValue.Numeric(7) ||
            calculation.Value(id, new(0, 1)) != FormulaValue.Numeric(2) ||
            calculation.Value(id, new(0, 2)) != FormulaValue.Error("#DIV/0!"))
            throw new InvalidDataException("IFNA did not preserve per-cell errors across an XLSX round trip.");
        Console.WriteLine("Verified Excel formula ranges and IFNA error propagation.");
    }
}
