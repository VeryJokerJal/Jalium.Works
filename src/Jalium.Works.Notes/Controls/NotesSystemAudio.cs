using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Notes;

internal sealed class NotesSystemAudio : INotesAudioDevice
{
    internal static readonly NotesSystemAudio Instance = new();

    public Task RecordAsync(NotesRecordingBuffer buffer, CancellationToken token) =>
        SystemAudioDevice.Instance.RecordAsync(buffer.Capture, token);

    public Task PlayAsync(NotesAudioClip audio, TimeSpan start, TimeSpan end, IProgress<TimeSpan> position, CancellationToken token) =>
        SystemAudioDevice.Instance.PlayAsync(audio.Wave, start, end, position, token);
}
