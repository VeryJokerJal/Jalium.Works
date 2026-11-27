using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

internal static class FormulaAuditExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var config = Worksheet.Create("Inputs") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(Address("A1"), new("Inputs!B1:B3")).Add(Address("B1"), new("7")).Add(Address("B3"), new("6"))
        };
        var summary = Worksheet.Create("Summary") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(Address("A1"), new("=SUM(INDIRECT(Inputs!A1))"))
                .Add(Address("B1"), new("=A1*2"))
                .Add(Address("C1"), new("=1/0")).Add(Address("D1"), new("=C1+5"))
        };
        var book = new WorkbookDocument(Guid.NewGuid(), [config, summary]);
        await using var session = ExcelSdk.FromDocument(book);
        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, DocumentFormat.Xlsx, cancellationToken: token);
        stream.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(stream, new WorksOpenOptions("audit.xlsx"), token);
        var snapshot = reopened.GetSnapshot();
        var reopenedBook = ExcelSdk.GetDocument(reopened, snapshot.Revision);
        var inputs = reopenedBook.Sheets.First(sheet => sheet.Name == "Inputs");
        var report = reopenedBook.Sheets.First(sheet => sheet.Name == "Summary");
        var dependents = await ExcelSdk.AuditFormulaAsync(reopened, inputs.Id, Address("B3"), snapshot.Revision, token);
        var steps = await ExcelSdk.AuditFormulaAsync(reopened, report.Id, Address("B1"), snapshot.Revision, token);
        var error = await ExcelSdk.AuditFormulaAsync(reopened, report.Id, Address("D1"), snapshot.Revision, token);
        if (!dependents.Dependents.Contains(new WorksheetFormulaDependency(report.Id, Range("B1"), 2)) ||
            !steps.Precedents.Contains(new WorksheetFormulaDependency(inputs.Id, Range("B1", "B3"), 2)) ||
            !steps.Steps.Any(step => step.Expression == "INDIRECT(Inputs!A1)" && step.Value.Text == "Inputs!B1:B3") ||
            steps.Value.Number != 26 || error.ErrorSources is not [{ Code: "#DIV/0!" }] ||
            error.ErrorSources[0].Cell != new WorksheetFormulaCell(report.Id, Address("C1")) ||
            reopened.GetSnapshot().Revision != snapshot.Revision)
            throw new InvalidDataException("The reopened workbook formula audit lost cross-sheet references, evaluation steps, or the original error.");
        Console.WriteLine("Traced native XLSX formula dependencies, evaluation steps, and the original error source without editing.");
    }

    private static CellRange Range(string start, string? end = null) => new(Address(start), Address(end ?? start));

    private static CellAddress Address(string value) => CellAddress.TryParse(value, out var result)
        ? result : throw new InvalidDataException($"Invalid example address {value}.");
}
