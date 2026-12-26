using System.Collections.Immutable;
using System.Runtime.InteropServices;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Jalium.Works.Sdk;

/// <summary>Validated little-endian PCM16 audio. Reading preserves RIFF metadata. Slicing emits a minimal WAVE file.</summary>
public sealed class PcmWave
{
    public const int MaximumBytes = 8 * 1024 * 1024;
    public ImmutableArray<byte> WaveBytes { get; }
    public int SampleRate { get; }
    public int Channels { get; }
    public int FrameCount => Samples.Length / (2 * Channels);
    public TimeSpan Duration => TimeAt(FrameCount);
    public ReadOnlyMemory<byte> Samples { get; }

    private PcmWave(ImmutableArray<byte> data, int rate, int channels, int offset, int size)
    {
        WaveBytes = data;
        SampleRate = rate;
        Channels = channels;
        Samples = data.AsMemory().Slice(offset, size);
    }

    public static PcmWave Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 44 or > MaximumBytes) throw new InvalidDataException("录音需要完整的 WAV 文件，最大 8 MiB。");
        return ReadFile(ImmutableCollectionsMarshal.AsImmutableArray(bytes.ToArray()));
    }

    internal static PcmWave ReadFile(ImmutableArray<byte> file, int maximumBytes = MaximumBytes)
    {
        var source = file.AsSpan();
        if (source.Length < 44 || source.Length > maximumBytes || !source.StartsWith("RIFF"u8) ||
            ReadUInt32LittleEndian(source[4..]) != source.Length - 8 || !source[8..12].SequenceEqual("WAVE"u8))
            throw new InvalidDataException($"录音需要完整的 WAV 文件，最大 {maximumBytes / (1024 * 1024)} MiB。");
        int rate = 0, channels = 0, data = 0, length = 0;
        for (int cursor = 12; cursor < source.Length;)
        {
            if (source.Length - cursor < 8) throw new InvalidDataException("录音数据块不完整。");
            var tag = source.Slice(cursor, 4);
            uint size = ReadUInt32LittleEndian(source[(cursor + 4)..]);
            cursor += 8;
            if ((long)size + (size & 1) > source.Length - cursor) throw new InvalidDataException("录音数据块超出文件范围。");
            var chunk = source.Slice(cursor, (int)size);
            if (tag.SequenceEqual("fmt "u8))
            {
                if (rate != 0 || size < 16) throw new InvalidDataException("录音格式块无效。");
                if (ReadUInt16LittleEndian(chunk) != 1 || ReadUInt16LittleEndian(chunk[14..]) != 16)
                    throw new NotSupportedException("仅支持 16 位 PCM 格式的 WAV 录音。");
                channels = ReadUInt16LittleEndian(chunk[2..]);
                rate = ReadInt32LittleEndian(chunk[4..]);
                RequireFormat(rate, channels);
                if (ReadInt32LittleEndian(chunk[8..]) != rate * channels * 2 ||
                    ReadUInt16LittleEndian(chunk[12..]) != channels * 2) throw new InvalidDataException("录音采样格式不一致。");
            }
            else if (tag.SequenceEqual("data"u8))
            {
                if (data != 0 || size == 0) throw new InvalidDataException("录音数据缺失或重复。");
                data = cursor;
                length = (int)size;
            }
            cursor += (int)size + ((int)size & 1);
        }
        if (data == 0 || rate == 0 || length % (channels * 2) != 0) throw new InvalidDataException("录音数据或格式不完整。");
        return new(file, rate, channels, data, length);
    }

    public static PcmWave FromPcm16(int sampleRate, int channels, ReadOnlySpan<byte> samples)
    {
        RequireFormat(sampleRate, channels);
        if (samples.IsEmpty || samples.Length > MaximumBytes - 44 || samples.Length % (channels * 2) != 0)
            throw new ArgumentException("请提供大小合理的完整采样帧。", nameof(samples));
        var wave = new byte[44 + samples.Length];
        "RIFF"u8.CopyTo(wave);
        WriteInt32LittleEndian(wave.AsSpan(4), wave.Length - 8);
        "WAVEfmt "u8.CopyTo(wave.AsSpan(8));
        WriteInt32LittleEndian(wave.AsSpan(16), 16);
        WriteUInt16LittleEndian(wave.AsSpan(20), 1);
        WriteUInt16LittleEndian(wave.AsSpan(22), (ushort)channels);
        WriteInt32LittleEndian(wave.AsSpan(24), sampleRate);
        WriteInt32LittleEndian(wave.AsSpan(28), sampleRate * channels * 2);
        WriteUInt16LittleEndian(wave.AsSpan(32), (ushort)(channels * 2));
        WriteUInt16LittleEndian(wave.AsSpan(34), 16);
        "data"u8.CopyTo(wave.AsSpan(36));
        WriteInt32LittleEndian(wave.AsSpan(40), samples.Length);
        samples.CopyTo(wave.AsSpan(44));
        return new(ImmutableCollectionsMarshal.AsImmutableArray(wave), sampleRate, channels, 44, samples.Length);
    }

    /// <summary>Creates a self-contained excerpt. The end is exclusive and both boundaries align to whole frames.</summary>
    public PcmWave Slice(TimeSpan start, TimeSpan end)
    {
        var (offset, length) = Bounds(start, end);
        return FromPcm16(SampleRate, Channels, Samples.Span.Slice(offset, length));
    }

    /// <summary>Peak sample magnitude for equal time intervals, inclusive of both stereo channels.</summary>
    public ImmutableArray<float> Peaks(int count)
    {
        if (count is < 1 or > 2048) throw new ArgumentOutOfRangeException(nameof(count));
        var result = ImmutableArray.CreateBuilder<float>(count);
        var samples = Samples.Span;
        for (int i = 0; i < count; i++)
        {
            int start = (int)((long)FrameCount * i / count);
            int end = Math.Max(start + 1, (int)((long)FrameCount * (i + 1) / count));
            int peak = 0;
            for (int offset = start * Channels * 2; offset < end * Channels * 2; offset += 2)
                peak = Math.Max(peak, Math.Abs((int)ReadInt16LittleEndian(samples[offset..])));
            result.Add(peak / 32768f);
        }
        return result.MoveToImmutable();
    }

    public bool IsValidRange(TimeSpan start, TimeSpan end) =>
        start >= TimeSpan.Zero && end <= Duration && end > start && FrameAt(start) < FrameAt(end);

    internal (int Offset, int Length) Bounds(TimeSpan start, TimeSpan end)
    {
        if (start < TimeSpan.Zero || end > Duration || end <= start)
            throw new ArgumentOutOfRangeException(nameof(start), "请选择录音范围内的非空片段。");
        int first = FrameAt(start);
        int last = FrameAt(end);
        if (first >= last) throw new ArgumentException("所选录音片段过短。");
        return (first * Channels * 2, (last - first) * Channels * 2);
    }

    private int FrameAt(TimeSpan time) =>
        (int)((time.Ticks * SampleRate + TimeSpan.TicksPerSecond / 2) / TimeSpan.TicksPerSecond);

    private TimeSpan TimeAt(int frame) => TimeSpan.FromTicks(((long)frame * TimeSpan.TicksPerSecond + SampleRate / 2) / SampleRate);

    private static void RequireFormat(int rate, int channels)
    {
        if (rate is < 8000 or > 48000 || channels is < 1 or > 2)
            throw new NotSupportedException("支持 8 kHz 到 48 kHz 的单声道或双声道录音。");
    }
}
