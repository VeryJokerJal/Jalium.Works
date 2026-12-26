using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using static Jalium.Works.Sdk.UI.UiState;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private sealed partial class SpeechTools
    {
        private CancellationTokenSource? _request;
        private string _operation = "";
        private TimeSpan _position;
        private IWorksAudioDevice Device => _owner.AudioDevice ?? SystemAudioDevice.Instance;
        public WaveBar[] Wave { get; private set; } = [];
        public Visibility Waveform => Visible(_operation == "Record" || _draft?.Audio is not null);
        public Visibility Working => Visible(_request is not null);
        public Visibility AudioActions => Visible(_request is null);
        public Visibility Correction => Visible(!_preview && !_inserted && _operation != "Record");
        public Visibility RecordingStatus => Visible(_operation == "Record");
        public bool Idle => _request is null && _confirm is null;
        public string StopText => _operation switch
        {
            "Record" => "结束录音",
            "Play" or "PlayCue" => "停止播放",
            _ => "取消"
        };
        public string Clock => WordSpeechDraft.Timestamp(_position);
        public string Length => _operation == "Record" ? "/ 04:00" :
            _draft?.Audio is { } audio ? "/ " + WordSpeechDraft.Timestamp(audio.Duration) : "";

        private void ResetAudio()
        {
            _operation = "";
            _position = TimeSpan.Zero;
            Wave = [];
        }

        private void UpdateAudio()
        {
            Notify(nameof(Wave)); Notify(nameof(Working)); Notify(nameof(StopText)); Notify(nameof(Idle));
            Notify(nameof(Waveform)); Notify(nameof(Clock)); Notify(nameof(Length));
            Notify(nameof(AudioActions)); Notify(nameof(Correction)); Notify(nameof(RecordingStatus));
        }

        internal void Stop() => _request?.Cancel();

        private async Task OperateAsync(string operation)
        {
            if (_request is not null || _draft is not { } draft) return;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(_owner.SessionLifetime);
            var token = request.Token;
            _request = request;
            _operation = operation;
            try
            {
                Update();
                Focus();
                switch (operation)
                {
                    case "Record" when draft.Audio is null && Count == 0 && !HasInput:
                        await CaptureAsync(request);
                        break;
                    case "Play" or "PlayCue" when draft.Audio is { } wave:
                        var start = TimeSpan.Zero;
                        var end = wave.Duration;
                        if (operation == "PlayCue")
                        {
                            start = Time(Start);
                            var requested = Time(End);
                            end = requested > wave.Duration && requested - wave.Duration < TimeSpan.FromMilliseconds(1)
                                ? wave.Duration : requested;
                            if (!wave.IsValidRange(start, end))
                                throw new InvalidDataException("请将起止时间设在录音范围内，终点须晚于起点。");
                        }
                        Message = operation == "PlayCue" ? "正在试听本段…" : "正在播放原始录音…";
                        var progress = new Progress<TimeSpan>(value =>
                        {
                            if (_request == request && !token.IsCancellationRequested) Tick(value);
                        });
                        Tick(start);
                        await Device.PlayAsync(wave, start, end, progress, token);
                        if (_request != request) return;
                        token.ThrowIfCancellationRequested();
                        Tick(end);
                        Message = "播放完毕。";
                        break;
                    case "Recognize" when _owner.SpeechProvider is { } provider && Count == 0 && !HasInput:
                        Message = "正在识别录音，取消后可继续手动校对。";
                        var result = await draft.RecognizeAsync(provider, token);
                        if (_request != request || token.IsCancellationRequested) return;
                        _draft = result;
                        _savedText = false;
                        ShowCue(0);
                        Message = $"已获取 {Count} 段。请核对文字和讲者。";
                        break;
                    case "ImportText" when Count == 0 && !HasInput:
                    case "ImportAudio" when draft.Audio is null:
                        await ImportAsync(operation == "ImportAudio", request);
                        break;
                    case "SaveAudio" or "SaveText":
                        await ExportAsync(operation == "SaveAudio", request);
                        break;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                if (_request == request) Message = "操作已停止，录音和校对内容已保留。";
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (_request != request) return;
                Message = operation == "Recognize" ? "语音服务未能完成识别。原始录音已保留，可重试或手动校对。" :
                    Problem(error);
            }
            finally
            {
                if (_request == request)
                {
                    _request = null;
                    _operation = "";
                    Update();
                    Focus();
                }
            }
        }

        private static string Problem(Exception error) => error switch
        {
            DllNotFoundException or EntryPointNotFoundException or BadImageFormatException =>
                "当前系统无法使用音频设备，可导入本地 WAV 和字幕。",
            UnauthorizedAccessException => "访问受限，请检查录音或文件授权。",
            _ => error.Message
        };

        private void Tick(TimeSpan value)
        {
            _position = value;
            Notify(nameof(Clock));
            int played = _draft?.Audio is { } wave ? (int)Math.Ceiling(value.TotalSeconds / wave.Duration.TotalSeconds * Wave.Length) : Wave.Length;
            for (int i = 0; i < Wave.Length; i++) Wave[i].Played = i < played;
        }

        private async Task CaptureAsync(CancellationTokenSource request)
        {
            using var buffer = new VoiceCaptureBuffer();
            var levels = new float[52];
            Wave = [.. levels.Select(level => new WaveBar(level))];
            Message = "最长录制 4 分钟。按 Esc 可停止并保留录音。";
            UpdateAudio();
            string? problem = null;
            try
            {
                var task = Device.RecordAsync(buffer, request.Token);
                while (!task.IsCompleted)
                {
                    await Task.WhenAny(task, Task.Delay(90));
                    if (_request != request) { request.Cancel(); break; }
                    Tick(buffer.Duration);
                    Array.Copy(levels, 1, levels, 0, levels.Length - 1);
                    levels[^1] = buffer.Peak;
                    for (int i = 0; i < Wave.Length; i++) Wave[i].SetLevel(levels[i]);
                    if (_position >= TimeSpan.FromSeconds(VoiceCaptureBuffer.MaximumSeconds)) request.Cancel();
                }
                await task;
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException) { problem = Problem(error); }
            if (_request != request) return;
            if (buffer.Duration == TimeSpan.Zero)
            {
                Wave = [];
                Message = problem ?? "没有录到声音，请检查设备后重试。";
                return;
            }
            LoadAudio(buffer.ToWave(), false);
            Message = problem is null ? "已保留录音，可试听和另存 WAV。" : problem + " 已保留中断前的录音。";
        }

        private void LoadAudio(PcmWave audio, bool saved)
        {
            _draft = _draft!.WithRecording(audio);
            _position = TimeSpan.Zero;
            _savedAudio = saved;
            Wave = [.. audio.Peaks(52).Select(level => new WaveBar(level))];
            if (Count == 0 && !HasInput) ShowCue(0);
        }

        private async Task ImportAsync(bool audio, CancellationTokenSource request)
        {
            if (Window.GetWindow(_owner) is not { } window) return;
            var picker = new Microsoft.Win32.OpenFileDialog
            {
                Title = audio ? "选择录音" : "选择 UTF-8 字幕",
                Filter = audio ? "16 位 PCM 音频|*.wav" : "字幕|*.vtt;*.srt"
            };
            if (picker.ShowDialog(window) != true) return;
            await using var file = new FileStream(picker.FileName, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (file.Length <= 0 || file.Length > (audio ? PcmWave.MaximumBytes : TimedTextTrack.MaximumBytes))
                throw new InvalidDataException(audio ? "请选择不超过 8 MiB 的非空 WAV 文件。" : "请选择不超过 1 MiB 的非空字幕文件。");
            byte[] bytes = new byte[(int)file.Length];
            await file.ReadExactlyAsync(bytes, request.Token);
            if (_request != request || request.IsCancellationRequested) return;
            if (audio)
            {
                LoadAudio(PcmWave.Read(bytes), true);
                Message = "录音已导入，可试听和校对。";
            }
            else
            {
                _draft = _draft!.WithTranscript(TimedTextTrack.Read(bytes)).WithOptions(WordSpeechMode.Transcript, Language.Tag);
                _savedText = true;
                ShowCue(0);
                Message = $"已导入 {Count} 段字幕。可逐段校对后再插入。";
            }
        }

        private async Task ExportAsync(bool audio, CancellationTokenSource request)
        {
            if (_draft is not { } draft || Window.GetWindow(_owner) is not { } window) return;
            ReadOnlyMemory<byte> data = audio ? draft.Audio!.WaveBytes.AsMemory() : draft.Transcript!.ToWebVtt();
            var picker = new Microsoft.Win32.SaveFileDialog
            {
                Title = audio ? "另存原始录音" : "另存校对稿",
                DefaultExt = audio ? "wav" : "vtt",
                Filter = audio ? "PCM 音频|*.wav" : "WebVTT 字幕|*.vtt",
                OverwritePrompt = false
            };
            if (picker.ShowDialog(window) != true) return;
            await AtomicFile.WriteAsync(picker.FileName, data, overwrite: false, request.Token);
            if (_request != request) return;
            if (audio) _savedAudio = true; else _savedText = true;
            Message = audio ? "已另存原始录音。" : "已另存带讲者和时间戳的 WebVTT 校对稿。";
        }
    }
}
