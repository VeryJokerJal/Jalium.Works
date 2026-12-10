using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

internal static class ExcelLookupArraysExample
{
    internal static async Task<int> RunAsync(string? output, CancellationToken token)
    {
        var source = Sheet("Lookup Data",
            ("A1", "10"), ("B1", "one"), ("C1", "1"), ("D1", "100"),
            ("A2", "20"), ("B2", "two"), ("C2", "2"), ("D2", "200"),
            ("A3", "30"), ("B3", "three"), ("C3", "3"), ("D3", "300"),
            ("A4", "20"), ("B4", "last"), ("C4", "4"), ("D4", "400"),
            ("A8", "Q1"), ("B8", "Q2"), ("C8", "Q3"),
            ("A9", "April"), ("B9", "May"), ("C9", "June"), ("A10", "111"), ("C10", "333"));
        var report = Sheet("Report",
            ("G2", "=XLOOKUP(20,'Lookup Data'!A1:A4,'Lookup Data'!B1:D4)"),
            ("G4", "=XMATCH({20;30},'Lookup Data'!A1:A4,0,-1)"),
            ("G7", "=SUM(XLOOKUP(10,'Lookup Data'!A1:A4,'Lookup Data'!C1:D4):XLOOKUP(30,'Lookup Data'!A1:A4,'Lookup Data'!C1:D4))"),
            ("G8", "=SUM(G2#)"),
            ("G9", "=INDIRECT(\"'Lookup Data'!R2C4\",FALSE)"),
            ("G10", "=XLOOKUP(1,FILTER('Lookup Data'!C1:C4,'Lookup Data'!A1:A4<=20),FILTER('Lookup Data'!D1:D4,'Lookup Data'!A1:A4<=20))"),
            ("G11", "=ISREF(XLOOKUP(20,'Lookup Data'!A1:A4,'Lookup Data'!B1:D4))"),
            ("G12", "=INDEX(XLOOKUP(\"b\",{\"a\";\"b\";\"c\"},{10,20;30,40;50,60}),1,2)"),
            ("G13", "=XLOOKUP(\"Q2\",'Lookup Data'!A8:C8,'Lookup Data'!A9:C10)"));
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [source, report]));
        foreach (var format in new[] { DocumentFormat.Xlsx, DocumentFormat.Works })
        {
            using var copy = new MemoryStream();
            await session.SaveCopyAsync(copy, format, cancellationToken: token);
            string name = "LookupArrays" + DocumentStore.Extension(format);
            copy.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(copy, new WorksOpenOptions(name), token);
            Verify(ExcelSdk.GetDocument(reopened));
            if (output is not null)
            {
                Directory.CreateDirectory(output);
                copy.Position = 0;
                await using var file = File.Create(Path.Combine(output, name));
                await copy.CopyToAsync(file, token);
            }
        }

        Console.WriteLine("EXCEL_LOOKUP_ARRAYS_OK: Reopened XLSX and JWORK with row and column spills, lookup references and R1C1 INDIRECT.");
        return 0;
    }

    private static void Verify(WorkbookDocument workbook)
    {
        Guid sheet = workbook.Sheets[1].Id;
        var calculation = new WorkbookCalculation(workbook);
        if (calculation.SpillAt(sheet, Address("G2"))?.Range != new CellRange(Address("G2"), Address("I2")) ||
            calculation.SpillAt(sheet, Address("G4"))?.Range != new CellRange(Address("G4"), Address("G5")) ||
            calculation.SpillAt(sheet, Address("G13"))?.Range != new CellRange(Address("G13"), Address("G14")))
            throw new InvalidDataException("Lookup spills did not retain their ranges.");

        foreach (var (address, expected) in new[] { ("G2", "two"), ("I2", "200"), ("G4", "4"), ("G5", "3"),
                     ("G7", "606"), ("G8", "202"), ("G9", "200"), ("G10", "100"), ("G11", "TRUE"), ("G12", "40"),
                     ("G13", "May"), ("G14", "0") })
        {
            string actual = calculation.Value(sheet, Address(address)).Display();
            if (actual != expected)
                throw new InvalidDataException($"Lookup example at {address} expected {expected}, received {actual}.");
        }
    }

    private static Worksheet Sheet(string name, params (string Address, string Input)[] cells) =>
        Worksheet.Create(name) with
        {
            Cells = cells.ToImmutableDictionary(cell => Address(cell.Address), cell => new Cell(cell.Input))
        };

    private static CellAddress Address(string address) => CellAddress.TryParse(address, out var position)
        ? position : throw new ArgumentException("Invalid cell address.", nameof(address));
}
