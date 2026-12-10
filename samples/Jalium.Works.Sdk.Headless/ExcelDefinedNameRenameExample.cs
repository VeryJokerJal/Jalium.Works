using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

internal static class ExcelDefinedNameRenameExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var overview = Worksheet.Create("Overview") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(new(0, 0), new("=LET(Basis,5,Rate+Basis)"))
                .Add(new(1, 0), new("='Retail Review'!Rate"))
        };
        var review = Worksheet.Create("Retail Review") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(new(0, 0), new("=[0]!Rate+Basis"))
        };
        var global = new WorkbookDefinedName(Guid.NewGuid(), "Rate", null, "=11", Comment: "Workbook-wide measure");
        var localRate = new WorkbookDefinedName(Guid.NewGuid(), "Rate", review.Id, "=29");
        var localBasis = new WorkbookDefinedName(Guid.NewGuid(), "Basis", review.Id, "=17");
        var workbook = new WorkbookDocument(Guid.NewGuid(), [overview, review]) { DefinedNames = [global, localRate, localBasis] };
        await using var session = ExcelSdk.FromDocument(workbook);
        if (!ExcelSdk.RenameDefinedName(session, global.Id, "Basis", expectedRevision: 0).Changed ||
            !ExcelSdk.RenameDefinedName(session, localRate.Id, "RetailRate", expectedRevision: 1).Changed)
            throw new InvalidDataException("The workbook or worksheet defined name did not change.");

        foreach (var format in new[] { DocumentFormat.Xlsx, DocumentFormat.Works })
        {
            using var bytes = new MemoryStream();
            await session.SaveCopyAsync(bytes, format, cancellationToken: token);
            bytes.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(bytes, new("RenamedNames" + DocumentStore.Extension(format)), token);
            var saved = ExcelSdk.GetDocument(reopened);
            var calculation = new WorkbookCalculation(saved);
            if (!saved.DefinedNames.Contains(global with { Name = "Basis" }) ||
                !saved.DefinedNames.Contains(localRate with { Name = "RetailRate" }) ||
                !saved.DefinedNames.Contains(localBasis) ||
                calculation.Value(saved.Sheets[0].Id, new(0, 0)) != FormulaValue.Numeric(16) ||
                calculation.Value(saved.Sheets[0].Id, new(1, 0)) != FormulaValue.Numeric(29) ||
                calculation.Value(saved.Sheets[1].Id, new(0, 0)) != FormulaValue.Numeric(28))
                throw new InvalidDataException("The saved workbook changed the identity or binding of a renamed defined name.");
        }

        Console.WriteLine("EXCEL_DEFINED_NAME_RENAME_OK: scope-safe rename in XLSX and JWORK.");
    }
}
