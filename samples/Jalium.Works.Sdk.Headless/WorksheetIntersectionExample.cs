using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

internal static class WorksheetIntersectionExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var target = new CellAddress(1, 7);
        var sheet = Worksheet.Create("Sales") with
        {
            Cells = new Dictionary<CellAddress, Cell>
            {
                [new(0, 3)] = new("100"), [new(1, 3)] = new("12"), [new(2, 3)] = new("18"),
                [new(0, 5)] = new("200"), [new(1, 5)] = new("40"), [new(2, 5)] = new("35"),
                [target] = new("=SUM((D1:D3,F1:F3) 2:3)")
            }.ToImmutableDictionary()
        };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        foreach (var format in new[] { Format.Xlsx, Format.Ods, Format.Xls })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format, allowLoss: true, cancellationToken: token);
            stream.Position = 0;
            await using var copy = await ExcelSdk.OpenAsync(stream, new WorksOpenOptions("Sales" + DocumentStore.Extension(format)), token);
            var workbook = ExcelSdk.GetDocument(copy);
            var restored = workbook.Sheets.Single();
            var audit = await ExcelSdk.AuditFormulaAsync(copy, restored.Id, target, cancellationToken: token);
            if (audit.Formula is null || audit.Value != FormulaValue.Numeric(105) ||
                !audit.Intersections.Select(area => area.Range.ToString()).SequenceEqual(["D2:D3", "F2:F3"]))
                throw new InvalidDataException($"The {format} intersection lost its formula, result or referenced cells.");
        }
        Console.WriteLine("Verified Excel reference intersections and audit areas in XLSX, ODS and XLS.");
    }
}
