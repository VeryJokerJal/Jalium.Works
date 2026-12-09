using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordParagraphBoundaryTests
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    [Fact]
    public async Task JoinRoundTripsNativeParagraphMarksAndIndependentFormatting()
    {
        var first = TextParagraph.Create("First") with { Layout = new(12), Alignment = ParagraphAlignment.Center, NativeParagraphId = 123 };
        var second = TextParagraph.Create("Second") with { Layout = new(30), Alignment = ParagraphAlignment.Right, NativeParagraphId = 456 };
        var bookmark = new ParagraphBookmark(Guid.NewGuid(), "BothParagraphs", 2) { End = new(second.Id, 2) };
        first = first with { Bookmarks = [bookmark] };
        var note = new TextNote(Guid.NewGuid(), TextNoteKind.Footnote, second.Id, 3, "Second paragraph note");
        var before = new TextDocument(Guid.NewGuid(), [first, second, TextParagraph.Create("Third")], new()) { Notes = [note] };
        await using var word = WordSdk.FromDocument(before);
        Guid comment = WordSdk.AddComment(word, first.Id, 1, 2, "Reviewer", "Check this");
        WordSdk.SetRevisionTracking(word, true);
        var edit = WordSdk.ReplaceText(word, new(first.Id, 5), new(second.Id, 0), "", revisionAuthor: "Writer");
        Assert.Equal(new TextRangePoint(second.Id, 5), edit.Caret);
        var joined = WordSdk.GetDocument(word);
        Assert.Equal(new[] { "FirstSecond", "Third" }, Lines(joined));
        Assert.Equal(12, joined.Paragraphs[0].Layout!.LeftIndent);
        Assert.Equal(8, Assert.Single(joined.Notes).Offset);
        Assert.Equal((second.Id, 1, 2), Comment(joined, comment));
        Assert.Equal(new TextRangePoint(second.Id, 7), TextNavigation.FindBookmark(joined, "BothParagraphs")!.End);
        var deletion = Assert.Single(joined.StructureRevisions.OfType<TextParagraphBoundaryRevision>());
        Assert.Equal(first.Id, deletion.RemovedParagraph!.Id);
        Assert.Equal(5, deletion.RemovedOffset);
        Assert.Equal(1, (await WordSdk.LocateStructureRevisionAsync(word, deletion.Id))!.PageNumber);

        using var docx = await Save(word, EngineFormat.Docx);
        using (var package = WordprocessingDocument.Open(new MemoryStream(docx.ToArray()), false))
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2013).Validate(package).Select(item => item.Description));
        using (var archive = new ZipArchive(docx, ZipArchiveMode.Read, leaveOpen: true))
        {
            using var main = archive.GetEntry("word/document.xml")!.Open();
            var paragraphs = XDocument.Load(main).Root!.Element(W + "body")!.Elements(W + "p").ToArray();
            Assert.Equal(new[] { "First", "Second", "Third" }, paragraphs.Select(item => item.Value));
            Assert.NotNull(paragraphs[0].Element(W + "pPr")!.Element(W + "rPr")!.Element(W + "del"));
            Assert.NotNull(paragraphs[1].Element(W + "pPr")!.Element(W + "pPrChange"));
        }

        docx.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(docx, new WorksOpenOptions("join.docx"));
        Assert.Equal(Lines(joined), Lines(WordSdk.GetDocument(reopened)));
        var format = Assert.Single(WordSdk.GetStructureRevisions(reopened).OfType<TextParagraphFormatRevision>());
        WordSdk.ReviewRevisions(reopened, [format.Id], accept: false);
        Assert.Equal(30, WordSdk.GetDocument(reopened).Paragraphs[0].Layout!.LeftIndent);
        WordSdk.ReviewRevisions(reopened, [deletion.Id], accept: false);
        var original = WordSdk.GetDocument(reopened);
        Assert.Equal(Lines(before), Lines(original));
        Assert.Equal(new double?[] { 12, 30, null }, original.Paragraphs.Select(item => item.Layout?.LeftIndent));
        Assert.Equal(new uint?[] { 123, 456 }, original.Paragraphs.Take(2).Select(item => item.NativeParagraphId));
        Assert.Equal((first.Id, 1, 2), Comment(original, comment));
        Assert.Equal(note, Assert.Single(original.Notes));
        Assert.Equal(bookmark.End, TextNavigation.FindBookmark(original, "BothParagraphs")!.End);
        Assert.True(reopened.Undo());
        Assert.True(reopened.Undo());
        WordSdk.ReviewRevisions(reopened, Ids(reopened), accept: true);
        Assert.Empty(WordSdk.GetStructureRevisions(reopened));
        Assert.Equal(Lines(joined), Lines(WordSdk.GetDocument(reopened)));
    }

    [Fact]
    public async Task MultipleCoincidentDeletedMarksKeepTheirHiddenTextInPhysicalOrder()
    {
        var paragraphs = new[] { "left", "middle", "right", "ending" }.Select(text => TextParagraph.Create(text)).ToImmutableArray();
        var model = new TextDocument(Guid.NewGuid(), paragraphs, new());
        await using var word = WordSdk.FromDocument(model);
        WordSdk.SetRevisionTracking(word, true);
        WordSdk.ReplaceText(word, new(paragraphs[0].Id, 0), new(paragraphs[2].Id, 0), "", revisionAuthor: "Editor");
        Assert.Equal(new[] { "right", "ending" }, Lines(WordSdk.GetDocument(word)));
        Assert.Equal(new int?[] { 0, 0 }, WordSdk.GetStructureRevisions(word).OfType<TextParagraphBoundaryRevision>()
            .Select(item => item.RemovedOffset));

        using var native = await Save(word, EngineFormat.Works);
        await using var reopened = await WordSdk.OpenAsync(native, new WorksOpenOptions("deletions.jwork"));
        var removals = WordSdk.GetRevisions(reopened);
        Assert.Equal(new[] { paragraphs[0].Id, paragraphs[1].Id }, removals.Select(item => item.PartitionId!.Value));
        WordSdk.ReviewRevisions(reopened, [removals[0].Id], accept: false);
        Assert.Equal(new[] { "leftright", "ending" }, Lines(WordSdk.GetDocument(reopened)));
        Assert.Equal(new int?[] { 4, 4 }, WordSdk.GetStructureRevisions(reopened).OfType<TextParagraphBoundaryRevision>()
            .Select(item => item.RemovedOffset));
        Assert.True(reopened.Undo());
        WordSdk.ReviewRevisions(reopened, Ids(reopened), accept: false);
        Assert.Equal(Lines(model), Lines(WordSdk.GetDocument(reopened)));
        Assert.Empty(WordSdk.GetRevisions(reopened));
    }

    [Fact]
    public async Task TrackedMultilineReplacementPreservesTextAndCaretInACell()
    {
        var first = TextParagraph.Create("Alpha start");
        var last = TextParagraph.Create("end Omega");
        var cell = new TextTableCell(Guid.NewGuid(), [first, last]);
        var table = new TextTable(Guid.NewGuid(), null, [150], [new(Guid.NewGuid(), [cell])]);
        var original = new TextDocument(Guid.NewGuid(), [TextParagraph.Create("Body")], new()) { Tables = [table] };
        await using var word = WordSdk.FromDocument(original);
        WordSdk.SetRevisionTracking(word, true);
        var edit = WordSdk.ReplaceText(word, new(first.Id, 6), new(last.Id, 4), "One\nTwo", revisionAuthor: "Writer");
        Assert.Equal(new TextRangePoint(last.Id, 3), edit.Caret);
        Assert.Equal(new[] { "Alpha One", "TwoOmega" }, CellLines(WordSdk.GetDocument(word)));
        Assert.Equal(2, WordSdk.GetStructureRevisions(word).OfType<TextParagraphBoundaryRevision>().Count());
        using var native = await Save(word, EngineFormat.Docx);
        await using var reopened = await WordSdk.OpenAsync(native, new WorksOpenOptions("cell.docx"));
        Assert.Equal(new[] { "Alpha One", "TwoOmega" }, CellLines(WordSdk.GetDocument(reopened)));
        WordSdk.ReviewRevisions(reopened, Ids(reopened), accept: false);
        Assert.Equal(CellLines(original), CellLines(WordSdk.GetDocument(reopened)));
        Assert.True(reopened.Undo());
        WordSdk.ReviewRevisions(reopened, Ids(reopened), accept: true);
        Assert.Equal(new[] { "Alpha One", "TwoOmega" }, CellLines(WordSdk.GetDocument(reopened)));
    }

    [Fact]
    public async Task EditsBeforeAndAfterADeletedMarkKeepTheRestorableCut()
    {
        var first = TextParagraph.Create("Left");
        var second = TextParagraph.Create("Right");
        var original = new TextDocument(Guid.NewGuid(), [first, second], new());
        await using var word = WordSdk.FromDocument(original);
        WordSdk.SetRevisionTracking(word, true);
        WordSdk.ReplaceText(word, new(first.Id, 4), new(second.Id, 0), "");
        WordSdk.ReplaceText(word, new(second.Id, 4), new(second.Id, 4), " After ");
        WordSdk.ReplaceText(word, new(second.Id, 3), new(second.Id, 4), "", revisionAuthor: "Reviewer");
        var mark = Assert.Single(WordSdk.GetStructureRevisions(word).OfType<TextParagraphBoundaryRevision>());
        Assert.Equal(3, mark.RemovedOffset);
        WordSdk.ReviewRevisions(word, [mark.Id], accept: false);
        Assert.Equal(new[] { "Lef", " After Right" }, Lines(WordSdk.GetDocument(word)));
        WordSdk.ReviewRevisions(word, Ids(word), accept: false);
        Assert.Equal(Lines(original), Lines(WordSdk.GetDocument(word)));
    }

    [Fact]
    public async Task JoinCannotCrossATableOrCommitAPartialReplacement()
    {
        var first = TextParagraph.Create("First");
        var second = TextParagraph.Create("Second");
        var table = new TextTable(Guid.NewGuid(), first.Id, [100], [TextTableRow.Create(1)]);
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [first, second], new()) { Tables = [table] });
        WordSdk.SetRevisionTracking(word, true);
        var before = word.GetSnapshot();
        Assert.Throws<WorksSdkException>(() => WordSdk.ReplaceText(word, new(first.Id, 2), new(second.Id, 2), "New"));
        Assert.Same(before.Document, word.GetSnapshot().Document);
        Assert.Equal(before.Revision, word.GetSnapshot().Revision);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ComparisonProducesAnUndoableNativeRevisionForAnExactBoundaryChange(bool join)
    {
        var first = TextParagraph.Create("First");
        var second = TextParagraph.Create("Second");
        var together = TextParagraph.Create("FirstSecond");
        var tail = TextParagraph.Create("Following paragraph");
        var original = new TextDocument(Guid.NewGuid(), join ? [first, second, tail] : [together, tail], new());
        var revised = original with { Paragraphs = join ? [together, tail] : [first, second, tail] };
        await using var baseline = WordSdk.FromDocument(original);
        await using var edited = WordSdk.FromDocument(revised);
        var comparison = WordSdk.CompareVersions(baseline, edited, new(IncomingAuthor: "Version reviewer"));
        var difference = Assert.Single(comparison.Changes, item => item.HasRevision);
        Assert.Equal(WordReviewPart.ParagraphStructure, difference.Part);
        await using var review = comparison.Review.Open();
        var boundary = Assert.IsType<TextParagraphBoundaryRevision>(Assert.Single(WordSdk.GetStructureRevisions(review)));
        Assert.Equal(join, boundary.IsDeletion);
        Assert.Empty(WordSdk.GetRevisions(review));
        WordSdk.ReviewRevisions(review, [boundary.Id], accept: false);
        Assert.Equal(Lines(original), Lines(WordSdk.GetDocument(review)));
    }

    [Fact]
    public async Task ThreeWayMergeRetainsTheParagraphMarkAndTheOtherReviewersText()
    {
        var first = TextParagraph.Create("First");
        var second = TextParagraph.Create("Second");
        var document = new TextDocument(Guid.NewGuid(), [first, second, TextParagraph.Create("Following paragraph")], new());
        await using var baseline = WordSdk.FromDocument(document);
        await using var current = WordSdk.FromDocument(document);
        await using var incoming = WordSdk.FromDocument(document);
        WordSdk.SetRevisionTracking(current, true);
        WordSdk.ReplaceText(current, new(first.Id, 5), new(second.Id, 0), "", revisionAuthor: "Layout reviewer");
        WordSdk.ReviseText(incoming, second.Id, 0, 6, [new TextRun("Updated")], "Text reviewer");
        var plan = WordSdk.PrepareVersionMerge(baseline, current, incoming);
        Assert.Empty(plan.Conflicts);
        await using var merged = plan.Resolve().Merged.Open();
        Assert.Equal(new[] { "FirstUpdated", "Following paragraph" }, Lines(WordSdk.GetDocument(merged)));
        var boundary = Assert.IsType<TextParagraphBoundaryRevision>(Assert.Single(WordSdk.GetStructureRevisions(merged)));
        Assert.Equal("Layout reviewer", boundary.Author);
        Assert.All(WordSdk.GetRevisions(merged), item => Assert.Equal("Text reviewer", item.Author));
        WordSdk.ReviewRevisions(merged, Ids(merged), accept: false);
        Assert.Equal(Lines(document), Lines(WordSdk.GetDocument(merged)));
    }

    private static string[] Lines(TextDocument document) => [.. document.Paragraphs.Select(item => item.Text)];
    private static string[] CellLines(TextDocument document) => [.. document.Tables[0].Rows[0].Cells[0].Paragraphs.Select(item => item.Text)];
    private static (Guid, int, int) Comment(TextDocument document, Guid id)
    {
        var anchor = document.CommentThreads.Single(item => item.Id == id).Anchor;
        return (anchor.ParagraphId, anchor.Start, anchor.Length);
    }
    private static ImmutableArray<Guid> Ids(WorksSession word) =>
        [.. WordSdk.GetRevisions(word).Select(item => item.Id), .. WordSdk.GetStructureRevisions(word).Select(item => item.Id)];

    private static async Task<MemoryStream> Save(WorksSession word, EngineFormat format)
    {
        var result = new MemoryStream();
        await word.SaveCopyAsync(result, format);
        result.Position = 0;
        return result;
    }
}
