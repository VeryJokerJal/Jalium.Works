using System.Collections.Immutable;
using System.Diagnostics;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.PowerPoint;

public sealed record PowerPointVideoProgress(int CompletedFrames, int TotalFrames, int SlideNumber, long WrittenBytes);
public sealed record PowerPointVideoReceipt(long Revision, int FrameCount, long AudioSampleFrames,
    TimeSpan Duration, long Length, ImmutableArray<string> Warnings);
public sealed record PowerPointVideoSample(PowerPointVideoFrame Frame, ReadOnlyMemory<byte> Jpeg,
    ReadOnlyMemory<byte> StereoPcm16, ImmutableArray<string> Warnings);

public sealed partial class PowerPointVideoPlan
{
    /// <summary>Sample a single frame and its stereo PCM interval without replaying the preceding slides.</summary>
    public Task<PowerPointVideoSample> RenderFrameAsync(int index, PowerPointMediaDecoder? decoder = null,
        CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        var frame = GetFrame(index);
        using var tracks = new MediaTracks(this, decoder, cancellationToken);
        tracks.Begin(frame.Segment);
        using var painter = new FramePainter(this, cancellationToken, tracks.Image);
        var jpeg = Paint(painter, frame);
        byte[] pcm = Options.IncludeAudio ? new byte[frame.AudioSampleCount * 4] : [];
        if (pcm.Length != 0) tracks.Audio(frame, pcm);
        cancellationToken.ThrowIfCancellationRequested();
        return new PowerPointVideoSample(frame, jpeg, pcm, tracks.Warnings);
    }, cancellationToken);

    internal Task<PowerPointVideoSample> RenderPreviewAsync(int index, PowerPointMediaDecoder decoder, CancellationToken token) =>
        Task.Run(() =>
        {
            var frame = GetFrame(index);
            using var tracks = new MediaTracks(this, (asset, _, ct) => decoder(asset, false, ct), token);
            using var painter = new FramePainter(this, token, tracks.Image, preview: true);
            var jpeg = Paint(painter, frame);
            return new PowerPointVideoSample(frame, jpeg, default, tracks.Warnings);
        }, token);

    internal Task PlayPreviewAsync(int first, PowerPointMediaDecoder decoder,
        Func<PowerPointVideoFrame, byte[]?, string, Task> present, CancellationToken token) => Task.Run(async () =>
    {
        using var tracks = new MediaTracks(this, (asset, _, ct) => decoder(asset, false, ct), token, preview: true);
        using var painter = new FramePainter(this, token, tracks.Image, preview: true);
        var clock = new PowerPointVideoClock(this);
        clock.Seek(GetFrame(first).Time);
        PowerPointVideoFrame? prior = null;
        clock.Play();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var now = clock.Sample();
            var frame = now.Frame;
            if (frame.Index != prior?.Index)
            {
                tracks.Begin(frame.Segment);
                byte[]? jpeg = NeedsPicture(prior, frame, tracks) ? Paint(painter, frame) : null;
                await present(frame, jpeg, tracks.Warnings.FirstOrDefault() ?? "").ConfigureAwait(false);
                prior = frame;
            }
            if (now.Ended) break;
            var remaining = TimeAt(frame.Index + 1) - clock.Sample().Position;
            if (remaining > TimeSpan.Zero)
                await Task.Delay(remaining, token).ConfigureAwait(false);
        }
    }, token);

    private static bool NeedsPicture(PowerPointVideoFrame? prior, PowerPointVideoFrame frame, MediaTracks tracks) =>
        prior is null || prior.Segment != frame.Segment || frame.TransitionProgress < 1 ||
        prior.TransitionProgress < 1 || tracks.Moving(frame.Segment) || !SameAppearance(prior.Animation, frame.Animation);

    /// <summary>Write an AVI into a new, empty, seekable stream without closing it.</summary>
    public Task<PowerPointVideoReceipt> ExportAsync(Stream destination, PowerPointMediaDecoder? decoder = null,
        IProgress<PowerPointVideoProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanSeek || !destination.CanWrite || destination.Position != 0 || destination.Length != 0)
            throw new ArgumentException("请选择一个空的、可写入和定位的流。", nameof(destination));
        return Task.Run(() =>
        {
            try { return Export(destination, decoder, progress, cancellationToken); }
            catch
            {
                try { destination.SetLength(0); destination.Position = 0; }
                catch (Exception error) when (error is IOException or NotSupportedException or ObjectDisposedException) { }
                throw;
            }
        }, cancellationToken);
    }

    /// <summary>Stage an AVI beside its destination. Only publish after the index is written successfully.</summary>
    public Task<PowerPointVideoReceipt> ExportAsync(string destination, bool overwrite = false,
        PowerPointMediaDecoder? decoder = null, IProgress<PowerPointVideoProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        if (!string.Equals(Path.GetExtension(destination), ".avi", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择扩展名为 .avi 的文件。", nameof(destination));
        if (!overwrite && File.Exists(destination)) throw new IOException("目标文件已存在。");
        return AtomicFile.WriteAsync(destination, overwrite, (stream, token) => ExportAsync(stream, decoder, progress, token),
            cancellationToken);
    }

    private PowerPointVideoReceipt Export(Stream output, PowerPointMediaDecoder? decoder,
        IProgress<PowerPointVideoProgress>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var writer = new MotionJpegAvi(output, Options.Width, Options.Height, FrameCount, Options.FramesPerSecond,
            Options.IncludeAudio ? SampleRate : 0, Options.MaximumBytes);
        using var tracks = new MediaTracks(this, decoder, token);
        using var painter = new FramePainter(this, token, tracks.Image);
        PowerPointVideoFrame? prior = null;
        byte[]? jpeg = null;
        byte[] samples = Options.IncludeAudio ? new byte[((SampleRate + Options.FramesPerSecond - 1) / Options.FramesPerSecond) * 4] : [];
        long updated = Stopwatch.GetTimestamp();
        for (int i = 0; i < FrameCount; i++)
        {
            token.ThrowIfCancellationRequested();
            var frame = GetFrame(i);
            tracks.Begin(frame.Segment);
            if (jpeg is null || NeedsPicture(prior, frame, tracks))
                jpeg = Paint(painter, frame);
            var pcm = samples.AsSpan(0, Options.IncludeAudio ? frame.AudioSampleCount * 4 : 0);
            if (!pcm.IsEmpty) tracks.Audio(frame, pcm);
            writer.WriteFrame(jpeg, pcm);
            prior = frame;
            if (progress is not null && (i == 0 || i == FrameCount - 1 || Stopwatch.GetElapsedTime(updated).TotalMilliseconds >= 100))
            {
                updated = Stopwatch.GetTimestamp();
                progress.Report(new(i + 1, FrameCount, Segments[frame.Segment].SlideNumber, output.Position));
            }
        }
        token.ThrowIfCancellationRequested();
        long length = writer.Complete(token);
        return new(Revision, FrameCount, Options.IncludeAudio ? SampleCount : 0, EncodedDuration, length, tracks.Warnings);
    }

    private byte[] Paint(FramePainter painter, PowerPointVideoFrame frame)
    {
        try { return painter.Jpeg(frame); }
        catch (ManagedWordFontUnavailableException error)
        {
            throw new InvalidDataException($"无法绘制第 {Segments[frame.Segment].SlideNumber} 页，请检查字体和图形复杂度。", error);
        }
    }

    private static bool SameAppearance(SlideAnimationFrame a, SlideAnimationFrame b) =>
        Same(a.Opacities, b.Opacities) && Same(a.Transforms, b.Transforms) &&
        a.Parts.Count == b.Parts.Count && a.Parts.All(pair =>
            b.Parts.TryGetValue(pair.Key, out var other) && Same(pair.Value, other));

    private static bool Same<TKey, TValue>(ImmutableDictionary<TKey, TValue> a, ImmutableDictionary<TKey, TValue> b)
        where TKey : notnull where TValue : struct, IEquatable<TValue> =>
        a == b || a.Count == b.Count && a.All(pair => b.TryGetValue(pair.Key, out var value) && pair.Value.Equals(value));
}
