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
