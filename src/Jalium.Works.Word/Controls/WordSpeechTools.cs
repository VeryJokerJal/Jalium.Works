using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using static Jalium.Works.Sdk.UI.UiState;

namespace Jalium.Works.Word;

[TemplatePart(Name = "PART_SpeechPanel", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_SpeechText", Type = typeof(TextBox))]
public partial class WordEditor
{
    /// <summary>Optional, explicit recognition service. No audio is sent by the default editor.</summary>
    public IWordSpeechProvider? SpeechProvider { get; set; }
    /// <summary>Overrides system audio input and output for this editor.</summary>
    public IWorksAudioDevice? AudioDevice { get; set; }

    private void StopSpeechOnUnload(object sender, RoutedEventArgs e) => _tools.Speech.Stop();

    private sealed partial class SpeechTools : Bindable
    {
        private readonly WordEditor _owner;
        private WordSpeechDraft? _draft;
        private int _index;
        private bool _visible, _preview, _timestamps = true, _speakers = true, _edited, _inserted;
        private bool _savedAudio, _savedText;
        private string _speaker = "", _text = "", _start = "", _end = "", _message = "";
        private string? _confirm;

        internal SpeechTools(WordEditor owner)
        {
            _owner = owner;
            Language = new("识别语言", "zh-CN", tag =>
            {
                _draft = _draft?.WithOptions(_draft.Mode, tag);
                Focus("PART_SpeechLanguage");
            });
            Open = new(OpenPanel, () => _owner.CanEdit && !_owner.IsReadingView && _owner._inlineCellDraft is null);
            Act = new(value => { if (value is string key) Run(key); });
        }

        public WorksCommand Open { get; }
        public WorksCommand Act { get; }
        public bool IsOpen => _visible;
        public Visibility Panel => Visible(_visible);
        public bool CanEdit => _request is null && !_inserted && _confirm is null;
        public Visibility Compose => Visible(!_preview && !_inserted);
        public Visibility Review => Visible(_preview || _inserted);
        public Visibility Footer => Visible(_confirm is null && _request is null);
        public Visibility Confirmation => Visible(_confirm is not null);
        public Visibility Stash => Visible(_confirm == "Close" && !_inserted);
        public Visibility Back => Visible(_preview && !_inserted);
        public Visibility Delivery => Visible(!_inserted);
        public string DeliveryText => !_preview ? "预览正文" : _draft?.Start == _draft?.End ? "插入正文" : "替换选区";
        public string ConfirmText => _confirm == "Remove" ? "删除此段" : "放弃并关闭";
        public string CloseText => _inserted ? "完成" : "关闭";
        public string Message { get => _message; private set { if (Set(ref _message, value)) Notify(nameof(HasMessage)); } }
        public Visibility HasMessage => Visible(Message.Length > 0);
        public string Target => _inserted ? "已插入正文" : _draft?.Start == _draft?.End ? "插入到光标处" : "将替换所选文字";
        public string PreviewText => _preview ? _draft?.Preview(Timestamps, Speakers) ?? "" : "";
        public bool Dictation => _draft?.Mode == WordSpeechMode.Dictation;
        public bool Transcript => _draft?.Mode == WordSpeechMode.Transcript;
        public Visibility Labels => Visible(Transcript && !_inserted);
        public bool Timestamps { get => _timestamps; set { if (Set(ref _timestamps, value)) Notify(nameof(PreviewText)); } }
        public bool Speakers { get => _speakers; set { if (Set(ref _speakers, value)) Notify(nameof(PreviewText)); } }
        public SpeechLanguages Language { get; }
        public string TimestampLabel => Timestamps ? "时间戳 · 显示" : "时间戳 · 隐藏";
        public string SpeakerLabel => Speakers ? "讲者 · 显示" : "讲者 · 隐藏";
        public string Speaker { get => _speaker; set { if (Set(ref _speaker, value ?? "")) Edited(); } }
        public string Text { get => _text; set { if (Set(ref _text, value ?? "")) Edited(); } }
        public string Start { get => _start; set { if (Set(ref _start, value ?? "")) Edited(); } }
        public string End { get => _end; set { if (Set(ref _end, value ?? "")) Edited(); } }
        private int Count => _draft?.Transcript?.Cues.Length ?? 0;
        private bool HasInput => _edited && (Count > 0 || Speaker.Length > 0 || Text.Length > 0);
        public string Position => _index == Count ? Count == 0 ? "第 1 段" : $"新段落 · {_index + 1}" : $"{_index + 1} / {Count}";
        public Visibility Sequence => Visible(Count > 0);
        public bool CanPrevious => _index > 0;
        public bool CanNext => _index + 1 < Count;
        public bool CanRemove => _index < Count;
        public Visibility Load => Visible(Count == 0 && !HasInput && _request is null);
        public Visibility Save => Visible(Count > 0 || HasInput);
        public Visibility Recording => Visible(_draft?.Audio is not null);
        public Visibility ChooseAudio => Visible(_draft?.Audio is null && !_preview && _request is null);
        public Visibility Capture => Visible(_draft?.Audio is null && Count == 0 && !HasInput && _request is null);
        public Visibility Recognize => Visible(_owner.SpeechProvider is not null && _draft?.Audio is not null && Count == 0 && !HasInput);
        public string ServiceHint => _owner.SpeechProvider is null
            ? "未连接识别服务。可本地录音、导入字幕或手动逐段校对。"
            : "点击「识别录音」才会将声音和语言选项交给宿主的语音服务。";

        internal bool Pending => _request is not null || HasInput || _draft?.Audio is not null && !_savedAudio ||
            Count > 0 && !_savedText && !_inserted;

        private void Edited()
        {
            if (_draft is null || _inserted || _preview || !CanEdit) return;
            _edited = true;
            Notify(nameof(Load)); Notify(nameof(Capture)); Notify(nameof(Save)); Notify(nameof(Recognize));
        }

        private void OpenPanel()
        {
            if (IsOpen) { Focus(); return; }
            try
            {
                if (_owner.GetTemplateChild("PART_SpeechPanel") is null ||
                    !_owner.CommitWordInput() || _owner.Session?.Snapshot is not { Document: TextDocument doc } snapshot ||
                    _owner._editor is not { } body) return;
                var selection = _owner.RichPasteSelection(body, doc) ?? throw new InvalidOperationException("请先在正文中选择插入位置。");
                var target = WordSdk.BeginSpeech(snapshot, selection.Start, selection.End,
                    _draft?.Mode ?? WordSpeechMode.Dictation, Language.Tag);
                bool resumed = _draft is not null;
                _draft = target.WithRecording(_draft?.Audio).WithTranscript(_draft?.Transcript);
                if (!resumed) ShowCue(0);
                _visible = true;
                _confirm = null;
                Message = resumed ? "已保留草稿。请确认当前插入位置。" : "";
                Update();
                Focus();
            }
            catch (Exception error) when (error is not OutOfMemoryException) { _owner.Report?.Invoke(error.Message); }
        }

        internal bool AllowCommit()
        {
            if (!Pending && !IsOpen) return true;
            _visible = true;
            if (_request is null) Message = "请先处理听写草稿。可另存录音和字幕，再关闭面板。";
            Update();
            Focus();
            _owner.Report?.Invoke(Message);
            return false;
        }

        internal void Focus(string? name = null) => _owner.Dispatcher.BeginInvoke(() =>
        {
            if (!_visible || !_owner.IsVisible) return;
            _owner.UpdateLayout();
            name ??= _request is not null ? "PART_SpeechStop" : _confirm is not null ? "PART_SpeechCancel" :
                _inserted ? "PART_SpeechClose" : _preview ? "PART_SpeechDeliver" : "PART_SpeechText";
            if (_owner.GetTemplateChild(name) is not FrameworkElement { IsVisible: true } target) return;
            target.Focus();
            if (_owner.GetTemplateChild("PART_SpeechScroll") is ScrollViewer scroll)
            {
                if (name == "PART_SpeechText") scroll.ScrollToVerticalOffset(scroll.ScrollableHeight);
                else if (name is "PART_SpeechLanguage" or "PART_SpeechDeliver") scroll.ScrollToVerticalOffset(0);
            }
        });

        internal void RevealText() => _owner.Dispatcher.BeginInvoke(() =>
        {
            if (_visible && _owner.GetTemplateChild("PART_SpeechText") is TextBox { IsKeyboardFocused: true } &&
                _owner.GetTemplateChild("PART_SpeechScroll") is ScrollViewer scroll)
                scroll.ScrollToVerticalOffset(scroll.ScrollableHeight);
        });

        internal void Reset()
        {
            Stop();
            _request = null;
            _draft = null;
            _visible = _preview = _inserted = _edited = _savedText = _savedAudio = false;
            _confirm = null;
            _text = _speaker = _start = _end = _message = "";
            _index = 0;
            Language.Expand(false);
            ResetAudio();
            Update();
        }

        private void Return(bool keep)
        {
            if (keep) { _visible = _preview = false; _confirm = null; Update(); }
            else Reset();
            _owner.Activate();
        }

        internal bool HandleKey(KeyEventArgs e)
        {
            if (!_visible) return false;
            if (InputMethod.IsComposing || e.KeyboardModifiers != ModifierKeys.None || e.Key != Key.Escape) return true;
            if (Language.IsExpanded) { Language.Expand(false); Focus("PART_SpeechLanguage"); e.Handled = true; return true; }
            Run(_request is not null ? "Stop" : _confirm is not null ? "Cancel" : _preview && !_inserted ? "Back" : "Close");
            e.Handled = true;
            return true;
        }

        private void Run(string key)
        {
            if (!_visible || _draft is null || InputMethod.IsComposing) return;
            if (key == "Stop") { Stop(); return; }
            if (_request is not null) return;
            if ((_preview || _inserted) && key is "ImportAudio" or "ImportText" or "Record" or "Recognize" or
                "Previous" or "Next" or "Add" or "Remove" or "PlayCue") return;
            try
            {
                Message = "";
                if (_confirm is not null)
                {
                    string proposal = _confirm;
                    _confirm = null;
                    if (key == "Confirm")
                    {
                        if (proposal == "Close") { Return(false); return; }
                        Remove();
                    }
                    else if (key == "Stash" && !_inserted && proposal == "Close") { Return(true); return; }
                    Focus();
                    return;
                }
                Language.Expand(false);
                switch (key)
                {
                    case "Timestamps": Timestamps = !Timestamps; break;
                    case "Speakers": Speakers = !Speakers; break;
                    case "Close":
                        if (!Pending) { Return(false); return; }
                        _confirm = "Close";
                        Message = _inserted ? "录音尚未另存。放弃后只保留已插入的正文。" :
                            "暂存仅保留在当前标签中。放弃将清除未另存的录音和草稿。";
                        Focus();
                        break;
                    case "SaveAudio": _ = OperateAsync("SaveAudio"); break;
                    case "SaveText": if (!_inserted && !_preview) ApplyCue(); _ = OperateAsync("SaveText"); break;
                    case "Play": _ = OperateAsync(key); break;
                    case "PlayCue": _ = OperateAsync(key); break;
                    case "Record" or "Recognize" or "ImportAudio" or "ImportText" when !_inserted && !_preview:
                        _ = OperateAsync(key);
                        break;
                    case "Dictate" or "Transcribe" when !_inserted:
                        _draft = _draft.WithOptions(key == "Dictate" ? WordSpeechMode.Dictation : WordSpeechMode.Transcript, Language.Tag);
                        break;
                    case "Back": _preview = false; Focus(); break;
                    case "Deliver" when !_inserted:
                        if (_preview) Insert();
                        else { ApplyCue(); _preview = true; Focus(); }
                        break;
                    case "Previous" when CanPrevious:
                    case "Next" when CanNext:
                        int next = _index + (key == "Next" ? 1 : -1);
                        if (_index < Count || HasInput) ApplyCue();
                        ShowCue(Math.Min(next, Count - 1));
                        Focus();
                        break;
                    case "Add":
                        ApplyCue();
                        ShowCue(Count);
                        Focus();
                        break;
                    case "Remove" when CanRemove:
                        Message = $"确定删除第 {_index + 1} 段转录文字吗？录音会保留。";
                        _confirm = "Remove";
                        Focus();
                        break;
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException) { Message = error.Message; }
            finally { Update(); }
        }

        private void ShowCue(int index)
        {
            _index = index;
            TimedTextCue? cue = index < Count ? _draft!.Transcript!.Cues[index] : null;
            var start = cue?.Start ?? _draft?.Transcript?.Duration ?? TimeSpan.Zero;
            var end = cue?.End ?? (start + TimeSpan.FromSeconds(5));
            if (cue is null && _draft?.Audio is { } audio)
            {
                if (start >= audio.Duration)
                {
                    start = _draft!.Transcript!.Cues[^1].Start;
                    Message = "已到录音末尾。请调整起止时间，可与其他讲者重叠。";
                }
                if (end > audio.Duration || Count == 0) end = audio.Duration;
            }
            _speaker = cue?.Speaker ?? "";
            _text = cue?.Text ?? "";
            _start = WordSpeechDraft.Timestamp(start);
            long remainder = end.Ticks % TimeSpan.TicksPerMillisecond;
            _end = WordSpeechDraft.Timestamp(remainder == 0 ? end : end.Add(TimeSpan.FromTicks(TimeSpan.TicksPerMillisecond - remainder)));
            _edited = false;
            Update();
        }

        private static TimeSpan Time(string value)
        {
            string[] formats = [@"hh\:mm\:ss\.fff", @"hh\:mm\:ss\.ff", @"hh\:mm\:ss\.f", @"hh\:mm\:ss",
                @"mm\:ss\.fff", @"mm\:ss\.ff", @"mm\:ss\.f", @"mm\:ss"];
            value = value.Trim().Replace(',', '.');
            if (value.Length is 8 or 10 or 11 or 12 && value[2] == ':' && value[5] == ':' &&
                int.TryParse(value[..2], NumberStyles.None, CultureInfo.InvariantCulture, out int hour))
                return TimeSpan.FromHours(hour) + Time(value[3..]);
            if (TimeSpan.TryParseExact(value, formats, CultureInfo.InvariantCulture, out var result)) return result;
            throw new InvalidDataException("时间请填写为 00:00:00.000 或 00:00。");
        }

        private void ApplyCue()
        {
            if (_draft is null) return;
            if (!_edited && _index < Count) return;
            if (_index == Count && !HasInput && Count > 0) { ShowCue(Count - 1); return; }
            if (string.IsNullOrWhiteSpace(Text)) throw new InvalidDataException("请输入本段内容，或导入 SRT / WebVTT 字幕。");
            var cues = _draft.Transcript?.Cues.ToList() ?? [];
            var item = new TimedTextCue(Time(Start), Time(End), Text.Trim().ReplaceLineEndings("\n"), Speaker.Trim());
            if (_index < Count) cues[_index] = item; else cues.Add(item);
            var ordered = cues.OrderBy(c => c.Start).ToArray();
            _draft = _draft.WithTranscript(new(ordered));
            _savedText = false;
            ShowCue(Array.FindIndex(ordered, c => ReferenceEquals(c, item)));
        }

        private void Remove()
        {
            if (!CanRemove || _draft?.Transcript is not { } track) return;
            _draft = _draft.WithTranscript(Count == 1 ? null : new(track.Cues.RemoveAt(_index)));
            _savedText = false;
            ShowCue(Math.Max(0, Math.Min(_index, Count - 1)));
        }

        private void Insert()
        {
            if (_draft is null || _owner.Session is not { } session || !_owner.CanEdit)
                throw new InvalidOperationException("当前文档不可编辑，仍可另存草稿。");
            var snapshot = session.Snapshot;
            var plan = WordSdk.PrepareSpeech(snapshot, _draft, Timestamps, Speakers, _owner.CurrentRevisionAuthor);
            if (plan.Edit is { } edit) session.Execute(EditCommand.Create(snapshot, edit, "Desktop"));
            _inserted = true;
            _owner.NavigateTo(plan.Caret.ParagraphId, plan.Caret.Offset, 0);
            _owner.SetStatus("已插入校对后的文字");
            if (!Pending) { Return(false); return; }
            Message = "正文已插入。可另存原始录音和字幕，关闭后不再保留录音。";
            Focus();
        }

        private void Update()
        {
            // Jalium bindings subscribe to individual names.
            Notify(nameof(IsOpen)); Notify(nameof(Panel)); Notify(nameof(CanEdit)); Notify(nameof(Compose));
            Notify(nameof(Review)); Notify(nameof(Footer)); Notify(nameof(Confirmation)); Notify(nameof(Stash));
            Notify(nameof(Back)); Notify(nameof(Delivery)); Notify(nameof(DeliveryText)); Notify(nameof(ConfirmText));
            Notify(nameof(CloseText)); Notify(nameof(Message)); Notify(nameof(Target)); Notify(nameof(PreviewText));
            Notify(nameof(HasMessage)); Notify(nameof(TimestampLabel)); Notify(nameof(SpeakerLabel));
            Notify(nameof(Dictation)); Notify(nameof(Transcript)); Notify(nameof(Labels)); Notify(nameof(Speaker));
            Notify(nameof(Text)); Notify(nameof(Start)); Notify(nameof(End)); Notify(nameof(Position)); Notify(nameof(Sequence));
            Notify(nameof(CanPrevious)); Notify(nameof(CanNext)); Notify(nameof(CanRemove)); Notify(nameof(Load));
            Notify(nameof(Save)); Notify(nameof(Recording)); Notify(nameof(ChooseAudio)); Notify(nameof(Capture));
            Notify(nameof(Recognize)); Notify(nameof(ServiceHint));
            UpdateAudio();
        }
    }
}
