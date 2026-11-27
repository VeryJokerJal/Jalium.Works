using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;

namespace Jalium.Works.Tests;

public sealed class WorksheetPrintOverflowTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LetsLongLeftTextCrossOnlyUnoccupiedColumnsOnItsPage(bool configured, bool anchored)
    {
        const string prefix = "MMMMMMMMMMMMMM";
        var sheet = Worksheet.Create("Overflow");
        sheet = sheet with
        {
            Cells = new Dictionary<CellAddress, Cell>
            {
                [At("A1")] = new(prefix + "Open"),
                [At("A2")] = new(prefix + "Value"), [At("B2")] = new("Occupied"),
                [At("A3")] = new(prefix + "Formula"), [At("B3")] = new("=\"\""),
                [At("A4")] = new(prefix + "Merge"),
                [At("A5")] = new(prefix + "Sparkline"),
                [At("A6")] = new(prefix + "Shade"), [At("B6")] = new("", Style: new(Fill: "#E5F0E8")),
                [At("A7")] = new(prefix + "Centered", Style: new CellStyle { HorizontalAlignment = CellHorizontalAlignment.Center }),
                [At("C8")] = new("Done"),
                [At("A9")] = new("11"), [At("B9")] = new("18")
            }.ToImmutableDictionary(),
            Merges = [new(Guid.NewGuid(), new(At("B4"), At("C4")))],
            SparklineGroups = [new(Guid.NewGuid(), WorksheetSparklineKind.Line, [new(At("B5"), sheet.Id, new(At("A9"), At("B9")))])],
            PrintSettings = configured ? new WorksheetPrintSettings { PrintArea = new(At("A1"), At("C9")) } : null,
            ManuallyHiddenColumns = anchored ? [5] : []
        };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        using var output = new MemoryStream();
        await session.ExportAsync(output, "Printed text overflow");
        var pdf = ImmutableArray.CreateRange(output.ToArray());
        Assert.NotEmpty(await DocumentOutput.FindPdfAsync(pdf, prefix + "Open"));
        Assert.NotEmpty(await DocumentOutput.FindPdfAsync(pdf, "Occupied"));
        foreach (string blocked in new[] { "Value", "Formula", "Merge", "Sparkline", "Shade", "Centered" })
            Assert.Empty(await DocumentOutput.FindPdfAsync(pdf, prefix + blocked));
    }

    private static CellAddress At(string text) => CellAddress.TryParse(text, out var address) ? address : throw new ArgumentException(text);
}
