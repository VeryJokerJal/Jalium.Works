using System.Collections.Immutable;
using System.Security.Cryptography;
using Jalium.Works.Sdk;

namespace Jalium.Works.Notes;

/// <summary>A validated PCM16 wave attached to a notebook, retaining its original filename and asset identity.</summary>
public sealed class NotesAudioClip
{
    public NotesAsset Asset { get; }
    public int SampleRate => Wave.SampleRate;
    public int Channels => Wave.Channels;
    public int FrameCount => Wave.FrameCount;
    public TimeSpan Duration => Wave.Duration;
    public ReadOnlyMemory<byte> Samples => Wave.Samples;
    internal PcmWave Wave { get; }

    private NotesAudioClip(NotesAsset asset, PcmWave wave)
    {
        Asset = asset;
        Wave = wave;
    }

    public static NotesAudioClip Read(NotesAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        return new(asset, PcmWave.ReadFile(asset.Bytes));
    }

    public static NotesAudioClip FromPcm16(string fileName, int sampleRate, int channels, ReadOnlySpan<byte> samples) =>
        FromWave(fileName, PcmWave.FromPcm16(sampleRate, channels, samples));

    internal static NotesAudioClip FromWave(string fileName, PcmWave wave)
    {
        if (wave.WaveBytes.Length > NotesValidation.MaximumAssetBytes) throw new InvalidDataException("录音超出附件容量。");
        string hash = Convert.ToHexString(SHA256.HashData(wave.WaveBytes.AsSpan()));
        return new(new NotesAsset(Guid.NewGuid(), fileName, "audio/wav", wave.WaveBytes, hash), wave);
    }

    public NotesAudioClip Slice(TimeSpan start, TimeSpan end) => FromWave("片段.wav", Wave.Slice(start, end));
    public ImmutableArray<float> Peaks(int count) => Wave.Peaks(count);
    internal bool IsValidRange(TimeSpan start, TimeSpan end) => Wave.IsValidRange(start, end);
}
