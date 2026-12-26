using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

namespace Jalium.Works.Tests;

public sealed class PowerPointCaptionTests
{
    [Fact]
    public void LocalTrackSupportsOverlapPauseReverseSeekAndExclusiveEnd()
    {
        var track = TimedTextTrack.Parse("WEBVTT\n\n00:01.000 --> 00:04.000\n<v 陈>采购进度？</v>\n\n" +
            "00:02.000 --> 00:03.000\n<v 林>已完成。</v>");
        using var view = PowerPointCaptionSession.FromTrack(track, new(Position: PowerPointCaptionPosition.Top));
        Assert.Equal(PowerPointCaptionState.Ready, view.GetFrame().State);
        var both = view.GetFrame(TimeSpan.FromSeconds(2));
        Assert.Equal("陈　采购进度？\n林　已完成。", both.Text);
        Assert.Equal(PowerPointCaptionPosition.Top, both.Position);
        Assert.Equal(both, view.GetFrame(TimeSpan.FromSeconds(2.8)));
        Assert.Equal("陈　采购进度？", view.GetFrame(TimeSpan.FromSeconds(3)).Text);
        Assert.Equal(PowerPointCaptionState.Completed, view.GetFrame(track.Duration).State);
        Assert.Equal(both, view.GetFrame(TimeSpan.FromSeconds(2)));
        Assert.Throws<InvalidOperationException>(() => view.Publish("invalid"));
        Assert.Throws<ArgumentOutOfRangeException>(() => view.GetFrame(TimeSpan.FromTicks(-1)));
        view.Dispose();
        Assert.Equal(PowerPointCaptionState.Stopped, view.GetFrame(TimeSpan.FromSeconds(2)).State);
        Assert.Empty(view.GetFrame(TimeSpan.FromSeconds(2)).Text);
    }

    [Fact]
    public async Task LiveInputReportsDelayDisconnectAndCannotResurrectAfterCancellation()
    {
        var clock = new TestClock();
        var source = new Source();
        using var view = PowerPointCaptionSession.StartLive(source, new("zh-CN"), clock: clock);
        var feed = await source.Ready.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("zh-CN", source.Locale);
        Assert.Equal(PowerPointCaptionState.Connecting, view.GetFrame().State);
        feed.Report(new(1, "本", Final: false));
        Assert.Equal("本", view.GetFrame().Text);
        feed.Report(new(1, "本季度", "王", Latency: TimeSpan.FromSeconds(3)));
        feed.Report(new(1, "重复"));
        feed.Report(new(0, "过期"));
        Assert.Equal("王　本季度", view.GetFrame().Text);
        Assert.Equal(PowerPointCaptionState.Delayed, view.GetFrame().State);
        feed.Report(new(2, null));
        Assert.Equal(PowerPointCaptionState.Showing, view.GetFrame().State);
        clock.Advance(5);
        Assert.Equal(PowerPointCaptionState.Delayed, view.GetFrame().State);
        clock.Advance(3);
        Assert.Empty(view.GetFrame().Text);
        clock.Advance(7);
        Assert.Equal(PowerPointCaptionState.Disconnected, view.GetFrame().State);
        await source.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(3));
        feed.Report(new(3, "迟到的内容"));
        Assert.Empty(view.GetFrame().Text);
        Assert.Equal(PowerPointCaptionState.Disconnected, view.GetFrame().State);
    }

    [Fact]
    public async Task OnlyFinalWordsAreSentAndOutdatedTranslationsCannotReplaceNewCaptions()
    {
        var clock = new TestClock();
        var source = new Source();
        var service = new Translation();
        using var view = PowerPointCaptionSession.StartLive(source, new("zh-CN", "en-US"), service, clock);
        var feed = await source.Ready.Task.WaitAsync(TimeSpan.FromSeconds(3));
        feed.Report(new(1, "预算", "机密发言人", Final: false));
        Assert.Equal(PowerPointTranslationState.Off, view.GetFrame().TranslationState);
        feed.Report(new(1, "预算", "机密发言人"));
        var sent = await service.Sent.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(("预算", "zh-CN", "en-US"), sent);
        Assert.Equal(PowerPointTranslationState.Waiting, view.GetFrame().TranslationState);
        clock.Advance(2);
        Assert.Equal(PowerPointTranslationState.Delayed, view.GetFrame().TranslationState);
        feed.Report(new(2, "结论"));
        Assert.True(SpinWait.SpinUntil(() => view.GetFrame().Translation == "Conclusion", TimeSpan.FromSeconds(3)));
        service.Late.TrySetResult("Budget");
        Assert.Equal("Conclusion", view.GetFrame().Translation);
        Assert.Equal("结论", view.GetFrame().Text);
        Assert.Equal(PowerPointTranslationState.Ready, view.GetFrame().TranslationState);
        feed.Report(new(3, "断线"));
        Assert.True(SpinWait.SpinUntil(() => view.GetFrame().TranslationState == PowerPointTranslationState.Unavailable, TimeSpan.FromSeconds(3)));
        Assert.Equal("断线", view.GetFrame().Text);
        Assert.Empty(view.GetFrame().Translation);
        view.Dispose();
        await source.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Empty(view.GetFrame().Text);
    }

    [Fact]
    public void ManualOriginalSurvivesMissingTranslationAndInvalidInput()
    {
        using var manual = PowerPointCaptionSession.Manual(new("zh-CN", "en-US"));
        manual.Publish("会议开始了。");
        Assert.Equal(PowerPointTranslationState.Unavailable, manual.GetFrame().TranslationState);
        Assert.Throws<InvalidDataException>(() => manual.Publish("\0"));
        Assert.Throws<InvalidDataException>(() => manual.Publish(new string('a', 4097)));
        Assert.Equal("会议开始了。", manual.GetFrame().Text);
        manual.Publish("");
        Assert.Empty(manual.GetFrame().Text);
        manual.Dispose();
        Assert.Throws<ObjectDisposedException>(() => manual.Publish("重试"));
        using var duplicateLanguage = PowerPointCaptionSession.Manual(new("zh-CN", "zh-CN"));
        duplicateLanguage.Publish("原文");
        Assert.Equal(PowerPointTranslationState.Off, duplicateLanguage.GetFrame().TranslationState);
    }

    [Fact]
    public async Task EarlyStreamFailureAndMalformedMessagesOnlySurfaceConnectionState()
    {
        using var broken = PowerPointCaptionSession.StartLive(new Failure(), new());
        Assert.True(SpinWait.SpinUntil(() => broken.GetFrame().State == PowerPointCaptionState.Disconnected,
            TimeSpan.FromSeconds(3)));
        Assert.Empty(broken.GetFrame().Text);
        var source = new Source();
        using var view = PowerPointCaptionSession.StartLive(source, new());
        var feed = await source.Ready.Task.WaitAsync(TimeSpan.FromSeconds(3));
        feed.Report(new(1, "有效"));
        feed.Report(new(2, "非法\0"));
        Assert.Equal(PowerPointCaptionState.Disconnected, view.GetFrame().State);
        Assert.Empty(view.GetFrame().Text);
    }

    private sealed class TestClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public void Advance(int seconds) => Interlocked.Add(ref _ticks, TimeSpan.FromSeconds(seconds).Ticks);
    }

    private sealed class Source : IPowerPointCaptionProvider
    {
        public TaskCompletionSource<IProgress<PowerPointCaptionMessage>> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Locale { get; private set; } = "";
        public async Task StreamAsync(string spokenLanguage, IProgress<PowerPointCaptionMessage> messages, CancellationToken token)
        {
            Locale = spokenLanguage;
            Ready.TrySetResult(messages);
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { Stopped.TrySetResult(); }
        }
    }

    private sealed class Failure : IPowerPointCaptionProvider
    {
        public Task StreamAsync(string spokenLanguage, IProgress<PowerPointCaptionMessage> messages, CancellationToken token) =>
            throw new IOException("Private endpoint details");
    }

    private sealed class Translation : IPowerPointCaptionTranslator
    {
        public TaskCompletionSource<(string, string, string)> Sent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string> Late { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<string> TranslateAsync(string text, string fromLanguage, string toLanguage, CancellationToken token)
        {
            Sent.TrySetResult((text, fromLanguage, toLanguage));
            return text switch
            {
                "预算" => Late.Task,
                "结论" => Task.FromResult("Conclusion"),
                _ => throw new IOException("Translation disabled")
            };
        }
    }
}
