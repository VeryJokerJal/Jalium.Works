using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

internal static class ExcelDisplayedPrecisionExample
{
    internal static async Task<int> RunAsync(string? output, CancellationToken token)
    {
        var report = Worksheet.Create("Report") with
        {
            Cells = new Dictionary<CellAddress, Cell>
            {
                [At("A1")] = Numeric("10.005", "0.00"),
                [At("A2")] = Numeric("10.005", "0.00"),
                [At("B1")] = new("=SUM(A1:A2)"),
                [At("C1")] = Numeric("0.1234567", "0.0%"),
                [At("D1")] = new("=C1*1000"),
                [At("E1")] = Numeric("12345.6789", "0.00E+00"),
                [At("F1")] = Numeric("1.249", "# ??/16"),
                [At("G1")] = Numeric("=1.005", "0.00"),
                [At("H1")] = new("=G1*100")
            }.ToImmutableDictionary()
        };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [report]));
        ExcelSdk.SetPrecisionAsDisplayed(session, true, session.GetSnapshot().Revision);
        Verify(session);

        foreach (var format in new[] { DocumentFormat.Xlsx, DocumentFormat.Works })
        {
            using var bytes = new MemoryStream();
            await session.SaveCopyAsync(bytes, format, cancellationToken: token);
            string fileName = "DisplayedPrecision" + DocumentStore.Extension(format);
            bytes.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions(fileName), token);
            Verify(reopened);
            if (output is not null)
            {
                Directory.CreateDirectory(output);
                bytes.Position = 0;
                await using var file = File.Create(Path.Combine(output, fileName));
                await bytes.CopyToAsync(file, token);
            }
        }

        ExcelSdk.SetPrecisionAsDisplayed(session, false);
        var workbook = ExcelSdk.GetDocument(session);
        if (workbook.Sheets[0].Cells[At("A1")].Input != "10.01" ||
            new WorkbookCalculation(workbook).Value(report.Id, At("G1")).Number != 1.005)
            throw new InvalidDataException("Disabling displayed precision changed a stored constant or retained a rounded formula result.");
        Console.WriteLine("EXCEL_DISPLAYED_PRECISION_OK: Stored values, formatted formulas and the workbook setting survive XLSX and JWORK.");
        return 0;
    }

    private static void Verify(WorksSession session)
    {
        var workbook = ExcelSdk.GetDocument(session);
        var sheet = workbook.Sheets[0];
        var calculation = new WorkbookCalculation(workbook);
        if (!ExcelSdk.GetPrecisionAsDisplayed(session) || sheet.Cells[At("A1")].Input != "10.01")
            throw new InvalidDataException("The stored number or calculation setting did not round-trip.");
        foreach (var (address, expected) in new[] { ("B1", 20.02), ("C1", 0.123), ("D1", 123d),
                     ("E1", 12300d), ("F1", 1.25), ("G1", 1.01), ("H1", 101d) })
        {
            double actual = calculation.Value(sheet.Id, At(address)).Number;
            if (Math.Abs(actual - expected) > 1e-12)
                throw new InvalidDataException($"Expected {expected} at {address}, received {actual}.");
        }
    }

    private static Cell Numeric(string input, string code) => new(input, Style: new() { NumberFormatCode = code });
    private static CellAddress At(string text) => CellAddress.TryParse(text, out var address)
        ? address : throw new ArgumentException("Invalid cell address.", nameof(text));
}
