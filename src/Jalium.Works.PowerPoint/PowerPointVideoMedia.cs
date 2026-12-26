using System.Buffers.Binary;
using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

/// <summary>Opens one embedded clip. The exporter owns the returned source. It never opens document links.</summary>
public delegate IPowerPointMediaSource PowerPointMediaDecoder(SlideMediaAsset asset, bool includeAudio,
    CancellationToken cancellationToken);

/// <summary>Random access to one embedded clip. Calls on the same source are serialized.</summary>
public interface IPowerPointMediaSource : IDisposable
{
    TimeSpan Duration { get; }
    int Width { get; }
    int Height { get; }
    int SampleRate { get; }
    /// <summary>One for mono, two for stereo or zero when there is no audio.</summary>
    int Channels { get; }
    /// <summary>Write tightly packed, top-down RGBA8 pixels for the indicated source instant.</summary>
    void ReadVideoFrame(TimeSpan time, Span<byte> rgba, CancellationToken cancellationToken);
    /// <summary>Write interleaved PCM16 from the requested source sample frame. Return frames read, zero at EOF.</summary>
    int ReadAudio(long firstFrame, Span<short> samples, CancellationToken cancellationToken);
}

public sealed partial class PowerPointVideoPlan
{
    private sealed class WaveSource(PcmWave wave) : IPowerPointMediaSource
    {
        public TimeSpan Duration => wave.Duration;
        public int Width => 0;
        public int Height => 0;
        public int SampleRate => wave.SampleRate;
        public int Channels => wave.Channels;
        public void ReadVideoFrame(TimeSpan time, Span<byte> rgba, CancellationToken token) => throw new NotSupportedException();
        public int ReadAudio(long firstFrame, Span<short> samples, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (firstFrame >= wave.FrameCount) return 0;
            int count = Math.Min(wave.FrameCount - (int)firstFrame, samples.Length / Channels);
            var source = wave.Samples.Span.Slice((int)firstFrame * 2 * Channels);
            for (int i = 0; i < count * Channels; i++)
                samples[i] = BinaryPrimitives.ReadInt16LittleEndian(source[(i * 2)..]);
            return count;
        }
        public void Dispose() { }
    }

    private sealed class MediaSource(IPowerPointMediaSource reader, CancellationToken token) : IDisposable
    {
        private readonly short[] _buffer = new short[8192];
        private long _start;
        private int _count;
        private long _end = long.MaxValue;
        private DecodedRaster? _video;
        public IPowerPointMediaSource Reader => reader;

        internal DecodedRaster Image(TimeSpan time)
        {
            _video ??= new(reader.Width, reader.Height, new byte[checked(reader.Width * reader.Height * 4)], true);
            reader.ReadVideoFrame(time, _video.Pixels, token);
            return _video;
        }

        internal (short Left, short Right) Sample(long frame)
        {
            if (frame >= _end) return default;
            if (frame < _start || frame >= _start + _count)
            {
                token.ThrowIfCancellationRequested();
                _start = frame;
                _count = reader.ReadAudio(frame, _buffer, token);
                if (_count < 0 || _count > _buffer.Length / reader.Channels)
                    throw new InvalidDataException("音频解码器返回的采样帧数无效。");
                if (_count == 0)
                {
                    _end = frame;
                    return default;
                }
            }
            int index = (int)(frame - _start) * reader.Channels;
            return (_buffer[index], _buffer[index + reader.Channels - 1]);
        }

        public void Dispose() => reader.Dispose();
    }

    private sealed record Clip(SlideMedia Media, MediaSource Source, long FirstTick, long LengthTicks)
    {
        internal static Clip Create(SlideMedia media, MediaSource source)
        {
            long start = TimeSpan.FromMilliseconds(media.TrimStartMilliseconds).Ticks;
            long length = source.Reader.Duration.Ticks - start - TimeSpan.FromMilliseconds(media.TrimEndMilliseconds).Ticks;
            if (length <= 0) throw new InvalidDataException("媒体裁剪后没有可播放的内容。");
            return new(media, source, start, length);
        }

        internal DecodedRaster Image(TimeSpan elapsed)
        {
            long at = Media.Loop ? elapsed.Ticks % LengthTicks : Math.Min(elapsed.Ticks, LengthTicks - 1);
            return Source.Image(TimeSpan.FromTicks(FirstTick + at));
        }

        internal void Mix(Span<double> output, long elapsed, CancellationToken token)
        {
            int rate = Source.Reader.SampleRate;
            if (Source.Reader.Channels == 0 || Media.Volume == 0) return;
            // Use an absolute rational clock for every sample, including the first sample after a seek.
            long duration = checked(LengthTicks * SampleRate);
            long start = checked(FirstTick * SampleRate);
            double toFrame = (double)rate / (TimeSpan.TicksPerSecond * (long)SampleRate);
            long lastFrame = (long)Math.Ceiling((start + duration) * toFrame) - 1;
            for (int i = 0; i < output.Length; i += 2, elapsed++)
            {
                if ((i & 0x7ff) == 0) token.ThrowIfCancellationRequested();
                long position = elapsed * TimeSpan.TicksPerSecond;
                if (position >= duration)
                {
                    if (!Media.Loop) return;
                    position %= duration;
                }
                double frame = (start + position) * toFrame;
                long index = Math.Min((long)frame, lastFrame);
                var a = Source.Sample(index);
                double fraction = frame - index;
                var b = fraction > 0 && index < lastFrame ? Source.Sample(index + 1) : a;
                output[i] += (a.Left + (b.Left - a.Left) * fraction) * Media.Volume;
                output[i + 1] += (a.Right + (b.Right - a.Right) * fraction) * Media.Volume;
            }
        }
    }

    internal sealed class MediaTracks : IDisposable
    {
        private const int SamplesPerMillisecond = SampleRate / 1000;
        private readonly PowerPointVideoPlan _plan;
        private readonly PowerPointMediaDecoder? _decoder;
        private readonly CancellationToken _token;
        private readonly Dictionary<Guid, MediaSource> _sources = [];
        private readonly Dictionary<SlideMedia, Clip?> _clips = [];
        private readonly HashSet<string> _warnings = [];
        private readonly Dictionary<int, SlideMedia[]> _pages = [];
        private readonly double[] _mix;
        private double[]? _trackMix;
        private readonly bool _preview;
        private int _segment = -1;
        private long _pixels;

        internal MediaTracks(PowerPointVideoPlan plan, PowerPointMediaDecoder? decoder, CancellationToken token, bool preview = false)
        {
            _preview = preview;
            _plan = plan;
            _decoder = decoder;
            _token = token;
            _mix = new double[2 * ((SampleRate + plan.Options.FramesPerSecond - 1) / plan.Options.FramesPerSecond)];
        }

        internal ImmutableArray<string> Warnings => [.. _warnings.Order(StringComparer.Ordinal)];
        internal bool Moving(int segment) => Page(segment).Any(media => media.Kind == SlideMediaKind.Video);

        internal void Begin(int segment)
        {
            if (_segment == segment) return;
            Clear();
            _segment = segment;
            foreach (var media in Page(segment)) Get(media);
        }

        private SlideMedia[] Page(int segment)
        {
            int number = _plan.Segments[segment].SlideNumber;
            if (!_pages.TryGetValue(number, out var clips))
            {
                var slide = _plan._deck.Slides[number - 1];
                clips = [.. slide.DrawingObjects.Where(item => item.Media is not null &&
                    (item.Media.Kind == SlideMediaKind.Video || !_preview && _plan.Options.IncludeAudio && item.Media.Volume > 0))
                    .Select(item => item.Media!)];
                if (clips.Length > 128) throw new InvalidDataException("单页同时播放的媒体不能超过 128 个。");
                _pages.Add(number, clips);
            }
            return clips;
        }

        private Clip? Get(SlideMedia media)
        {
            if (_clips.TryGetValue(media, out var clip)) return clip;
            try
            {
                _token.ThrowIfCancellationRequested();
                if (media.EmbeddedAssetId is not { } id)
                    throw new NotSupportedException("请先嵌入媒体。视频导出不会读取本地或网络链接。");
                if (!_sources.TryGetValue(id, out var source))
                {
                    var asset = _plan._deck.MediaAssets[id];
                    IPowerPointMediaSource reader;
                    if (asset.Format == SlideMediaFormat.Wave)
                    {
                        try { reader = new WaveSource(PcmWave.ReadFile(asset.Bytes, SlideMediaAsset.MaximumFileBytes)); }
                        catch (NotSupportedException) when (_decoder is not null)
                        {
                            reader = _decoder(asset, _plan.Options.IncludeAudio, _token);
                        }
                    }
                    else reader = _decoder?.Invoke(asset, _plan.Options.IncludeAudio, _token) ??
                        throw new NotSupportedException($"需要可读取 {asset.Format} 的媒体解码器。");
                    try
                    {
                        if (reader.Duration <= TimeSpan.Zero || reader.Duration > TimeSpan.FromDays(1) ||
                            reader.Channels is < 0 or > 2 ||
                            reader.Channels > 0 && (reader.SampleRate is < 8000 or > 192000) ||
                            media.Kind == SlideMediaKind.Audio && reader.Channels == 0 ||
                            media.Kind == SlideMediaKind.Video && (reader.Width is < 1 or > 8192 || reader.Height is < 1 or > 8192 ||
                                reader.Width * reader.Height > 3840 * 2160 || _pixels + reader.Width * reader.Height > 16_777_216))
                            throw new InvalidDataException("媒体时长、画面尺寸或音频格式超出导出范围。");
                        if (media.Kind == SlideMediaKind.Video) _pixels += reader.Width * reader.Height;
                        source = new(reader, _token);
                        _sources.Add(id, source);
                    }
                    catch { reader.Dispose(); throw; }
                }
                clip = Clip.Create(media, source);
            }
            catch (Exception error) when (error is InvalidDataException or IOException or NotSupportedException)
            {
                Missing(media, error);
                clip = null;
            }
            _clips.Add(media, clip);
            return clip;
        }

        private void Missing(SlideMedia media, Exception error)
        {
            _token.ThrowIfCancellationRequested();
            if (!_plan.Options.UsePostersForMissingMedia)
                throw new InvalidDataException($"无法导出「{media.Name}」。{error.Message}", error);
            _warnings.Add($"「{media.Name}」保留封面并静音。{error.Message}");
        }

        internal DecodedRaster? Image(SlideObject item, TimeSpan local)
        {
            if (item.Media is not { } media || Get(media) is not { } clip) return null;
            try { return clip.Image(local); }
            catch (Exception error) when (error is InvalidDataException or IOException or NotSupportedException)
            {
                Missing(media, error);
                _clips[media] = null;
                return null;
            }
        }

        internal void Audio(PowerPointVideoFrame frame, Span<byte> pcm)
        {
            if (pcm.Length != frame.AudioSampleCount * 4) throw new ArgumentException(nameof(pcm));
            var mixed = _mix.AsSpan(0, frame.AudioSampleCount * 2);
            mixed.Clear();
            long first = frame.FirstAudioSample;
            long last = first + frame.AudioSampleCount;
            // A single video frame can straddle transitions or contain several short slides.
            for (int i = _plan.SegmentAt(first / SamplesPerMillisecond); i < _plan.Segments.Length; i++)
            {
                var segment = _plan.Segments[i];
                long start = segment.ContentMilliseconds * SamplesPerMillisecond;
                if (start >= last) break;
                long from = Math.Max(start, first), to = Math.Min(last, segment.EndMilliseconds * SamplesPerMillisecond);
                if (to <= from) continue;
                var window = mixed.Slice(checked((int)(from - first) * 2), checked((int)(to - from) * 2));
                foreach (var media in Page(i))
                {
                    if (Get(media) is not { } clip) continue;
                    if (!_plan.Options.UsePostersForMissingMedia)
                    {
                        clip.Mix(window, from - start, _token);
                        continue;
                    }
                    // Do not commit a partially decoded block over other clips on the same slide.
                    var isolated = (_trackMix ??= new double[_mix.Length]).AsSpan(0, window.Length);
                    isolated.Clear();
                    try { clip.Mix(isolated, from - start, _token); }
                    catch (Exception error) when (error is InvalidDataException or IOException or NotSupportedException)
                    {
                        Missing(media, error);
                        _clips[media] = null;
                        continue;
                    }
                    for (int sample = 0; sample < window.Length; sample++) window[sample] += isolated[sample];
                }
            }
            for (int i = 0; i < mixed.Length; i++)
                BinaryPrimitives.WriteInt16LittleEndian(pcm[(i * 2)..],
                    (short)Math.Clamp(Math.Round(mixed[i]), short.MinValue, short.MaxValue));
        }

        private void Clear()
        {
            Exception? failure = null;
            foreach (var source in _sources.Values)
            {
                try { source.Dispose(); }
                catch (Exception error) when (error is not OutOfMemoryException) { failure ??= error; }
            }
            _sources.Clear();
            _clips.Clear();
            _pixels = 0;
            if (failure is not null) throw new IOException("未能释放媒体资源。", failure);
        }

        public void Dispose() => Clear();
    }
}
