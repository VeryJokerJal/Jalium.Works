using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordParagraphSearchTests
{
    [Theory]
    [InlineData("plan^p目标", WordSearchPattern.Text)]
    [InlineData("pla?^13目标", WordSearchPattern.Wildcard)]
    [InlineData(@"plan\n目标", WordSearchPattern.RegularExpression)]
    public async Task MatchesReportExactParagraphEndpointsAndFormatting(string query, WordSearchPattern pattern)
    {
        var first = new TextParagraph(Guid.NewGuid(), [new("😀　ＰＬＡＮ", new TextFormat(Bold: true))]);
        var last = new TextParagraph(Guid.NewGuid(), [new("目标", new TextFormat(Bold: true)), new(" 普通")]);
        await using var session = WordSdk.FromDocument(new(Guid.NewGuid(), [first, last], new()));
        var options = new WordSearchOptions(query, pattern, IgnoreWidth: true, MatchWholeWord: true, Format: new(Bold: true))
        { AcrossParagraphs = true };

        var found = Assert.Single(WordSdk.Find(session, options).Matches);
        Assert.Equal("ＰＬＡＮ\n目标", found.Text);
        Assert.Equal(3, found.Start);
        Assert.Equal(new TextRangePoint(last.Id, 2), found.EndParagraph);
        Assert.Equal(new WordTextRange(new(first.Id, 3), new(last.Id, 2)), found.SourceRange);
        var page = await WordSdk.GetPageTextLayoutAsync(session, 1);
        var range = found.SourceRange!;
        Assert.True(page.GetSelectionBounds(range.Start, range.End).Length >= 2);
        Assert.Empty(WordSdk.Find(session, options with { Format = new(Bold: false) }).Matches);
        Assert.Empty(WordSdk.Find(session, options with { AcrossParagraphs = false }).Matches);
    }

    [Theory]
    [InlineData(Format.Docx)]
    [InlineData(Format.Works)]
    public async Task ReplacesBodyAndTwoTablesAtomicallyAndRoundTrips(Format format)
    {
        var first = TextParagraph.Create("前 旧");
        var second = new TextParagraph(Guid.NewGuid(), [new("值"), new(" 尾", new TextFormat(Italic: true))]);
        var after = TextParagraph.Create("后续");
        var one = Table(second.Id, "一");
        var two = Table(after.Id, "二");
        await using var session = WordSdk.FromDocument(new(Guid.NewGuid(), [first, second, after], new()) { Tables = [one, two] });
        var before = session.GetSnapshot();
        var options = new WordSearchOptions("旧^p值") { AcrossParagraphs = true };
        var result = WordSdk.Find(session, options);

        Assert.Equal(new Guid?[] { null, one.Id, two.Id }, result.Matches.Select(hit => hit.Location.TableId));
        var preview = WordSdk.PreviewReplace(session, options, "完成");
        Assert.Equal(result.Matches, preview.Replacements.Select(row => row.Match));
        Assert.Equal(3, preview.ChangeCount);
        Assert.Same(before.Document, session.GetSnapshot().Document);
        Assert.Equal(before.Revision + 1, WordSdk.ApplyReplace(session, preview).Revision);
        var changed = WordSdk.GetDocument(session);
        Assert.Equal(first.Id, changed.Paragraphs[0].Id);
        Assert.Equal("前 完成 尾", changed.Paragraphs[0].Text);
        Assert.True(changed.Paragraphs[0].Runs[^1].Format.Italic);
        Assert.Equal(first.Id, changed.Tables[0].AfterParagraphId);
        Assert.Equal("一 完成", Assert.Single(changed.Tables[0].Rows[0].Cells[0].Paragraphs).Text);
        Assert.Equal("二 完成", Assert.Single(changed.Tables[1].Rows[0].Cells[0].Paragraphs).Text);
        Assert.Equal("保持", Assert.Single(changed.Tables[1].Rows[0].Cells[1].Paragraphs).Text);
        Assert.Throws<EditConflictException>(() => WordSdk.ApplyReplace(session, preview));

        using var package = new MemoryStream();
        await session.SaveCopyAsync(package, format);
        package.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(package, new WorksOpenOptions("matches" + DocumentStore.Extension(format)));
        Assert.Equal(3, WordSdk.Find(reopened, new("完成")).Matches.Length);
        Assert.True(session.Undo());
        Assert.Same(before.Document, session.GetSnapshot().Document);
        Assert.True(session.Redo());
        Assert.Equal(3, WordSdk.Find(session, new("完成")).Matches.Length);
    }

    [Fact]
    public async Task AParagraphMarkMustBeIncludedInTheSelection()
    {
        var left = TextParagraph.Create("a");
        var right = TextParagraph.Create("b");
        await using var session = WordSdk.FromDocument(new(Guid.NewGuid(), [left, right], new()));
        var options = new WordSearchOptions("^p") { AcrossParagraphs = true };
        var range = new WordTextRange(new(left.Id, 1), new(right.Id, 0));
        var continuous = options with { Selection = new(range.Start, range.End) };
        Assert.Equal(range, Assert.Single(WordSdk.Find(session, continuous).Matches).SourceRange);

        var page = await WordSdk.GetPageTextLayoutAsync(session, 1);
        var disjoint = page.SelectText([new(new(left.Id, 0), range.Start), new(range.End, new(right.Id, 1))]);
        Assert.Empty(WordSdk.Find(session, options with { PageSelection = disjoint }).Matches);
        var pinned = page.SelectText([range]);
        Assert.Single(WordSdk.Find(session, options with { PageSelection = pinned }).Matches);
    }

    [Fact]
    public async Task SeparatesParagraphMarksFromManualLineBreaks()
    {
        var left = TextParagraph.Create("a\nb ^p");
        var right = TextParagraph.Create("c");
        await using var session = WordSdk.FromDocument(new(Guid.NewGuid(), [left, right], new()));
        var paragraph = new WordSearchOptions("^p") { AcrossParagraphs = true };
        Assert.Equal("^p", Assert.Single(WordSdk.Find(session, new("^p")).Matches).Text);
        Assert.Equal("^p", Assert.Single(WordSdk.Find(session, paragraph with { Query = "^^p" }).Matches).Text);
        Assert.Null(Assert.Single(WordSdk.Find(session, paragraph with { Query = "^l" }).Matches).EndParagraph);

        WordSdk.ApplyReplace(session, WordSdk.PreviewReplace(session, paragraph, "^l"));
        Assert.Equal("a\nb ^p\nc", Assert.Single(WordSdk.GetDocument(session).Paragraphs).Text);
        var split = WordSdk.PreviewReplace(session, paragraph with { Query = "b" }, "u^lp^pq");
        Assert.Equal(1, split.ChangeCount);
        WordSdk.ApplyReplace(session, split);
        Assert.Equal(new[] { "a\nu\np", "q ^p\nc" }, WordSdk.GetDocument(session).Paragraphs.Select(item => item.Text));
    }

    [Fact]
    public async Task MixedRegexMatchesRebaseAcrossEarlierInParagraphChanges()
    {
        var first = TextParagraph.Create("fix before");
        var second = TextParagraph.Create("start fix");
        var third = TextParagraph.Create("fix");
        await using var session = WordSdk.FromDocument(new(Guid.NewGuid(), [first, second, third], new()));
        var before = session.GetSnapshot();
        var options = new WordSearchOptions(@"fix|before\nstart", WordSearchPattern.RegularExpression) { AcrossParagraphs = true };
        var preview = WordSdk.PreviewReplace(session, options, "longer");
        Assert.Equal(4, preview.ChangeCount);
        Assert.Equal("before\nstart", preview.Replacements[1].Match.Text);
        WordSdk.ApplyReplace(session, preview);
        Assert.Equal(new[] { "longer longer longer", "longer" }, WordSdk.GetDocument(session).Paragraphs.Select(item => item.Text));
        Assert.True(session.Undo());
        Assert.Same(before.Document, session.GetSnapshot().Document);
    }

    [Fact]
    public async Task KeepsTableSeparatorsAndReportsBlockedAnchors()
    {
        var first = TextParagraph.Create("上");
        var second = TextParagraph.Create("下 留") with { Bookmarks = [new(Guid.NewGuid(), "Keep", 2, 1)] };
        var third = TextParagraph.Create("上");
        var fourth = TextParagraph.Create("下");
        var table = Table(third.Id, "一");
        await using var session = WordSdk.FromDocument(new(Guid.NewGuid(), [first, second, third, fourth], new()) { Tables = [table] });
        var options = new WordSearchOptions("上^p下", Scope: WordSearchScope.Body) { AcrossParagraphs = true };
        var preview = WordSdk.PreviewReplace(session, options, "新");
        var blocked = Assert.Single(preview.Replacements);
        Assert.Equal(first.Id, blocked.Match.Location.ParagraphId);
        Assert.NotNull(blocked.BlockedReason);
        Assert.Equal(0, preview.ChangeCount);
        Assert.False(WordSdk.ApplyReplace(session, preview).Changed);
        Assert.Equal(third.Id, WordSdk.GetDocument(session).Tables[0].AfterParagraphId);
    }

    private static TextTable Table(Guid anchor, string label)
    {
        var first = TextTableCell.Create() with { Paragraphs = [TextParagraph.Create(label + " 旧"), TextParagraph.Create("值")] };
        var second = TextTableCell.Create() with { Paragraphs = [TextParagraph.Create("保持")] };
        return new(Guid.NewGuid(), anchor, [130, 90], [new(Guid.NewGuid(), [first, second])]);
    }
}
