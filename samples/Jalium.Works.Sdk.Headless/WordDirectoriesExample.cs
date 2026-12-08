using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

internal static class WordDirectoriesExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var first = TextParagraph.Create("Growing fruit and First v. Second.");
        var second = TextParagraph.Create("Storing fruit.") with { Pagination = new(PageBreakBefore: true) };
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [first, second], new()));
        var range = new TextBookmarkRange(Guid.NewGuid(), "FruitPages", new(first.Id, 0), new(second.Id, second.Text.Length));
        WordSdk.SetBookmark(session, range);
        WordSdk.SetIndexEntry(session, new(second.Id, second.Text.Length), new("Fruit", "Storage", range.Name));
        WordSdk.SetAuthorityCitation(session, new(first.Id, first.Text.Length), new("First", "First v. Second, 44 Rep. 7", 1));
        await WordSdk.InsertDirectoryAsync(session, WordDirectoryKind.Index, second.Id, cancellationToken: token);
        await WordSdk.InsertDirectoryAsync(session, WordDirectoryKind.TableOfAuthorities, second.Id, cancellationToken: token);

        using var bytes = new MemoryStream();
        await session.SaveCopyAsync(bytes, DocumentFormat.Docx, cancellationToken: token);
        bytes.Position = 0;
        await using var restored = await WordSdk.OpenAsync(bytes, new WorksOpenOptions("index-and-authorities.docx"), token);
        var fields = WordSdk.GetFields(restored);
        var index = fields.Single(field => field.Field.Definition.Code.Trim() == "INDEX");
        var authority = fields.Single(field => field.Field.Definition.Code.TrimStart().StartsWith("TOA", StringComparison.Ordinal));
        var indexParagraph = WordSdk.GetDocument(restored).Paragraphs.Single(paragraph => paragraph.Id == index.ParagraphId);
        if (WordSdk.GetDirectoryMarks(restored).Length != 2 || index.CachedResult != "Fruit\n\u2002\u2002Storage, 1–2" ||
            indexParagraph.Links.Single().Target != range.Name || authority.CachedResult != "案例\nFirst v. Second, 44 Rep. 7\t1" ||
            (await WordSdk.UpdateFieldsAsync(restored, cancellationToken: token)).ChangedFields != 0)
            throw new InvalidDataException("Native Word directory results or source marks changed after reopening.");
        Console.WriteLine("Reopened native Word index and table of authorities with linked page ranges.");
    }
}
