using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

internal static class ExcelReferenceStyleExample
{
    internal static async Task<int> RunAsync(string? output, CancellationToken token)
    {
        var report = Sheet("Report", ("B4", "3"), ("C5", "5"), ("B2", "2"), ("C3", "4"));
        var source = Sheet("O'Brien", ("A1", "7"));
        var name = new WorkbookDefinedName(Guid.NewGuid(), "Tax_Rate", null, "=0.2");
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [report, source]) { DefinedNames = [name] });
        ExcelSdk.SetReferenceStyle(session, WorkbookReferenceStyle.R1C1);
        var formulaCell = Address("G10");
        const string r1c1 = "=R[-6]C2+R5C[-4]+R2C2+R[-7]C[-4]+'O''Brien'!R1C1+Tax_Rate";
        ExcelSdk.SetCellFormula(session, report.Id, formulaCell, r1c1);
        ExcelSdk.SetCellFormula(session, report.Id, Address("G11"), "=SEQUENCE(2,1,11)");
        ExcelSdk.SetCellFormula(session, report.Id, Address("G15"), "=SUM(R[-4]C#)");

        var location = ExcelSdk.LocateCellReference(session, report.Id, "'O''Brien'!R1C1:R4C3", formulaCell);
        if (location.SheetId != source.Id || !location.Selection.Areas.SequenceEqual(new[] { new CellRange(Address("A1"), Address("C4")) }))
            throw new InvalidDataException("The R1C1 address did not locate the expected region.");

        foreach (var format in new[] { DocumentFormat.Xlsx, DocumentFormat.Works })
        {
            using var bytes = new MemoryStream();
            await session.SaveCopyAsync(bytes, format, cancellationToken: token);
            string fileName = "ReferenceStyle" + DocumentStore.Extension(format);
            bytes.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions(fileName), token);
            var book = ExcelSdk.GetDocument(reopened);
            var sheetId = book.Sheets[0].Id;
            var calculation = new WorkbookCalculation(book);
            if (ExcelSdk.GetReferenceStyle(reopened) != WorkbookReferenceStyle.R1C1 ||
                ExcelSdk.GetCellFormula(reopened, sheetId, formulaCell) != r1c1 ||
                ExcelSdk.GetLocalizedFormula(reopened, sheetId, formulaCell, WorksheetFormulaLocale.EnUs) !=
                    "=$B4+C$5+$B$2+C3+'O''Brien'!$A$1+Tax_Rate" ||
                calculation.Value(sheetId, formulaCell).Number != 21.2 ||
                calculation.Value(sheetId, Address("G15")).Number != 23)
                throw new InvalidDataException("The reference style, formula or spill did not round-trip.");

            if (output is not null)
            {
                Directory.CreateDirectory(output);
                bytes.Position = 0;
                await using var file = File.Create(Path.Combine(output, fileName));
                await bytes.CopyToAsync(file, token);
            }
        }

        Console.WriteLine("EXCEL_REFERENCE_STYLE_OK: R1C1 entry, navigation and canonical formulas in XLSX and JWORK.");
        return 0;
    }

    private static Worksheet Sheet(string name, params (string Key, string Value)[] cells) =>
        Worksheet.Create(name) with { Cells = cells.ToImmutableDictionary(cell => Address(cell.Key), cell => new Cell(cell.Value)) };

    private static CellAddress Address(string text) => CellAddress.TryParse(text, out var address)
        ? address : throw new ArgumentException("Invalid cell address.", nameof(text));
}
