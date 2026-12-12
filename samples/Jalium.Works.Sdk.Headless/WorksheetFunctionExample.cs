using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

internal static class WorksheetFunctionExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        const string preserved = """=_xlfn.TRANSLATE("原文","zh","en")""";
        var sheet = Worksheet.Create("Compatibility") with
        {
            Cells = new Dictionary<CellAddress, Cell>
            {
                [new(0, 0)] = new("""=REGEXEXTRACT("Q4-0012","(Q\d)-(\d+)",2)"""),
                [new(1, 0)] = new("""=REGEXREPLACE("a-0012","(\w+)-(\d+)","$2/$1")"""),
                [new(2, 0)] = new(preserved),
                [new(3, 0)] = new("""=REGEXTEST("Jalium","^jal",1)""")
            }.ToImmutableDictionary()
        };
        await using var author = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        using var copy = new MemoryStream();
        await author.SaveCopyAsync(copy, DocumentFormat.Xlsx, allowLoss: true, cancellationToken: token);
        copy.Position = 0;
        await using var restored = await ExcelSdk.OpenAsync(copy, new WorksOpenOptions("compatibility.xlsx"), token);
        var document = ExcelSdk.GetDocument(restored);
        var opened = document.Sheets.Single();
        var calculation = new WorkbookCalculation(document);
        var report = ExcelSdk.InspectFunctionCompatibility(restored, ExcelFunctionVersion.Excel2024, cancellationToken: token);
        if (report.Functions.Count(item => item.RequiresNewerVersion) != 4 ||
            report.Functions.Single(item => item.Name == "TRANSLATE").Definition?.Service != WorkbookFunctionService.Translation ||
            opened.Cells[new(2, 0)].Input != preserved ||
            calculation.Value(opened.Id, new(0, 1)) != FormulaValue.String("0012") ||
            calculation.Value(opened.Id, new(1, 0)) != FormulaValue.String("0012/a") ||
            calculation.Value(opened.Id, new(3, 0)) != FormulaValue.Boolean(true) ||
            !restored.PreviewSave(DocumentFormat.Xls).Notices.Any(item => item.Code == "XLS-BIFF-EXPORT-FUNCTION"))
            throw new InvalidDataException("The worksheet compatibility report or a regular expression changed on reopen.");
        Console.WriteLine("Verified Excel function compatibility, offline regex and preserved service formulas.");
    }
}
