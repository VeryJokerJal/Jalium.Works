using System.Collections.Immutable;

namespace Jalium.Works.Notes;

/// <summary>The host receives just the selected interval, without the original filename, other cues or the page.</summary>
public interface INotesTranscriber
{
    Task<string> TranscribeAsync(NotesAudioClip excerpt, CancellationToken token);
}

/// <summary>Optional host audio device. Record into the supplied buffer until stopped or it reports full.</summary>
public interface INotesAudioDevice
{
    Task RecordAsync(NotesRecordingBuffer buffer, CancellationToken token);
    Task PlayAsync(NotesAudioClip audio, TimeSpan start, TimeSpan end, IProgress<TimeSpan> position, CancellationToken token);
}

public sealed record NotesCue(int SourceIndex, NotesSourceKind Kind, string Text, TimeSpan Start, TimeSpan End);

public sealed class NotesRecording
{
    public NotesAudioClip Clip { get; }
    public ImmutableArray<NotesCue> Cues { get; }

    internal NotesRecording(NotesAudioClip clip, ImmutableArray<NotesSourceText> sources)
    {
        Clip = clip;
        var timed = sources.Select((value, index) => (value, index))
            .Where(p => p.value.StartsAt is { } start && clip.IsValidRange(start, p.value.EndsAt ?? clip.Duration))
            .OrderBy(p => p.value.StartsAt).ToArray();
        var cues = ImmutableArray.CreateBuilder<NotesCue>(timed.Length);
        foreach (var (source, index) in timed)
        {
            var start = source.StartsAt!.Value;
            var end = source.EndsAt ?? timed.Select(p => p.value.StartsAt!.Value)
                .FirstOrDefault(time => time > start && clip.IsValidRange(start, time), clip.Duration);
            cues.Add(new(index, source.Kind, source.Text, start, end));
        }
        Cues = cues.MoveToImmutable();
    }

    public NotesAudioClip Excerpt(int sourceIndex)
    {
        var cue = Cues.FirstOrDefault(c => c.SourceIndex == sourceIndex) ??
            throw new ArgumentOutOfRangeException(nameof(sourceIndex));
        return Clip.Slice(cue.Start, cue.End);
    }
}

public static partial class NotesSdk
{
    public static NotesRecording OpenRecording(NotesSnapshot snapshot, Guid objectId)
    {
        var item = NotesEdits.Object(snapshot, objectId);
        RequirePage(snapshot, item.PageId);
        if (item.Content is not NotesAttachment attachment)
            throw new ArgumentException("请选择录音附件。", nameof(objectId));
        var asset = snapshot.Assets.First(f => f.Id == attachment.AssetId);
        return new(NotesAudioClip.Read(asset), item.SourceText);
    }

    public static NotesObject CreateRecording(Guid pageId, NotesBounds bounds, NotesAudioClip clip, string caption = "",
        ImmutableArray<NotesSourceText> cues = default)
    {
        ArgumentNullException.ThrowIfNull(clip);
        var item = new NotesObject(Guid.NewGuid(), pageId, bounds, new NotesAttachment(clip.Asset.Id, caption))
        {
            SourceText = cues.IsDefault ? [] : cues
        };
        if (item.SourceText.Length > 128) throw new InvalidDataException("每个录音最多可保留 128 条时间标记。");
        foreach (var cue in item.SourceText) RequireCue(clip, cue);
        return item;
    }

    internal static void RequireCue(NotesAudioClip clip, NotesSourceText cue)
    {
        if (cue is not { Kind: NotesSourceKind.TimeNote or NotesSourceKind.Transcript, SourcePage: null, StartsAt: { } start } ||
            !clip.IsValidRange(start, cue.EndsAt ?? clip.Duration) || string.IsNullOrWhiteSpace(cue.Text) || cue.Text.Length > 20000)
            throw new InvalidDataException("请输入时间范围内的标记或转录内容，最多 20,000 个字符。");
    }

    public static async Task<NotesSourceText> TranscribeExcerptAsync(NotesAudioClip audio, TimeSpan start, TimeSpan end,
        INotesTranscriber transcriber, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(audio);
        ArgumentNullException.ThrowIfNull(transcriber);
        token.ThrowIfCancellationRequested();
        var sample = audio.Slice(start, end);
        string text = await transcriber.TranscribeAsync(sample, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidDataException("这个片段未识别出文字。");
        var cue = new NotesSourceText(NotesSourceKind.Transcript, text.Trim(), StartsAt: start) { EndsAt = end };
        RequireCue(audio, cue);
        return cue;
    }
}

/// <summary>Append or replace a time note or transcript. The original sound stays unchanged.</summary>
public sealed record SetNotesCue(Guid ObjectId, NotesSourceText Cue, int? SourceIndex = null) : NotesEdit
{
    internal override NotesSnapshot Apply(NotesSnapshot snapshot)
    {
        var audio = NotesSdk.OpenRecording(snapshot, ObjectId);
        NotesSdk.RequireCue(audio.Clip, Cue);
        var item = NotesEdits.Object(snapshot, ObjectId);
        var values = item.SourceText;
        if (SourceIndex is { } index)
        {
            if (!audio.Cues.Any(c => c.SourceIndex == index)) throw new ArgumentOutOfRangeException(nameof(SourceIndex));
            if (values[index] == Cue) return snapshot;
            values = values.SetItem(index, Cue);
            snapshot = new SaveNotesPageVersion(item.PageId, "修改录音笔记前").Apply(snapshot);
        }
        else values = values.Add(Cue);
        return new SetNotesObject(item with { SourceText = values }).Apply(snapshot);
    }
}

public sealed record DeleteNotesCue(Guid ObjectId, int SourceIndex) : NotesEdit
{
    internal override NotesSnapshot Apply(NotesSnapshot snapshot)
    {
        var audio = NotesSdk.OpenRecording(snapshot, ObjectId);
        if (!audio.Cues.Any(c => c.SourceIndex == SourceIndex)) throw new ArgumentOutOfRangeException(nameof(SourceIndex));
        var item = NotesEdits.Object(snapshot, ObjectId);
        snapshot = new SaveNotesPageVersion(item.PageId, "删除录音笔记前").Apply(snapshot);
        return new SetNotesObject(item with { SourceText = item.SourceText.RemoveAt(SourceIndex) }).Apply(snapshot);
    }
}

public sealed partial class NotesSession
{
    /// <summary>Attach the transcript only if the reviewed page and recording still belong to this revision.</summary>
    public async Task<NotesSnapshot> TranscribeAsync(long expectedRevision, Guid objectId, TimeSpan start, TimeSpan end,
        INotesTranscriber transcriber, bool allowProtectedContent = false, CancellationToken token = default)
    {
        var current = Snapshot;
        if (current.Revision != expectedRevision) throw new NotesConflictException("录音已更新，请重新选择片段。");
        var item = NotesEdits.Object(current, objectId);
        var recording = NotesSdk.OpenRecording(current, objectId);
        if (!allowProtectedContent && NotesSdk.IsPrivatePage(current, item.PageId))
            throw new UnauthorizedAccessException("请先确认允许向转录提供方交付所选录音片段。");
        var cue = await NotesSdk.TranscribeExcerptAsync(recording.Clip, start, end, transcriber, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return Apply(expectedRevision, new SetNotesCue(objectId, cue));
    }
}
