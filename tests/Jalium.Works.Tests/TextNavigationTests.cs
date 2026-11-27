using Jalium.Works.Engine;
using Jalium.Works.Sdk;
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
}
