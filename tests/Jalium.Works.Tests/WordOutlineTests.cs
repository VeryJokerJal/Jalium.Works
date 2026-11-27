using System.Collections.Immutable;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace Jalium.Works.Tests;

public sealed class WordOutlineTests
{
    [Fact]
    public async Task OutlineTracksHierarchyBookmarkOffsetsAndActualPaginationAfterEdits()
    {
        var root = TextParagraph.Create("ROOTHEADING", ParagraphRole.Heading);
        string bodyText = string.Concat(Enumerable.Repeat("甲乙\tordinary text السلام\r\n", 24)) + "BOOKMARKWITNESS additional material";
        int start = bodyText.IndexOf("BOOKMARKWITNESS", StringComparison.Ordinal);
        var bookmark = new ParagraphBookmark(Guid.NewGuid(), "AfterWrap", start, "BOOKMARKWITNESS".Length);
        var body = TextParagraph.Create(bodyText) with { Bookmarks = [bookmark] };
        var deep = TextParagraph.Create("DEEPHEADING", ParagraphRole.Subheading) with { OutlineLevel = 4 };
        var cellHeading = TextParagraph.Create("TABLEHEADING", ParagraphRole.Subheading) with { OutlineLevel = 5 };
        var table = new TextTable(Guid.NewGuid(), deep.Id, [140],
            [new TextTableRow(Guid.NewGuid(), [new TextTableCell(Guid.NewGuid(), [cellHeading])])]);
        var document = new TextDocument(Guid.NewGuid(), [root, body, deep], new PageSetup(300, 155, 24, 24, 24, 24))
        {
            Tables = [table]
        };
        await using var session = WordSdk.FromDocument(document);
        var outline = await WordSdk.GetOutlineAsync(session);
        Assert.Equal(new[] { root.Id, bookmark.Id, deep.Id, cellHeading.Id }, outline.Entries.Select(entry => entry.Id));
        var note = outline.Entries[1];
        Assert.Equal(body.Id, note.ParagraphId);
        Assert.Equal(start, note.Offset);
        Assert.Equal(bookmark.Length, note.Length);
        Assert.Equal(root.Id, note.ParentHeadingId);
        Assert.True(note.PageNumber >= 3);
        Assert.Equal(4, outline.Entries[2].Level);
        Assert.Equal(root.Id, outline.Entries[2].ParentHeadingId);
        Assert.Equal(deep.Id, outline.Entries[3].ParentHeadingId);
        await AssertPage(session, note, "BOOKMARKWITNESS");
        await AssertPage(session, outline.Entries[3], "TABLEHEADING");

        var renamed = deep with { Runs = [new TextRun("RENAMEDHEADING")] };
        session.ApplyCommands(new ApplyRequest(session.DocumentId, 0, Guid.NewGuid(), "test",
            [new ReplaceParagraphs([root, body, renamed]), new SetPageSetup(document.Page with { Height = 273 })]));
        var updated = await WordSdk.GetOutlineAsync(session);
        Assert.Equal(outline.Entries.Select(item => item.Id), updated.Entries.Select(item => item.Id));
        Assert.Equal("RENAMEDHEADING", updated.Entries[2].Title);
        Assert.Equal(deep.Id, updated.Entries[3].ParentHeadingId);
        Assert.True(updated.Entries[1].PageNumber < note.PageNumber);
        await AssertPage(session, updated.Entries[2], "RENAMEDHEADING");
        Assert.Equal("DEEPHEADING", (await WordSdk.GetOutlineAsync(session, revision: 0)).Entries[2].Title);
    }

    [Fact]
    public async Task ContentsCopyLinksToStableTargetsAndUsesItsOwnDisplayedPageNumbers()
    {
        var first = TextParagraph.Create("FIRSTHEADING", ParagraphRole.Heading);
        var filler = TextParagraph.Create(string.Concat(Enumerable.Repeat("A normal page row\n", 10)));
        var mark = new ParagraphBookmark(Guid.NewGuid(), "CustomBookmark", 0, 5);
        var second = TextParagraph.Create("SECONDHEADING", ParagraphRole.Subheading) with { OutlineLevel = 3, Bookmarks = [mark] };
        var original = new TextDocument(Guid.NewGuid(), [first, filler, second], new PageSetup(315, 126, 23, 23, 23, 23))
        {
            SectionBreaks = [new TextSectionBreak(filler.Id, TextSectionStart.NextPage, PageNumberStart: 11)]
        };
        await using var session = WordSdk.FromDocument(original);
        var outline = await WordSdk.GetOutlineAsync(session);
        Assert.Equal(11, outline.Entries.Single(item => item.Id == second.Id).PageLabel);
        using var copy = new MemoryStream();
        var receipt = await WordSdk.WriteWithTableOfContentsAsync(session, copy, new WordContentsOptions("MY CONTENTS", IncludeBookmarks: true));
        Assert.Equal(EngineFormat.Docx, receipt.Format);
        Assert.Same(original, WordSdk.GetDocument(session));
        using (var docx = WordprocessingDocument.Open(new MemoryStream(copy.ToArray()), false))
        {
            Assert.Empty(new OpenXmlValidator().Validate(docx));
            var body = docx.MainDocumentPart!.Document!.Body!;
            var links = body.Descendants<W.Hyperlink>().ToArray();
            var targets = body.Descendants<W.BookmarkStart>().Select(mark => mark.Name!.Value).ToArray();
            Assert.Equal(3, links.Length);
            Assert.All(links, link => Assert.Contains(link.Anchor!.Value, targets));
        }

        copy.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(copy, new WorksOpenOptions("contents.docx"));
        var copyDocument = WordSdk.GetDocument(reopened);
        var copiedOutline = await WordSdk.GetOutlineAsync(reopened);
        Assert.Equal("MY CONTENTS", copyDocument.Paragraphs[0].Text);
        var copiedSecond = Assert.Single(copiedOutline.Entries, item => item.Id == second.Id);
        Assert.Equal(3, copiedSecond.Level);
        Assert.Equal(11, copiedSecond.PageLabel);
        Assert.True(copiedSecond.PageNumber > outline.Entries.Single(item => item.Id == second.Id).PageNumber);
        Assert.EndsWith("\t11", copyDocument.Paragraphs[2].Text);
        Assert.EndsWith("\t11", copyDocument.Paragraphs[3].Text);
        await AssertPage(reopened, copiedSecond, "SECONDHEADING");
    }

    private static async Task AssertPage(WorksSession session, WordOutlineEntry target, string witness)
    {
        using var stream = new MemoryStream();
        var rendered = await session.ExportAsync(stream, "Outline geometry");
        var bytes = ImmutableArray.CreateRange(rendered.Bytes);
        Assert.Contains(witness, await DocumentOutput.ReadPdfTextAsync(bytes, target.PageNumber));
    }
}
