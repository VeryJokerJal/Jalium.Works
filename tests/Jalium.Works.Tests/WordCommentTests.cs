using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordCommentTests
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace W15 = "http://schemas.microsoft.com/office/word/2012/wordml";
    private static readonly DateTimeOffset When = new(2026, 9, 13, 11, 22, 0, TimeSpan.Zero);

    [Fact]
    public async Task RemovingAnIndistinguishableDuplicateLeavesAnExplainedUnmappedAnchor()
    {
        var paragraph = TextParagraph.Create("echoecho");
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], new PageSetup()));
        Guid id = WordSdk.AddComment(session, paragraph.Id, 0, 4, "Writer", "Discuss the first copy", When);
        Set(session, new ReplaceParagraphs([paragraph with { Runs = [new TextRun("echo")] }]));
        Assert.Equal(TextCommentAnchorState.AmbiguousEdit, Only(session).Anchor.State);
        Assert.Equal("echo", Only(session).Anchor.OriginalQuote);
        Assert.Null(await WordSdk.LocateCommentAsync(session, id));
    }

    [Fact]
    public async Task PrefixAndPartialEditsRemapButDeletingTheQuoteDoesNotRetargetToDuplicateText()
    {
        var paragraph = TextParagraph.Create("Prefix original wording suffix. Original wording elsewhere.");
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], new PageSetup()));
        int start = paragraph.Text.IndexOf("original wording", StringComparison.Ordinal);
        Guid id = WordSdk.AddComment(session, paragraph.Id, start, "original wording".Length, "Writer", "Review this wording", When);
        Assert.Equal(start, Only(session).Anchor.Start);
        Assert.Equal(1, (await WordSdk.LocateCommentAsync(session, id))!.PageNumber);

        SetText("Before " + paragraph.Text);
        Assert.Equal(start + 7, Only(session).Anchor.Start);
        Assert.Equal(TextCommentAnchorState.Attached, Only(session).Anchor.State);
        SetText("Before Prefix original phrasing suffix. Original wording elsewhere.");
        var edited = Only(session).Anchor;
        Assert.Equal(TextCommentAnchorState.Edited, edited.State);
        Assert.Equal("original wording", edited.OriginalQuote);
        Assert.True(edited.CanLocate);

        SetText("Before Prefix suffix. original wording elsewhere.");
        var detached = Only(session).Anchor;
        Assert.Equal(TextCommentAnchorState.TextRemoved, detached.State);
        Assert.Equal("original wording", detached.OriginalQuote);
        Assert.Null(await WordSdk.LocateCommentAsync(session, id));
        Assert.NotNull(await WordSdk.LocateCommentAsync(session, id, revision: 1));

        using var copy = new MemoryStream();
        await session.SaveCopyAsync(copy, EngineFormat.Docx);
        Assert.DoesNotContain(ReadPart(copy, "word/document.xml").Descendants(), element => element.Name == W + "commentReference");
        copy.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(copy, new WorksOpenOptions("detached.docx"));
        Assert.Equal(detached, Only(reopened).Anchor);
        Assert.Equal(id, Only(reopened).Id);
        Assert.Null(await WordSdk.LocateCommentAsync(reopened, id));

        var rest = WordSdk.GetDocument(session).Paragraphs[0];
        int newStart = rest.Text.IndexOf("original wording", StringComparison.Ordinal);
        WordSdk.ReanchorComment(session, id, rest.Id, newStart, "original wording".Length);
        Assert.Equal(TextCommentAnchorState.Attached, Only(session).Anchor.State);
        Assert.Equal(newStart, Only(session).Anchor.Start);
        Set(session, new ReplaceParagraphs([TextParagraph.Create("Different paragraph original wording.")]));
        Assert.Equal(TextCommentAnchorState.ParagraphRemoved, Only(session).Anchor.State);
        Assert.Null(await WordSdk.LocateCommentAsync(session, id));

        void SetText(string value)
        {
            var item = WordSdk.GetDocument(session).Paragraphs[0];
            Set(session, new ReplaceParagraphs([item with { Runs = [new TextRun(value)] }]));
        }
    }

    [Fact]
    public async Task StandardDocxThreadsKeepRangesRepliesAuthorsMentionsAndResolution()
    {
        string text = "Start text with a reviewed phrase and linked field cache.";
        int start = text.IndexOf("reviewed", StringComparison.Ordinal);
        var paragraph = TextParagraph.Create(text) with
        {
            Links = [new ParagraphLink(Guid.NewGuid(), start, "reviewed phrase".Length, TextLinkKind.External, "https://example.test")],
            Fields = [new TextField(Guid.NewGuid(), 37, 6, new TextFieldDefinition(" PAGE ", Locked: true))]
        };
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], new PageSetup()));
        Guid id = WordSdk.AddComment(session, paragraph.Id, start + 2, 11, "Lin", "Please review @reviewer@example.test today.", When);
        Guid reply = WordSdk.ReplyToComment(session, id, "Mei", "I'll check.", When.AddMinutes(1));
        var root = Only(session).Messages[0];
        Guid child = WordSdk.ReplyToComment(session, id, "He", "Additional evidence.", When.AddMinutes(2), replyTo: reply);
        Guid last = WordSdk.ReplyToComment(session, id, "Lin", "Noted.", When.AddMinutes(3));
        WordSdk.SetCommentResolved(session, id, true, "Mei", When.AddMinutes(4));
        WordSdk.SetCommentResolved(session, id, false, "Lin", When.AddMinutes(5));
        WordSdk.SetCommentResolved(session, id, true, "Mei", When.AddMinutes(6));
        var before = Only(session);

        foreach (var format in new[] { EngineFormat.Docx, EngineFormat.Works })
        {
            using var data = new MemoryStream();
            await session.SaveCopyAsync(data, format);
            if (format == EngineFormat.Docx)
            {
                using var native = WordprocessingDocument.Open(new MemoryStream(data.ToArray()), false);
                Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2013).Validate(native));
                var body = ReadPart(data, "word/document.xml");
                Assert.Single(body.Descendants(W + "commentRangeStart"));
                Assert.Single(body.Descendants(W + "commentRangeEnd"));
                Assert.Single(body.Descendants(W + "commentReference"));
                var ex = ReadPart(data, "word/commentsExtended.xml").Elements(W15 + "commentEx").ToArray();
                Assert.Equal("1", ex[0].Attribute(W15 + "done")?.Value);
                Assert.Equal(ex[1].Attribute(W15 + "paraId")?.Value, ex[2].Attribute(W15 + "paraIdParent")?.Value);
                Assert.Contains(ReadPart(data, "word/comments.xml").Descendants(W + "fldSimple"),
                    element => (string?)element.Attribute(W + "instr") == " HYPERLINK \"mailto:reviewer@example.test\" ");
            }
            data.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(data, new WorksOpenOptions("thread" + DocumentStore.Extension(format)));
            Assert.Empty(reopened.Compatibility);
            var actual = Only(reopened);
            Assert.Equal(before.Id, actual.Id);
            Assert.Equal(before.Anchor, actual.Anchor);
            Assert.True(actual.Resolved);
            Assert.Equal(before.History.ToArray(), actual.History.ToArray());
            Assert.Equal(new[] { root.Id, reply, child, last }, actual.Messages.Select(message => message.Id));
            Assert.Equal(new Guid?[] { null, root.Id, reply, root.Id }, actual.Messages.Select(message => message.ReplyTo));
            Assert.Equal(new[] { "Lin", "Mei", "He", "Lin" }, actual.Messages.Select(message => message.Author));
            Assert.Equal(When.AddMinutes(2), actual.Messages[2].CreatedAt);
            Assert.Equal("reviewer@example.test", Assert.Single(actual.Messages[0].Mentions).Address);
            Assert.Single(WordSdk.GetDocument(reopened).Paragraphs[0].Fields);
            Assert.Single(WordSdk.GetDocument(reopened).Paragraphs[0].Links);

            if (format == EngineFormat.Docx)
            {
                RemoveWorksAnchorPart(data);
                await using var standard = await WordSdk.OpenAsync(data, new WorksOpenOptions("standard.docx"));
                var portable = Only(standard);
                Assert.True(portable.Resolved);
                Assert.Equal(before.Anchor, portable.Anchor);
                Assert.Empty(portable.History);
                Assert.Equal(new Guid?[] { null, root.Id, reply, root.Id }, portable.Messages.Select(message => message.ReplyTo));
            }
        }
    }

    [Fact]
    public async Task TableCommentUsesTheActualFixedPageAndSupportsATextPoint()
    {
        var first = TextParagraph.Create("FIRST");
        var tableText = TextParagraph.Create("TABLE COMMENT");
        var table = new TextTable(Guid.NewGuid(), first.Id, [140],
            [new TextTableRow(Guid.NewGuid(), [new TextTableCell(Guid.NewGuid(), [tableText])])]);
        var model = new TextDocument(Guid.NewGuid(), [first], new PageSetup(305, 150, 22, 22, 22, 22))
        {
            Tables = [table], SectionBreaks = [new TextSectionBreak(first.Id, PageNumberStart: 12)]
        };
        await using var session = WordSdk.FromDocument(model);
        Guid id = WordSdk.AddComment(session, tableText.Id, 6, 0, "Test", "Point in table", When);
        var location = Assert.IsType<WordCommentLocation>(await WordSdk.LocateCommentAsync(session, id));
        Assert.Equal(2, location.PageNumber);
        Assert.Equal(12, location.PageLabel);
        using var pdf = new MemoryStream();
        var export = await session.ExportAsync(pdf, "Page locations");
        Assert.Contains("TABLE COMMENT", await DocumentOutput.ReadPdfTextAsync([.. export.Bytes], location.PageNumber));
        using var native = new MemoryStream();
        await session.SaveCopyAsync(native, EngineFormat.Docx);
        Assert.Empty(ReadPart(native, "word/document.xml").Descendants(W + "commentRangeStart"));
        native.Position = 0;
        await using var copy = await WordSdk.OpenAsync(native, new WorksOpenOptions("point.docx"));
        Assert.Equal(location.Anchor, Only(copy).Anchor);
    }

    [Fact]
    public async Task RangeFromBodyAcrossCellsKeepsBothPagesAndNativeEndpoints()
    {
        var body = TextParagraph.Create("Before launch");
        var left = TextParagraph.Create("alpha cell");
        var right = TextParagraph.Create("omega cell");
        var table = new TextTable(Guid.NewGuid(), body.Id, [100, 100], [new TextTableRow(Guid.NewGuid(),
            [new TextTableCell(Guid.NewGuid(), [left]), new TextTableCell(Guid.NewGuid(), [right])])]);
        var model = new TextDocument(Guid.NewGuid(), [body], new PageSetup(305, 150, 22, 22, 22, 22))
        {
            Tables = [table], SectionBreaks = [new TextSectionBreak(body.Id, PageNumberStart: 12)]
        };
        await using var session = WordSdk.FromDocument(model);
        var start = new TextRangePoint(body.Id, 7);
        var end = new TextRangePoint(right.Id, 5);
        Guid id = WordSdk.AddComment(session, start, end, "Lin", "Review the launch and the table.", When);
        var anchor = Only(session).Anchor;
        Assert.Equal("launch\nalpha cell\nomega", anchor.OriginalQuote);
        Assert.Equal(start, anchor.StartPoint);
        Assert.Equal(end, anchor.End);
        Assert.False(anchor.IsPoint);

        var location = Assert.IsType<WordCommentLocation>(await WordSdk.LocateCommentAsync(session, id));
        Assert.Equal(1, location.PageNumber);
        Assert.Equal(12, location.EndLocation?.PageLabel);
        Assert.Equal(2, location.EndLocation?.PageNumber);
        Guid reply = WordSdk.ReplyToComment(session, id, "Mei", "Confirmed.", When.AddMinutes(1));
        WordSdk.SetCommentResolved(session, id, true, "Lin", When.AddMinutes(2));

        foreach (var format in new[] { EngineFormat.Works, EngineFormat.Docx })
        {
            using var bytes = new MemoryStream();
            await session.SaveCopyAsync(bytes, format);
            if (format == EngineFormat.Docx)
            {
                using var native = WordprocessingDocument.Open(new MemoryStream(bytes.ToArray()), false);
                Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2013).Validate(native));
                var xml = ReadPart(bytes, "word/document.xml");
                Assert.Equal("Before launch", ParentText(Assert.Single(xml.Descendants(W + "commentRangeStart"))));
                Assert.Equal("omega cell", ParentText(Assert.Single(xml.Descendants(W + "commentRangeEnd"))));
                Assert.Equal("omega cell", ParentText(Assert.Single(xml.Descendants(W + "commentReference"))));
            }
            bytes.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(bytes, new WorksOpenOptions("ranges" + DocumentStore.Extension(format)));
            Assert.Empty(reopened.Compatibility);
            var thread = Only(reopened);
            Assert.Equal(anchor, thread.Anchor);
            Assert.Equal(reply, thread.Messages[1].Id);
            Assert.True(Assert.Single(thread.History).Resolved);

            if (format == EngineFormat.Docx)
            {
                RemoveWorksAnchorPart(bytes);
                await using var portable = await WordSdk.OpenAsync(bytes, new WorksOpenOptions("native-ranges.docx"));
                Assert.Equal(anchor, Only(portable).Anchor);
            }
        }

        static string ParentText(XElement marker) =>
            string.Concat(marker.Ancestors(W + "p").First().Descendants(W + "t").Select(run => run.Value));
    }

    [Fact]
    public async Task NativeBlockMarkersEncloseWholeParagraphs()
    {
        var first = TextParagraph.Create("Opening line");
        var last = TextParagraph.Create("Closing line");
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [first, last], new PageSetup()));
        WordSdk.AddComment(session, new(first.Id, 0), new(last.Id, last.Text.Length), "Lin", "Review both.", When);
        using var data = new MemoryStream();
        await session.SaveCopyAsync(data, EngineFormat.Docx);
        RemoveWorksAnchorPart(data);
        using (var archive = new ZipArchive(data, ZipArchiveMode.Update, leaveOpen: true))
        using (var content = archive.GetEntry("word/document.xml")!.Open())
        {
            var xml = XElement.Load(content);
            var start = Assert.Single(xml.Descendants(W + "commentRangeStart"));
            var end = Assert.Single(xml.Descendants(W + "commentRangeEnd"));
            var from = start.Parent!;
            var to = end.Parent!;
            start.Remove();
            end.Remove();
            from.AddBeforeSelf(start);
            to.AddAfterSelf(end);
            content.SetLength(0);
            content.Position = 0;
            xml.Save(content);
        }
        data.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(data, new WorksOpenOptions("block-ranges.docx"));
        Assert.Equal(Only(session).Anchor, Only(reopened).Anchor);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SplittingAndRejoiningACommentPreservesTheSelectedText(bool tracked)
    {
        var paragraph = TextParagraph.Create("Keep selected text and tail");
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], new PageSetup()));
        WordSdk.AddComment(session, paragraph.Id, 5, 13, "Lin", "Review these words.", When);
        if (tracked) WordSdk.SetRevisionTracking(session, true);
        var cut = new TextRangePoint(paragraph.Id, 13);
        WordSdk.ReplaceText(session, cut, cut, "\n", revisionAuthor: "Lin");
        var halves = WordSdk.GetDocument(session).Paragraphs;
        var anchor = Only(session).Anchor;
        Assert.Equal(new TextRangePoint(halves[0].Id, 5), anchor.StartPoint);
        Assert.Equal(new TextRangePoint(halves[1].Id, 5), anchor.EndPoint);
        Assert.Equal("selected text", anchor.OriginalQuote);

        if (tracked)
        {
            var revision = Assert.Single(WordSdk.GetStructureRevisions(session));
            WordSdk.ReviewRevisions(session, [revision.Id], accept: false);
        }
        else
            WordSdk.ReplaceText(session, new(halves[0].Id, 13), new(halves[1].Id, 0), "");
        var joined = Only(session).Anchor;
        Assert.Equal("selected text", Assert.Single(WordSdk.GetDocument(session).Paragraphs).Text.Substring(joined.Start, joined.Length));
        Assert.Null(joined.End);
    }

    [Fact]
    public async Task RemovedAndReorderedParagraphsNeverRelocateACommentToIdenticalText()
    {
        var first = TextParagraph.Create("Remove 😀 left");
        var middle = TextParagraph.Create("middle");
        var end = TextParagraph.Create("copied here");
        var copy = TextParagraph.Create("copied here");
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [first, middle, end, copy], new PageSetup()));
        var invalid = Assert.Throws<WorksSdkException>(() =>
            WordSdk.AddComment(session, new(first.Id, 8), new(end.Id, 6), "Lin", "Invalid boundary."));
        Assert.IsType<InvalidDataException>(invalid.InnerException);
        var start = new TextRangePoint(first.Id, 7);
        var last = new TextRangePoint(end.Id, 6);
        Guid id = WordSdk.AddComment(session, start, last, "Lin", "Review this range.");
        Assert.Equal("😀 left\nmiddle\ncopied", Only(session).Anchor.OriginalQuote);

        Set(session, new ReplaceParagraphs([middle, end, copy]));
        Assert.Equal(new TextRangePoint(middle.Id, 0), Only(session).Anchor.StartPoint);
        Assert.Equal(last, Only(session).Anchor.End);
        Assert.Equal(TextCommentAnchorState.Edited, Only(session).Anchor.State);

        Set(session, new ReplaceParagraphs([middle, copy, end]));
        Assert.Equal(TextCommentAnchorState.AmbiguousEdit, Only(session).Anchor.State);
        Assert.Null(Only(session).Anchor.End);
        Assert.Null(await WordSdk.LocateCommentAsync(session, id));

        WordSdk.ReanchorComment(session, id, new(middle.Id, 0), new(copy.Id, 6));
        Set(session, new ReplaceParagraphs([end]));
        var detached = Only(session).Anchor;
        Assert.Equal(TextCommentAnchorState.ParagraphRemoved, detached.State);
        Assert.Equal("middle\ncopied", detached.OriginalQuote);
    }

    [Fact]
    public async Task ThreeWayMergeKeepsTheRangeOfANewCommentAfterEditsAtBothEnds()
    {
        var first = TextParagraph.Create("Before selected");
        var last = TextParagraph.Create("text after");
        var model = new TextDocument(Guid.NewGuid(), [first, last], new PageSetup());
        await using var baseline = WordSdk.FromDocument(model);
        await using var current = WordSdk.FromDocument(model);
        await using var incoming = WordSdk.FromDocument(model);
        var id = WordSdk.AddComment(current, new(first.Id, 7), new(last.Id, 4), "Lin", "Both paragraphs.");
        WordSdk.ReplaceText(incoming, new(first.Id, 0), new(first.Id, 0), "Now ");
        WordSdk.ReplaceText(incoming, new(last.Id, 0), new(last.Id, 0), "New ");
        var plan = WordSdk.PrepareVersionMerge(baseline, current, incoming);
        Assert.Empty(plan.Conflicts);
        await using var merged = plan.Resolve().Merged.Open();
        var thread = Only(merged);
        Assert.Equal(id, thread.Id);
        Assert.Equal(new TextRangePoint(first.Id, 11), thread.Anchor.StartPoint);
        Assert.Equal(new TextRangePoint(last.Id, 8), thread.Anchor.EndPoint);
        Assert.Equal("selected\ntext", thread.Anchor.OriginalQuote);
        Assert.Equal(TextCommentAnchorState.Edited, thread.Anchor.State);
    }

    private static TextCommentThread Only(WorksSession session) => Assert.Single(WordSdk.GetCommentThreads(session));

    private static void Set(WorksSession session, DocumentEdit edit) => session.ApplyCommands(new ApplyRequest(session.DocumentId,
        session.GetSnapshot().Revision, Guid.NewGuid(), "test", [edit]));

    private static XElement ReadPart(MemoryStream data, string path)
    {
        using var input = new MemoryStream(data.ToArray());
        using var archive = new ZipArchive(input, ZipArchiveMode.Read);
        using var file = archive.GetEntry(path)!.Open();
        return XElement.Load(file);
    }

    private static void RemoveWorksAnchorPart(MemoryStream data)
    {
        using (var archive = new ZipArchive(data, ZipArchiveMode.Update, leaveOpen: true))
        {
            archive.GetEntry("word/jaliumCommentAnchors.xml")!.Delete();
            using var content = archive.GetEntry("word/_rels/document.xml.rels")!.Open();
            var xml = XElement.Load(content);
            xml.Elements().Single(element => (string?)element.Attribute("Id") == "rIdWorksCommentAnchors").Remove();
            content.Position = 0;
            content.SetLength(0);
            xml.Save(content);
        }
        data.Position = 0;
    }
}
