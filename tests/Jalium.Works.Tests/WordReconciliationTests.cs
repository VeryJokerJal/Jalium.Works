using Jalium.Works.Engine;

namespace Jalium.Works.Tests;

public sealed class WordReconciliationTests
{
    [Fact]
    public void SeveralIndependentChangesInOneParagraphConverge()
    {
        var basis = Document("alpha / middle / omega 😀");
        var local = Change(basis, "begin / middle / ending 😀");
        var remote = Change(basis, "alpha / reviewed / omega 😀!");
        var first = WordBodyReconciliation.Merge(basis, local, remote);
        var second = WordBodyReconciliation.Merge(basis, remote, local);
        Assert.Equal("begin / reviewed / ending 😀!", first.Paragraphs.Single().Text);
        Assert.True(WordBodyReconciliation.EqualModel(Change(basis, first.Paragraphs[0].Text), second));
    }

    [Theory]
    [InlineData("abXYcdef", "ab34cdef")]
    [InlineData("abef", "abcXYdef")]
    [InlineData("abCDef", "abcf")]
    public void CompetingChangesKeepTheOriginalModels(string left, string right)
    {
        var basis = Document("abcdef");
        var local = Change(basis, left);
        var remote = Change(basis, right);
        Assert.Throws<EditConflictException>(() => WordBodyReconciliation.Merge(basis, local, remote));
        Assert.Equal(left, local.Paragraphs[0].Text);
        Assert.Equal(right, remote.Paragraphs[0].Text);
    }

    [Theory]
    [InlineData("", "😀")]
    [InlineData("A😀Z", "A😄Z")]
    [InlineData("😀 abc Ω abc 😀", "🎉 abc 🥰 abc 🥳")]
    [InlineData("a long change from this phrase to the next", "a new change before that phrase and the last")]
    [InlineData("abcd", "dcba")]
    [InlineData("abcdef", "")]
    public void ChangedIntervalsReproduceUnicodeText(string before, string after)
    {
        var id = Guid.NewGuid();
        string actual = before;
        foreach (var edit in WordTextDifferences.Find(id, before, after).Reverse())
        {
            Assert.True(TextComments.ValidRange(before, edit.Start, edit.Original.Length));
            Assert.Equal(edit.Original, before.Substring(edit.Start, edit.Original.Length));
            actual = actual.Remove(edit.Start, edit.Original.Length).Insert(edit.Start, edit.Replacement);
        }
        Assert.Equal(after, actual);
    }

    [Fact]
    public void AnIndistinguishableRepeatedDeletionCannotConsumeTheOtherEdit()
    {
        var basis = Document("aaaa");
        Assert.Throws<EditConflictException>(() =>
            WordBodyReconciliation.Merge(basis, Change(basis, "xaaa"), Change(basis, "aaa")));
    }

    [Fact]
    public void AStructuralOrFormatChangeIsKeptForReview()
    {
        var basis = Document("alpha and beta");
        var local = Change(basis, "alpha and new text");
        local = local with { Paragraphs = [local.Paragraphs[0] with { Alignment = ParagraphAlignment.Center }] };
        Assert.Throws<EditConflictException>(() => WordBodyReconciliation.Merge(basis, local, Change(basis, "first and beta")));
        var removed = basis with { Paragraphs = [TextParagraph.Create("Replacement paragraph.")] };
        Assert.Throws<EditConflictException>(() => WordBodyReconciliation.Merge(basis, Change(basis, "alpha and delta"), removed));
    }

    private static TextDocument Document(string text) => new(Guid.NewGuid(), [TextParagraph.Create(text)], new PageSetup());

    private static TextDocument Change(TextDocument document, string text) =>
        document with { Paragraphs = [document.Paragraphs[0] with { Runs = [new TextRun(text)] }] };
}
