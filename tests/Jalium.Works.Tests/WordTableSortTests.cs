using System.Collections.Immutable;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordTableSortTests
{
    [Fact]
    public async Task StableTypedKeysMoveCompleteRecordsThroughUndoAndNativeFiles()
    {
        var anchor = TextParagraph.Create("Receipts");
        var data = new[]
        {
            Row("Department", "Amount", "Due") with { Header = true },
            Row("BETA", "2,50 €", "21.05.2026"),
            Row("alpha", "9,80 €", "02.06.2026"),
            Row("Alpha", "9,80 €", "07.01.2026"),
            Row("ALPHA", "9,80 €", "07.01.2026"),
            Row("Alpha", "Pending", "01.01.2020"),
            Row("beta", "3,00 €", "18.04.2026")
        };
        var owning = data[2].Cells[0];
        var paragraph = owning.Paragraphs[0];
        var mark = new ParagraphBookmark(Guid.NewGuid(), "LedgerGroup", 0, paragraph.Text.Length);
        var tagged = owning with { Paragraphs = [paragraph with { Bookmarks = [mark] }],
            Borders = new(Left: new(Size: 8, Color: "#2A736E")) };
        data[2] = data[2] with { Cells = data[2].Cells.SetItem(0, tagged), KeepTogether = true };
        var table = new TextTable(Guid.NewGuid(), anchor.Id, [90, 95, 116], [.. data]);
        var child = new TextTable(Guid.NewGuid(), paragraph.Id, [60], [Row("Tender")]) { ParentCellId = owning.Id };
        var comment = new TextCommentThread(Guid.NewGuid(), new(paragraph.Id, 0, paragraph.Text.Length, paragraph.Text),
            [new(Guid.NewGuid(), "Reviewer", "Check shipment allocation")]);
        var document = new TextDocument(Guid.NewGuid(), [anchor], new(390, 360, 24, 24, 24, 24))
        {
            Tables = [table, child],
            CommentThreads = [comment]
        };
        await using var word = WordSdk.FromDocument(document);

        var options = new WordTableSortOptions(
        [
            new(0),
            new(1, WordTableSortType.Number, SortDirection.Descending),
            new(2, WordTableSortType.Date)
        ], CultureName: "de-DE");
        var expected = new[] { 0, 3, 4, 2, 5, 6, 1 }.Select(index => data[index].Id).ToArray();
        var receipt = WordSdk.SortTable(word, table.Id, options);
        Assert.Equal(1, receipt.Revision);
        Assert.Equal(expected, WordSdk.GetTable(word, table.Id).Rows.Select(row => row.Id));
        Assert.Equal(data[2], WordSdk.GetTable(word, table.Id).Rows[3]);
        Assert.Equal(owning.Id, WordSdk.GetTable(word, child.Id).ParentCellId);
        Assert.Equal(1, WordSdk.SortTable(word, table.Id, options).Revision);
        Assert.True(word.Undo());
        Assert.Equal(data.Select(row => row.Id), WordSdk.GetTable(word, table.Id).Rows.Select(row => row.Id));
        Assert.True(word.Redo());

        foreach (var (format, label) in new[] { (Format.Docx, "sorted.docx"), (Format.Works, "sorted.jwork") })
        {
            using var bytes = new MemoryStream();
            await word.SaveCopyAsync(bytes, format);
            bytes.Position = 0;
            if (format == Format.Docx)
            {
                using var package = WordprocessingDocument.Open(bytes, false);
                Assert.Empty(new OpenXmlValidator().Validate(package));
            }
            bytes.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(bytes, new(label));
            var sorted = WordSdk.GetTable(reopened, table.Id);
            Assert.Equal(expected, sorted.Rows.Select(row => row.Id));
            Assert.Equal(1, sorted.RepeatingHeaderRowCount);
            Assert.Equal("#2A736E", sorted.Rows[3].Cells[0].Borders?.Left?.Color);
            Assert.Equal(mark, Assert.Single(sorted.Rows[3].Cells[0].Paragraphs[0].Bookmarks));
            var thread = Assert.Single(((TextDocument)reopened.GetSnapshot().Document).CommentThreads);
            Assert.Equal(comment.Anchor, thread.Anchor);
            Assert.Equal("Check shipment allocation", Assert.Single(thread.Messages).Body);
            var nested = WordSdk.GetTable(reopened, child.Id);
            Assert.Equal(owning.Id, nested.ParentCellId);
            Assert.Equal(paragraph.Id, nested.AfterParagraphId);
            var pdf = await DocumentOutput.RenderPdfAsync(reopened.GetSnapshot(), "Sorted receipts");
            string rendered = string.Join(" ", await Task.WhenAll(Enumerable.Range(1, pdf.PageCount)
                .Select(page => DocumentOutput.ReadPdfTextAsync([.. pdf.Bytes], page))));
            Assert.Contains("07.01.2026", rendered);
            Assert.Contains("02.06.2026", rendered);
            Assert.True(rendered.IndexOf("07.01.2026", StringComparison.Ordinal) < rendered.IndexOf("02.06.2026", StringComparison.Ordinal));
            Assert.Contains("Tender", rendered);
        }
    }

    [Fact]
    public async Task SelectedRowsSortWholeMergedBlocksAndRejectCutBoundaries()
    {
        var anchor = TextParagraph.Create("Lots");
        var prices = new[] { "Cost", "100", "", "", "3", "20", "", "Outside" };
        var data = prices.Select((price, index) => Row($"Lot {index}", $"Batch {index}", price)).ToImmutableArray();
        var table = new TextTable(Guid.NewGuid(), anchor.Id, [90, 90, 75], data);
        await using var word = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [anchor], new()) { Tables = [table] });
        WordSdk.MergeTableCells(word, table.Id, new(new(1, 0), new(2, 0)));
        WordSdk.MergeTableCells(word, table.Id, new(new(2, 1), new(3, 1)));
        WordSdk.MergeTableCells(word, table.Id, new(new(5, 0), new(6, 0)));
        var options = new WordTableSortOptions([new(2, WordTableSortType.Number)], FirstRow: 1, LastRow: 6, CultureName: "en-US");
        var pinned = word.GetSnapshot();
        var previous = WordSdk.GetTable(word, table.Id);
        Assert.Throws<InvalidOperationException>(() => WordSdk.SortTable(word, table.Id, options with { FirstRow = 2 }));
        Assert.Equal(pinned.Revision, word.GetSnapshot().Revision);
        WordSdk.SortTable(word, table.Id, options);
        var expected = new[] { 0, 4, 5, 6, 1, 2, 3, 7 }.Select(index => data[index].Id).ToArray();
        var sorted = WordSdk.GetTable(word, table.Id);
        Assert.Equal(expected, sorted.Rows.Select(row => row.Id));
        Assert.Equal(new[]
        {
            new CellRange(new(4, 0), new(5, 0)), new CellRange(new(5, 1), new(6, 1)), new CellRange(new(2, 0), new(3, 0))
        }, sorted.VerticalMerges);
        Assert.Equal(data[1].Cells[0].Id, sorted.Rows[4].Cells[0].Id);
        Assert.Same(previous.Rows[^1], sorted.Rows[^1]);
    }

    private static TextTableRow Row(params string[] values) => new(Guid.NewGuid(),
        [.. values.Select(value => new TextTableCell(Guid.NewGuid(), [TextParagraph.Create(value)]))]);
}
