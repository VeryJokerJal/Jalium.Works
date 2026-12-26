using System.Globalization;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public enum WordSpeechMode { Dictation, Transcript }

/// <summary>Only PCM audio and recognition options are shared with a host-selected service.</summary>
public sealed record WordSpeechRequest(PcmWave Audio, string Language, WordSpeechMode Mode);

public interface IWordSpeechProvider
{
    Task<TimedTextTrack> RecognizeAsync(WordSpeechRequest request, CancellationToken cancellationToken);
}

/// <summary>Immutable review copy. Recording, recognition and corrections never write to the document.</summary>
public sealed class WordSpeechDraft
{
    public Guid DocumentId { get; }
    public long Revision { get; }
    public TextRangePoint Start { get; }
    public TextRangePoint End { get; }
    public string Language { get; }
    public WordSpeechMode Mode { get; }
    public PcmWave? Audio { get; }
    public TimedTextTrack? Transcript { get; }

    internal WordSpeechDraft(Guid documentId, long revision, TextRangePoint start, TextRangePoint end,
        WordSpeechMode mode, string language, PcmWave? audio = null, TimedTextTrack? transcript = null)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        ArgumentException.ThrowIfNullOrWhiteSpace(language);
        DocumentId = documentId;
        Revision = revision;
        Start = start;
        End = end;
        Mode = mode;
        Language = CultureInfo.GetCultureInfo(language).Name;
        Audio = audio;
        Transcript = transcript;
        if (audio is not null && transcript is not null && transcript.Duration > audio.Duration)
        {
            // Subtitles use whole milliseconds. Round the very last fractional sample back into the file.
            var ticks = audio.Duration.Ticks;
            var limit = TimeSpan.FromTicks((ticks + TimeSpan.TicksPerMillisecond - 1) /
                TimeSpan.TicksPerMillisecond * TimeSpan.TicksPerMillisecond);
            if (transcript.Duration > limit || transcript.Cues[^1].Start >= audio.Duration)
                throw new InvalidDataException("时间戳超出录音时长。请检查字幕与音频是否匹配。");
            Transcript = new(transcript.Cues.Select(cue =>
                cue.End > audio.Duration ? cue with { End = audio.Duration } : cue));
        }
    }

    public WordSpeechDraft WithOptions(WordSpeechMode mode, string language) =>
        new(DocumentId, Revision, Start, End, mode, language, Audio, Transcript);

    public WordSpeechDraft WithRecording(PcmWave? audio) =>
        new(DocumentId, Revision, Start, End, Mode, Language, audio, Transcript);

    public WordSpeechDraft WithTranscript(TimedTextTrack? transcript) =>
        new(DocumentId, Revision, Start, End, Mode, Language, Audio, transcript);

    /// <summary>The original draft remains usable if recognition fails, is canceled or returns invalid times.</summary>
    public async Task<WordSpeechDraft> RecognizeAsync(IWordSpeechProvider provider, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        cancellationToken.ThrowIfCancellationRequested();
        var source = Audio ?? throw new InvalidOperationException("请先录音或导入 WAV。");
        var request = new WordSpeechRequest(source.Slice(TimeSpan.Zero, source.Duration), Language, Mode);
        var result = await provider.RecognizeAsync(request, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return WithTranscript(result ?? throw new InvalidDataException("语音服务没有返回转录内容。"));
    }

    public WordSpeechDraft Correct(int index, string text, string? speaker = null)
    {
        var track = Transcript ?? throw new InvalidOperationException("请先添加转录内容。");
        if ((uint)index >= (uint)track.Cues.Length) throw new ArgumentOutOfRangeException(nameof(index));
        var cue = track.Cues[index];
        return WithTranscript(new(track.Cues.SetItem(index, cue with { Text = text, Speaker = speaker ?? cue.Speaker })));
    }

    public string Preview(bool includeTimestamps = true, bool includeSpeakers = true)
    {
        if (Transcript is null) return "";
        var text = new StringBuilder();
        foreach (var cue in Transcript.Cues)
        {
            var words = cue.Text.Trim();
            if (Mode == WordSpeechMode.Transcript)
            {
                if (text.Length > 0) text.Append('\n');
                if (includeTimestamps)
                    text.Append('[').Append(Timestamp(cue.Start)).Append("] ");
                if (includeSpeakers && !string.IsNullOrWhiteSpace(cue.Speaker))
                    text.Append(cue.Speaker.Trim()).Append("　");
                text.Append(words);
            }
            else
            {
                foreach (var line in words.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    if (text.Length > 0 && NeedsSpace(text[^1], line[0])) text.Append(' ');
                    text.Append(line);
                }
            }
        }
        return text.ToString();

        static bool NeedsSpace(char previous, char next) =>
            (char.IsLetterOrDigit(previous) || previous is '.' or ',' or ';' or ':' or '!' or '?' or ')') &&
            (char.IsLetterOrDigit(next) || next == '(') && !EastAsian(previous) && !EastAsian(next);
        static bool EastAsian(char c) => c is >= '\u2e80' and <= '\u9fff' or >= '\uac00' and <= '\ud7af' or >= '\uf900' and <= '\ufaff';
    }

    internal static string Timestamp(TimeSpan time) =>
        FormattableString.Invariant($"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}.{time.Milliseconds:000}");

    internal void RequireTarget(DocumentSnapshot snapshot)
    {
        if (snapshot.Document.Id != DocumentId || snapshot.Revision != Revision)
            throw new EditConflictException("插入位置已变化。转录稿已保留，请重新选择正文位置。");
    }
}

public static partial class WordSdk
{
    public static WordSpeechDraft BeginSpeech(WorksSession session, TextRangePoint start, TextRangePoint end,
        WordSpeechMode mode = WordSpeechMode.Dictation, string language = "zh-CN", long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        return BeginSpeech(session.GetSnapshot(revision), start, end, mode, language);
    }

    internal static WordSpeechDraft BeginSpeech(DocumentSnapshot snapshot, TextRangePoint start, TextRangePoint end,
        WordSpeechMode mode, string language)
    {
        if (snapshot.Document is not TextDocument document)
            throw new ArgumentException("听写与转录需要 Word 会话。", nameof(snapshot));
        WordTextEditing.Prepare(document, start, end, "", "Works SDK");
        return new(document.Id, snapshot.Revision, start, end, mode, language);
    }

    /// <summary>Insert the reviewed text as one undo step, only at the original revision and selection.</summary>
    public static WordTextEditResult InsertSpeech(WorksSession session, WordSpeechDraft draft,
        bool includeTimestamps = true, bool includeSpeakers = true, string revisionAuthor = "Works SDK")
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(draft);
        var snapshot = session.GetSnapshot();
        return CommitSelectionEdit(session, snapshot,
            PrepareSpeech(snapshot, draft, includeTimestamps, includeSpeakers, revisionAuthor));
    }

    internal static WordTextEditing.Plan PrepareSpeech(DocumentSnapshot snapshot, WordSpeechDraft draft,
        bool includeTimestamps, bool includeSpeakers, string revisionAuthor)
    {
        draft.RequireTarget(snapshot);
        string text = draft.Preview(includeTimestamps, includeSpeakers);
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("请先校对转录内容。");
        return WordTextEditing.Prepare((TextDocument)snapshot.Document, draft.Start, draft.End, text, revisionAuthor);
    }
}
