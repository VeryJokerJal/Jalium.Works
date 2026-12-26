using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

/// <summary>Classic RIFF AVI, independent MJPEG frames interleaved with signed little-endian PCM16 stereo.</summary>
internal sealed class MotionJpegAvi : IDisposable
{
    private const uint Video = 0x63643030; // 00dc
    private const uint Audio = 0x62773130; // 01wb
    private readonly record struct Entry(uint Code, uint Offset, int Length);
    private readonly BinaryWriter _file;
    private readonly List<Entry> _index = [];
    private readonly int _frames, _fps, _sampleRate;
    private readonly long _limit, _riff, _movie, _mainBuffer, _videoBuffer, _indexBytes;
    private int _written, _maximum;
    private bool _finished;
    private long Position => _file.BaseStream.Position;

    internal MotionJpegAvi(Stream output, int width, int height, int frames, int fps, int sampleRate, long limit)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (!output.CanWrite || !output.CanSeek || output.Position != 0 || output.Length != 0)
            throw new ArgumentException("AVI 输出需要空的可写、可定位流。", nameof(output));
        if (width is < 1 or > 3840 || height is < 1 or > 3840 || frames is < 1 or > 1_000_000 ||
            fps is < 1 or > 60 || sampleRate is not (0 or 48000) || limit is < 1024 or > 2_000_000_000)
            throw new ArgumentOutOfRangeException(nameof(frames));
        _frames = frames;
        _fps = fps;
        _sampleRate = sampleRate;
        _limit = limit;
        int tracks = sampleRate == 0 ? 1 : 2;
        long samples = (long)frames * sampleRate / fps;
        _indexBytes = 8 + 16L * frames * tracks;
        EnsureFits(_indexBytes + samples * 4 + 8L * frames * tracks + (tracks == 1 ? 224 : 324));

        _file = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        _riff = Start("RIFF"u8);
        _file.Write("AVI "u8);
        var header = List("hdrl"u8);
        var main = Start("avih"u8);
        _file.Write((1_000_000 + fps / 2) / fps);
        _file.Write(0); // patched peak bytes per second
        _file.Write(0);
        _file.Write(tracks == 1 ? 0x10 : 0x110);
        _file.Write(frames);
        _file.Write(0);
        _file.Write(tracks);
        _mainBuffer = Position;
        _file.Write(0);
        _file.Write(width); _file.Write(height);
        _file.Write(0L); _file.Write(0L);
        End(main);

        var video = List("strl"u8);
        _videoBuffer = WriteStream("vids"u8, "MJPG"u8, 1, fps, frames, 0, 0, width, height);
        var bitmap = Start("strf"u8);
        _file.Write(40);
        _file.Write(width); _file.Write(height);
        _file.Write((short)1); _file.Write((short)24);
        _file.Write("MJPG"u8);
        _file.Write(((width * 3 + 3) & ~3) * height);
        _file.Write(0L); _file.Write(0L);
        End(bitmap);
        End(video);
        if (sampleRate > 0)
        {
            var audio = List("strl"u8);
            WriteStream("auds"u8, [0, 0, 0, 0], 4, sampleRate * 4, checked((int)samples), AudioBuffer, 4, 0, 0);
            var pcm = Start("strf"u8);
            _file.Write((short)1); _file.Write((short)2);
            _file.Write(sampleRate); _file.Write(sampleRate * 4);
            _file.Write((short)4); _file.Write((short)16);
            End(pcm);
            End(audio);
        }
        End(header);
        _movie = List("movi"u8);
    }

    private int AudioBuffer => ((_sampleRate + _fps - 1) / _fps) * 4;

    private long WriteStream(ReadOnlySpan<byte> kind, ReadOnlySpan<byte> handler, int scale, int rate, int count,
        int buffer, int block, int width, int height)
    {
        long start = Start("strh"u8);
        _file.Write(kind);
        _file.Write(handler);
        _file.Write(0); _file.Write(0); _file.Write(0);
        _file.Write(scale); _file.Write(rate);
        _file.Write(0); _file.Write(count);
        long suggested = Position;
        _file.Write(buffer); _file.Write(-1); _file.Write(block);
        _file.Write(0);
        _file.Write((short)width); _file.Write((short)height);
        End(start);
        return suggested;
    }

    internal void WriteFrame(ReadOnlySpan<byte> jpeg, ReadOnlySpan<byte> pcm)
    {
        if (_finished || _written >= _frames) throw new InvalidOperationException("已写完视频帧。");
        long expected = ((long)(_written + 1) * _sampleRate / _fps - (long)_written * _sampleRate / _fps) * 4;
        if (pcm.Length != expected) throw new InvalidDataException("本帧音频采样数量与时间轴不符。");
        if (jpeg.Length < 4 || jpeg[0] != 255 || jpeg[1] != 216 || jpeg[^2] != 255 || jpeg[^1] != 217)
            throw new InvalidDataException("视频帧不是完整的 JPEG 图像。");
        EnsureFits(Position + _indexBytes + 8 + jpeg.Length + (jpeg.Length & 1) + (pcm.IsEmpty ? 0 : 8 + pcm.Length));
        _maximum = Math.Max(_maximum, jpeg.Length);
        Chunk(Video, jpeg);
        if (!pcm.IsEmpty) Chunk(Audio, pcm);
        _written++;
    }

    private void Chunk(uint code, ReadOnlySpan<byte> data)
    {
        // The first offset is 4, relative to the four-character movi list type.
        _index.Add(new(code, checked((uint)(Position - _movie - 4)), data.Length));
        _file.Write(code); _file.Write(data.Length); _file.Write(data);
        if ((data.Length & 1) != 0) _file.Write((byte)0);
    }

    internal long Complete(CancellationToken token)
    {
        if (_finished || _written != _frames) throw new InvalidOperationException("请检查视频总帧数。");
        _finished = true;
        End(_movie);
        long index = Start("idx1"u8);
        foreach (var entry in _index)
        {
            token.ThrowIfCancellationRequested();
            _file.Write(entry.Code); _file.Write(0x10);
            _file.Write(entry.Offset); _file.Write(entry.Length);
        }
        End(index);
        End(_riff);
        long length = Position;
        Put(_mainBuffer - 24, checked((int)Math.Min(int.MaxValue, ((long)_maximum + AudioBuffer + 16) * _fps)));
        Put(_mainBuffer, Math.Max(_maximum, AudioBuffer));
        Put(_videoBuffer, _maximum);
        _file.BaseStream.Position = length;
        _file.Flush();
        return length;
    }

    private void EnsureFits(long length)
    {
        if (length > _limit)
            throw new InvalidDataException("AVI 超出文件大小上限，请降低分辨率、帧率或缩短放映时间。");
        WorkerArtifactOutputLimit.CheckLength(length);
    }

    private long List(ReadOnlySpan<byte> type)
    {
        long position = Start("LIST"u8);
        _file.Write(type);
        return position;
    }

    private long Start(ReadOnlySpan<byte> tag)
    {
        _file.Write(tag);
        long position = Position;
        _file.Write(0);
        return position;
    }

    private void End(long offset)
    {
        long end = Position;
        Put(offset, checked((int)(end - offset - 4)));
        _file.BaseStream.Position = end;
    }

    private void Put(long offset, int value)
    {
        _file.BaseStream.Position = offset;
        _file.Write(value);
    }

    public void Dispose() => _file.Dispose();
}
