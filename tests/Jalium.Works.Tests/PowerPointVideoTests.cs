using System.Buffers.Binary;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

namespace Jalium.Works.Tests;

public sealed class PowerPointVideoTests
{
    private static SlideObject Square(string color = "#E52530") =>
        new(Guid.NewGuid(), SlideObjectKind.Rectangle, new(48, 27, 224, 126), Fill: color);
    private static Slide Blank(string color = "#FFFFFF") => new(Guid.NewGuid(), color, []);
    private static PresentationDocument Deck(params Slide[] slides) => new(Guid.NewGuid(), [.. slides], 320, 180);
    private static int Int(byte[] file, int at) => BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(at));

    [Fact]
    public async Task FrozenTimelineHonorsCuesHiddenSlidesRepeatedShowsAndReverseSeeking()
    {
        var shape = Square();
        var first = Blank() with
        {
            Objects = [shape],
            Animations = [new(Guid.NewGuid(), shape.Id, SlideAnimationKind.FadeIn, SlideAnimationTrigger.OnClick, 400)],
            Rehearsal = new(1000, [250]),
            Transition = new(AdvanceAfterMilliseconds: 350)
        };
        var second = Blank("#110000") with { Transition = new(SlideTransitionKind.Wipe, 500, AdvanceAfterMilliseconds: 510) };
        var show = new PresentationCustomShow(Guid.NewGuid(), "路线", [first.Id, second.Id, first.Id]);
        var doc = Deck(first, Blank() with { Hidden = true }, second) with { CustomShows = [show], DefaultCustomShowId = show.Id };
        await using var session = PowerPointSdk.FromDocument(doc);
        var plan = PowerPointSdk.PrepareVideo(session, new(320, 180, 20));
        Assert.Equal(new[] { 1, 3, 1 }, plan.Segments.Select(segment => segment.SlideNumber));
        Assert.Equal(TimeSpan.FromMilliseconds(3010), plan.ShowDuration);
        Assert.Equal(61, plan.FrameCount);
        Assert.Equal(TimeSpan.FromMilliseconds(3050), plan.EncodedDuration);
        Assert.Equal(.5, plan.GetFrame(25).TransitionProgress, 7);
        Assert.Equal(1, plan.GetFrame(20).Segment);
        Assert.Equal(2, plan.GetFrame(60).Segment);
        Assert.Equal(0, plan.GetFrame(3).Animation.Opacities[shape.Id]);
        Assert.Equal(.5, plan.GetFrame(9).Animation.Opacities[shape.Id], 7);
        PowerPointSdk.SetAnimations(session, first.Id, []);
        Assert.NotEqual(session.GetSnapshot().Revision, plan.Revision);
        Assert.Equal(.5, plan.GetFrame(9).Animation.Opacities[shape.Id], 7);
        var all = PowerPointSdk.PrepareVideo(session, new(UseDefaultShow: false));
        Assert.Equal(new[] { 1, 3 }, all.Segments.Select(segment => segment.SlideNumber));
        Assert.Throws<ArgumentOutOfRangeException>(() => plan.GetFrame(plan.FrameCount));
        Assert.Throws<ArgumentOutOfRangeException>(() => plan.Seek(plan.EncodedDuration));
    }

    [Fact]
    public async Task NonDivisorFrameRateUsesAbsoluteSampleBoundariesWithNoDrift()
    {
        await using var session = PowerPointSdk.FromDocument(Deck(Blank()));
        var timeline = PowerPointSdk.PrepareVideo(session, new(320, 180, 29, 12345));
        long total = 0;
        for (int i = 0; i < timeline.FrameCount; i++)
        {
            var frame = timeline.GetFrame(i);
            Assert.Equal(i, timeline.Seek(frame.Time).Index);
            Assert.Equal(total, frame.FirstAudioSample);
            total += frame.AudioSampleCount;
            Assert.Equal((long)(i + 1) * PowerPointVideoPlan.SampleRate / 29, total);
        }
        Assert.Equal(timeline.SampleCount, total);
        Assert.InRange(Math.Abs(timeline.EncodedDuration.TotalSeconds * PowerPointVideoPlan.SampleRate - total), 0d, 1d);
        Assert.Throws<ArgumentOutOfRangeException>(() => PowerPointSdk.PrepareVideo(session, new(FramesPerSecond: 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => PowerPointSdk.PrepareVideo(session, new(9999, 9999)));
    }

    private static int Pixel(FixedRasterSurface surface, int x, int y)
    {
        var pixel = surface.Pixels.Slice((y * 320 + x) * 4, 4);
        Assert.Equal(255, pixel[3]);
        return pixel[0] << 16 | pixel[1] << 8 | pixel[2];
    }

    [Fact]
    public async Task AllDirectionsAndFadeEndpointsCanBeRenderedInAnyOrder()
    {
        foreach (var kind in Enum.GetValues<SlideTransitionKind>().Except([SlideTransitionKind.Cut]))
        foreach (var direction in kind is SlideTransitionKind.Push or SlideTransitionKind.Wipe
            ? Enum.GetValues<SlideTransitionDirection>() : [SlideTransitionDirection.Left])
        {
            var a = Blank("#FF0000");
            var b = Blank("#0000FF") with { Transition = new(kind, 500, direction) };
            await using var session = PowerPointSdk.FromDocument(Deck(a, b));
            var plan = PowerPointSdk.PrepareVideo(session, new(320, 180, 20, 500));
            using var painter = new PowerPointVideoPlan.FramePainter(plan, default);
            Assert.Equal(0x0000ff, Pixel(painter.Paint(plan.GetFrame(20)), 10, 12));
            var mid = painter.Paint(plan.GetFrame(15));
            int near = Pixel(mid, 10, 12), far = Pixel(mid, 300, 160);
            if (kind is SlideTransitionKind.Push or SlideTransitionKind.Wipe)
            {
                bool reverse = direction is SlideTransitionDirection.Right or SlideTransitionDirection.Down;
                Assert.Equal(reverse ? 0x0000ff : 0xff0000, near);
                Assert.Equal(reverse ? 0xff0000 : 0x0000ff, far);
            }
            else if (kind == SlideTransitionKind.FadeThroughBlack)
                Assert.Equal(0, near);
            else
            {
                Assert.InRange(near >> 16, 127, 128);
                Assert.InRange(near & 255, 127, 128);
            }
            Assert.Equal(0xff0000, Pixel(painter.Paint(plan.GetFrame(10)), 10, 12));
            Assert.Equal(near, Pixel(painter.Paint(plan.GetFrame(15)), 10, 12));
        }
    }

    [Fact]
    public async Task RetainsAnimationOpacityAndMorphGeometryAtMidpoints()
    {
        var square = Square("#FF0000") with { Bounds = new(0, 45, 80, 90), MorphKey = "Tile" };
        var a = Blank() with
        {
            Objects = [square],
            Animations = [new(Guid.NewGuid(), square.Id, SlideAnimationKind.FadeIn, SlideAnimationTrigger.WithPrevious, 400)]
        };
        var b = Blank() with
        {
            Objects = [square with { Id = Guid.NewGuid(), Bounds = new(240, 45, 80, 90) }],
            Transition = new(SlideTransitionKind.Morph, 400)
        };
        await using var session = PowerPointSdk.FromDocument(Deck(a, b));
        var plan = PowerPointSdk.PrepareVideo(session, new(320, 180, 10, 100));
        using var painter = new PowerPointVideoPlan.FramePainter(plan, default);
        Assert.Equal(0xffffff, Pixel(painter.Paint(plan.GetFrame(0)), 40, 90));
        Assert.InRange(Pixel(painter.Paint(plan.GetFrame(2)), 40, 90) & 255, 127, 128);
        Assert.Equal(0xff0000, Pixel(painter.Paint(plan.GetFrame(4)), 40, 90));
        var middle = painter.Paint(plan.GetFrame(7));
        Assert.Equal(0xffffff, Pixel(middle, 40, 90));
        Assert.Equal(0xff0000, Pixel(middle, 160, 90));
        Assert.Equal(0xffffff, Pixel(middle, 280, 90));
        Assert.Equal(0xff0000, Pixel(painter.Paint(plan.GetFrame(9)), 280, 90));
    }

    [Fact]
    public async Task ParagraphAndSeriesBuildsPreserveLayoutWhileHidden()
    {
        var text = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(0, 0, 140, 165), "First\nNext", PointSize: 20);
        var chart = new SlideObject(Guid.NewGuid(), SlideObjectKind.Chart, new(140, 0, 180, 180))
        {
            Chart = new(WorksheetChartKind.Column, "Totals", ["A", "B"], [new("Count", [5, 9], "#E52530")], false)
        };
        var slide = Blank() with
        {
            Objects = [text, chart],
            Animations =
            [
                new(Guid.NewGuid(), text.Id, SlideAnimationKind.FadeIn, SlideAnimationTrigger.WithPrevious, 200)
                    { Part = new(SlideAnimationPartKind.Paragraph, 1) },
                new(Guid.NewGuid(), chart.Id, SlideAnimationKind.FadeIn, SlideAnimationTrigger.WithPrevious, 200)
                    { Part = new(SlideAnimationPartKind.ChartSeries) }
            ]
        };
        await using var session = PowerPointSdk.FromDocument(Deck(slide));
        var plan = PowerPointSdk.PrepareVideo(session, new(320, 180, 10, 200));
        using var painter = new PowerPointVideoPlan.FramePainter(plan, default);
        var before = painter.Paint(plan.GetFrame(0)).Pixels.ToArray();
        var during = painter.Paint(plan.GetFrame(1)).Pixels.ToArray();
        var after = painter.Paint(plan.GetFrame(2)).Pixels.ToArray();
        foreach (var area in new[] { (0, 140), (140, 320) })
        {
            long Ink(byte[] pixels)
            {
                long total = 0;
                for (int y = 0; y < 180; y++)
                for (int x = area.Item1; x < area.Item2; x++)
                    total += 255 - pixels[(y * 320 + x) * 4 + 1];
                return total;
            }
            Assert.True(Ink(before) > 0);
            Assert.InRange(Ink(during), Ink(before) + 1, Ink(after) - 1);
        }
    }

    private static SlideObject Media(SlideMedia media) =>
        new(Guid.NewGuid(), SlideObjectKind.Media, new(0, 0, 320, 180), AlternateText: media.Name) { Media = media };

    private static short AudioAt(ReadOnlyMemory<byte> samples, int index, int channel = 0) =>
        BinaryPrimitives.ReadInt16LittleEndian(samples.Span[(index * 4 + channel * 2)..]);

    private static SlideMediaAsset Impulse()
    {
        var samples = new byte[192 * 2];
        BinaryPrimitives.WriteInt16LittleEndian(samples.AsSpan(48 * 2), 24000);
        BinaryPrimitives.WriteInt16LittleEndian(samples.AsSpan(49 * 2), -8000);
        var wave = PcmWave.FromPcm16(24000, 1, samples);
        return SlideMediaAsset.Read(wave.WaveBytes.AsSpan(), "impulse.wav");
    }

    [Fact]
    public async Task StereoMixResamplesLoopsClampsAndTrimsInsideOneVideoFrame()
    {
        var asset = Impulse();
        var voice = new SlideMedia(SlideMediaKind.Audio, "A", asset.Id, TrimStartMilliseconds: 2,
            TrimEndMilliseconds: 2, Volume: .5, Loop: true);
        var first = Blank() with { Transition = new(AdvanceAfterMilliseconds: 7) };
        var last = Blank() with
        {
            Objects = [Media(voice), Media(voice with { Volume = 1 })],
            Transition = new(SlideTransitionKind.Fade, 3, AdvanceAfterMilliseconds: 10)
        };
        var doc = Deck(first, last);
        await using var session = PowerPointSdk.FromDocument(doc with { MediaAssets = doc.MediaAssets.Add(asset.Id, asset) });
        var plan = PowerPointSdk.PrepareVideo(session, new(96, 72, 29));
        Assert.Equal(1, plan.FrameCount);
        var sample = await plan.RenderFrameAsync(0);
        var pcm = sample.StereoPcm16;
        Assert.Equal(plan.SampleCount * 4, pcm.Length);
        Assert.Equal(0, AudioAt(pcm, 479));
        Assert.Equal(short.MaxValue, AudioAt(pcm, 480));
        Assert.Equal(12000, AudioAt(pcm, 481));
        Assert.Equal(-12000, AudioAt(pcm, 482, 1));
        Assert.Equal(short.MaxValue, AudioAt(pcm, 672));
        Assert.Equal(short.MaxValue, AudioAt(pcm, 864));
        Assert.All(pcm[3840..].ToArray(), value => Assert.Equal(0, value));
        using var output = new MemoryStream();
        var receipt = await plan.ExportAsync(output);
        var bytes = output.ToArray();
        Assert.Equal(receipt.Length, bytes.Length);
        Assert.Equal(receipt.AudioSampleFrames, plan.SampleCount);
        Assert.Equal(plan.EncodedDuration, receipt.Duration);
        Assert.Empty(receipt.Warnings);
        int chunk = bytes.AsSpan().IndexOf("01wb"u8);
        Assert.True(chunk > 0);
        Assert.Equal(pcm.Length, Int(bytes, chunk + 4));
        Assert.True(pcm.Span.SequenceEqual(bytes.AsSpan(chunk + 8, pcm.Length)));
    }

    [Fact]
    public async Task MediaLinksAreNeverFetchedAndFallbackIsExplicit()
    {
        var link = Media(new(SlideMediaKind.Video, "linked", LinkedSource: "https://example.invalid/private.mp4"));
        await using var session = PowerPointSdk.FromDocument(Deck(Blank() with { Objects = [link] }));
        var options = new PowerPointVideoOptions(160, 90, 15, 200, IncludeAudio: false);
        using var output = new MemoryStream();
        var strict = PowerPointSdk.PrepareVideo(session, options);
        await Assert.ThrowsAsync<InvalidDataException>(() => strict.ExportAsync(output, (_, _, _) => throw new Exception("link")));
        Assert.Equal(0, output.Length);
        var poster = PowerPointSdk.PrepareVideo(session, options with { UsePostersForMissingMedia = true });
        var receipt = await poster.ExportAsync(output, (_, _, _) => throw new Exception("link"));
        Assert.Contains("linked", Assert.Single(receipt.Warnings));
        Assert.Equal(0, receipt.AudioSampleFrames);
        Assert.Equal(-1, output.ToArray().AsSpan().IndexOf("auds"u8));
        long length = output.Length;
        await Assert.ThrowsAsync<ArgumentException>(() => strict.ExportAsync(output));
        Assert.Equal(length, output.Length);
    }

    private sealed class SampleSource(bool fault = false) : IPowerPointMediaSource
    {
        public TimeSpan Duration => TimeSpan.FromMilliseconds(500);
        public int Width => 8;
        public int Height => 4;
        public int SampleRate => 48000;
        public int Channels => 2;
        public List<TimeSpan> Times { get; } = [];
        public bool Disposed { get; private set; }

        public void ReadVideoFrame(TimeSpan time, Span<byte> rgba, CancellationToken token)
        {
            Assert.False(Disposed);
            Times.Add(time);
            for (int i = 0; i < rgba.Length; i += 4)
            {
                rgba[i] = (byte)(time.TotalMilliseconds / 2);
                rgba[i + 3] = 255;
            }
        }

        public int ReadAudio(long firstFrame, Span<short> samples, CancellationToken token)
        {
            Assert.False(Disposed);
            if (fault && firstFrame > 0) throw new InvalidDataException("Audio decode failed.");
            for (int i = 0; i < samples.Length; i += 2)
            {
                samples[i] = (short)(firstFrame + i / 2);
                samples[i + 1] = (short)-samples[i];
            }
            return samples.Length / 2;
        }

        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task EmbeddedVideoAndAudioShareTrimAndLoopClockOnExportAndOnSeek()
    {
        var asset = SlideMediaAsset.Read(Convert.FromHexString("000000186674797069736F6D00000000"), "clip.mp4");
        var video = Media(new(SlideMediaKind.Video, "clip", asset.Id, TrimStartMilliseconds: 100, TrimEndMilliseconds: 100, Loop: true));
        var doc = Deck(Blank() with { Objects = [video] });
        await using var session = PowerPointSdk.FromDocument(doc with { MediaAssets = doc.MediaAssets.Add(asset.Id, asset) });
        var plan = PowerPointSdk.PrepareVideo(session, new(160, 90, 10, 500));
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => plan.ExportAsync(output));
        var source = new SampleSource();
        var receipt = await plan.ExportAsync(output, (item, audio, _) =>
        {
            Assert.Equal(asset.Id, item.Id);
            Assert.True(audio);
            return source;
        });
        Assert.Equal(5, receipt.FrameCount);
        Assert.Equal(new double[] { 100, 200, 300, 100, 200 }, source.Times.Select(time => time.TotalMilliseconds));
        Assert.True(source.Disposed);
        var seek = new SampleSource();
        var frame = await plan.RenderFrameAsync(4, (_, _, _) => seek);
        Assert.Equal(200, Assert.Single(seek.Times).TotalMilliseconds);
        Assert.Equal(9600, AudioAt(frame.StereoPcm16, 0));
        Assert.Equal(-9600, AudioAt(frame.StereoPcm16, 0, 1));
        Assert.True(seek.Disposed);
        var file = output.ToArray();
        int index = file.AsSpan().IndexOf("idx1"u8), movi = file.AsSpan().IndexOf("movi"u8);
        int at = movi + Int(file, index + 16 + 32 * 4);
        Assert.True(frame.Jpeg.Span.SequenceEqual(file.AsSpan(at + 8, Int(file, at + 4))));
    }

    private sealed class CancelExport(CancellationTokenSource cancellation) : IProgress<PowerPointVideoProgress>
    {
        public void Report(PowerPointVideoProgress value)
        {
            Assert.True(value.WrittenBytes > 0);
            cancellation.Cancel();
        }
    }

    [Fact]
    public async Task CancellationAndSizeLimitKeepDestinationUnchangedWithoutLeftovers()
    {
        var folder = Directory.CreateTempSubdirectory("works-video-");
        string path = Path.Combine(folder.FullName, "clip.avi");
        try
        {
            await File.WriteAllBytesAsync(path, [3, 2, 1]);
            await using var session = PowerPointSdk.FromDocument(Deck(Blank("#CBB6F9")));
            var options = new PowerPointVideoOptions(160, 90, 10, 500, IncludeAudio: false);
            var plan = PowerPointSdk.PrepareVideo(session, options);
            using var cancellation = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                plan.ExportAsync(path, true, progress: new CancelExport(cancellation), cancellationToken: cancellation.Token));
            Assert.Equal(new byte[] { 3, 2, 1 }, await File.ReadAllBytesAsync(path));
            Assert.Single(folder.EnumerateFiles());
            var small = PowerPointSdk.PrepareVideo(session, options with { MaximumBytes = 1500 });
            await Assert.ThrowsAsync<InvalidDataException>(() => small.ExportAsync(path, true));
            Assert.Equal(new byte[] { 3, 2, 1 }, await File.ReadAllBytesAsync(path));
            Assert.Single(folder.EnumerateFiles());
            await Assert.ThrowsAsync<IOException>(() => plan.ExportAsync(path));
            var receipt = await plan.ExportAsync(path, true);
            Assert.Equal(receipt.Length, new FileInfo(path).Length);
            Assert.Equal(path, Assert.Single(folder.EnumerateFiles()).FullName);
        }
        finally
        {
            File.Delete(path);
            folder.Delete();
        }
    }

    private sealed class SimulatedTime : TimeProvider
    {
        public long Timestamp { get; set; }
        public override long GetTimestamp() => Timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public void Advance(int milliseconds) => Timestamp += milliseconds * TimeSpan.TicksPerMillisecond;
    }

    [Fact]
    public async Task MonotonicPlaybackCanSkipRefreshesPauseAndSeekWithoutAudioDrift()
    {
        var shape = Square();
        var initial = Blank() with
        {
            Objects = [shape],
            Animations = [new(Guid.NewGuid(), shape.Id, SlideAnimationKind.FadeIn, SlideAnimationTrigger.WithPrevious, 500)
                { Easing = new(.25, .25) }]
        };
        var end = Blank() with { Transition = new(SlideTransitionKind.Push, 500) };
        await using var session = PowerPointSdk.FromDocument(Deck(initial, end));
        var plan = PowerPointSdk.PrepareVideo(session, new(160, 90, 29, 1500));
        var time = new SimulatedTime();
        var clock = new PowerPointVideoClock(plan, time);
        clock.Play();
        time.Advance(2201);
        var late = clock.Sample();
        Assert.Equal(1, late.Frame.Segment);
        Assert.InRange(late.Frame.TransitionProgress, .30, .41);
        Assert.Equal(2201 * 48, late.AudioSampleFrame);
        clock.Pause();
        time.Advance(34000);
        Assert.Equal(late.Position, clock.Sample().Position);
        clock.Seek(plan.GetFrame(6).Time);
        var paused = clock.Sample();
        Assert.False(paused.Playing);
        Assert.Equal(6, paused.Frame.Index);
        Assert.Equal(paused.Frame.FirstAudioSample, paused.AudioSampleFrame);
        Assert.InRange(paused.Frame.Animation.Opacities[shape.Id], .37, .40);
        clock.Play();
        clock.Seek(TimeSpan.FromSeconds(1));
        time.Advance(70);
        Assert.Equal(1070 * 48, clock.Sample().AudioSampleFrame);
        time.Advance(5500);
        var last = clock.Sample();
        Assert.True(last.Ended);
        Assert.False(last.Playing);
        Assert.Equal(plan.FrameCount - 1, last.Frame.Index);
        Assert.Equal(plan.SampleCount, last.AudioSampleFrame);
        clock.Play();
        Assert.Equal(0, clock.Sample().Frame.Index);
        Assert.Throws<ArgumentOutOfRangeException>(() => clock.Seek(TimeSpan.FromTicks(-1)));
    }

    [Fact]
    public async Task FaultingAudioCanBeMutedWithoutContaminatingAnotherTrack()
    {
        var movie = SlideMediaAsset.Read(Convert.FromHexString("000000186674797069736F6D00000000"), "clip.mp4");
        var wav = Impulse();
        var clip = Media(new(SlideMediaKind.Video, "bad sound", movie.Id));
        var sound = Media(new(SlideMediaKind.Audio, "impulse", wav.Id, TrimStartMilliseconds: 2));
        var doc = Deck(Blank() with { Objects = [clip, sound] });
        await using var session = PowerPointSdk.FromDocument(doc with
        {
            MediaAssets = doc.MediaAssets.Add(movie.Id, movie).Add(wav.Id, wav)
        });
        var options = new PowerPointVideoOptions(160, 90, 10, 100);
        var strict = PowerPointSdk.PrepareVideo(session, options);
        await Assert.ThrowsAsync<InvalidDataException>(() => strict.RenderFrameAsync(0, (_, _, _) => new SampleSource(true)));
        var plan = PowerPointSdk.PrepareVideo(session, options with { UsePostersForMissingMedia = true });
        var fallback = new SampleSource(true);
        var frame = await plan.RenderFrameAsync(0, (_, _, _) => fallback);
        Assert.True(fallback.Disposed);
        Assert.Contains("bad sound", Assert.Single(frame.Warnings));
        Assert.Equal(24000, AudioAt(frame.StereoPcm16, 0));
        Assert.Equal(-8000, AudioAt(frame.StereoPcm16, 2));
        Assert.Equal(0, AudioAt(frame.StereoPcm16, 200));
    }

    [Fact]
    public void ClassicAviPadsChunksIndexesKeyframesAndRejectsRaggedAudio()
    {
        using var stream = new MemoryStream();
        using var mux = new MotionJpegAvi(stream, 96, 72, 2, 24, 48000, 50000);
        byte[] odd = [255, 216, 0, 255, 217];
        Assert.Throws<InvalidDataException>(() => mux.WriteFrame(odd, new byte[7999]));
        mux.WriteFrame(odd, new byte[8000]);
        mux.WriteFrame(odd, new byte[8000]);
        long count = mux.Complete(default);
        var bytes = stream.ToArray();
        Assert.Equal(bytes.Length, count);
        Assert.Equal(count - 8, Int(bytes, 4));
        int movi = bytes.AsSpan().IndexOf("movi"u8);
        int index = bytes.AsSpan().IndexOf("idx1"u8);
        Assert.Equal(64, Int(bytes, index + 4));
        Assert.Equal(4, Int(bytes, index + 16));
        for (int i = 0; i < 4; i++)
        {
            int entry = index + 8 + i * 16;
            int chunk = movi + Int(bytes, entry + 8);
            Assert.Equal(0, chunk % 2);
            Assert.Equal(Int(bytes, entry), Int(bytes, chunk));
            Assert.Equal(Int(bytes, entry + 12), Int(bytes, chunk + 4));
        }
    }
}
