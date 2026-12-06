using Jalium.Works.Engine;
using Jalium.Works.Word;

namespace Jalium.Works.Tests;

public sealed class WordStatisticsTests
{
    [Fact]
    public async Task WholeAndSelectedTextUseTheSameGraphemeAndWordRulesAcrossRuns()
    {
        var paragraph = new TextParagraph(Guid.NewGuid(),
            [new("co", new TextFormat(Bold: true)), new("operate cafe"), new("\u0301 can't re-entry 中\U00020000 "),
                new("\U0001F469\u200D\U0001F4BB\tA\nB")]);
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        var page = await WordSdk.GetPageTextLayoutAsync(word, 1);
        var selection = page.SelectText([Range(paragraph, 0, paragraph.Text.Length)]);

        var whole = await WordSdk.GetStatisticsAsync(word);
        var selected = await WordSdk.GetStatisticsAsync(word, selection: selection);
        Assert.Equal(whole with { IsSelection = true }, selected);
        Assert.Equal((1, 1L, 8L, 2L, 37L, 31L), (
            whole.Pages, whole.Paragraphs, whole.Words, whole.HanCharacters, whole.Characters, whole.CharactersWithoutWhitespace));
        Assert.Equal(whole with { Words = 6 }, await WordSdk.GetStatisticsAsync(word, new(CountHanAsWords: false)));
    }

    [Fact]
    public async Task HiddenFormattingAndNestedTableContentFollowTheSameScopeRules()
    {
        var body = new TextParagraph(Guid.NewGuid(), [new("hide"), new("show", new TextFormat { Hidden = false })])
        { StyleId = "Quiet" };
        var cell = TextParagraph.Create("格");
        var nested = TextParagraph.Create("巢");
        var parent = new TextTableCell(Guid.NewGuid(), [cell]);
        var table = new TextTable(Guid.NewGuid(), body.Id, [200], [new(Guid.NewGuid(), [parent])]);
        var child = new TextTable(Guid.NewGuid(), cell.Id, [100], [new(Guid.NewGuid(), [new(Guid.NewGuid(), [nested])])])
        { ParentCellId = parent.Id };
        var styles = new TextStyleSheet([new("Quiet", "Quiet", Properties: new TextStyleProperties { Hidden = true })]);
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [body], new()) { Styles = styles, Tables = [table, child] });
        var page = await WordSdk.GetPageTextLayoutAsync(word, 1);

        var whole = await WordSdk.GetStatisticsAsync(word);
        Assert.Equal((1, 3L, 3L, 2L, 6L), (whole.Pages, whole.Paragraphs, whole.Words, whole.HanCharacters, whole.Characters));
        var hidden = await WordSdk.GetStatisticsAsync(word, new(IncludeHiddenText: true));
        Assert.Equal(whole with { Characters = 10, CharactersWithoutWhitespace = 10 }, hidden);

        var cellsAndBody = page.SelectText([Range(body, 4, 8), Range(cell, 0, 1), Range(nested, 0, 1)]);
        Assert.Equal(whole with { IsSelection = true }, await WordSdk.GetStatisticsAsync(word, selection: cellsAndBody));
        var hiddenOnly = page.SelectText([Range(body, 0, 4)]);
        var excluded = await WordSdk.GetStatisticsAsync(word, selection: hiddenOnly);
        Assert.Equal((0, 1L, 0L), (excluded.Pages, excluded.Paragraphs, excluded.Characters));
        var included = await WordSdk.GetStatisticsAsync(word, new(IncludeHiddenText: true), hiddenOnly);
        Assert.Equal((1, 1L, 4L), (included.Pages, included.Words, included.Characters));
    }

    [Fact]
    public async Task FootnotesAndEndnotesAreCountedByAnchorWithIndependentOptions()
    {
        var body = TextParagraph.Create("Alpha beta");
        var first = new TextNote(Guid.NewGuid(), TextNoteKind.Footnote, body.Id, 1, "脚 note\r\nagain");
        var after = new TextNote(Guid.NewGuid(), TextNoteKind.Footnote, body.Id, 5, "skipped");
        var last = new TextNote(Guid.NewGuid(), TextNoteKind.Endnote, body.Id, 10, "end");
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [body], new()) { Notes = [first, after, last] });
        var page = await WordSdk.GetPageTextLayoutAsync(word, 1);
        var alpha = page.SelectText([Range(body, 0, 5)]);
        var beta = page.SelectText([Range(body, 6, 10)]);

        var unselected = await WordSdk.GetStatisticsAsync(word);
        Assert.Equal((1L, 2L, 10L), (unselected.Paragraphs, unselected.Words, unselected.Characters));
        var selected = await WordSdk.GetStatisticsAsync(word, new(IncludeFootnotes: true, IncludeEndnotes: true), alpha);
        Assert.Equal((1, 3L, 4L, 1L, 16L, 15L), (
            selected.Pages, selected.Paragraphs, selected.Words, selected.HanCharacters, selected.Characters, selected.CharactersWithoutWhitespace));
        var lastSelected = await WordSdk.GetStatisticsAsync(word, new(IncludeEndnotes: true), beta);
        Assert.Equal((1, 2L, 2L, 7L), (lastSelected.Pages, lastSelected.Paragraphs, lastSelected.Words, lastSelected.Characters));

        var everything = await WordSdk.GetStatisticsAsync(word, new(IncludeFootnotes: true, IncludeEndnotes: true));
        Assert.Equal((5L, 7L, 31L), (everything.Paragraphs, everything.Words, everything.Characters));
        Assert.Equal(unselected.Pages, everything.Pages);
    }

    [Fact]
    public async Task DisjointRangesCountOnlyCoveredPhysicalPagesAndContentOnce()
    {
        var paragraph = TextParagraph.Create("one\vskip\vtwo");
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        var page = await WordSdk.GetPageTextLayoutAsync(word, 1);
        var ranges = page.SelectText([Range(paragraph, 0, 2), Range(paragraph, 1, 3), Range(paragraph, 9, 12)]);
        var selected = await WordSdk.GetStatisticsAsync(word, selection: ranges);

        Assert.Equal((2, 1L, 2L, 6L), (selected.Pages, selected.Paragraphs, selected.Words, selected.Characters));
        var whole = await WordSdk.GetStatisticsAsync(word);
        Assert.Equal((3, 1L, 3L, 10L), (whole.Pages, whole.Paragraphs, whole.Words, whole.Characters));
        Assert.Equal(0, (await WordSdk.GetStatisticsAsync(word, selection: page.SelectText([]))).Pages);
    }

    [Fact]
    public async Task FilledTextControlsContributeWithoutCountingControlPlaceholders()
    {
        var value = new TextContentControl(Guid.NewGuid(), TextControlKind.PlainText) { Text = "中文" };
        var blank = new TextContentControl(Guid.NewGuid(), TextControlKind.PlainText) { Placeholder = "Fill this" };
        var paragraph = new TextParagraph(Guid.NewGuid(),
            [new("A"), TextRun.FromContentControl(value), TextRun.FromContentControl(blank), new("B")]);
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        var page = await WordSdk.GetPageTextLayoutAsync(word, 1);

        var selected = page.SelectText([Range(paragraph, 1, 2)]);
        var totals = await WordSdk.GetStatisticsAsync(word, selection: selected);
        Assert.Equal((1, 1L, 2L, 2L, 2L), (totals.Pages, totals.Paragraphs, totals.Words, totals.Characters, totals.HanCharacters));
        var all = await WordSdk.GetStatisticsAsync(word);
        Assert.Equal((4L, 4L), (all.Characters, all.Words));
    }

    [Fact]
    public async Task ASelectionUsesItsOwnAvailableRevisionAndHonorsCancellation()
    {
        var paragraph = TextParagraph.Create("Older");
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        var page = await WordSdk.GetPageTextLayoutAsync(word, 1);
        var selection = page.SelectText([Range(paragraph, 0, 5)]);
        WordSdk.ReplaceSelection(word, selection, "New");
        var current = await WordSdk.GetStatisticsAsync(word);
        var older = await WordSdk.GetStatisticsAsync(word, selection: selection);
        Assert.Equal(selection.Revision, older.Revision);
        Assert.Equal(5L, older.Characters);
        Assert.Equal(3L, current.Characters);
        await Assert.ThrowsAsync<EditConflictException>(() =>
            WordSdk.GetStatisticsAsync(word, selection: selection, revision: current.Revision));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WordSdk.GetStatisticsAsync(word, cancellationToken: new CancellationToken(true)));
    }

    private static WordTextRange Range(TextParagraph paragraph, int start, int end) =>
        new(new(paragraph.Id, start), new(paragraph.Id, end));
}
