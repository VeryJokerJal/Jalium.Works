using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Tests;

public sealed class WorksheetMergedPaginationTests
{
    [Fact]
    public async Task PlainBottomAlignedMergePrintsItsLabelOnTheContinuation()
    {
        var anchor = new CellAddress(0, 0);
        var merge = new WorksheetMerge(Guid.NewGuid(), new(anchor, new(1, 0)));
        var sheet = new Worksheet(Guid.NewGuid(), "Bottom aligned",
            ImmutableDictionary<CellAddress, Cell>.Empty.Add(anchor, new("MERGED")))
        {
            Merges = [merge],
            PrintSettings = new() { PrintArea = merge.Range, ManualRowBreaks = [1] }
        };
        var snapshot = new DocumentSnapshot(0, new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var pdf = await DocumentOutput.RenderPdfAsync(snapshot, "Bottom aligned");
        Assert.Equal(2, pdf.PageCount);
        var bytes = ImmutableArray.CreateRange(pdf.Bytes);
        Assert.DoesNotContain("MERGED", await DocumentOutput.ReadPdfTextAsync(bytes, 1));
        Assert.Contains("MERGED", await DocumentOutput.ReadPdfTextAsync(bytes, 2));
    }

    [Fact]
    public async Task RightAlignedMergePrintsOnlyOnItsHorizontalContinuation()
    {
        var anchor = new CellAddress(0, 0);
        var merge = new WorksheetMerge(Guid.NewGuid(), new(anchor, new(0, 1)));
        var style = new CellStyle { HorizontalAlignment = CellHorizontalAlignment.Right };
        var sheet = new Worksheet(Guid.NewGuid(), "Right aligned",
            ImmutableDictionary<CellAddress, Cell>.Empty.Add(anchor, new("MERGED", Style: style)))
        {
            Merges = [merge],
            PrintSettings = new() { PrintArea = merge.Range, ManualColumnBreaks = [1] }
        };
        var snapshot = new DocumentSnapshot(0, new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var pdf = await DocumentOutput.RenderPdfAsync(snapshot, "Right aligned");
        Assert.Equal(2, pdf.PageCount);
        var bytes = ImmutableArray.CreateRange(pdf.Bytes);
        Assert.DoesNotContain("MERGED", await DocumentOutput.ReadPdfTextAsync(bytes, 1));
        Assert.Contains("MERGED", await DocumentOutput.ReadPdfTextAsync(bytes, 2));
    }

    [Fact]
    public async Task ManualBreakClipsTheSameMergedLabelOnBothPagesWithRepeatedTitles()
    {
        var anchor = new CellAddress(1, 0);
        var merge = new WorksheetMerge(Guid.NewGuid(), new(anchor, new(3, 0)));
        var style = new CellStyle
        {
            WrapText = true,
            VerticalAlignment = CellVerticalAlignment.Center,
            FontFamily = "Arial"
        };
        var cells = ImmutableDictionary<CellAddress, Cell>.Empty
            .Add(new(0, 0), new("REPEATED"))
            .Add(anchor, new("FIRST\nSECOND", Style: style));
        var sheet = new Worksheet(Guid.NewGuid(), "Merged pages", cells)
        {
            Merges = [merge],
            ManuallyHiddenRows = [2],
            RowHeights = ImmutableDictionary<int, double>.Empty.Add(1, 36).Add(3, 36),
            PrintSettings = new()
            {
                PrintArea = new(new(0, 0), new(3, 0)),
                RepeatRows = new(0, 0),
                ManualRowBreaks = [3]
            }
        };
        var snapshot = new DocumentSnapshot(0, new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var pagination = Assert.Single(DocumentOutput.GetWorksheetPagination(snapshot, sheet.Id));
        Assert.Equal(new WorksheetPageBoundary(3, 3), Assert.Single(pagination.Rows));
        var pdf = await DocumentOutput.RenderPdfAsync(snapshot, "Merged pages");
        Assert.Equal(2, pdf.PageCount);
        var bytes = ImmutableArray.CreateRange(pdf.Bytes);
        string firstPage = await DocumentOutput.ReadPdfTextAsync(bytes, 1);
        string secondPage = await DocumentOutput.ReadPdfTextAsync(bytes, 2);
        Assert.Contains("REPEATED", firstPage);
        Assert.Contains("REPEATED", secondPage);
        Assert.Contains("FIRST", firstPage);
        Assert.DoesNotContain("SECOND", firstPage);
        Assert.Contains("SECOND", secondPage);
        Assert.DoesNotContain("FIRST", secondPage);
    }
}
