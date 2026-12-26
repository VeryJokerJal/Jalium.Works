using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

internal static class PowerPointCaptionExample
{
    private sealed class Service : IPowerPointCaptionProvider, IPowerPointCaptionTranslator
    {
        public async Task StreamAsync(string spokenLanguage, IProgress<PowerPointCaptionMessage> messages, CancellationToken token)
        {
            messages.Report(new(1, "开始", "主持人"));
            await Task.Delay(Timeout.Infinite, token);
        }

        public Task<string> TranslateAsync(string text, string fromLanguage, string toLanguage, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (text != "开始" || fromLanguage != "zh-CN" || toLanguage != "en-US")
                throw new InvalidDataException("Unexpected translation scope.");
            return Task.FromResult("Begin");
        }
    }

    internal static async Task RunAsync(CancellationToken token)
    {
        var track = TimedTextTrack.Parse("WEBVTT\n\n00:01.000 --> 00:03.000\n<v 主持人>开始</v>");
        using var local = PowerPointCaptionSession.FromTrack(track, new());
        if (local.GetFrame(track.Duration).Text != "" || local.GetFrame(TimeSpan.FromSeconds(1)).Text != "主持人　开始")
            throw new InvalidDataException("Caption timing or speaker changed.");

        var service = new Service();
        using var live = PowerPointCaptionSession.StartLive(service, new("zh-CN", "en-US", PowerPointCaptionPosition.Top), service);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (live.GetFrame().TranslationState != PowerPointTranslationState.Ready)
            await Task.Delay(10, timeout.Token);
        if (live.GetFrame() is not { Text: "主持人　开始", Translation: "Begin", Position: PowerPointCaptionPosition.Top })
            throw new InvalidDataException("Live captions did not reach the expected output.");
        live.Dispose();
        if (live.GetFrame().Text != "") throw new InvalidDataException("A stopped show retained caption words.");
        Console.WriteLine("WORKS_PPT_CAPTIONS_OK");
    }
}
