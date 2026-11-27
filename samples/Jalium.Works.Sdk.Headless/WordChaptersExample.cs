using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

internal static class WordChaptersExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var first = TextParagraph.Create("Delivery", ParagraphRole.Heading);
        var detail = TextParagraph.Create("Evidence", ParagraphRole.Subheading);
        var mark = new ParagraphBookmark(Guid.NewGuid(), "EvidenceAnchor", 0, 8);
        var body = TextParagraph.Create("Evidence gathered on site") with { Bookmarks = [mark] };
        var second = TextParagraph.Create("Review", ParagraphRole.Heading);
        var cell = TextParagraph.Create("Evidence table");
        var table = new TextTable(Guid.NewGuid(), body.Id, [125], [new(Guid.NewGuid(), [new(Guid.NewGuid(), [cell])])]);
        var document = new TextDocument(Guid.NewGuid(), [first, detail, body, second], new PageSetup()) { Tables = [table] };
        await using var session = WordSdk.FromDocument(document);
        var note = WordSdk.AddNote(session, TextNoteKind.Footnote, cell.Id, 8, "Recorded before the final review");
        await WordSdk.MoveChapterAsync(session, first.Id, second.Id, before: false, cancellationToken: token);
        await WordSdk.SetChapterLevelAsync(session, first.Id, 2, token);

        using var file = new MemoryStream();
        await session.SaveCopyAsync(file, DocumentFormat.Docx, cancellationToken: token);
        file.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(file, new WorksOpenOptions("outline.docx"), token);
        var outline = WordSdk.GetChapters(reopened);
        var persisted = WordSdk.GetDocument(reopened);
        if (!outline.Select(chapter => chapter.HeadingId).SequenceEqual(new[] { second.Id, first.Id, detail.Id }) ||
            !outline.Select(chapter => chapter.Level).SequenceEqual(new[] { 1, 2, 3 }) ||
            persisted.Tables.Single().AfterParagraphId != body.Id ||
            persisted.Paragraphs[^1].Bookmarks.Single() != mark ||
            WordSdk.GetNotes(reopened).Single().Note is not { } restored || restored.Id != note || restored.ParagraphId != cell.Id)
            throw new InvalidDataException("The chapter move detached its persisted content.");

        Console.WriteLine("Reopened a moved DOCX chapter with heading levels, table, footnote, and bookmark intact.");
    }
}
