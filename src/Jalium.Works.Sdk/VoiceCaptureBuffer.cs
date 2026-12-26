using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Jalium.Works.Sdk;

/// <summary>Thread-safe, bounded input for a single voice recording. Samples are signed, little-endian, mono PCM16.</summary>
public sealed class VoiceCaptureBuffer : IDisposable
{
    public const int SampleRate = 16000;
    public const int MaximumSeconds = 240;
    private const int BytesPerSecond = SampleRate * 2;
    private readonly object _gate = new();
    private readonly MemoryStream _audio = new(MaximumSeconds * BytesPerSecond);
    private bool _disposed;
    private float _peak;

    public TimeSpan Duration { get { lock (_gate) return TimeSpan.FromSeconds(_audio.Length / (double)BytesPerSecond); } }
    public float Peak { get { lock (_gate) return _peak; } }

    /// <summary>Append complete samples in capture order. A false return requests the device to stop at the duration limit.</summary>
    public bool Write(ReadOnlySpan<byte> samples)
    {
        if (samples.Length % 2 != 0) throw new ArgumentException("录音数据缺少完整的采样。", nameof(samples));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            int remaining = MaximumSeconds * BytesPerSecond - (int)_audio.Length;
            samples = samples[..Math.Min(remaining, samples.Length)];
            int peak = 0;
            for (int i = 0; i < samples.Length; i += 2)
                peak = Math.Max(peak, Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(samples[i..])));
            _peak = peak / 32768f;
            _audio.Write(samples);
            return _audio.Length < MaximumSeconds * BytesPerSecond;
        }
    }

    public PcmWave ToWave()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_audio.Length == 0) throw new InvalidOperationException("尚未录制到声音。");
            return PcmWave.FromPcm16(SampleRate, 1, _audio.GetBuffer().AsSpan(0, (int)_audio.Length));
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            CryptographicOperations.ZeroMemory(_audio.GetBuffer());
            _peak = 0;
            _audio.Dispose();
        }
    }
}

/// <summary>A host may supply a microphone and player independently of the document application.</summary>
public interface IWorksAudioDevice
{
    Task RecordAsync(VoiceCaptureBuffer buffer, CancellationToken token);
    Task PlayAsync(PcmWave wave, TimeSpan start, TimeSpan end, IProgress<TimeSpan> position, CancellationToken token);
}
