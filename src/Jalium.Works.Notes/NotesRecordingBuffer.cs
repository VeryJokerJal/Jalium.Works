using Jalium.Works.Sdk;

namespace Jalium.Works.Notes;

/// <summary>Thread-safe bounded recorder for a single notebook attachment.</summary>
public sealed class NotesRecordingBuffer : IDisposable
{
    public const int SampleRate = VoiceCaptureBuffer.SampleRate;
    public const int MaximumSeconds = VoiceCaptureBuffer.MaximumSeconds;
    internal VoiceCaptureBuffer Capture { get; } = new();
    public TimeSpan Duration => Capture.Duration;
    public float Peak => Capture.Peak;
    public bool Write(ReadOnlySpan<byte> samples) => Capture.Write(samples);
    public NotesAudioClip ToClip(string fileName) => NotesAudioClip.FromWave(fileName, Capture.ToWave());
    public void Dispose() => Capture.Dispose();
}
