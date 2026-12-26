using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Sdk.UI;
using static Jalium.Works.Sdk.UI.UiState;

namespace Jalium.Works.Notes;

public sealed partial class NotesWorkspace
{
    public static readonly DependencyProperty AudioDeviceProperty = DependencyProperty.Register(nameof(AudioDevice),
        typeof(INotesAudioDevice), typeof(NotesWorkspace), new PropertyMetadata(null));
    public static readonly DependencyProperty TranscriberProperty = DependencyProperty.Register(nameof(Transcriber),
        typeof(INotesTranscriber), typeof(NotesWorkspace), new PropertyMetadata(null,
            (owner, _) => ((NotesWorkspace)owner)._state.UpdateVoice()));

    public INotesAudioDevice? AudioDevice
    {
        get => (INotesAudioDevice?)GetValue(AudioDeviceProperty);
        set => SetValue(AudioDeviceProperty, value);
    }
    public INotesTranscriber? Transcriber
    {
        get => (INotesTranscriber?)GetValue(TranscriberProperty);
        set => SetValue(TranscriberProperty, value);
    }

    public bool IsRecording => _state.IsRecording;
    public bool HasPendingRecording => _state.HasPendingRecording;

    private sealed class WaveBar(float level) : Bindable
    {
        private double _height = Amplitude(level);
        private bool _played;
        public double Height { get => _height; private set => Set(ref _height, value); }
        public bool Played { get => _played; set => Set(ref _played, value); }
        public void SetLevel(float value) => Height = Amplitude(value);
        private static double Amplitude(float value) => 3 + Math.Round(31 * Math.Sqrt(Math.Clamp(value, 0, 1)));
    }

    private sealed record VoiceRow(string At, string Text, string Label, bool Current, WorksCommand Choose,
        WorksCommand Listen, WorksCommand Remove)
    {
        public string PlayName => $"播放 {At} 的片段";
        public string RemoveName => $"删除 {At} 的{Label}";
    }

    private static string Stamp(TimeSpan value) => value.ToString(@"mm\:ss\.f", CultureInfo.InvariantCulture);

    private sealed partial class CardState
    {
        private NotesAudioClip? _clip;
        public string VoiceSummary => _clip is null ? "" : $"{Stamp(_clip.Duration)}   ·   {Model.SourceText.Count(s => s.StartsAt.HasValue)} 个时间点";
        public Visibility AudioVisibility => Visible(_clip is not null);
        public WaveBar[] MiniWave { get; private set; } = [];
        public WorksCommand OpenVoice { get; }
        internal bool HasAudio => _clip is not null;

        private void ReadVoice()
        {
            if (_attachment is null || !(Path.GetExtension(_attachment.FileName).Equals(".wav", StringComparison.OrdinalIgnoreCase) ||
                _attachment.MediaType is "audio/wav" or "audio/x-wav")) return;
            try
            {
                _clip = NotesAudioClip.Read(_attachment);
                MiniWave = [.. _clip.Peaks(34).Select(level => new WaveBar(level))];
            }
            catch (Exception e) when (e is NotSupportedException or InvalidDataException) { }
        }
    }

    private sealed partial class WorkspaceState
    {
        private NotesAudioClip? _voiceClip;
        private ImmutableArray<NotesSourceText> _voiceSources = [];
        private Guid? _voiceId, _voicePage;
        private long _voiceRevision;
        private string _voiceName = "", _voiceText = "";
        private int? _editingVoice, _selectedCue;
        private (TimeSpan Start, TimeSpan End)? _playRange;
        private TimeSpan _playhead, _recorded, _rangeStart;
        private TimeSpan? _rangeEnd;
        private bool _discard, _manualStart;
        private CancellationTokenSource? _microphone, _speaker, _recognitionRequest;
        private Task _playing = Task.CompletedTask;
        private bool IsPlaying => _speaker is not null;
        private TimeSpan VoiceLength => _voiceClip?.Duration ?? _recorded;
        private bool NewClip => _voiceClip is not null && _voiceId is null;
        internal bool HasPendingRecording => IsRecording || NewClip || _panel == "Voice" && CueDraft;
        internal bool IsRecording => _microphone is not null;
        public Visibility VoicePanel => Visible(_panel == "Voice");
        public Visibility VoiceLanding => Visible(!IsRecording && _voiceClip is null);
        public Visibility VoiceStudio => Visible((IsRecording || _voiceClip is not null) && !_discard);
        public Visibility VoiceConfirm => Visible(_discard);
        public Visibility VoiceSave => Visible(NewClip);
        public Visibility VoiceExisting => Visible(_voiceId.HasValue);
        public Visibility VoiceReady => Visible(_voiceClip is not null);
        public Visibility VoiceLive => Visible(IsRecording);
        public Visibility VoiceCancelEdit => Visible(_editingVoice.HasValue || _manualStart || VoiceText.Length > 0);
        public Visibility VoiceProvider => Visible(_voiceClip is not null && _owner.Transcriber is not null && !Opened);
        public string VoiceFile => _voiceName;
        public string VoiceHeading => IsRecording ? "正在录音" : IsPlaying ? "正在播放" : NewClip ? "录音预览" : "录音笔记";
        public string VoicePrompt => _dictated ? "输入所选片段的原话" : "记下此刻的内容";
        public bool IsTranscript => _dictated;
        public bool IsTimeNote => !_dictated;
        public string VoiceTimer => Stamp(IsRecording ? _recorded : _playhead);
        public string VoiceTotal => IsRecording ? "最多 04:00" : "/ " + Stamp(VoiceLength);
        public string VoicePlayLabel => IsPlaying ? "暂停" : _playRange.HasValue ? "播放片段" : "播放";
        public string VoicePlayIcon => IsPlaying ? "\uE769" : "\uE768";
        public string VoiceAddLabel => _editingVoice.HasValue ? "更新" : "添加";
        public string VoiceRange => _rangeEnd is { } stop ? Stamp(_rangeStart) + " – " + Stamp(stop) :
            Stamp(_manualStart || _editingVoice.HasValue ? _rangeStart : IsRecording ? _recorded : _playhead);
        public string VoiceTitle { get => _voiceName; set => Set(ref _voiceName, value ?? ""); }
        public string VoiceText
        {
            get => _voiceText;
            set
            {
                if (!_manualStart && !_editingVoice.HasValue && _voiceText.Length == 0 && !string.IsNullOrEmpty(value))
                    SetVoiceStart();
                if (Set(ref _voiceText, value ?? "")) Notify(nameof(VoiceCancelEdit));
            }
        }

        public WaveBar[] AudioWave { get; private set; } = [];
        public VoiceRow[] AudioRows { get; private set; } = [];
        public double VoicePosition
        {
            get => VoiceLength.Ticks > 0 ? 1000d * _playhead.Ticks / VoiceLength.Ticks : 0;
            set
            {
                if (_voiceClip is null || !double.IsFinite(value) || Math.Abs(VoicePosition - value) < .001) return;
                SeekVoice(TimeSpan.FromTicks((long)(VoiceLength.Ticks * Math.Clamp(value / 1000d, 0, 1))));
            }
        }

        [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(WaveBar))]
        [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(VoiceRow))]
        internal void UpdateVoice()
        {
            foreach (string name in new[] { nameof(VoicePrompt), nameof(IsTranscript), nameof(IsTimeNote), nameof(VoicePanel), nameof(VoiceLanding), nameof(VoiceStudio), nameof(VoiceConfirm),
                nameof(VoiceSave), nameof(VoiceExisting), nameof(VoiceReady), nameof(VoiceLive), nameof(VoiceCancelEdit), nameof(VoiceProvider),
                nameof(VoiceHeading), nameof(VoicePlayLabel), nameof(VoicePlayIcon), nameof(VoiceAddLabel), nameof(PanelTitle),
                nameof(VoiceTitle), nameof(VoiceFile), nameof(VoiceText), nameof(AudioWave), nameof(AudioRows) }) Notify(name);
            UpdateClock();
        }

        private void UpdateClock()
        {
            Notify(nameof(VoiceTimer)); Notify(nameof(VoiceTotal)); Notify(nameof(VoiceRange)); Notify(nameof(VoicePosition));
            if (_voiceClip is null) return;
            int completed = (int)Math.Ceiling(VoicePosition * AudioWave.Length / 1000);
            for (int i = 0; i < AudioWave.Length; i++) AudioWave[i].Played = i < completed;
        }

        private void ReadCues()
        {
            var sources = _voiceSources;
            bool Active() => !_discard && !Working && _panel == "Voice" && _voiceSources == sources;
            AudioRows = _voiceClip is null
                ? [.. _voiceSources.Select((entry, index) => MakeRow(index, entry.StartsAt!.Value, null, entry.Text, entry.Kind))]
                : [.. new NotesRecording(_voiceClip, _voiceSources).Cues.Select(entry =>
                    MakeRow(entry.SourceIndex, entry.Start, entry.End, entry.Text, entry.Kind))];
            Notify(nameof(AudioRows));

            VoiceRow MakeRow(int index, TimeSpan start, TimeSpan? end, string text, NotesSourceKind kind) =>
                new(Stamp(start), text, kind == NotesSourceKind.Transcript ? "转录" : "笔记", _selectedCue == index,
                    new(() => { if (Active()) ChooseCue(index, start, end); }), new(() =>
                    {
                        if (Active() && end is { } limit && _voiceClip is not null)
                        {
                            SelectInterval(index, start, limit);
                            StartPlaying(start, limit);
                        }
                    }, () => end is not null), new(() => { if (Active()) RemoveCue(index); }));
        }

        internal void OpenVoicePanel(Guid? objectId = null, int? sourceIndex = null)
        {
            if (PanelOpen || !CommitPending() || Session is not { } session || _pageId is not { } page) return;
            var snapshot = session.Snapshot;
            ResetVoice();
            _voicePage = page;
            _voiceRevision = snapshot.Revision;
            if (objectId is { } id)
            {
                var item = NotesEdits.Object(snapshot, id);
                if (item.PageId != page) return;
                var recording = NotesSdk.OpenRecording(snapshot, id);
                _voiceId = id;
                _voiceSources = item.SourceText;
                _voiceName = item.Content is NotesAttachment { Caption.Length: > 0 } file ? file.Caption : recording.Clip.Asset.FileName;
                LoadClip(recording.Clip);
                if (recording.Cues.FirstOrDefault(c => c.SourceIndex == sourceIndex) is { } cue)
                    SelectInterval(cue.SourceIndex, cue.Start, cue.End);
            }
            ShowPanel("Voice", "PART_Voice");
            UpdateVoice();
        }

        private void SelectInterval(int index, TimeSpan start, TimeSpan end)
        {
            StopPlaying();
            _selectedCue = index;
            _playRange = (start, end);
            _playhead = start;
            if (_editingVoice is null && !CueDraft)
            {
                _rangeStart = start;
                _rangeEnd = end;
                _manualStart = true;
            }
            ReadCues();
            UpdateVoice();
        }

        private void ClearInterval()
        {
            _playRange = null;
            Notify(nameof(VoicePlayLabel));
            if (_selectedCue is null) return;
            _selectedCue = null;
            ReadCues();
        }

        private void LoadClip(NotesAudioClip clip)
        {
            if (_manualStart && _rangeStart == clip.Duration)
                _rangeStart -= TimeSpan.FromTicks(TimeSpan.TicksPerSecond / NotesRecordingBuffer.SampleRate);
            _voiceClip = clip;
            _recorded = _playhead = TimeSpan.Zero;
            AudioWave = [.. clip.Peaks(52).Select(level => new WaveBar(level))];
            ReadCues();
            UpdateVoice();
        }

        private bool CueDraft => !string.IsNullOrWhiteSpace(VoiceText) && (_editingVoice is not { } index ||
            _voiceSources[index].Text != VoiceText || _rangeStart != _voiceSources[index].StartsAt ||
            _rangeEnd != _voiceSources[index].EndsAt ||
            _dictated != (_voiceSources[index].Kind == NotesSourceKind.Transcript));

        private void SetVoiceStart()
        {
            _manualStart = true;
            _rangeStart = IsRecording ? _recorded : _playhead;
            if (_rangeEnd <= _rangeStart) _rangeEnd = null;
            ClearInterval();
            Notify(nameof(VoiceRange)); Notify(nameof(VoiceCancelEdit));
        }

        private void SetVoiceEnd()
        {
            if (_voiceClip is null || !_voiceClip.IsValidRange(_rangeStart, _playhead))
            { PanelError = "请先设定起点，再把进度拖到起点之后。"; return; }
            StopPlaying();
            _manualStart = true;
            _rangeEnd = _playhead;
            _playRange = (_rangeStart, _playhead);
            Notify(nameof(VoicePlayLabel));
            Notify(nameof(VoiceRange)); Notify(nameof(VoiceCancelEdit));
        }

        private void ChooseCue(int index, TimeSpan start, TimeSpan? end)
        {
            if (_discard || Working || _panel != "Voice") return;
            if (CueDraft) { PanelError = "先保存或清空正在编辑的标记。"; return; }
            PanelError = "";
            if (end is { } limit) SelectInterval(index, start, limit);
            _selectedCue = index;
            _manualStart = true;
            _rangeStart = start;
            _rangeEnd = _voiceSources[index].EndsAt;
            _editingVoice = index;
            _dictated = _voiceSources[index].Kind == NotesSourceKind.Transcript;
            _voiceText = _voiceSources[index].Text;
            ReadCues();
            UpdateVoice();
            _owner.FocusLibrary("PART_VoiceText");
        }

        private void ClearCue()
        {
            StopPlaying();
            _selectedCue = null;
            _playRange = null;
            _voiceText = "";
            _manualStart = false;
            _editingVoice = null;
            _rangeStart = TimeSpan.Zero;
            _rangeEnd = null;
            _dictated = false;
            ReadCues();
            UpdateVoice();
        }

        private bool _dictated;
        private bool SaveCue()
        {
            if (string.IsNullOrWhiteSpace(VoiceText)) { PanelError = "请先输入时间点对应的内容。"; return false; }
            if (_editingVoice is null && _voiceSources.Length >= 128)
            { PanelError = "录音最多可保留 128 条标记。请编辑或删除现有标记。"; return false; }
            if (!_manualStart) SetVoiceStart();
            var start = _rangeStart;
            if (VoiceLength <= TimeSpan.Zero) { PanelError = "正在等待麦克风采样。"; return false; }
            if (start == VoiceLength && IsRecording) start -= TimeSpan.FromTicks(TimeSpan.TicksPerSecond / NotesRecordingBuffer.SampleRate);
            if (_dictated && _rangeEnd is null &&
                (_editingVoice is not { } saved || _voiceSources[saved].Kind != NotesSourceKind.Transcript))
            { PanelError = "请拖动进度设定转录的起点和终点。"; return false; }
            var kind = _dictated ? NotesSourceKind.Transcript : NotesSourceKind.TimeNote;
            var cue = new NotesSourceText(kind, VoiceText.Trim(), StartsAt: start) { EndsAt = _rangeEnd };
            if (_voiceClip is not null) NotesSdk.RequireCue(_voiceClip, cue);
            if (_voiceId is { } id) ApplyVoice(new SetNotesCue(id, cue, _editingVoice));
            else _voiceSources = _editingVoice is { } index ? _voiceSources.SetItem(index, cue) : _voiceSources.Add(cue);
            ClearCue();
            _owner.FocusLibrary("PART_VoiceText");
            return true;
        }

        private void RemoveCue(int index)
        {
            if (_discard || Working || _panel != "Voice") return;
            if (CueDraft) { PanelError = "先保存或清空正在编辑的标记。"; return; }
            try
            {
                PanelError = "";
                if (_voiceId is { } id)
                {
                    ApplyVoice(new DeleteNotesCue(id, index));
                    Status = "已删除时间点，可从历史版本恢复";
                }
                else _voiceSources = _voiceSources.RemoveAt(index);
                ClearCue();
            }
            catch (Exception error) when (Expected(error)) { PanelError = error.Message; }
        }

        private void ApplyVoice(NotesEdit edit)
        {
            if (Session is not { } session || _voiceId is not { } id) return;
            var next = session.Apply(_voiceRevision, edit);
            _voiceRevision = next.Revision;
            _voiceSources = NotesEdits.Object(next, id).SourceText;
        }

        private void AttachVoice()
        {
            if (_voiceClip is not { } clip || _voiceId.HasValue || Session is not { } session || _voicePage is not { } page) return;
            if (CueDraft && !SaveCue()) return;
            string title = VoiceTitle.Trim();
            if (title.Length == 0) { PanelError = "请填写录音名称。"; return; }
            var item = NotesSdk.CreateRecording(page, NextCardBounds(460, 165), clip, title, _voiceSources);
            session.Apply(_voiceRevision, new SetNotesAsset(clip.Asset), new SetNotesObject(item));
            ResetVoice();
            Dismiss();
            SetSelection(_cards.FirstOrDefault(c => c.Model.Id == item.Id));
            _owner.Reveal(item.Bounds);
            Status = "已添加录音和时间标记";
        }

        private bool CloseVoice()
        {
            if (_panel != "Voice") return true;
            StopAudio();
            if (IsRecording) return false;
            if (HasPendingRecording)
            {
                _discard = !_discard;
                PanelError = "";
                UpdateVoice();
                _owner.FocusLibrary(_discard ? "PART_VoiceKeep" : "PART_VoiceText");
                return false;
            }
            return true;
        }

        private void ResetVoice()
        {
            StopAudio();
            _microphone = null;
            _recognitionRequest = null;
            _voiceClip = null;
            _voiceId = _voicePage = null;
            _voiceName = _voiceText = "";
            _voiceSources = [];
            _recorded = _playhead = _rangeStart = TimeSpan.Zero;
            _rangeEnd = null;
            _manualStart = _discard = _dictated = false;
            _editingVoice = _selectedCue = null;
            _playRange = null;
            AudioRows = [];
            AudioWave = [];
            UpdateVoice();
        }

        internal void StopAudio()
        {
            _microphone?.Cancel();
            _recognitionRequest?.Cancel();
            StopPlaying();
        }

        private void VoiceCommand(string action)
        {
            if (_panel != "Voice" || Working || _discard && action is not ("VoiceKeep" or "VoiceDiscard")) return;
            switch (action)
            {
                case "VoiceBegin" when _voiceClip is null && !IsRecording: _ = CaptureAudioAsync(); break;
                case "VoiceImport" when _voiceClip is null && !IsRecording: _ = ChooseAudioAsync(); break;
                case "VoiceStop": _microphone?.Cancel(); break;
                case "VoiceToggle" when _voiceClip is not null:
                    if (IsPlaying) StopPlaying();
                    else
                    {
                        var (start, end) = _playRange ?? (TimeSpan.Zero, VoiceLength);
                        var from = _playhead >= start && _voiceClip.IsValidRange(_playhead, end) ? _playhead : start;
                        StartPlaying(from, end);
                    }
                    break;
                case "VoiceEarlier": SeekVoice(_playhead - TimeSpan.FromSeconds(5)); break;
                case "VoiceLater": SeekVoice(_playhead + TimeSpan.FromSeconds(5)); break;
                case "VoiceStart": SetVoiceStart(); break;
                case "VoiceEnd": SetVoiceEnd(); break;
                case "VoiceAdd": SaveCue(); break;
                case "VoiceClear": ClearCue(); break;
                case "VoiceInsert": AttachVoice(); break;
                case "VoiceKeep" when _discard: CloseVoice(); break;
                case "VoiceNote" or "VoiceTranscript" when _voiceClip is not null:
                    _dictated = action == "VoiceTranscript";
                    UpdateVoice();
                    _owner.FocusLibrary("PART_VoiceText");
                    break;
                case "VoiceDiscard" when _discard: ResetVoice(); Dismiss(); break;
                case "VoiceTranscribe": _ = TranscribeAudioAsync(); break;
            }
        }
    }
}
