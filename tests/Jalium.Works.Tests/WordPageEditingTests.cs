using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordPageEditingTests
{
    [Fact]
    public async Task ReplacesWholeGraphemesAndKeepsRevisionAndUndoBoundaries()
    {
        var paragraph = TextParagraph.Create("A😀e\u0301表");
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            WordSdk.ReplaceText(word, new(paragraph.Id, 2), new(paragraph.Id, 2), "x"));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            WordSdk.ReplaceText(word, new(paragraph.Id, 3), new(paragraph.Id, 4), ""));
        Assert.Equal(0, word.GetSnapshot().Revision);
        var replaced = WordSdk.ReplaceText(word, new(paragraph.Id, 1), new(paragraph.Id, 5), "中文", revision: 0);
        Assert.True(replaced.Change.Changed);
        Assert.Equal(new(paragraph.Id, 3), replaced.Caret);
        Assert.Equal("A中文表", Assert.Single(WordSdk.GetDocument(word).Paragraphs).Text);
        Assert.Throws<WorksSdkException>(() => WordSdk.ReplaceText(word, new(paragraph.Id, 0), new(paragraph.Id, 0), "!", revision: 0));
        Assert.True(word.Undo());
        Assert.Equal(paragraph.Text, Assert.Single(WordSdk.GetDocument(word).Paragraphs).Text);
    }

    [Fact]
    public async Task SplitAndMergeKeepInlineFormattingAndTheCaretAndRoundTrip()
    {
        var first = new TextParagraph(Guid.NewGuid(), [new("Before "), new("removed", new(Bold: true))]);
        var second = new TextParagraph(Guid.NewGuid(), [new("old "), new("suffix", new(Italic: true))]);
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [first, second], new()));
        var result = WordSdk.ReplaceText(word, new(first.Id, 7), new(second.Id, 4), "第一\r\n第二");
        var paragraphs = WordSdk.GetDocument(word).Paragraphs;
        Assert.Equal(2, paragraphs.Length);
        Assert.Equal(first.Id, paragraphs[0].Id);
        Assert.Equal("Before 第一", paragraphs[0].Text);
        Assert.Equal("第二suffix", paragraphs[1].Text);
        Assert.NotEqual(second.Id, paragraphs[1].Id);
        Assert.Equal(new(paragraphs[1].Id, 2), result.Caret);
        Assert.Equal("suffix", paragraphs[1].Runs[^1].Text);
        Assert.True(paragraphs[1].Runs[^1].Format.Italic);
        using var stream = new MemoryStream();
        await word.SaveCopyAsync(stream, Format.Docx);
        stream.Position = 0;
        await using var opened = await WordSdk.OpenAsync(stream, new WorksOpenOptions("Edited.docx"));
        Assert.Equal(paragraphs.Select(item => item.Text), WordSdk.GetDocument(opened).Paragraphs.Select(item => item.Text));
        var merge = WordSdk.ReplaceText(word, new(first.Id, paragraphs[0].Text.Length), new(paragraphs[1].Id, 0), "");
        Assert.Equal(first.Id, merge.Caret.ParagraphId);
        Assert.Equal("Before 第一第二suffix", Assert.Single(WordSdk.GetDocument(word).Paragraphs).Text);
        Assert.True(word.Undo());
        Assert.Equal(paragraphs.Select(item => item.Text), WordSdk.GetDocument(word).Paragraphs.Select(item => item.Text));
    }

    [Fact]
    public async Task MutatesOnlyTheTargetCellAndSupportsASecondParagraph()
    {
        var body = TextParagraph.Create("Body stays intact");
        var cell = new TextTableCell(Guid.NewGuid(), [TextParagraph.Create("Unit")]);
        var neighbor = new TextTableCell(Guid.NewGuid(), [TextParagraph.Create("Neighbor")]);
        var table = new TextTable(Guid.NewGuid(), body.Id, [110, 110], [new TextTableRow(Guid.NewGuid(), [cell, neighbor])]);
        await using var word = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [body], new()) { Tables = [table] });
        var paragraph = cell.Paragraphs[0];
        var receipt = WordSdk.ReplaceText(word, new(paragraph.Id, 4), new(paragraph.Id, 4), "\n第二行");
        var contents = WordSdk.GetTable(word, table.Id).Rows[0].Cells;
        Assert.Equal(new[] { "Unit", "第二行" }, contents[0].Paragraphs.Select(item => item.Text));
        Assert.Equal(receipt.Caret, new(contents[0].Paragraphs[1].Id, 3));
        Assert.Equal(neighbor, contents[1]);
        Assert.Equal(body, Assert.Single(WordSdk.GetDocument(word).Paragraphs));
        Assert.Throws<InvalidOperationException>(() => WordSdk.ReplaceText(word, new(paragraph.Id, 0), new(neighbor.Paragraphs[0].Id, 1), ""));
        Assert.Equal(receipt.Change.Revision, word.GetSnapshot().Revision);
    }

    [Fact]
    public async Task UsesExactTrackedEditsAndLeavesNoteAnchorsInPlaceWhenASplitIsRejected()
    {
        var paragraph = TextParagraph.Create("Original text");
        var note = new TextNote(Guid.NewGuid(), TextNoteKind.Footnote, paragraph.Id, 9, "Source note");
        await using var word = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], new()) { Notes = [note] });
        Assert.Throws<InvalidOperationException>(() => WordSdk.ReplaceText(word, new(paragraph.Id, 4), new(paragraph.Id, 4), "\n"));
        Assert.Equal(note, Assert.Single(WordSdk.GetDocument(word).Notes));
        WordSdk.SetRevisionTracking(word, true);
        WordSdk.ReplaceText(word, new(paragraph.Id, paragraph.Text.Length), new(paragraph.Id, paragraph.Text.Length), " 新增", revisionAuthor: "验收作者");
        var changed = WordSdk.GetDocument(word);
        Assert.Equal("Original text 新增", Assert.Single(changed.Paragraphs).Text);
        var revision = Assert.Single(changed.Revisions);
        Assert.Equal(TextRevisionKind.Insertion, revision.Kind);
        Assert.Equal("验收作者", revision.Author);
        Assert.Equal(paragraph.Text.Length, revision.Start);
        Assert.Equal(note, Assert.Single(changed.Notes));
    }

    [Fact]
    public async Task AdjacentTypingCoalescesPlainRunsWithoutMergingDifferentFormats()
    {
        var paragraph = new TextParagraph(Guid.NewGuid(), [new("Bold ", new(Bold: true)), new("Tail")]);
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        var caret = new TextRangePoint(paragraph.Id, paragraph.Text.Length);
        foreach (char character in " updated several times")
            caret = WordSdk.ReplaceText(word, caret, caret, character.ToString()).Caret;
        var runs = Assert.Single(WordSdk.GetDocument(word).Paragraphs).Runs;
        Assert.Equal(2, runs.Length);
        Assert.True(runs[0].Format.Bold);
        Assert.Equal("Tail updated several times", runs[1].Text);
    }

    [Fact]
    public async Task ASoftBreakRemainsInItsParagraphAndProvidesTheNextCaret()
    {
        var paragraph = TextParagraph.Create("Text before a line break");
        var document = new TextDocument(Guid.NewGuid(), [paragraph], new());
        await using var word = WordSdk.FromDocument(document);
        var end = new TextRangePoint(paragraph.Id, paragraph.Text.Length);
        var plan = WordTextEditing.Prepare(document, end, end, "\n", "Editor", softLine: true);
        var snapshot = word.GetSnapshot();
        word.ApplyCommands(new(document.Id, snapshot.Revision, Guid.NewGuid(), "test-soft-line", [plan.Edit!]));
        Assert.Equal(paragraph.Text + "\n", Assert.Single(WordSdk.GetDocument(word).Paragraphs).Text);
        var page = await WordSdk.GetPageTextLayoutAsync(word, 1);
        var before = Assert.IsType<WordPageCaret>(page.GetCaret(end, WordCaretAffinity.Upstream));
        var after = Assert.IsType<WordPageCaret>(page.GetCaret(plan.Caret));
        Assert.True(after.Bounds.Y > before.Bounds.Y);
    }

    [Fact]
    public async Task RepaginatesAndLocatesTheInsertedCaretAfterAnExistingPageBreak()
    {
        var prior = TextParagraph.Create("Prior page");
        var target = TextParagraph.Create("After the break e\u0301") with { Pagination = new(PageBreakBefore: true) };
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [prior, target], new(315, 245, 30, 30, 30, 30)));
        var result = WordSdk.ReplaceText(word, new(target.Id, target.Text.Length), new(target.Id, target.Text.Length), "\n");
        var preview = await WordSdk.BuildPagePreviewAsync(word.GetSnapshot(), default, result.Caret);
        Assert.Equal(2, preview.FocusPage);
        var first = await preview.RenderPageAsync(1);
        Assert.Null(first.TextLayout.GetCaret(result.Caret));
        var second = await preview.RenderPageAsync(2);
        Assert.Equal(result.Caret, second.TextLayout.GetCaret(result.Caret)?.Position);
        Assert.Equal(0, result.Caret.Offset);
        Assert.Empty(WordSdk.GetDocument(word).Paragraphs[^1].Text);
        Assert.True(word.Undo());
        Assert.Equal(2, WordSdk.GetDocument(word).Paragraphs.Length);
    }
}
