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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImpliedPrintAreaIncludesOverflowButAnExplicitAreaClipsIt(bool customWidths)
    {
        const string label = "Budget review extends into the next empty cell";
        var sheet = Worksheet.Create("Text area") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(At("B1"), new(label)),
            ColumnWidths = customWidths ? ImmutableDictionary<int, double>.Empty.Add(1, 13) : ImmutableDictionary<int, double>.Empty,
            PrintSettings = new WorksheetPrintSettings()
        };
        var workbook = new WorkbookDocument(Guid.NewGuid(), [sheet]);
        var result = await DocumentOutput.RenderPdfAsync(new(0, workbook), "Implied print area");
        Assert.NotEmpty(await DocumentOutput.FindPdfAsync(ImmutableArray.CreateRange(result.Bytes), "empty cell"));
        var restrained = workbook with { Sheets = [sheet with { PrintSettings = new() { PrintArea = new(At("B1"), At("B1")) } }] };
        var fixedArea = await DocumentOutput.RenderPdfAsync(new(0, restrained), "Fixed print area");
        Assert.Empty(await DocumentOutput.FindPdfAsync(ImmutableArray.CreateRange(fixedArea.Bytes), "empty cell"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OverflowContinuesOnLaterPrintedPages(bool customWidths)
    {
        string label = "Start " + string.Concat(Enumerable.Repeat("middle ", 70)) + "FINALMARKER";
        var sheet = Worksheet.Create("Overflow continuation") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(At("B1"), new(label)),
            ColumnWidths = customWidths ? ImmutableDictionary<int, double>.Empty.Add(1, 16) : ImmutableDictionary<int, double>.Empty,
            PrintSettings = new WorksheetPrintSettings()
        };
        var result = await DocumentOutput.RenderPdfAsync(new(0, new WorkbookDocument(Guid.NewGuid(), [sheet])), "Overflow continuation");
        Assert.True(result.PageCount > 1);
        var pdf = ImmutableArray.CreateRange(result.Bytes);
        var first = Assert.Single(await DocumentOutput.FindPdfAsync(pdf, "Start"));
        var last = Assert.Single(await DocumentOutput.FindPdfAsync(pdf, "FINALMARKER"));
        Assert.True(last.PageNumber > first.PageNumber);
    }
}
