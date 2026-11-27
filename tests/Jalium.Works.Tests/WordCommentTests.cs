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
