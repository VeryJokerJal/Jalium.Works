using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Tests;

public sealed class WordInlineTableLayoutTests
{
    [Fact]
    public void BodyLayoutPlacesRootTablesInReadingOrderAndPicksTheDeepestCell()
    {
        var first = TextParagraph.Create("Receipt reconciliation");
        var second = TextParagraph.Create("Next shipment");
        var outer = new TextTable(Guid.NewGuid(), first.Id, [140, 90],
            [Row(Cell("Receipt details"), Cell("Warehouse")), Row(TextTableCell.Create(), Cell("In transit"))])
        {
            VerticalMerges = [new(new(0, 0), new(1, 0))]
        };
        var owner = outer.Rows[0].Cells[0];
        var inner = Table(null, Cell("Inspection"), 110) with { ParentCellId = owner.Id };
        var leafCell = Cell("Approved");
        var leaf = Table(null, leafCell, 72) with { ParentCellId = inner.Rows[0].Cells[0].Id };
        var beginning = Table(null, Cell("Dispatch record"), 150);
        var sibling = Table(first.Id, Cell("Next revision"), 100);
        var document = new TextDocument(Guid.NewGuid(), [first, second], new(320, 220, 24, 24, 24, 24))
        {
            Tables = [outer, leaf, beginning, inner, sibling]
        };

        var layout = DocumentOutput.LayoutWordInlineTables(document, 220);
        Assert.Equal(new[] { beginning.Id, outer.Id, sibling.Id }, layout.Select(table => table.Id));
        Assert.Null(layout[0].AfterParagraphId);
        Assert.Equal(first.Id, layout[1].AfterParagraphId);
        Assert.Equal(220, layout[1].Width, 3);
        var band = Assert.Single(layout[1].Bands);
        var merge = Assert.Single(band.Cells, cell => cell.CellId == owner.Id);
        var nested = Assert.Single(band.Cells, cell => cell.CellId == leafCell.Id);
        Assert.True(merge.Bounds.Height > nested.Bounds.Height);
        Assert.Equal(nested, layout[1].CellAt(nested.Bounds.MidX, nested.Bounds.MidY));
        Assert.Equal(merge, layout[1].CellAt(merge.Bounds.Left + .5, merge.Bounds.Bottom - .5));
        Assert.Null(layout[1].CellAt(layout[1].Width + 1, 0));
        Assert.Null(layout[1].CellAt(2, layout[1].Height));
        Assert.All(layout[1].Bands, item => item.Drawing.VerifyState());
    }

    [Fact]
    public void ContinuousRowsKeepOneCellAcrossSeveralPageHeights()
    {
        var paragraph = TextParagraph.Create("Inventory");
        var cell = new TextTableCell(Guid.NewGuid(),
            Enumerable.Range(1, 56).Select(index => TextParagraph.Create($"Item {index:000}")).ToImmutableArray());
        var table = Table(paragraph.Id, cell, 150);
        var page = new PageSetup(320, 180, 24, 24, 24, 24);
        var document = new TextDocument(Guid.NewGuid(), [paragraph], page) { Tables = [table] };

        var layout = Assert.Single(DocumentOutput.LayoutWordInlineTables(document, 260));
        Assert.True(layout.Height > 3 * page.Height);
        Assert.Single(layout.Bands);
        Assert.Equal(cell.Id, layout.CellAt(10, 10)?.CellId);
        Assert.Equal(cell.Id, layout.CellAt(10, layout.Height - 2)?.CellId);
    }

    private static TextTable Table(Guid? anchor, TextTableCell cell, double width) =>
        new(Guid.NewGuid(), anchor, [width], [Row(cell)]);

    private static TextTableCell Cell(string text) => new(Guid.NewGuid(), [TextParagraph.Create(text)]);

    private static TextTableRow Row(params TextTableCell[] cells) => new(Guid.NewGuid(), [.. cells]);
}
