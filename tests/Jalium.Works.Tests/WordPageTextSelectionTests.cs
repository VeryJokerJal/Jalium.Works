using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

namespace Jalium.Works.Tests;

public sealed class WordPageTextSelectionTests
{
    [Fact]
    public async Task RectangleSelectsTheSameVisualColumnWithoutTheSurroundingText()
    {
        var first = TextParagraph.Create("Start value A");
        var second = TextParagraph.Create("Start value B");
        var outside = TextParagraph.Create("Start value C");
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [first, second, outside], new()));
        var page = await WordSdk.GetPageTextLayoutAsync(word, 1);
        var left = Assert.Single(page.GetSelectionBounds(new(first.Id, 6), new(first.Id, 11)));
        var below = Assert.Single(page.GetSelectionBounds(new(second.Id, 6), new(second.Id, 11)));
        var selection = page.SelectRectangle(new(left.X, left.Y, left.Width, below.Bottom - left.Y));

        Assert.Equal<WordTextRange>([Range(first, 6, 11), Range(second, 6, 11)], selection.Ranges);
        Assert.Equal("value" + Environment.NewLine + "value", page.GetSelectionText(selection));
        Assert.Collection(page.GetSelectionBounds(selection), bounds => Assert.Equal(left, bounds), bounds => Assert.Equal(below, bounds));
        Assert.True(page.SelectRectangle(new(left.X, left.Y, 0, left.Height)).IsEmpty);
    }

    [Fact]
    public async Task RectangleKeepsVisualRowsOfOneWrappedParagraphInTheClipboard()
    {
        var paragraph = TextParagraph.Create("ABCDEF");
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        var page = new WordPageTextLayout(word.GetSnapshot(), 1, new(200, 180,
        [
            new(paragraph.Id, 20, 38, [new(0, 3, 10, 70, false)]),
            new(paragraph.Id, 38, 56, [new(3, 6, 10, 70, false)])
        ]), default);
        var selection = page.SelectRectangle(new(10, 20, 60, 36));

        Assert.Equal<WordTextRange>([Range(paragraph, 0, 3), Range(paragraph, 3, 6)], selection.Ranges);
        Assert.Equal("ABC" + Environment.NewLine + "DEF", page.GetSelectionText(selection));
        Assert.Equal(2, page.GetSelectionBounds(selection).Length);
        Assert.True(WordSdk.ReplaceSelection(word, selection, "one").Change.Changed);
        Assert.Equal("one", WordSdk.GetDocument(word).Paragraphs[0].Text);
    }

    [Fact]
    public async Task ShapedClusterIsDividedByGraphemeCountAndHonorsRightToLeft()
    {
        var paragraph = TextParagraph.Create("e\u0301😀Z");
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        var page = new WordPageTextLayout(word.GetSnapshot(), 1, new(200, 180,
        [
            new(paragraph.Id, 20, 40, [new(0, 5, 10, 70, true)])
        ]), default);

        var selection = page.SelectRectangle(new(30, 20, 20, 20));
        Assert.Equal(Range(paragraph, 2, 4), Assert.Single(selection.Ranges));
        Assert.Equal("😀", page.GetSelectionText(selection));
        Assert.Equal(new LayoutRect(30, 20, 20, 20), Assert.Single(page.GetSelectionBounds(selection)));
        Assert.Equal(new TextRangePoint(paragraph.Id, 4), page.HitTest(new(33, 25))?.Position);
        Assert.Equal(WordCaretAffinity.Downstream, page.HitTest(new(47, 25))?.Affinity);
        Assert.Throws<ArgumentOutOfRangeException>(() => page.SelectText([Range(paragraph, 1, 2)]));
        Assert.Throws<ArgumentOutOfRangeException>(() => page.GetSelectionText(new(paragraph.Id, 1), new(paragraph.Id, 2)));
    }

    [Fact]
    public async Task OverlappingSelectionsAcrossPagesCopyOnceAndReplaceInOneUndo()
    {
        var first = TextParagraph.Create("Alpha anchor");
        var second = TextParagraph.Create("Beta status") with { Pagination = new(PageBreakBefore: true) };
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [first, second], new()));
        var left = await WordSdk.GetPageTextLayoutAsync(word, 1);
        var right = await WordSdk.GetPageTextLayoutAsync(word, 2);
        var selection = left.SelectText([Range(second, 4, 0), Range(first, 0, 4), Range(first, 2, 5)]);

        Assert.Equal<WordTextRange>([Range(first, 0, 5), Range(second, 0, 4)], selection.Ranges);
        Assert.Equal("Alpha" + Environment.NewLine + "Beta", right.GetSelectionText(selection));
        Assert.Single(left.GetSelectionBounds(selection));
        Assert.Single(right.GetSelectionBounds(selection));
        var result = WordSdk.ReplaceSelection(word, selection, "✅");
        Assert.Equal(new TextRangePoint(first.Id, 1), result.Caret);
        Assert.Equal(["✅ anchor", "✅ status"], WordSdk.GetDocument(word).Paragraphs.Select(paragraph => paragraph.Text));
        Assert.Throws<EditConflictException>(() => WordSdk.ReplaceSelection(word, selection, "Stale"));
        var edited = await WordSdk.GetPageTextLayoutAsync(word, 1);
        Assert.Throws<EditConflictException>(() => edited.GetSelectionBounds(selection));
        Assert.True(word.Undo());
        Assert.Equal([first.Text, second.Text], WordSdk.GetDocument(word).Paragraphs.Select(paragraph => paragraph.Text));
        Assert.False(word.Undo());
    }

    [Fact]
    public async Task DisjointSelectionCanEditBodyAndCellTogether()
    {
        var body = TextParagraph.Create("Body keep");
        var cell = TextParagraph.Create("Cell keep");
        var table = new TextTable(Guid.NewGuid(), body.Id, [160], [new(Guid.NewGuid(), [new(Guid.NewGuid(), [cell])])]);
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [body], new()) { Tables = [table] });
        var page = await WordSdk.GetPageTextLayoutAsync(word, 1);
        var ranges = page.SelectText([Range(body, 0, 4), Range(cell, 0, 4)]);
        Assert.Equal(2, page.GetSelectionBounds(ranges).Length);
        WordSdk.ReplaceSelection(word, ranges, "更新");

        var edited = WordSdk.GetDocument(word);
        Assert.Equal("更新 keep", edited.Paragraphs[0].Text);
        Assert.Equal("更新 keep", edited.Tables[0].Rows[0].Cells[0].Paragraphs[0].Text);
        Assert.True(word.Undo());
        Assert.Equal(cell.Text, WordSdk.GetDocument(word).Tables[0].Rows[0].Cells[0].Paragraphs[0].Text);
    }

    [Fact]
    public async Task FailureInOneRangeLeavesAllOtherRangesAndHistoryUntouched()
    {
        var head = TextParagraph.Create("Body text");
        var cell = TextParagraph.Create("Cell text");
        var tail = TextParagraph.Create("Tail text");
        var table = new TextTable(Guid.NewGuid(), head.Id, [160], [new(Guid.NewGuid(), [new(Guid.NewGuid(), [cell])])]);
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [head, tail], new()) { Tables = [table] });
        var page = await WordSdk.GetPageTextLayoutAsync(word, 1);
        var selection = page.SelectText([new(new(head.Id, 3), new(cell.Id, 3)), Range(tail, 0, 4)]);
        var before = word.GetSnapshot();

        Assert.Throws<InvalidOperationException>(() => WordSdk.ReplaceSelection(word, selection, "replaced"));
        Assert.Same(before, word.GetSnapshot());
        Assert.Equal(tail.Text, WordSdk.GetDocument(word).Paragraphs[1].Text);
        Assert.False(word.Undo());
    }

    private static WordTextRange Range(TextParagraph paragraph, int start, int end) =>
        new(new(paragraph.Id, start), new(paragraph.Id, end));
}
