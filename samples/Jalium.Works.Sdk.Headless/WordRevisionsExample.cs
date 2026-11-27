using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

internal static class WordRevisionsExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var source = TextParagraph.Create("First move last.");
        var target = TextParagraph.Create("Review here.");
        var time = new DateTimeOffset(2026, 9, 14, 10, 15, 0, TimeSpan.Zero);
        await using var word = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [source, target], new PageSetup()));
        WordSdk.SetRevisionTracking(word, true);
        WordSdk.ReviseText(word, source.Id, 0, 5, [new TextRun("Final")], "Writer", time);
        WordSdk.ReviseText(word, source.Id, 11, 4, [new TextRun("last", new TextFormat(Bold: true))], "Editor", time.AddMinutes(1));
        WordSdk.MoveText(word, source.Id, 6, 5, target.Id, 7, "Editor", time.AddMinutes(2));

        using var output = new MemoryStream();
        await word.SaveCopyAsync(output, DocumentFormat.Docx, cancellationToken: token);
        output.Position = 0;
        await using var copy = await WordSdk.OpenAsync(output, new WorksOpenOptions("revisions.docx"), token);
        var revisions = WordSdk.GetRevisions(copy);
        var move = revisions.Single(item => item.Kind == TextRevisionKind.MoveTo);
        var insertion = revisions.Single(item => item.Kind == TextRevisionKind.Insertion);
        var location = await WordSdk.LocateRevisionAsync(copy, move.Id, cancellationToken: token);
        if (!WordSdk.GetDocument(copy).TrackTextRevisions || revisions.Length != 5 || move.Author != "Editor" ||
            move.At != time.AddMinutes(2) || insertion.Author != "Writer" || location is not { PageNumber: 1 } ||
            move.MoveId != revisions.Single(item => item.Kind == TextRevisionKind.MoveFrom).MoveId)
            throw new InvalidDataException("The native DOCX did not retain the expected text revisions.");

        WordSdk.ReviewRevisions(copy, [move.Id], accept: false);
        if (!WordSdk.GetDocument(copy).Paragraphs.Select(item => item.Text).SequenceEqual(new[] { "Final move last.", "Review here." }) ||
            WordSdk.GetRevisions(copy).Length != 3 || !copy.Undo() || WordSdk.GetRevisions(copy).Length != 5)
            throw new InvalidDataException("Rejecting the move and undoing the review did not restore the expected document.");

        WordSdk.ReviewRevisions(copy, revisions.Select(item => item.Id).ToImmutableArray(), accept: false);
        if (!WordSdk.GetRevisions(copy).IsEmpty || !WordSdk.GetDocument(copy).Paragraphs.Select(item => item.Text).SequenceEqual(new[] { source.Text, target.Text }))
            throw new InvalidDataException("Rejecting all revisions did not restore the original text.");
        Console.WriteLine("Verified DOCX text revisions and undoable review.");
    }
}
