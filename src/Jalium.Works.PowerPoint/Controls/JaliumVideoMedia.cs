using System.Buffers.Binary;
using Jalium.UI.Media.Imaging;
using Jalium.UI.Media.Native;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

/// <summary>Adapter for the media backend shipped with Jalium. Only embedded assets enter this path.</summary>
internal sealed class JaliumVideoMedia : IPowerPointMediaSource
{
    private readonly string _path;
    private NativeAudioDecoder? _audio;
    private NativeVideoDecoder? _video;
    private readonly float[] _samples = new float[8192];
    private long _audioCursor;
    private MediaFrame? _current, _next;
    private bool _ended;
    private TimeSpan _requested;

    private JaliumVideoMedia(string path) => _path = path;

    public int Channels => _audio?.Channels ?? 0;
    public int SampleRate => _audio?.SampleRate ?? 0;
    public int Width => _video?.Width ?? 0;
    public int Height => _video?.Height ?? 0;
    public TimeSpan Duration => _video?.Duration ?? _audio?.Duration ?? TimeSpan.Zero;

    internal static IPowerPointMediaSource Open(SlideMediaAsset asset, bool includeAudio, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var path = Path.Combine(Path.GetTempPath(), $"jalium-media-{Guid.NewGuid():N}{asset.Extension}");
        var source = new JaliumVideoMedia(path);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var output = new FileStream(path, options);
        try
        {
            using (output)
            {
                const int size = 64 * 1024;
                for (int offset = 0; offset < asset.Bytes.Length; offset += size)
                {
                    token.ThrowIfCancellationRequested();
                    output.Write(asset.Bytes.AsSpan(offset, Math.Min(size, asset.Bytes.Length - offset)));
                }
            }
            if (asset.Kind == SlideMediaKind.Video)
            {
                source._video = new NativeVideoDecoder();
                source._video.Open(SlideMediaAsset.LocalFileUri(path));
            }
            token.ThrowIfCancellationRequested();
            if (includeAudio && (asset.Kind == SlideMediaKind.Audio || ContainsAudioTrack(asset.Bytes.AsSpan())))
            {
                source._audio = new NativeAudioDecoder();
                source._audio.Open(path);
            }
            return source;
        }
        catch (Exception error)
        {
            source.Dispose();
            if (DecoderUnavailable(error))
                throw new NotSupportedException($"此设备无法解码 {asset.Format} 媒体。", error);
            throw;
        }
    }

    private static bool DecoderUnavailable(Exception error) => error is NativeMediaException or DllNotFoundException
        or EntryPointNotFoundException or PlatformNotSupportedException or BadImageFormatException;

    // Inspect only moov/trak/mdia/hdlr. Avoid misclassifying strings in compressed video as audio tracks.
    internal static bool ContainsAudioTrack(ReadOnlySpan<byte> bytes, int depth = 0)
    {
        ReadOnlySpan<byte> expected = depth switch { 0 => "moov"u8, 1 => "trak"u8, 2 => "mdia"u8, _ => "hdlr"u8 };
        while (bytes.Length >= 8)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(bytes);
            int header = 8;
            if (size == 0) size = bytes.Length;
            else if (size == 1)
            {
                if (bytes.Length < 16) throw new InvalidDataException("视频容器的扩展长度不完整。");
                size = BinaryPrimitives.ReadInt64BigEndian(bytes[8..]);
                header = 16;
            }
            if (size < header || size > bytes.Length) throw new InvalidDataException("视频容器长度无效。");
            if (bytes[4..8].SequenceEqual(expected))
            {
                var body = bytes[header..(int)size];
                if (depth < 3)
                {
                    if (ContainsAudioTrack(body, depth + 1)) return true;
                }
                else if (body.Length >= 12 && body[8..12].SequenceEqual("soun"u8)) return true;
            }
            bytes = bytes[(int)size..];
        }
        return false;
    }

    public int ReadAudio(long firstFrame, Span<short> samples, CancellationToken token)
    {
        if (_audio is null) return 0;
        try
        {
            token.ThrowIfCancellationRequested();
            if (firstFrame != _audioCursor)
            {
                _audio.Seek(TimeSpan.FromTicks(firstFrame * TimeSpan.TicksPerSecond / SampleRate));
                _audioCursor = firstFrame;
            }
            int frames = _audio.ReadFrames(_samples.AsSpan(0, Math.Min(samples.Length, _samples.Length)));
            for (int i = 0; i < frames * Channels; i++)
                samples[i] = (short)Math.Clamp(Math.Round(_samples[i] * 32768), short.MinValue, short.MaxValue);
            _audioCursor += frames;
            return frames;
        }
        catch (Exception error) when (DecoderUnavailable(error))
        {
            throw new InvalidDataException("读取嵌入音轨失败。", error);
        }
    }

    public void ReadVideoFrame(TimeSpan time, Span<byte> rgba, CancellationToken token)
    {
        if (_video is null) throw new NotSupportedException("媒体没有视频轨道。");
        try
        {
            token.ThrowIfCancellationRequested();
            if (time < _requested || time - _requested > TimeSpan.FromSeconds(2))
            {
                ReleaseFrames();
                _ended = false;
                _video.Seek(time > TimeSpan.FromSeconds(1) ? time - TimeSpan.FromSeconds(1) : TimeSpan.Zero);
            }
            _requested = time;
            for (int count = 0; !_ended; count++)
            {
                token.ThrowIfCancellationRequested();
                if (count > 8192) throw new InvalidDataException("无法定位嵌入视频的时间戳。");
                if (_next is null && (!_video.TryReadFrame(out _next) || _next is null))
                {
                    _ended = true;
                    break;
                }
                if (_current is not null && _next.PresentationTime > time) break;
                _current?.Dispose();
                _current = _next;
                _next = null;
            }
            if (_current is not { } picture || picture.Width != Width || picture.Height != Height ||
                picture.Stride < Width * 4 || picture.Format is not (NativePixelFormat.Bgra8 or NativePixelFormat.Rgba8))
                throw new InvalidDataException("嵌入视频没有可用画面或画面尺寸已更改。");
            for (int y = 0; y < Height; y++)
            {
                var row = rgba.Slice(y * Width * 4, Width * 4);
                picture.Pixels.Span.Slice(y * picture.Stride, Width * 4).CopyTo(row);
                if (picture.Format == NativePixelFormat.Bgra8)
                    for (int i = 0; i < row.Length; i += 4) (row[i], row[i + 2]) = (row[i + 2], row[i]);
            }
        }
        catch (Exception error) when (DecoderUnavailable(error))
        {
            throw new InvalidDataException("读取嵌入视频失败。", error);
        }
    }

    private void ReleaseFrames()
    {
        _current?.Dispose();
        _next?.Dispose();
        _current = _next = null;
    }

    public void Dispose()
    {
        try
        {
            ReleaseFrames();
            try { _video?.Dispose(); }
            finally { _audio?.Dispose(); }
        }
        finally { File.Delete(_path); }
    }
}
