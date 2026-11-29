using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class TextNavigationTests
{
    [Fact]
    public async Task PreservesMixedFormatLinksAndInternalBookmarksInEditableFiles()
    {
        var paragraph = new TextParagraph(Guid.NewGuid(),
            [new TextRun("指南 Wo"), new TextRun("rks", new TextFormat(Bold: true)), new TextRun("，跳到正文。")]);
        var target = TextParagraph.Create("正文在这里。", ParagraphRole.Heading);
        var website = new ParagraphLink(Guid.NewGuid(), 3, 5, TextLinkKind.External, "https://example.com/guide", "产品指南");
        var jump = new ParagraphLink(Guid.NewGuid(), 9, 4, TextLinkKind.Bookmark, "Details");
        var detail = new ParagraphBookmark(Guid.NewGuid(), "Details", 0, 2);
        var point = new ParagraphBookmark(Guid.NewGuid(), "ReadingPosition", 5);
        await using var session = WorksSdk.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph, target], new PageSetup()));
        session.ApplyCommands(new(session.DocumentId, 0, Guid.NewGuid(), "test",
            [new SetParagraphNavigation(paragraph.Id, [website, jump], [point]), new SetParagraphNavigation(target.Id, [], [detail])]));
        foreach (var format in new[] { EngineFormat.Docx, EngineFormat.Works })
        {
            using var output = new MemoryStream();
            var saved = await session.SaveCopyAsync(output, format);
            output.Position = 0;
            await using var opened = await WorksSdk.OpenAsync(output, new WorksOpenOptions("links" + DocumentStore.Extension(format)));
            var document = Assert.IsType<TextDocument>(opened.GetSnapshot().Document);
            Assert.Empty(opened.Compatibility);
            Assert.False(saved.Preview.RequiresConfirmation);
            Assert.Equal(paragraph.Text, document.Paragraphs[0].Text);
            Assert.Equal(new[] { website, jump }, document.Paragraphs[0].Links);
            Assert.Equal(point, Assert.Single(document.Paragraphs[0].Bookmarks));
            Assert.Equal(detail, Assert.Single(document.Paragraphs[1].Bookmarks));
            var parts = TextNavigation.Segments(document.Paragraphs[0]).Where(part => part.Link?.Id == website.Id).ToArray();
            Assert.Equal("Works", string.Concat(parts.Select(part => part.Run.Text)));
            Assert.Contains(parts, part => part.Run.Format.Bold);
        }
        using var plain = new MemoryStream();
        Assert.Contains((await session.SaveCopyAsync(plain, EngineFormat.Text, allowLoss: true)).Preview.Notices,
            notice => notice.Impact == CompatibilityImpact.PotentialLoss);
    }

    [Fact]
    public void ParagraphEditsPreserveAnchorPositionsAndRemoveDeletedLinkText()
    {
        var original = TextParagraph.Create("前缀 🔗名称 末尾");
        var link = new ParagraphLink(Guid.NewGuid(), 3, 4, TextLinkKind.Bookmark, "End");
        var bookmark = new ParagraphBookmark(Guid.NewGuid(), "End", 8, 2);
        original = original with { Links = [link], Bookmarks = [bookmark] };
        var session = DocumentSession.FromDocument(new TextDocument(Guid.NewGuid(), [original], new PageSetup()));
        session.Execute(new ReplaceParagraphs([original with { Runs = [new TextRun("新前缀 🔗名称 末尾")] }]));
        Assert.Equal(link with { Start = 4 }, Assert.Single(Current().Links));
        Assert.Equal(bookmark with { Start = 9 }, Assert.Single(Current().Bookmarks));
        session.Execute(new ReplaceParagraphs([Current() with { Runs = [new TextRun("新前缀  末尾")] }]));
        Assert.Empty(Current().Links);
        Assert.Equal(bookmark with { Start = 5 }, Assert.Single(Current().Bookmarks));
        Assert.True(session.Undo());
        var invalid = link with { Start = 5, Length = 1 };
        Assert.Throws<InvalidDataException>(() => session.Execute(new SetParagraphNavigation(original.Id, [invalid], [])));

        TextParagraph Current() => ((TextDocument)session.Snapshot.Document).Paragraphs[0];
    }

    [Theory]
    [InlineData("https://example.com/document", true)]
    [InlineData("mailto:office@example.com", true)]
    [InlineData("file:///C:/Temp/document.docx", false)]
    [InlineData("../document.docx", false)]
    [InlineData("https://user@example.com/document", false)]
    public void ExternalDesktopTargetsAreLimitedToExplicitBrowserAndMailLinks(string target, bool expected)
    {
        var link = new ParagraphLink(Guid.NewGuid(), 0, 1, TextLinkKind.External, target);
        Assert.Equal(expected, TextNavigation.TryBrowserTarget(link, out var address));
        Assert.Equal(expected, address is not null);
    }

    [Fact]
    public async Task ReadsAndWritesNativeSpanningAndNestedBookmarks()
    {
        var first = TextParagraph.Create("Alpha blue");
        var cell = TextParagraph.Create("cell data");
        var last = TextParagraph.Create("omega rest");
        var table = new TextTable(Guid.NewGuid(), first.Id, [220d],
            [new TextTableRow(Guid.NewGuid(), [new TextTableCell(Guid.NewGuid(), [cell])])]);
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [first, last], new PageSetup()) { Tables = [table] });
        var outer = new TextBookmarkRange(Guid.NewGuid(), "Span", new(first.Id, 6), new(last.Id, 5));
        var inner = new TextBookmarkRange(Guid.NewGuid(), "Nested", new(cell.Id, 0), new(last.Id, 3));
        Assert.True(WordSdk.SetBookmark(session, outer, 0).Changed);
        Assert.True(WordSdk.SetBookmark(session, inner, 1).Changed);
        foreach (var format in new[] { EngineFormat.Docx, EngineFormat.Works })
        {
            using var output = new MemoryStream();
            await session.SaveCopyAsync(output, format);
            if (format == EngineFormat.Docx)
            {
                using var word = WordprocessingDocument.Open(new MemoryStream(output.ToArray()), false);
                Assert.Empty(new OpenXmlValidator().Validate(word));
                using var zip = new ZipArchive(new MemoryStream(output.ToArray()));
                using var part = zip.GetEntry("word/document.xml")!.Open();
                var xml = XDocument.Load(part);
                var w = xml.Root!.Name.Namespace;
                var start = xml.Descendants(w + "bookmarkStart").Single(element => (string?)element.Attribute(w + "name") == outer.Name);
                var end = xml.Descendants(w + "bookmarkEnd").Single(element => (string?)element.Attribute(w + "id") == (string?)start.Attribute(w + "id"));
                Assert.NotSame(start.Parent, end.Parent);
                Assert.Equal("Alpha blue", string.Concat(start.Parent!.Descendants(w + "t").Select(node => node.Value)));
                Assert.Equal("omega", string.Concat(end.ElementsBeforeSelf(w + "r").Select(node => node.Value)));
            }
            output.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(output, new WorksOpenOptions("spans" + DocumentStore.Extension(format)));
            Assert.Empty(reopened.Compatibility);
            Assert.Equal(new[] { outer, inner }, WordSdk.GetBookmarks(reopened).ToArray());
            var doc = WordSdk.GetDocument(reopened);
            Assert.Equal("blue\ncell data\nomega", TextNavigation.BookmarkText(doc, outer));
            Assert.Equal("cell data\nome", TextNavigation.BookmarkText(doc, inner));
            Assert.Equal(outer, TextNavigation.FindBookmark(doc, "span"));
        }
    }

    [Fact]
    public async Task BookmarkEndpointsTrackIndependentReplacementsAndRevisionHistory()
    {
        var first = TextParagraph.Create("old A start mid end");
        var middle = TextParagraph.Create("middle");
        var last = TextParagraph.Create("left A finish middle B");
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [first, middle, last], new PageSetup()));
        var bookmark = new TextBookmarkRange(Guid.NewGuid(), "Status", new(first.Id, 6), new(last.Id, 13));
        WordSdk.SetBookmark(session, bookmark);
        session.ApplyCommands(new(session.DocumentId, 1, Guid.NewGuid(), "test",
            [new ReplaceTextRanges([new(first.Id, 0, "old", "NEW PREFIX"), new(first.Id, 16, "end", "FIN"),
                new(last.Id, 0, "left", "L"), new(last.Id, 14, "middle", "MIDDLELONG")], "test", DateTimeOffset.UnixEpoch)]));
        var actual = Assert.Single(WordSdk.GetBookmarks(session));
        Assert.Equal(bookmark with { Start = new(first.Id, 13), End = new(last.Id, 10) }, actual);
        Assert.Equal("start mid FIN\nmiddle\nL A finish", TextNavigation.BookmarkText(WordSdk.GetDocument(session), actual));
        Assert.Equal(bookmark, Assert.Single(WordSdk.GetBookmarks(session, 1)));
        Assert.Throws<WorksSdkException>(() => WordSdk.RemoveBookmark(session, bookmark.Id, expectedRevision: 1));
        Assert.True(WordSdk.RemoveBookmark(session, bookmark.Id, expectedRevision: 2).Changed);
        Assert.Empty(WordSdk.GetBookmarks(session));
    }

    [Fact]
    public void SplittingAndMergingParagraphsKeepsTheSameBookmarkAndRestoresOnUndo()
    {
        var original = TextParagraph.Create("Prefix target suffix");
        var mark = new ParagraphBookmark(Guid.NewGuid(), "Target", 7, 6);
        original = original with { Bookmarks = [mark] };
        var next = TextParagraph.Create("get suffix");
        var session = DocumentSession.FromDocument(new TextDocument(Guid.NewGuid(), [original], new PageSetup()));
        session.Execute(new ReplaceParagraphs([original with { Runs = [new TextRun("Prefix tar")] }, next]));
        var split = TextNavigation.FindBookmark(Current(), mark.Name)!;
        Assert.Equal(new TextRangePoint(next.Id, 3), split.End);
        Assert.Equal("tar\nget", TextNavigation.BookmarkText(Current(), split));
        var first = Current().Paragraphs[0];
        session.Execute(new ReplaceParagraphs([first with { Runs = original.Runs }]));
        Assert.Equal(mark, Assert.Single(Current().Paragraphs[0].Bookmarks));
        Assert.True(session.Undo());
        Assert.Equal(split, TextNavigation.FindBookmark(Current(), mark.Name));
        Assert.True(session.Redo());
        Assert.Equal(mark, Assert.Single(Current().Paragraphs[0].Bookmarks));

        TextDocument Current() => (TextDocument)session.Snapshot.Document;
    }

    [Fact]
    public async Task SpanningReferenceUsesSelectedTextAndDetectsFieldsInsideItsRange()
    {
        var first = TextParagraph.Create("prefix one");
        var second = TextParagraph.Create("two suffix");
        var reference = TextParagraph.Create("result") with
        {
            Fields = [new(Guid.NewGuid(), 0, 6, new(" REF Span ", Dirty: true))]
        };
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [first, second, reference], new PageSetup()));
        var mark = new TextBookmarkRange(Guid.NewGuid(), "Span", new(first.Id, 7), new(second.Id, 3));
        WordSdk.SetBookmark(session, mark);
        Assert.Equal(1, (await WordSdk.UpdateFieldsAsync(session)).ChangedFields);
        Assert.Equal("one\ntwo", WordSdk.GetDocument(session).Paragraphs[2].Text);
        WordSdk.SetBookmark(session, mark with { End = new(reference.Id, 7) });
        Assert.Equal(1, (await WordSdk.UpdateFieldsAsync(session)).ChangedFields);
        Assert.Equal("错误！交叉引用包含自身。", WordSdk.GetDocument(session).Paragraphs[2].Text);
    }

    [Fact]
    public void InsertingAtBothBoundariesUsesWordBookmarkAffinity()
    {
        var first = TextParagraph.Create("Alpha blue sprint");
        var last = TextParagraph.Create("Echo amber checkpoint");
        var mark = new TextBookmarkRange(Guid.NewGuid(), "Span", new(first.Id, 6), new(last.Id, 10));
        var session = DocumentSession.FromDocument(new TextDocument(Guid.NewGuid(), [first, last], new PageSetup()));
        session.Execute(new SetTextBookmark(mark.Id, mark));
        session.Execute(new EditBatch(
        [
            new ReviseText(first.Id, 6, 0, [new("Outer ")], "test", DateTimeOffset.UnixEpoch, Guid.NewGuid()) { RespectTracking = true },
            new ReviseText(last.Id, 10, 0, [new("Outside end")], "test", DateTimeOffset.UnixEpoch, Guid.NewGuid()) { RespectTracking = true }
        ]));
        var result = (TextDocument)session.Snapshot.Document;
        Assert.Equal(mark, TextNavigation.FindBookmark(result, "Span"));
        Assert.Equal("Outer blue sprint\nEcho amber", TextNavigation.BookmarkText(result, mark));
    }

    [Fact]
    public async Task PastingMultipleParagraphsKeepsTheExistingCrossParagraphSelection()
    {
        var first = TextParagraph.Create("Alpha target");
        var last = TextParagraph.Create("omega suffix");
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [first, last], new PageSetup()));
        var mark = new TextBookmarkRange(Guid.NewGuid(), "Preserved", new(first.Id, 6), new(last.Id, 5));
        WordSdk.SetBookmark(session, mark);
        var point = new TextRangePoint(first.Id, 0);
        var paste = WordSdk.PreviewPasteRich(session, point, point, WorksClipboard.ReadHtml("<p>First</p><p>Second</p>"));
        Assert.True(WordSdk.PasteRich(session, paste, WorksPasteFormatting.KeepSource).Changed);
        var document = WordSdk.GetDocument(session);
        var actual = Assert.Single(WordSdk.GetBookmarks(session));
        Assert.Equal(mark with { Start = new(document.Paragraphs[1].Id, 12) }, actual);
        Assert.Equal("target\nomega", TextNavigation.BookmarkText(document, actual));
    }

    [Theory]
    [InlineData("parts/Companion%20Guide.docx#Milestone", true)]
    [InlineData("parts\\Companion%20Guide.docx", true)]
    [InlineData("../another.xlsx", true)]
    [InlineData("file://server/queue/document.docx", false)]
    [InlineData("//server/queue/document.docx", false)]
    [InlineData("%2f%2fserver/queue/document.docx", false)]
    [InlineData("parts/%00.docx", false)]
    [InlineData("parts/launch.exe", false)]
    [InlineData("https://example.com/companion.docx", false)]
    public void FileTargetsResolveAgainstTheSourceAndStayInsideTheSupportedFormats(string address, bool allowed)
    {
        var link = new ParagraphLink(Guid.NewGuid(), 0, 1, TextLinkKind.External, address);
        string source = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "handbook", "Source.docx"));
        Assert.Equal(allowed, TextNavigation.TryFileTarget(link, source, out var target));
        if (!allowed) { Assert.Null(target); return; }
        Assert.NotNull(target);
        if (address.StartsWith("parts", StringComparison.Ordinal))
        {
            Assert.Equal(Path.Combine(Path.GetDirectoryName(source)!, "parts", "Companion Guide.docx"), target.Path);
            Assert.Equal(address.Contains('#') ? "Milestone" : null, target.Bookmark);
        }
        Assert.False(TextNavigation.TryFileTarget(link, null, out _));
        var absolute = link with { Target = new Uri(target.Path).AbsoluteUri, TargetAnchor = "Milestone" };
        Assert.True(TextNavigation.TryFileTarget(absolute, null, out var absoluteTarget));
        Assert.Equal(new TextFileLinkTarget(target.Path, "Milestone"), absoluteTarget);
    }
}
