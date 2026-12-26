using System.Buffers.Binary;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

namespace Jalium.Works.Tests;

public sealed class WordSpeechTests
{
    private static readonly TimeSpan Zero = TimeSpan.Zero;
    private static readonly TimeSpan One = TimeSpan.FromSeconds(1);
    private const string Interview = "\uFEFFWEBVTT 访谈\r\nKind: captions\r\n\r\nNOTE 开场\r\n\r\n" +
        "a\r\n00:00.000 --> 00:02.000 align:start\r\n<v 徐宁>预算 &amp; 营销</v>\r\n\r\n" +
        "b\r\n00:01.250 --> 00:02.500\r\n<v 罗宇><b>商讨</b></v>\r\n";

    [Fact]
    public void SubtitlesRetainOverlappingVoicesAcrossSeeksAndRoundTrip()
    {
        var track = TimedTextTrack.Read(Encoding.UTF8.GetBytes(Interview));
        Assert.Equal(TimeSpan.FromMilliseconds(2500), track.Duration);
        Assert.Empty(track.At(track.Duration));
        Assert.Equal("罗宇", Assert.Single(track.At(One + One)).Speaker);
        Assert.Equal(new[] { "徐宁", "罗宇" }, track.At(TimeSpan.FromMilliseconds(1250)).Select(c => c.Speaker));
        Assert.Equal("预算 & 营销", Assert.Single(track.At(Zero)).Text);
        Assert.Empty(track.At(-One));
        Assert.Equal(track.Cues.AsEnumerable(), TimedTextTrack.Read(track.ToWebVtt()).Cues);
        var escaped = new TimedTextTrack([new(Zero, One, "a <b>\n<b> & \"x\"", "甲 & 乙 >")]);
        Assert.Equal(escaped.Cues.AsEnumerable(), TimedTextTrack.Read(escaped.ToWebVtt()).Cues);
        var outer = new TimedTextTrack([new(Zero, One * 4, "outer"), new(One, One * 2, "inner")]);
        Assert.Equal("outer", Assert.Single(outer.At(One * 3)).Text);
        Assert.Equal(2, outer.At(One).Length);
        var srt = TimedTextTrack.Parse("1\n00:00:01,020 --> 00:00:02,010\n<i>访谈</i>\n第二行\n\n2\n00:00:03,000 --> 00:00:04,000\n尾声");
        Assert.Equal("访谈\n第二行", srt.Cues[0].Text);
        Assert.Empty(srt.At(TimeSpan.FromMilliseconds(2300)));
        Assert.Equal(srt.Cues.AsEnumerable(), TimedTextTrack.Read(srt.ToWebVtt()).Cues);
    }

    [Fact]
    public void EmptyInvalidHugeUnorderedAndOutOfRangeTextIsRejected()
    {
        foreach (var invalid in new[] { "", "1", "WEBVTT", "00:00:01,000 --> 00:01:00,100\n ",
            "1\n00:00:02,000 --> 00:00:01,000\n倒序", "00:00:00,000 --> 00:60:00,010\n分",
            "00:00:00,000 --> 00:00:60,010\n秒", "00:00:00,000 --> 00:00:01,500\n" + new string('x', 16_001),
            "00:01.000 --> 00:02.000\n缺头", "WEBVTT\n\n00:01.000 --> 00:02.000\n甲\n\n00:00.000 --> 00:01.000\n乙" })
            Assert.Throws<InvalidDataException>(() => TimedTextTrack.Parse(invalid));
        Assert.Throws<InvalidDataException>(() => TimedTextTrack.Read([0xff, 0xfe]));
        Assert.Throws<InvalidDataException>(() => TimedTextTrack.Read(new byte[TimedTextTrack.MaximumBytes + 1]));
        Assert.Throws<InvalidDataException>(() => new TimedTextTrack(Enumerable.Repeat(new TimedTextCue(Zero, One, "A"), 4097)));
        Assert.Throws<InvalidDataException>(() => new TimedTextTrack([new(Zero, One, "A", "x\nB")]));
        Assert.Throws<InvalidDataException>(() => new TimedTextTrack([new(Zero, One, "A\0")]));
        Assert.Throws<InvalidDataException>(() => new TimedTextTrack([new(Zero, TimeSpan.FromHours(100), "A")]));
    }

    [Fact]
    public async Task ReviewPrecedesOneUndoableInsertAndDocxContainsOnlyApprovedText()
    {
        var paragraph = TextParagraph.Create("纪要：待定。");
        await using var session = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        var draft = WordSdk.BeginSpeech(session, new(paragraph.Id, 5), new(paragraph.Id, 3), WordSpeechMode.Transcript)
            .WithRecording(PcmWave.FromPcm16(16000, 1, new byte[96000]))
            .WithTranscript(TimedTextTrack.Parse(Interview));
        var reviewed = draft.Correct(1, "通过", "李云");
        Assert.Contains("商讨", draft.Preview());
        Assert.Equal("预算 & 营销\n通过", reviewed.Preview(false, false));
        Assert.Equal("[00:00:00.000] 徐宁　预算 & 营销\n[00:00:01.250] 李云　通过", reviewed.Preview());
        Assert.Equal(paragraph.Text, Assert.Single(WordSdk.GetDocument(session).Paragraphs).Text);
        var result = WordSdk.InsertSpeech(session, reviewed);
        var expected = new[] { "纪要：[00:00:00.000] 徐宁　预算 & 营销", "[00:00:01.250] 李云　通过。" };
        Assert.Equal(draft.Revision + 1, result.Change.Revision);
        Assert.Equal(expected, WordSdk.GetDocument(session).Paragraphs.Select(p => p.Text));
        Assert.Equal(expected[1].Length - 1, result.Caret.Offset);
        Assert.True(session.Undo());
        Assert.Equal(paragraph.Text, Assert.Single(WordSdk.GetDocument(session).Paragraphs).Text);
        Assert.True(session.Redo());
        using var file = new MemoryStream();
        await session.SaveCopyAsync(file, Engine.DocumentFormat.Docx);
        file.Position = 0;
        using (var zip = new System.IO.Compression.ZipArchive(file, System.IO.Compression.ZipArchiveMode.Read, true))
            Assert.DoesNotContain(zip.Entries, entry => entry.FullName.EndsWith(".wav", StringComparison.OrdinalIgnoreCase));
        file.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(file, new WorksOpenOptions("interview.docx"));
        Assert.Equal(expected, WordSdk.GetDocument(reopened).Paragraphs.Select(p => p.Text));
    }

    [Fact]
    public async Task OnlyIsolatedSamplesReachProviderAndFailureOrLateCancellationKeepsDraft()
    {
        var paragraph = TextParagraph.Create("do not send");
        await using var session = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        var pcm = PcmWave.FromPcm16(8000, 1, new byte[32000]);
        byte[] annotated = [..pcm.WaveBytes, .."JUNK"u8, 4, 0, 0, 0, .."name"u8];
        BinaryPrimitives.WriteInt32LittleEndian(annotated.AsSpan(4), annotated.Length - 8);
        var draft = WordSdk.BeginSpeech(session, new(paragraph.Id, 0), new(paragraph.Id, 0), language: "en-US")
            .WithRecording(PcmWave.Read(annotated)).WithTranscript(new([new(Zero, One, "keep")]));
        var result = await draft.RecognizeAsync(new Provider((request, _) =>
        {
            Assert.Equal(WordSpeechMode.Dictation, request.Mode);
            Assert.Equal("en-US", request.Language);
            Assert.Equal(pcm.WaveBytes.AsEnumerable(), request.Audio.WaveBytes);
            return Task.FromResult(new TimedTextTrack([new(Zero, One, "Hello"), new(One, One * 2, "world.")]));
        }));
        Assert.Equal("Hello world.", result.Preview());
        Assert.Equal("你好，世界。", result.Correct(0, "你好，").Correct(1, "世界。").Preview());
        await Assert.ThrowsAsync<IOException>(() => draft.RecognizeAsync(new Provider((_, _) => throw new IOException())));
        await Assert.ThrowsAsync<InvalidDataException>(() => draft.RecognizeAsync(new Provider((_, _) =>
            Task.FromResult(new TimedTextTrack([new(Zero, One * 3, "invalid")])))));
        using var stop = new CancellationTokenSource();
        var service = new TaskCompletionSource<TimedTextTrack>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = draft.RecognizeAsync(new Provider((_, _) => service.Task), stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending.WaitAsync(TimeSpan.FromSeconds(1)));
        service.SetResult(TimedTextTrack.Parse(Interview));
        Assert.Equal("keep", draft.Preview());
        Assert.Equal(annotated.AsEnumerable(), draft.Audio!.WaveBytes);
        Assert.Equal(draft.Revision, session.GetSnapshot().Revision);
    }

    [Fact]
    public async Task InvalidTargetOrEmptyDraftNeverReplacesSelectionAndAudioChecksMillisecondRounding()
    {
        var p = TextParagraph.Create("a🌞z");
        await using var session = WordSdk.FromDocument(new(Guid.NewGuid(), [p], new()));
        await using var different = WordSdk.Create();
        var start = new TextRangePoint(p.Id, 0);
        var end = new TextRangePoint(p.Id, p.Text.Length);
        var draft = WordSdk.BeginSpeech(session, start, end);
        Assert.Throws<InvalidOperationException>(() => WordSdk.InsertSpeech(session, draft));
        var audio = PcmWave.FromPcm16(16000, 1, new byte[32002]);
        var ready = draft.WithRecording(audio).WithTranscript(new([new(Zero, One + TimeSpan.FromMilliseconds(1), "保留")]));
        Assert.Equal(audio.Duration, ready.Transcript!.Duration);
        Assert.Throws<EditConflictException>(() => WordSdk.InsertSpeech(different, ready));
        Assert.Throws<InvalidDataException>(() => ready.Correct(0, ""));
        Assert.Throws<InvalidDataException>(() => ready.WithTranscript(TimedTextTrack.Parse(Interview)));
        WordSdk.ReplaceText(session, end, end, "新增");
        Assert.Throws<EditConflictException>(() => WordSdk.InsertSpeech(session, ready));
        Assert.Equal("a🌞z新增", Assert.Single(WordSdk.GetDocument(session).Paragraphs).Text);
        Assert.Equal("保留", ready.Preview());
    }

    private sealed class Provider(Func<WordSpeechRequest, CancellationToken, Task<TimedTextTrack>> recognize) : IWordSpeechProvider
    {
        public Task<TimedTextTrack> RecognizeAsync(WordSpeechRequest request, CancellationToken cancellationToken) =>
            recognize(request, cancellationToken);
    }
}
