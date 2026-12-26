using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

internal static class WordSpeechExample
{
    // A deterministic host adapter exercises the same interface without opening a device or contacting a service.
    private sealed class TestProvider : IWordSpeechProvider
    {
        public Task<TimedTextTrack> RecognizeAsync(WordSpeechRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.Mode != WordSpeechMode.Transcript || request.Audio.Duration != TimeSpan.FromSeconds(2))
                throw new InvalidDataException("The provider received the wrong excerpt.");
            return Task.FromResult(TimedTextTrack.Parse(
                "WEBVTT\n\n00:00.000 --> 00:01.000\n<v 陈>下周交付？</v>\n\n00:01.000 --> 00:02.000\n<v 林>周一。</v>"));
        }
    }

    internal static async Task RunAsync(CancellationToken token)
    {
        var paragraph = TextParagraph.Create("访谈记录　");
        await using var session = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        var caret = new TextRangePoint(paragraph.Id, paragraph.Text.Length);
        using var capture = new VoiceCaptureBuffer();
        capture.Write(new byte[VoiceCaptureBuffer.SampleRate * 4]);
        var recording = WordSdk.BeginSpeech(session, caret, caret, WordSpeechMode.Transcript).WithRecording(capture.ToWave());
        var recognized = await recording.RecognizeAsync(new TestProvider(), token);
        var ready = recognized.Correct(1, "周三。", "林月");
        var saved = TimedTextTrack.Read(ready.Transcript!.ToWebVtt());
        if (saved.Cues[1].Speaker != "林月" || session.GetSnapshot().Revision != ready.Revision ||
            recognized.Preview().Contains("周三", StringComparison.Ordinal))
            throw new InvalidDataException("Review must preserve the source and the document.");
        WordSdk.InsertSpeech(session, ready);
        using var bytes = new MemoryStream();
        await session.SaveCopyAsync(bytes, Format.Docx, cancellationToken: token);
        bytes.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(bytes, new WorksOpenOptions("interview.docx"), token);
        if (WordSdk.GetDocument(reopened).Paragraphs.Last().Text != "[00:00:01.000] 林月　周三。" ||
            !session.Undo() || WordSdk.GetDocument(session).Paragraphs.Single().Text != paragraph.Text)
            throw new InvalidDataException("The corrected transcript did not survive save or undo.");
        Console.WriteLine("WORKS_WORD_SPEECH_OK");
    }
}
