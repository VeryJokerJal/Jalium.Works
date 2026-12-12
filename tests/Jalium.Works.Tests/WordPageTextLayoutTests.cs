using System.Globalization;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using PdfFile = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class WordPageTextLayoutTests
{
    [Fact]
    public async Task SelectsAndCopiesSourceAcrossPhysicalPagesInEitherDirection()
    {
        var first = TextParagraph.Create("Alpha 끝");
        var second = TextParagraph.Create("Beta start") with { Pagination = new(PageBreakBefore: true) };
        var document = new TextDocument(Guid.NewGuid(), [first, second], new(260, 220, 24, 24, 24, 24));
        await using var word = WordSdk.FromDocument(document);
        var left = await WordSdk.GetPageTextLayoutAsync(word, 1);
        var right = await WordSdk.GetPageTextLayoutAsync(word, 2);
        var start = new TextRangePoint(first.Id, 3);
        var end = new TextRangePoint(second.Id, 4);

        Assert.Equal(document.Id, left.DocumentId);
        Assert.Equal(word.GetSnapshot().Revision, left.Revision);
        Assert.Equal(2, right.PageNumber);
        Assert.Equal("ha 끝" + Environment.NewLine + "Beta", right.GetSelectionText(end, start));
        Assert.Single(left.GetSelectionBounds(start, end));
        Assert.Single(right.GetSelectionBounds(start, end));
        Assert.Empty(left.GetSelectionBounds(new(second.Id, 0), end));
        Assert.Null(right.HitTest(new(1, 1)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => WordSdk.GetPageTextLayoutAsync(word, 3));

        var output = await DocumentOutput.RenderPdfAsync(word.GetSnapshot(), "Actual rendered text");
        using var pdf = PdfFile.Open(output.Bytes);
        Assert.Equal(2, pdf.NumberOfPages);
        var page = pdf.GetPage(2);
        Assert.Equal(page.Width, right.Bounds.Width, 2);
        Assert.Equal(page.Height, right.Bounds.Height, 2);
        var beta = Assert.Single(page.GetWords().Where(candidate => candidate.Text == "Beta")).BoundingBox;
        var nearLead = right.HitTest(new(beta.Left + .5, page.Height - (beta.Top + beta.Bottom) / 2));
        Assert.Equal(new(second.Id, 0), nearLead?.Position);
        Assert.Equal(WordCaretAffinity.Downstream, nearLead?.Affinity);
        Assert.Null(left.MoveCaret(nearLead!, WordCaretMovement.Right));
    }

    [Fact]
    public async Task HorizontalMovementChangesAffinityAtASoftWrapBeforeConsumingTheNextGrapheme()
    {
        var text = TextParagraph.Create(new string('W', 72));
        await using var word = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [text], new(186, 360, 20, 20, 20, 20)));
        var page = await WordSdk.GetPageTextLayoutAsync(word, 1);
        var first = Assert.IsType<WordPageCaret>(page.GetCaret(new(text.Id, 0)));
        var end = Assert.IsType<WordPageCaret>(page.MoveCaret(first, WordCaretMovement.LineEnd));
        var start = Assert.IsType<WordPageCaret>(page.MoveCaret(end, WordCaretMovement.Right));
        Assert.Equal(end.Position, start.Position);
        Assert.Equal(WordCaretAffinity.Upstream, end.Affinity);
        Assert.Equal(WordCaretAffinity.Downstream, start.Affinity);
        Assert.True(start.Bounds.Y > end.Bounds.Y && start.Bounds.X < end.Bounds.X);
        Assert.Equal(end, page.MoveCaret(start, WordCaretMovement.Left));
        var next = Assert.IsType<WordPageCaret>(page.MoveCaret(start, WordCaretMovement.Right));
        Assert.Equal("W", page.GetSelectionText(start.Position, next.Position));
        Assert.Null(page.SingleLineSelectionEdge(first.Position, next.Position, right: true));
        Assert.Equal(end, page.SingleLineSelectionEdge(first.Position, end.Position, right: true));
        Assert.Equal(start, page.MoveCaret(next, WordCaretMovement.LineStart));
        Assert.Null(page.MoveCaret(first, WordCaretMovement.Left));
        Assert.Throws<ArgumentOutOfRangeException>(() => page.MoveCaret(first, (WordCaretMovement)100));
        Assert.Throws<ArgumentOutOfRangeException>(() => page.MoveCaret(first, WordCaretMovement.Down, double.NaN));
    }

    [Fact]
    public async Task VerticalMovementStopsAtShortLinesAndCanResumeAtThePreferredHorizontalPosition()
    {
        var text = TextParagraph.Create("0123456789\nA\n0123456789");
        await using var word = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [text], new()));
        var page = await WordSdk.GetPageTextLayoutAsync(word, 1);
        var first = Assert.IsType<WordPageCaret>(page.GetCaret(new(text.Id, 8)));
        var middle = Assert.IsType<WordPageCaret>(page.MoveCaret(first, WordCaretMovement.Down));
        var last = Assert.IsType<WordPageCaret>(page.MoveCaret(middle, WordCaretMovement.Down, first.Bounds.X));
        Assert.Equal(12, middle.Position.Offset);
        Assert.Equal(21, last.Position.Offset);
        Assert.Equal(first.Bounds.X, last.Bounds.X, 2);
        Assert.Equal(middle.Position, page.MoveCaret(last, WordCaretMovement.Up)?.Position);
        Assert.Null(page.MoveCaret(last, WordCaretMovement.Down));
        Assert.Null(page.MoveCaret(first, WordCaretMovement.Up));
    }

    [Fact]
    public async Task ReportedCaretsStayAtGraphemeBoundariesEvenAcrossFormattingRuns()
    {
        var text = new TextParagraph(Guid.NewGuid(), [new TextRun("A e"), new TextRun("\u0301", new(Bold: true)),
            new TextRun(" \U0001F600 Z")]);
        await using var word = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [text], new()));
        var page = await WordSdk.GetPageTextLayoutAsync(word, 1);
        var all = Assert.Single(page.GetSelectionBounds(new(text.Id, 0), new(text.Id, text.Text.Length)));
        var legal = StringInfo.ParseCombiningCharacters(text.Text).Append(text.Text.Length).ToHashSet();

        for (double x = all.X + .2; x < all.Right; x += .3)
        {
            var hit = Assert.IsType<WordPageCaret>(page.HitTest(new(x, all.Y + all.Height / 2)));
            Assert.Equal(text.Id, hit.Position.ParagraphId);
            Assert.Contains(hit.Position.Offset, legal);
        }
        Assert.Equal("e\u0301", page.GetSelectionText(new(text.Id, 2), new(text.Id, 4)));
        Assert.Equal("\U0001F600", page.GetSelectionText(new(text.Id, 5), new(text.Id, 7)));
        var combining = Assert.IsType<WordPageCaret>(page.GetCaret(new(text.Id, 2)));
        var emoji = Assert.IsType<WordPageCaret>(page.GetCaret(new(text.Id, 7)));
        Assert.Equal(4, page.MoveCaret(combining, WordCaretMovement.Right)?.Position.Offset);
        Assert.Equal(5, page.MoveCaret(emoji, WordCaretMovement.Left)?.Position.Offset);
    }

    [Fact]
    public async Task RtlWrapMovesBetweenReadingEdgesEvenWhenTheWholeLineIsLatin()
    {
        var text = TextParagraph.Create(new string('W', 72)) with { Layout = new() { RightToLeft = true } };
        await using var word = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [text], new(186, 360, 20, 20, 20, 20)));
        var page = await WordSdk.GetPageTextLayoutAsync(word, 1);
        var first = Assert.IsType<WordPageCaret>(page.PageEdge(trailing: false));
        var end = Assert.IsType<WordPageCaret>(page.MoveCaret(first, WordCaretMovement.LineEnd));
        Assert.True(first.Bounds.X > end.Bounds.X);
        Assert.Equal(0, end.Position.Offset);
        Assert.Equal(first, page.MoveCaret(end, WordCaretMovement.LineStart));
        Assert.Null(page.MoveCaret(first, WordCaretMovement.Right));
        Assert.Null(page.AdjacentLine(first, right: true));

        var second = Assert.IsType<WordPageCaret>(page.MoveCaret(end, WordCaretMovement.Left));
        Assert.True(second.Bounds.Y > end.Bounds.Y && second.Bounds.X > end.Bounds.X);
        Assert.Equal(end, page.MoveCaret(second, WordCaretMovement.Right));
        var next = Assert.IsType<WordPageCaret>(page.MoveCaret(second, WordCaretMovement.Left));
        Assert.Equal("W", page.GetSelectionText(second.Position, next.Position));
        Assert.Equal(first.Position, page.MoveCaret(second, WordCaretMovement.LineEnd)?.Position);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MixedRtlEdgesEnterNeighboringParagraphsInTheirOwnDirection(bool pageBreak)
    {
        var previous = TextParagraph.Create("Lead");
        var rtl = TextParagraph.Create("ABC שלום 12") with { Layout = new() { RightToLeft = true } };
        var following = TextParagraph.Create("سعر 34") with { Pagination = new(PageBreakBefore: pageBreak) };
        await using var word = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [previous, rtl, following], new()));
        var page = await WordSdk.GetPageTextLayoutAsync(word, 1);
        var target = pageBreak ? await WordSdk.GetPageTextLayoutAsync(word, 2) : page;
        var start = Assert.IsType<WordPageCaret>(page.EnterLine(new(rtl.Id, 0), forward: true));
        var end = Assert.IsType<WordPageCaret>(page.EnterLine(new(rtl.Id, rtl.Text.Length), forward: false));
        Assert.Equal(3, start.Position.Offset);
        Assert.True(start.Bounds.X > end.Bounds.X);
        Assert.Null(page.MoveCaret(start, WordCaretMovement.Right));
        Assert.Null(page.MoveCaret(end, WordCaretMovement.Left));
        var before = page.AdjacentLine(start, right: true);
        Assert.NotNull(before);
        Assert.False(before.Value.Forward);
        Assert.Equal(new(previous.Id, previous.Text.Length), before.Value.Position);
        Assert.Equal(before.Value.Position, page.EnterLine(before.Value.Position, before.Value.Forward)?.Position);
        var after = page.AdjacentLine(end, right: false);
        Assert.NotNull(after);
        Assert.True(after.Value.Forward);
        Assert.Equal(new(following.Id, 0), after.Value.Position);
        var arabic = Assert.IsType<WordPageCaret>(target.EnterLine(after.Value.Position, after.Value.Forward));
        Assert.Equal(after.Value.Position, arabic.Position);
        Assert.True(arabic.Bounds.X > target.MoveCaret(arabic, WordCaretMovement.LineEnd)!.Bounds.X);
        var back = target.AdjacentLine(arabic, right: true);
        Assert.NotNull(back);
        Assert.Equal(end, page.EnterLine(back.Value.Position, back.Value.Forward));
        Assert.Equal(rtl.Text + Environment.NewLine + following.Text,
            target.GetSelectionText(new(rtl.Id, 0), new(following.Id, following.Text.Length)));
    }

    [Fact]
    public async Task HitTestingUsesMixedDirectionalVisualOrderAndCaretAffinity()
    {
        var paragraph = TextParagraph.Create("ABC אבג 12");
        await using var word = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], new()));
        var page = await WordSdk.GetPageTextLayoutAsync(word, 1);
        var alef = Assert.Single(page.GetSelectionBounds(new(paragraph.Id, 4), new(paragraph.Id, 5)));
        var gimel = Assert.Single(page.GetSelectionBounds(new(paragraph.Id, 6), new(paragraph.Id, 7)));
        Assert.True(alef.X > gimel.X);
        double y = alef.Y + alef.Height / 2;
        var left = page.HitTest(new(alef.X + alef.Width * .25, y));
        var right = page.HitTest(new(alef.X + alef.Width * .75, y));

        Assert.Equal(new(paragraph.Id, 5), left?.Position);
        Assert.Equal(WordCaretAffinity.Upstream, left?.Affinity);
        Assert.Equal(new(paragraph.Id, 4), right?.Position);
        Assert.Equal(WordCaretAffinity.Downstream, right?.Affinity);
        Assert.True(left!.Bounds.X < right!.Bounds.X);
        Assert.Equal(left, page.SingleLineSelectionEdge(right.Position, left.Position, right: false));
        Assert.Equal(right, page.SingleLineSelectionEdge(right.Position, left.Position, right: true));

        // The logical span "C א" has two distinct visual fragments around the digits.
        var start = new TextRangePoint(paragraph.Id, 2);
        Assert.Equal(2, page.GetSelectionBounds(start, left.Position).Length);
        Assert.Equal(page.GetCaret(start), page.SingleLineSelectionEdge(start, left.Position, right: false));
        Assert.Equal(right, page.SingleLineSelectionEdge(start, left.Position, right: true));
    }

    [Fact]
    public async Task PreservesSourceOffsetsAfterAnInlinePageBreak()
    {
        var text = TextParagraph.Create("First" + TextParagraphPagination.PageBreak + "Second");
        await using var word = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [text], new()));
        var page = await WordSdk.GetPageTextLayoutAsync(word, 2);
        var start = new TextRangePoint(text.Id, "First".Length + 1);
        var bound = Assert.Single(page.GetSelectionBounds(start, new(text.Id, start.Offset + 1)));
        Assert.Equal(start, page.HitTest(new(bound.X + bound.Width / 4, bound.Y + bound.Height / 2))?.Position);
        Assert.Equal("First" + Environment.NewLine + "Second",
            page.GetSelectionText(new(text.Id, 0), new(text.Id, text.Text.Length)));
    }

    [Fact]
    public async Task CapturesVisibleNestedTableAndItsSourceOrder()
    {
        var lead = TextParagraph.Create("Main");
        var after = TextParagraph.Create("Closing");
        var parentText = TextParagraph.Create("Outer");
        var childText = TextParagraph.Create("Nested");
        var owner = new TextTableCell(Guid.NewGuid(), [parentText]);
        var childCell = new TextTableCell(Guid.NewGuid(), [childText]);
        var outer = new TextTable(Guid.NewGuid(), lead.Id, [190], [new(Guid.NewGuid(), [owner])]);
        var nested = new TextTable(Guid.NewGuid(), parentText.Id, [114], [new(Guid.NewGuid(), [childCell])])
        { ParentCellId = owner.Id };
        await using var word = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [lead, after], new(320, 250, 22, 22, 22, 22))
        { Tables = [outer, nested] });
        var page = await WordSdk.GetPageTextLayoutAsync(word, 1);
        var region = Assert.Single(page.GetSelectionBounds(new(childText.Id, 0), new(childText.Id, 1)));
        var hit = page.HitTest(new(region.X + region.Width / 4, region.Y + region.Height / 2));

        Assert.Equal(new(childText.Id, 0), hit?.Position);
        Assert.Equal(string.Join(Environment.NewLine, "Main", "Outer", "Nested", "Closing"),
            page.GetSelectionText(new(lead.Id, 0), new(after.Id, after.Text.Length)));
    }
}
