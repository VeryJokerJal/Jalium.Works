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
        await VerifyTableColumnsAsync(token);
    }

    private static async Task VerifyTableColumnsAsync(CancellationToken token)
    {
        var intro = TextParagraph.Create("Regional metrics");
        var rows = new[]
        {
            new[] { "North", "42", "Current" },
            new[] { "South", "35", "Current" },
            new[] { "West", "24", "Forecast" }
        };
        var table = new TextTable(Guid.NewGuid(), intro.Id, [90, 90, 90],
            [.. rows.Select(row => new TextTableRow(Guid.NewGuid(),
                [.. row.Select(value => new TextTableCell(Guid.NewGuid(), [TextParagraph.Create(value)]))]))]);
        var document = new TextDocument(Guid.NewGuid(), [intro], new PageSetup()) { Tables = [table] };
        await using var session = WordSdk.FromDocument(document);
        var bookmarkId = Guid.NewGuid();
        var selection = new CellRange(new(0, 1), new(1, 1));
        WordSdk.SetTableColumnBookmark(session, bookmarkId, "CurrentMetrics", table.Id, selection);

        foreach (var format in new[] { DocumentFormat.Docx, DocumentFormat.Works })
        {
            using var copy = new MemoryStream();
            await session.SaveCopyAsync(copy, format, cancellationToken: token);
            copy.Position = 0;
            await using var opened = await WordSdk.OpenAsync(copy, new WorksOpenOptions("metrics" + DocumentStore.Extension(format)), token);
            var reopened = WordSdk.GetDocument(opened);
            var bookmark = TextNavigation.FindBookmark(reopened, "CurrentMetrics");
            if (bookmark is null || bookmark.Id != bookmarkId ||
                !TextNavigation.TryGetTableBookmarkRange(reopened, bookmark, out var restored) || restored != selection ||
                TextNavigation.BookmarkText(reopened, bookmark) != "42\n35")
                throw new InvalidDataException("The editable copy changed the table bookmark selection.");
        }

        Console.WriteLine("WORD_TABLE_COLUMN_BOOKMARK_OK: DOCX and JWORK preserve the selected cells.");
    }
}
