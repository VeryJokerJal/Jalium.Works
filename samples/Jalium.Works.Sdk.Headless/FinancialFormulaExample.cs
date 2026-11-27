using System.Collections.Immutable;
using System.IO.Compression;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

internal static class FinancialFormulaExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        string[] flows = ["-100", "230", "-132"];
        string[] formulas = ["=IRR(A1:A3,0.08)", "=IRR(A1:A3,0.3)", "=PMT(0.06/12,24,3000,,1)",
            "=RATE(24,C3,3000,,1)", "=XNPV(0.1,A1:A3,B1:B3)", "=FORECAST.LINEAR(4,A1:A3,D1:D3)",
            "=COVARIANCE.P(A1:A3,A1:A3)", "=NORM.S.DIST(-8,TRUE)"];
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        for (int row = 0; row < flows.Length; row++)
        {
            cells.Add(new(row, 0), new Cell(flows[row]));
            cells.Add(new(row, 1), new Cell($"=DATE({2023 + row},1,1)"));
            cells.Add(new(row, 3), new Cell((row + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        for (int row = 0; row < formulas.Length; row++) cells.Add(new(row, 2), new Cell(formulas[row]));
        var worksheet = Worksheet.Create("Investment schedule") with { Cells = cells.ToImmutable() };

        await using var source = ExcelSdk.FromDocument(new(Guid.NewGuid(), [worksheet]));
        using var xlsx = new MemoryStream();
        await source.SaveCopyAsync(xlsx, DocumentFormat.Xlsx, cancellationToken: token);
        xlsx.Position = 0;
        using (var package = new ZipArchive(xlsx, ZipArchiveMode.Read, leaveOpen: true))
        using (var sheetXml = new StreamReader(package.GetEntry("xl/worksheets/sheet1.xml")!.Open()))
        {
            string xml = await sheetXml.ReadToEndAsync(token);
            foreach (string name in new[] { "FORECAST.LINEAR", "COVARIANCE.P", "NORM.S.DIST" })
                if (!xml.Contains("_xlfn." + name + "(", StringComparison.Ordinal))
                    throw new InvalidDataException($"The XLSX formula did not use the native prefix for {name}.");
        }
        xlsx.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(xlsx, new WorksOpenOptions("finance.xlsx"), token);
        var sheet = ExcelSdk.GetDocument(reopened).Sheets[0];
        var range = new CellRange(new(0, 2), new(formulas.Length - 1, 2));
        var result = await reopened.CalculateAsync(sheet.Id, range, cancellationToken: token);
        double[] expected = [.1, .2, -132.30032911270715, .005, .028482511684217116, -32.66666666666667, 26774.22222222222, 6.220960574271738e-16];
        for (int row = 0; row < formulas.Length; row++)
        {
            var value = result.Cells[row].Value;
            if (sheet.Cells[new(row, 2)].Input != formulas[row] || value.Kind != FormulaValueKind.Number ||
                Math.Abs(value.Number - expected[row]) > Math.Abs(expected[row]) * 1e-9)
                throw new InvalidDataException($"Financial result for {formulas[row]} changed after reopening XLSX.");
        }
        Console.WriteLine("Reopened native XLSX finance and statistics with guessed roots, regression, and small normal tails.");
    }
}
