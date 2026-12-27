using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

internal static class WordInkExample
{
    // A deterministic host adapter for the AOT smoke test. No uploaded handwriting or network calls.
    private sealed class ExampleRecognizer : IWordInkRecognizer
    {
        public ValueTask<string?> RecognizeAsync(WordInkRecognitionRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (request.Strokes.Length != 2 || request.Strokes[0].Root.Ink!.Points[1].TiltY != 17)
                throw new InvalidDataException("Unexpected stroke selection.");
            return ValueTask.FromResult<string?>("十");
        }
    }

    internal static async Task RunAsync(CancellationToken token)
    {
        var paragraph = TextParagraph.Create("数量");
        await using var session = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new(420, 596, 40, 40, 40, 40)));
        var horizontal = WordSdk.AddInk(session, paragraph.Id, [new(50, 108, .3f), new(110, 108, .9f, 12, 17, 64)]);
        var vertical = WordSdk.AddInk(session, paragraph.Id, [new(80, 83), new(80, 144, .7f, Milliseconds: 81)]);
        WordSdk.TransformInk(session, [horizontal, vertical], 4, 8, 1.25);
        Guid thread = WordSdk.AnnotateInk(session, [horizontal, vertical], "林", "请确认数量");
        var review = await WordSdk.RecognizeInkAsync(session, [horizontal, vertical], new ExampleRecognizer(), cancellationToken: token);
        WordSdk.InsertInkText(session, review, new(paragraph.Id, paragraph.Text.Length));
        if (WordSdk.GetDocument(session).Paragraphs[0].Text != "数量十" || !session.Undo() ||
            WordSdk.GetDocument(session).Paragraphs[0].Text != "数量" || WordSdk.GetInk(session).Length != 2)
            throw new InvalidDataException("Transcription did not undo independently.");
        foreach (var format in new[] { Format.Works, Format.Docx })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format, cancellationToken: token);
            stream.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(stream, new WorksOpenOptions("ink" + DocumentStore.Extension(format)), token);
            var strokes = WordSdk.GetInk(reopened);
            if (strokes.Length != 2 || strokes[0].Root.Ink!.Points[1].Pressure != .9f ||
                strokes.Any(item => item.Root.Ink!.CommentThreadId != thread) || WordSdk.GetCommentThreads(reopened).Single().Id != thread)
                throw new InvalidDataException("The samples or review thread changed on reopen.");
            WordSdk.EraseInk(reopened, [vertical]);
            if (WordSdk.GetInk(reopened).Single().Root.Id != horizontal) throw new InvalidDataException("Unexpected stroke erased.");
        }
        Console.WriteLine("WORKS_WORD_INK_OK");
    }
}
