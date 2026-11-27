using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

internal static class WorksheetLegacyArrayExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var sheet = Worksheet.Create("Arrays") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(new(0, 0), new("2"))
                .Add(new(1, 0), new("3")).Add(new(2, 0), new("4")).Add(new(0, 5), new("=SEQUENCE(2,1,10)"))
                .Add(new(1, 7), new("=A1:A3"))
        };
        var id = Guid.NewGuid();
        var fixedArea = new CellRange(new(0, 3), new(3, 3));
        await using var original = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        ExcelSdk.SetArrayFormula(original, sheet.Id, id, fixedArea, "=A1:A3*2", expectedRevision: 0);
        ExcelSdk.SetLegacyImplicitIntersection(original, true, expectedRevision: 1);
        foreach (var format in new[] { DocumentFormat.Xlsx, DocumentFormat.Works })
        {
            using var bytes = new MemoryStream();
            await original.SaveCopyAsync(bytes, format, cancellationToken: token);
            bytes.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("Arrays" + DocumentStore.Extension(format)), token);
            var workbook = ExcelSdk.GetDocument(reopened);
            var array = ExcelSdk.GetArrayFormulas(reopened, sheet.Id).Single();
            var calculation = new WorkbookCalculation(workbook);
            if (array.Id != id || array.Range != fixedArea || ExcelSdk.GetSpill(reopened, sheet.Id, new(1, 3)) is not null ||
                ExcelSdk.GetSpill(reopened, sheet.Id, new(1, 5)) is null || calculation.Value(sheet.Id, new(1, 3)).Number != 6 ||
                calculation.Value(sheet.Id, new(3, 3)).Text != "#N/A" || calculation.Value(sheet.Id, new(1, 7)).Number != 3)
                throw new InvalidDataException("The fixed array, spill or legacy intersection mode did not round-trip.");
            ExcelSdk.SetArrayFormula(reopened, sheet.Id, id, new(new(0, 3), new(1, 3)), "={5;6;7}");
            if (new WorkbookCalculation(ExcelSdk.GetDocument(reopened)).Value(sheet.Id, new(2, 3)).Kind != FormulaValueKind.Blank)
                throw new InvalidDataException("Resizing the complete fixed array left a projected cell behind.");
        }
        Console.WriteLine("Reopened separate fixed CSE arrays and dynamic spills in native XLSX and JWORK.");
    }
}
