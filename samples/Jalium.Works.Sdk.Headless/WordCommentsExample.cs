using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

internal static class WordCommentsExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        const string quote = "reviewed phrase";
        var paragraph = TextParagraph.Create("A reviewed phrase remains in the document.");
        int start = paragraph.Text.IndexOf(quote, StringComparison.Ordinal);
        var time = new DateTimeOffset(2026, 9, 13, 11, 22, 0, TimeSpan.Zero);
        await using var word = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], new PageSetup()));
        Guid thread = WordSdk.AddComment(word, paragraph.Id, start, quote.Length, "Writer", "Please check @reviewer@example.test.", time);
        Guid reply = WordSdk.ReplyToComment(word, thread, "Reviewer", "Checked and confirmed.", time.AddMinutes(1));
        WordSdk.SetCommentResolved(word, thread, true, "Reviewer", time.AddMinutes(2));

        using var docx = new MemoryStream();
        await word.SaveCopyAsync(docx, DocumentFormat.Docx, cancellationToken: token);
        docx.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(docx, new WorksOpenOptions("comments.docx"), token);
        var actual = WordSdk.GetCommentThreads(reopened).Single();
        var location = await WordSdk.LocateCommentAsync(reopened, actual.Id, cancellationToken: token);
        if (actual.Id != thread || !actual.Resolved || actual.Messages.Length != 2 || actual.Messages[1].Id != reply ||
            actual.Messages[1].ReplyTo != actual.Messages[0].Id || actual.Messages[1].Author != "Reviewer" ||
            actual.Messages[1].CreatedAt != time.AddMinutes(1) || actual.History.Single().At != time.AddMinutes(2) ||
            actual.Messages[0].Mentions.Single().Address != "reviewer@example.test" ||
            location is not { PageNumber: 1, PageLabel: 1 } || location.Anchor.ParagraphId != paragraph.Id ||
            location.Anchor.Start != start || location.Anchor.Length != quote.Length || location.Anchor.OriginalQuote != quote)
            throw new InvalidDataException("The DOCX comment thread, reply, resolution, or anchor did not round-trip.");

        Console.WriteLine("Verified DOCX comment threads, replies, and resolution.");
    }
}
