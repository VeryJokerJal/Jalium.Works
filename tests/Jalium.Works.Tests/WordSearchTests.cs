using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordSearchTests
{
    [Fact]
    public async Task WidthAndCaseOptionsKeepExactUtf16OffsetsAndGraphemeBoundaries()
    {
        var paragraph = TextParagraph.Create("😀 ＡＢＣ abc XABC ｶﾞ ガ e\u0301");
        await using var session = Open(paragraph);
        var width = new WordSearchOptions("ABC", MatchWholeWord: true, IgnoreWidth: true);
        Assert.Collection(WordSdk.Find(session, width).Matches,
            hit => { Assert.Equal(3, hit.Start); Assert.Equal("ＡＢＣ", hit.Text); },
            hit => { Assert.Equal(7, hit.Start); Assert.Equal("abc", hit.Text); });
        Assert.Single(WordSdk.Find(session, width with { MatchCase = true }).Matches);
        Assert.Equal(new[] { "ｶﾞ", "ガ" }, WordSdk.Find(session, new("ガ", IgnoreWidth: true)).Matches.Select(hit => hit.Text));
        Assert.Empty(WordSdk.Find(session, new("e", MatchCase: true)).Matches);
        Assert.Equal("😀", Assert.Single(WordSdk.Find(session, new("^..", WordSearchPattern.RegularExpression)).Matches).Text);
    }

    [Fact]
    public async Task PreviewFromAnIdenticalDocumentInstanceBelongsToItsOriginalSession()
    {
        var doc = new TextDocument(Guid.NewGuid(), [TextParagraph.Create("FY26")], new());
        await using var first = WordSdk.FromDocument(doc);
        await using var other = WordSdk.FromDocument(doc);
        var before = other.GetSnapshot();
        var plan = WordSdk.PreviewReplace(first, new("FY26"), "FY27");
        Assert.Throws<EditConflictException>(() => WordSdk.ApplyReplace(other, plan));
        Assert.Same(before, other.GetSnapshot());
        Assert.False(other.Undo());
        Assert.True(WordSdk.ApplyReplace(first, plan).Changed);
        Assert.Equal("FY27", WordSdk.GetDocument(first).Paragraphs[0].Text);
    }

    [Fact]
    public async Task WholeWordsRespectSupplementaryLettersAndSelectionEdges()
    {
        var paragraph = TextParagraph.Create("𐐀FY26 FY26𐐀 𐐀FY26𐐀 FY26 🌐FY26");
        await using var session = Open(paragraph);
        var query = new WordSearchOptions("FY26", MatchWholeWord: true);
        Assert.Equal(2, WordSdk.Find(session, query).Matches.Length);
        Assert.Equal(2, WordSdk.Find(session, query with { Query = @"FY\d+", Pattern = WordSearchPattern.RegularExpression }).Matches.Length);
        Assert.Empty(WordSdk.Find(session, query with { Selection = new(new(paragraph.Id, 2), new(paragraph.Id, 6)) }).Matches);
        Assert.Equal(5, WordSdk.Find(session, query with { MatchWholeWord = false }).Matches.Length);
    }

    [Fact]
    public async Task WildcardsAndRegexReplaceLiteralTextAndHandleEscapedQuestionMarks()
    {
        await using var session = Open(TextParagraph.Create("ref-A? ref-😀! / ref-22! / end"));
        Assert.Equal("ref-A?", Assert.Single(WordSdk.Find(session, new(@"ref-?\?", WordSearchPattern.Wildcard)).Matches).Text);
        var options = new WordSearchOptions(@"ref-([0-9]+)!", WordSearchPattern.RegularExpression);
        var plan = WordSdk.PreviewReplace(session, options, "$1");
        Assert.Equal("ref-22!", Assert.Single(plan.Replacements).Match.Text);
        Assert.Equal(1, plan.ChangeCount);
        Assert.True(WordSdk.ApplyReplace(session, plan).Changed);
        Assert.Equal("ref-A? ref-😀! / $1 / end", WordSdk.GetDocument(session).Paragraphs[0].Text);
        Assert.Throws<ArgumentException>(() => WordSdk.Find(session, new("(", WordSearchPattern.RegularExpression)));
        Assert.Throws<OperationCanceledException>(() => WordSdk.Find(session, new("ref"), cancellationToken: new CancellationToken(true)));
    }

    [Fact]
    public async Task FormattingAndSelectionFindBodyAndNestedTableTextInReadingOrder()
    {
        var first = TextParagraph.Create("code code", ParagraphRole.Heading) with { StyleId = "Strong" };
        var last = new TextParagraph(Guid.NewGuid(), [new("code", new TextFormat(Bold: true)), new(" code")]);
        var outer = new TextTable(Guid.NewGuid(), first.Id, [180], [new(Guid.NewGuid(), [TextTableCell.Create()])]);
        await using var session = WordSdk.FromDocument(new(Guid.NewGuid(), [first, last], new())
        {
            Styles = new([new("Strong", "Strong", Properties: new(Bold: true))]), Tables = [outer]
        });
        var table = outer.Id;
        var nested = WordSdk.InsertNestedTable(session, table, new CellAddress(0, 0), 1, 1).TableId;
        WordSdk.SetTableCellText(session, table, new(0, 0), "code 1");
        WordSdk.SetTableCellText(session, nested, new(0, 0), "code 2");
        var options = new WordSearchOptions("code", Selection: new(new(first.Id, 5), new(last.Id, 4)));
        var hits = WordSdk.Find(session, options).Matches;
        Assert.Equal(4, hits.Length);
        Assert.Equal(first.Id, hits[0].Location.ParagraphId);
        Assert.Equal(new Guid?[] { null, nested, table, null }, hits.Select(match => match.Location.TableId));
        Assert.Equal(last.Id, hits[^1].Location.ParagraphId);
        var format = WordSdk.Find(session, options with { Query = "", Format = new(Bold: true) });
        Assert.Equal(new Guid?[] { first.Id, last.Id }, format.Matches.Select(hit => hit.Location.ParagraphId));
        Assert.All(format.Matches, hit => Assert.Equal("code", hit.Text));
        Assert.Equal(2, WordSdk.Find(session, new("code", Scope: WordSearchScope.Tables)).Matches.Length);
    }

    [Fact]
    public async Task PreviewIsRevisionBoundAndRoundTripsRelatedTextAndNativePageFields()
    {
        var paragraph = TextParagraph.Create("Draft plan Draft anchor") with
        {
            Fields = [new(Guid.NewGuid(), 11, 5, new(" UNKNOWN ", Locked: true))],
            Bookmarks = [new(Guid.NewGuid(), "Anchor", 17, 6)]
        };
        var child = new TextFigureNode(Guid.NewGuid(), TextFigureKind.TextBox, new(0, 0, 100, 30), "Callout", Text: "Draft caption");
        var root = new TextFigureNode(Guid.NewGuid(), TextFigureKind.Group, new(0, 0, 100, 30), "Group")
        { ChildSpace = new(0, 0, 100, 30), Children = [child] };
        await using var session = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new())
        {
            HeaderFooter = new(Header: new("Draft {PAGE}/{NUMPAGES}")),
            Figures = [new(paragraph.Id, new(), root)]
        });
        Guid thread = WordSdk.AddComment(session, paragraph.Id, 17, 6, "Writer", "Draft @reviewer@example.test");
        Guid note = WordSdk.AddNote(session, TextNoteKind.Footnote, paragraph.Id, 17, "Draft note");
        var before = WordSdk.GetDocument(session);
        var preview = WordSdk.PreviewReplace(session, new("Draft"), "Published {PAGE}");
        Assert.Equal(6, preview.Replacements.Length);
        Assert.Equal(5, preview.ChangeCount);
        Assert.Single(preview.Replacements, entry => entry.BlockedReason is not null);
        Assert.Same(before, WordSdk.GetDocument(session));
        Assert.True(WordSdk.ApplyReplace(session, preview).Changed);
        var result = WordSdk.GetDocument(session);
        Assert.Equal("Published {PAGE} plan Draft anchor", result.Paragraphs[0].Text);
        var field = Assert.Single(result.Paragraphs[0].Fields);
        Assert.Equal("Draft", result.Paragraphs[0].Text.Substring(field.Start, field.Length));
        Assert.Equal(28, Assert.Single(result.Paragraphs[0].Bookmarks).Start);
        Assert.Equal(28, Assert.Single(result.Notes).Offset);
        Assert.Equal(note, result.Notes[0].Id);
        Assert.Equal("Published {PAGE} note", result.Notes[0].Body);
        var comment = Assert.Single(result.CommentThreads);
        Assert.Equal(thread, comment.Id);
        Assert.Equal(28, comment.Anchor.Start);
        var message = Assert.Single(comment.Messages);
        Assert.Equal("Published {PAGE} @reviewer@example.test", message.Body);
        Assert.Equal(17, Assert.Single(message.Mentions).Start);
        Assert.Equal(child.Id, result.Figures[0].Root.Children[0].Id);
        Assert.Equal("Published {PAGE} caption", result.Figures[0].Root.Children[0].Text);
        Assert.Equal("Published {PAGE} 2/9", result.HeaderFooter!.Header!.Resolve(2, 9));
        Assert.Throws<EditConflictException>(() => WordSdk.ApplyReplace(session, preview));
        var mention = WordSdk.PreviewReplace(session, new("reviewer", Scope: WordSearchScope.Comments), "editor");
        Assert.Equal(0, mention.ChangeCount);
        Assert.NotNull(Assert.Single(mention.Replacements).BlockedReason);

        using var docx = new MemoryStream();
        await session.SaveCopyAsync(docx, Format.Docx);
        docx.Position = 0;
        using (var zip = new ZipArchive(docx, ZipArchiveMode.Read, true))
        {
            using var part = zip.Entries.Single(entry => entry.FullName.StartsWith("word/header", StringComparison.Ordinal)).Open();
            var xml = XElement.Load(part);
            var w = xml.Name.Namespace;
            Assert.Equal(new[] { "PAGE", "NUMPAGES" }, xml.Descendants(w + "fldSimple").Select(element => ((string?)element.Attribute(w + "instr"))!.Trim()));
            Assert.Contains("Published {PAGE} ", xml.Descendants(w + "t").Select(element => element.Value));
        }
        using var works = new MemoryStream();
        await session.SaveCopyAsync(works, Format.Works);
        works.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(works, new WorksOpenOptions("search.jwork"));
        Assert.Equal(5, WordSdk.Find(reopened, new("Published")).Matches.Length);
        Assert.True(session.Undo());
        Assert.Same(before, WordSdk.GetDocument(session));
        Assert.True(session.Redo());
        Assert.Equal(result.Paragraphs[0].Text, WordSdk.GetDocument(session).Paragraphs[0].Text);
    }

    [Fact]
    public async Task ProtectedRangesAndTrackedReplacementsUseTheSameEditRulesAsTyping()
    {
        var paragraph = TextParagraph.Create("one two one");
        var editable = new TextEditableRange(Guid.NewGuid(), new(paragraph.Id, 0), new(paragraph.Id, 3));
        await using var locked = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new())
        { EditingProtection = new(TextEditingMode.ReadOnly), EditableRanges = [editable] });
        var preview = WordSdk.PreviewReplace(locked, new("one"), "first");
        Assert.Equal(1, preview.ChangeCount);
        Assert.True(WordSdk.ApplyReplace(locked, preview).Changed);
        Assert.Equal("first two one", WordSdk.GetDocument(locked).Paragraphs[0].Text);

        await using var tracked = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()) { TrackTextRevisions = true });
        Assert.True(WordSdk.ApplyReplace(tracked, WordSdk.PreviewReplace(tracked, new("one"), "first")).Changed);
        var revisions = WordSdk.GetDocument(tracked).Revisions;
        Assert.Equal(2, revisions.Count(revision => revision.Kind == TextRevisionKind.Insertion));
        Assert.Equal(2, revisions.Count(revision => revision.Kind == TextRevisionKind.Deletion));
        Assert.True(tracked.Undo());
        Assert.Empty(WordSdk.GetDocument(tracked).Revisions);
        Assert.Equal(paragraph.Text, WordSdk.GetDocument(tracked).Paragraphs[0].Text);
    }

    private static WorksSession Open(TextParagraph paragraph) => WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));

    [Theory]
    [InlineData("aa", WordSearchPattern.Text)]
    [InlineData("a*", WordSearchPattern.Wildcard)]
    [InlineData("a+", WordSearchPattern.RegularExpression)]
    public async Task DisjointScopesStartEachPatternInsideTheSelectedText(string query, WordSearchPattern pattern)
    {
        var paragraph = TextParagraph.Create("aaaaa ignored aaaaa");
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        var page = await WordSdk.GetPageTextLayoutAsync(word, 1);
        var selection = page.SelectText([
            new(new(paragraph.Id, 1), new(paragraph.Id, 3)),
            new(new(paragraph.Id, 15), new(paragraph.Id, 17))
        ]);
        var options = new WordSearchOptions(query, pattern) { PageSelection = selection };
        var found = WordSdk.Find(word, options);
        Assert.Equal(new[] { 1, 15 }, found.Matches.Select(match => match.Start));
        Assert.All(found.Matches, hit => Assert.Equal("aa", hit.Text));

        var preview = WordSdk.PreviewReplace(word, options, "Z");
        Assert.Equal(2, preview.ChangeCount);
        Assert.Equal(found.Matches, preview.Replacements.Select(row => row.Match));
        Assert.True(WordSdk.ApplyReplace(word, preview).Changed);
        Assert.Equal("aZaa ignored aZaa", WordSdk.GetDocument(word).Paragraphs.Single().Text);
        Assert.True(word.Undo());
        Assert.Equal(paragraph.Text, WordSdk.GetDocument(word).Paragraphs.Single().Text);
        Assert.False(word.Undo());
    }

    [Fact]
    public async Task FoldedMatchesAtSelectionBoundariesRespectWholeWordRules()
    {
        const string source = "XＡＡ ＡＡＹ ＡＡ";
        var paragraph = TextParagraph.Create(source);
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        var layout = await WordSdk.GetPageTextLayoutAsync(word, 1);
        var selection = layout.SelectText([
            new(new(paragraph.Id, 1), new(paragraph.Id, 3)),
            new(new(paragraph.Id, 4), new(paragraph.Id, 6)),
            new(new(paragraph.Id, 8), new(paragraph.Id, 10))
        ]);
        var options = new WordSearchOptions("AA", MatchWholeWord: true, IgnoreWidth: true) { PageSelection = selection };
        var hit = Assert.Single(WordSdk.Find(word, options).Matches);
        Assert.Equal(8, hit.Start);
        Assert.Equal("ＡＡ", hit.Text);
        Assert.Equal(3, WordSdk.Find(word, options with { MatchWholeWord = false }).Matches.Length);
    }

    [Fact]
    public async Task PageRangesReplaceExactBodyAndTableMatchesAcrossMultiplePagesInOneEdit()
    {
        var start = TextParagraph.Create("tag");
        var skipped = TextParagraph.Create("tag") with { Pagination = new(PageBreakBefore: true) };
        var last = TextParagraph.Create("tag") with { Pagination = new(PageBreakBefore: true) };
        var left = TextParagraph.Create("tag one");
        var right = TextParagraph.Create("tag two");
        var firstTable = new TextTable(Guid.NewGuid(), start.Id, [120], [new(Guid.NewGuid(), [new(Guid.NewGuid(), [left])])]);
        var nextTable = new TextTable(Guid.NewGuid(), last.Id, [120], [new(Guid.NewGuid(), [new(Guid.NewGuid(), [right])])]);
        var original = new TextDocument(Guid.NewGuid(), [start, skipped, last], new()) { Tables = [firstTable, nextTable] };
        await using var word = WordSdk.FromDocument(original);
        var layout = await WordSdk.GetPageTextLayoutAsync(word, 1);
        var selection = layout.SelectText([
            new(new(start.Id, 0), new(left.Id, 3)),
            new(new(last.Id, 0), new(right.Id, 3))
        ]);
        var preview = WordSdk.PreviewReplace(word, new("tag") { PageSelection = selection }, "Done");
        Assert.Equal(new[] { start.Id, left.Id, last.Id, right.Id }, preview.Replacements.Select(row => row.Match.Location.ParagraphId!.Value));
        Assert.Equal(4, preview.ChangeCount);
        Assert.True(WordSdk.ApplyReplace(word, preview).Changed);

        var changed = WordSdk.GetDocument(word);
        Assert.Equal(new[] { "Done", "tag", "Done" }, changed.Paragraphs.Select(para => para.Text));
        Assert.Equal("Done one", changed.Tables[0].Rows[0].Cells[0].Paragraphs[0].Text);
        Assert.Equal("Done two", changed.Tables[1].Rows[0].Cells[0].Paragraphs[0].Text);
        Assert.True(word.Undo());
        var restored = WordSdk.GetDocument(word);
        Assert.Equal(original.Paragraphs, restored.Paragraphs);
        Assert.Equal(original.Tables, restored.Tables);
        Assert.False(word.Undo());
    }

    [Fact]
    public async Task AReplacementPreviewAndPageSelectionRejectUnrelatedSnapshotsWithTheSameIdentity()
    {
        var first = TextParagraph.Create("replace me");
        var document = new TextDocument(Guid.NewGuid(), [first], new());
        await using var word = WordSdk.FromDocument(document);
        await using var other = WordSdk.FromDocument(document with { Page = new(450, 550, 36, 36, 36, 36) });
        Assert.Equal(word.DocumentId, other.DocumentId);
        Assert.Equal(word.GetSnapshot().Revision, other.GetSnapshot().Revision);

        var layout = await WordSdk.GetPageTextLayoutAsync(word, 1);
        var selection = layout.SelectText([new(new(first.Id, 0), new(first.Id, 7))]);
        var options = new WordSearchOptions("replace") { PageSelection = selection };
        var preview = WordSdk.PreviewReplace(word, options, "changed");
        Assert.Throws<EditConflictException>(() => WordSdk.Find(other, options));
        Assert.Throws<EditConflictException>(() => WordSdk.ApplyReplace(other, preview));
        Assert.Equal(first.Text, WordSdk.GetDocument(other).Paragraphs.Single().Text);
        Assert.False(other.Undo());
    }
}
