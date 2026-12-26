using System.Buffers.Binary;
using Jalium.Works.Notes;

namespace Jalium.Works.Tests;

public sealed class NotesAudioTests
{
    [Fact]
    public void VoiceBufferTracksSamplesAndClipsAtTheHardLimit()
    {
        using var buffer = new NotesRecordingBuffer();
        Assert.Throws<InvalidOperationException>(() => buffer.ToClip("空.wav"));
        Assert.Throws<ArgumentException>(() => buffer.Write([1]));
        var block = new byte[32000];
        block[1] = 128;
        Assert.True(buffer.Write(block));
        Assert.Equal(1f, buffer.Peak);
        Assert.Equal(TimeSpan.FromSeconds(1), buffer.Duration);
        var clip = buffer.ToClip("采访.wav");
        Assert.Equal(16000, clip.FrameCount);
        Assert.Equal(1, clip.Channels);
        Assert.Equal(1f, clip.Peaks(6)[0]);
        Assert.All(clip.Peaks(6).Skip(1), value => Assert.Equal(0, value));
        for (int i = 1; i < NotesRecordingBuffer.MaximumSeconds; i++)
            Assert.Equal(i + 1 < NotesRecordingBuffer.MaximumSeconds, buffer.Write(block));
        Assert.False(buffer.Write(block));
        Assert.Equal(TimeSpan.FromMinutes(4), buffer.Duration);
        Assert.Equal(TimeSpan.FromSeconds(1), clip.Duration);
        buffer.Dispose();
        Assert.Throws<ObjectDisposedException>(() => buffer.Write(block));
    }

    [Fact]
    public void StereoCutsUseWholeFramesAndDoNotCopyTheOriginalMetadata()
    {
        byte[] pcm = new byte[44100 * 4];
        pcm[22050 * 4 + 3] = 50;
        var clip = NotesAudioClip.FromPcm16("私密采访.wav", 44100, 2, pcm);
        var parsed = NotesAudioClip.Read(clip.Asset);
        var excerpt = parsed.Slice(TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(750));
        Assert.Equal(11025, excerpt.FrameCount);
        Assert.Equal(50, excerpt.Samples.Span[3]);
        Assert.Equal("片段.wav", excerpt.Asset.FileName);
        Assert.Equal(2, excerpt.Channels);
        Assert.True(excerpt.Peaks(3)[0] > 0);
        Assert.Equal(TimeSpan.FromMilliseconds(250), NotesAudioClip.Read(excerpt.Asset).Duration);
        Assert.Throws<ArgumentOutOfRangeException>(() => parsed.Slice(TimeSpan.Zero, TimeSpan.MaxValue));
        Assert.Throws<ArgumentException>(() => parsed.Slice(TimeSpan.Zero, TimeSpan.FromTicks(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => parsed.Peaks(0));
    }

    [Fact]
    public void MalformedOrCompressedAudioNeverReachesThePlayer()
    {
        var clip = Silence();
        foreach (var (offset, value) in new[] { (4, int.MaxValue), (16, -1), (22, 0), (28, 1), (40, int.MaxValue) })
        {
            var bytes = clip.Asset.Bytes.ToArray();
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset), value);
            var asset = NotesAsset.Create("损坏.wav", "audio/wav", bytes);
            if (offset == 22) Assert.Throws<NotSupportedException>(() => NotesAudioClip.Read(asset));
            else Assert.Throws<InvalidDataException>(() => NotesAudioClip.Read(asset));
        }
        var compressed = clip.Asset.Bytes.ToArray();
        compressed[20] = 3;
        Assert.Throws<NotSupportedException>(() => NotesAudioClip.Read(NotesAsset.Create("格式.wav", "audio/wav", compressed)));
        Assert.Throws<InvalidDataException>(() => NotesAudioClip.Read(NotesAsset.Create("损坏.wav", "audio/wav", [1, 2, 3])));
        Assert.Throws<ArgumentException>(() => NotesAudioClip.FromPcm16("空.wav", 16000, 1, []));
    }

    [Fact]
    public async Task TimeNotesSurviveStorageAndPackageSharingButAreNotPartOfPlainTextGrants()
    {
        using var session = Example(out var card);
        var snapshot = session.Snapshot;
        var result = Assert.Single(NotesSdk.Search(snapshot, "定稿"));
        Assert.Equal(NotesSearchKind.TimeNote, result.Kind);
        Assert.Equal(1, result.ItemIndex);
        Assert.Equal(TimeSpan.FromMilliseconds(500), result.StartsAt);
        var recording = NotesSdk.OpenRecording(snapshot, card.Id);
        Assert.Equal(TimeSpan.FromSeconds(2), recording.Cues[0].End);
        Assert.Equal(TimeSpan.FromMilliseconds(1500), recording.Excerpt(1).Duration);
        Assert.Equal(TimeSpan.FromSeconds(1), recording.Excerpt(0).Duration);
        using var grant = session.SharePage(1, card.PageId, NotesShareRights.Text);
        Assert.DoesNotContain("定稿", grant.ReadText());
        using var full = session.SharePage(1, card.PageId, NotesShareRights.All);
        var bundle = await full.ExportAsync(NotesFormat.PagePackage);
        var checkedPage = await NotesSdk.ReviewImportAsync("会议.zip", bundle.Bytes);
        using var other = NotesSdk.Create();
        var imported = other.ImportPage(0, other.Snapshot.Nodes[1].Id, checkedPage);
        var copy = NotesSdk.OpenRecording(imported.Snapshot, imported.Snapshot.Objects.Single().Id);
        Assert.Equal(recording.Cues.ToArray(), copy.Cues.ToArray());
        Assert.Equal(recording.Clip.Asset.Sha256, copy.Clip.Asset.Sha256);
        var dir = Directory.CreateTempSubdirectory("works-notes-audio-");
        try
        {
            var path = Path.Combine(dir.FullName, "会议.jnotes");
            await NotesSdk.SaveCopyAsync(snapshot, path);
            using var saved = await NotesSdk.OpenAsync(path);
            Assert.Equal(recording.Cues.ToArray(), NotesSdk.OpenRecording(saved.Snapshot, card.Id).Cues.ToArray());
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void EditingAndDeletingCuesSaveRestorableVersionsAndRespectTrash()
    {
        using var session = Example(out var card);
        var original = session.Snapshot;
        var cue = new NotesSourceText(NotesSourceKind.TimeNote, "交接", StartsAt: TimeSpan.FromSeconds(1));
        Assert.Throws<InvalidDataException>(() => session.Apply(1, new SetNotesCue(card.Id, cue with { EndsAt = TimeSpan.FromSeconds(4) })));
        Assert.Throws<ArgumentOutOfRangeException>(() => session.Apply(1, new DeleteNotesCue(card.Id, 2)));
        Assert.Same(original, session.Snapshot);
        var changed = session.Apply(1, new SetNotesCue(card.Id, cue, 1));
        Assert.Single(changed.History);
        var removed = session.Apply(2, new DeleteNotesCue(card.Id, 1));
        Assert.Empty(NotesSdk.Search(removed, "交接"));
        var recovered = session.Apply(3, new RestoreNotesPageVersion(changed.History[0].Id));
        Assert.Equal(card.SourceText, recovered.Objects.Single().SourceText);
        var deleted = session.Apply(4, new TrashNotesPage(card.PageId));
        Assert.Throws<InvalidOperationException>(() => NotesSdk.OpenRecording(deleted, card.Id));
        Assert.Throws<InvalidOperationException>(() => session.Apply(5, new SetNotesCue(card.Id, cue)));
        Assert.Empty(NotesSdk.Search(deleted, "定稿"));
    }

    [Fact]
    public async Task TranscriptionIsBoundToItsSelectedRangeAndRevision()
    {
        using var session = Example(out var card);
        var service = new Transcriber();
        var start = TimeSpan.FromSeconds(1);
        var end = TimeSpan.FromMilliseconds(1750);
        var updated = await session.TranscribeAsync(1, card.Id, start, end, service);
        Assert.Equal(TimeSpan.FromMilliseconds(750), service.Excerpt!.Duration);
        Assert.Equal("片段.wav", service.Excerpt.Asset.FileName);
        var line = Assert.Single(NotesSdk.Search(updated, "预算"));
        Assert.Equal(NotesSearchKind.Transcript, line.Kind);
        Assert.Equal(start, line.StartsAt);
        Assert.Equal(end, NotesSdk.OpenRecording(updated, card.Id).Cues.Single(c => c.SourceIndex == line.ItemIndex).End);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            session.TranscribeAsync(2, card.Id, start, end, service, token: new(true)));
        service.Change = () => session.Apply(2, new MoveNotesObject(card.Id, new(300, 40, 500, 144)));
        await Assert.ThrowsAsync<NotesConflictException>(() => session.TranscribeAsync(2, card.Id, start, end, service));
        Assert.Single(NotesSdk.Search(session.Snapshot, "预算"));
        var section = session.Snapshot.Nodes[1].Id;
        var sealedData = await session.ProtectSectionAsync(section, 3, "private-音频-2222");
        Assert.Empty(NotesSdk.Search(sealedData, "预算"));
        var open = await session.UnlockSectionAsync(section, sealedData.Revision, "private-音频-2222");
        service.Excerpt = null;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            session.TranscribeAsync(open.Revision, card.Id, start, end, service));
        Assert.Null(service.Excerpt);
    }

    [Fact]
    public void IndependentCuesAtTheSameTimeRetainTheirSourcePositionsAndWholeFrames()
    {
        using var session = Example(out var card);
        var start = TimeSpan.FromMilliseconds(500);
        var cue = new NotesSourceText(NotesSourceKind.Transcript, "同步文字", StartsAt: start)
            { EndsAt = TimeSpan.FromMilliseconds(625) };
        var snapshot = session.Apply(1, new SetNotesCue(card.Id, cue));
        var audio = NotesSdk.OpenRecording(snapshot, card.Id);
        Assert.Equal(new[] { 1, 2, 0 }, audio.Cues.Select(c => c.SourceIndex).ToArray());
        Assert.Equal(24000, audio.Excerpt(1).FrameCount);
        Assert.Equal(2000, audio.Excerpt(2).FrameCount);
        Assert.Throws<NotesConflictException>(() => session.Apply(1, new DeleteNotesCue(card.Id, 2)));
        Assert.Throws<InvalidDataException>(() => session.Apply(2, new SetNotesCue(card.Id, cue with { EndsAt = start })));
        Assert.Throws<InvalidDataException>(() => session.Apply(2, new SetNotesCue(card.Id, cue with { Text = " " })));
        Assert.Throws<InvalidDataException>(() => session.Apply(2, new SetNotesCue(card.Id, cue with { SourcePage = 1 })));
        Assert.Same(snapshot, session.Snapshot);
    }

    [Fact]
    public async Task CancelledAndEmptyRecognitionCannotInsertOrSendAdditionalAudio()
    {
        using var session = Example(out var card);
        using var cancelled = new CancellationTokenSource();
        var snapshot = session.Snapshot;
        var service = new Transcriber { Change = cancelled.Cancel };
        var stop = TimeSpan.FromMilliseconds(250);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            session.TranscribeAsync(1, card.Id, TimeSpan.Zero, stop, service, token: cancelled.Token));
        Assert.Equal(4000, service.Excerpt!.FrameCount);
        service.Excerpt = null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            session.TranscribeAsync(1, card.Id, TimeSpan.Zero, stop, service, token: cancelled.Token));
        Assert.Null(service.Excerpt);
        service.Change = null;
        service.Result = " ";
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            session.TranscribeAsync(1, card.Id, TimeSpan.Zero, stop, service));
        Assert.Same(snapshot, session.Snapshot);
    }

    private sealed class Transcriber : INotesTranscriber
    {
        internal NotesAudioClip? Excerpt;
        internal Action? Change;
        internal string Result = "预算确认";
        public Task<string> TranscribeAsync(NotesAudioClip excerpt, CancellationToken token)
        {
            Excerpt = excerpt;
            Change?.Invoke();
            return Task.FromResult(Result);
        }
    }

    private static NotesAudioClip Silence() => NotesAudioClip.FromPcm16("周会.wav", 16000, 1, new byte[3 * 32000]);

    private static NotesSession Example(out NotesObject card)
    {
        var session = NotesSdk.Create();
        var clip = Silence();
        card = NotesSdk.CreateRecording(session.Snapshot.Nodes.Last().Id, new(42, 40, 500, 144), clip, "周会",
            [new(NotesSourceKind.TimeNote, "分配任务", StartsAt: TimeSpan.FromSeconds(2)),
             new(NotesSourceKind.TimeNote, "定稿日期", StartsAt: TimeSpan.FromMilliseconds(500))]);
        session.Apply(0, new SetNotesAsset(clip.Asset), new SetNotesObject(card));
        return session;
    }
}
