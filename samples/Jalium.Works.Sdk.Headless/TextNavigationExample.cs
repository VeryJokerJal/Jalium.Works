using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

internal static class TextNavigationExample
{
    internal static async Task RunAsync(CancellationToken token)
    {
        var introduction = TextParagraph.Create("Read the review notes.");
        var details = TextParagraph.Create("Review notes", ParagraphRole.Heading);
        var bookmark = new ParagraphBookmark(Guid.NewGuid(), "Review", 0, details.Text.Length);
        var link = new ParagraphLink(Guid.NewGuid(), 9, 12, TextLinkKind.Bookmark, bookmark.Name);
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [introduction, details], new PageSetup()));
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "sdk-sample",
            [new SetParagraphNavigation(introduction.Id, [link], []), new SetParagraphNavigation(details.Id, [], [bookmark])]));

        using var copy = new MemoryStream();
        await session.SaveCopyAsync(copy, DocumentFormat.Docx, cancellationToken: token);
        copy.Position = 0;
        await using var opened = await WordSdk.OpenAsync(copy, new WorksOpenOptions("review.docx"), token);
        var document = WordSdk.GetDocument(opened);
        if (document.Paragraphs.Length != 2 || !document.Paragraphs[0].Links.SequenceEqual([link]) ||
            !document.Paragraphs[1].Bookmarks.SequenceEqual([bookmark]))
            throw new InvalidDataException("The DOCX copy changed the link or bookmark.");
        Console.WriteLine("Reopened a DOCX link and its bookmark.");
    }
}
