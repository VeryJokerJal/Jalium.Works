using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Notes;

public sealed partial class NotesWorkspace
{
    private sealed class VoiceProgress(Action<TimeSpan> update) : IProgress<TimeSpan>
    {
        public void Report(TimeSpan value) => update(value);
    }

    private sealed partial class WorkspaceState
    {
        private static string DeviceProblem(Exception error) => error switch
        {
            DllNotFoundException or EntryPointNotFoundException or BadImageFormatException =>
                "系统音频接口不可用。请检查设备驱动或为宿主设置音频服务。",
            UnauthorizedAccessException => "无法访问音频设备，请检查录音权限。",
            _ => error.Message
        };

        private async Task CaptureAudioAsync()
        {
            using var request = CancellationTokenSource.CreateLinkedTokenSource(_owner._lifetime.Token);
            using var capture = new NotesRecordingBuffer();
            _microphone = request;
            _voiceName = "录音 " + DateTime.Now.ToString("MM-dd HH.mm");
            AudioWave = [.. Enumerable.Range(0, 52).Select(_ => new WaveBar(0))];
            UpdateVoice();
            _owner.FocusLibrary("PART_VoiceText");
            string? problem = null;
            try
            {
                var device = _owner.AudioDevice ?? NotesSystemAudio.Instance;
                var task = device.RecordAsync(capture, request.Token);
                float[] peaks = new float[AudioWave.Length];
                while (!task.IsCompleted)
                {
                    await Task.WhenAny(task, Task.Delay(85));
                    if (_owner._disposed || _microphone != request) { request.Cancel(); break; }
                    _recorded = capture.Duration;
                    Array.Copy(peaks, 1, peaks, 0, peaks.Length - 1);
                    peaks[^1] = capture.Peak;
                    for (int i = 0; i < peaks.Length; i++) AudioWave[i].SetLevel(peaks[i]);
                    UpdateClock();
                    if (_recorded >= TimeSpan.FromSeconds(NotesRecordingBuffer.MaximumSeconds)) request.Cancel();
                }
                await task;
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException) { problem = DeviceProblem(error); }
            finally
            {
                if (_microphone == request)
                {
                    _microphone = null;
                    if (!_owner._disposed)
                    {
                        _recorded = capture.Duration;
                        if (_recorded > TimeSpan.Zero)
                        {
                            var clip = capture.ToClip(_voiceName + ".wav");
                            LoadClip(clip);
                            PanelError = problem is null ? "" : problem + " 已保留中断前录制的部分。";
                            _owner.FocusLibrary("PART_VoiceInsert");
                        }
                        else
                        {
                            ResetVoice();
                            PanelError = problem ?? "本次未录到声音，可检查设备后重新录制。";
                        }
                    }
                }
            }
        }

        private async Task ChooseAudioAsync()
        {
            if (Window.GetWindow(_owner) is not { } window) return;
            var token = _owner._lifetime.Token;
            try
            {
                var picker = new Microsoft.Win32.OpenFileDialog { Title = "选择录音", Filter = "PCM 录音|*.wav" };
                if (picker.ShowDialog(window) != true) return;
                Working = true;
                ProgressText = "正在检查音频格式…";
                await using var stream = new FileStream(picker.FileName, FileMode.Open, FileAccess.Read, FileShare.Read,
                    64 * 1024, FileOptions.SequentialScan | FileOptions.Asynchronous);
                if (stream.Length is < 1 or > NotesValidation.MaximumAssetBytes)
                    throw new InvalidDataException("请选择小于或等于 8 MiB 的非空 WAV 文件。");
                var data = new byte[(int)stream.Length];
                await stream.ReadExactlyAsync(data, token);
                if (_owner._disposed) return;
                string file = Path.GetFileName(picker.FileName);
                var clip = NotesAudioClip.Read(NotesAsset.Create(file, "audio/wav", data));
                _voiceName = Path.GetFileNameWithoutExtension(file);
                LoadClip(clip);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (Expected(error)) { if (!_owner._disposed) PanelError = error.Message; }
            finally { Working = false; }
        }

        private void SeekVoice(TimeSpan position)
        {
            if (_voiceClip is null) return;
            StopPlaying();
            ClearInterval();
            _playhead = TimeSpan.FromTicks(Math.Clamp(position.Ticks, 0, VoiceLength.Ticks));
            UpdateClock();
        }

        private void StartPlaying(TimeSpan start, TimeSpan end)
        {
            if (_voiceClip is not { } clip || !_voiceClip.IsValidRange(start, end)) return;
            StopPlaying();
            PanelError = "";
            var request = CancellationTokenSource.CreateLinkedTokenSource(_owner._lifetime.Token);
            _speaker = request;
            _playhead = start;
            UpdateVoice();
            _playing = PlayAudioAsync(_playing, request, clip, start, end);
        }

        private async Task PlayAudioAsync(Task previous, CancellationTokenSource request, NotesAudioClip clip,
            TimeSpan start, TimeSpan end)
        {
            try
            {
                await previous;
                if (request.IsCancellationRequested) return;
                var progress = new VoiceProgress(time =>
                {
                    if (request.IsCancellationRequested || _owner._disposed) return;
                    _owner.Dispatcher.BeginInvoke(() =>
                    {
                        if (_speaker != request || time < start || time > end || _owner._disposed) return;
                        _playhead = time;
                        UpdateClock();
                    });
                });
                var device = _owner.AudioDevice ?? NotesSystemAudio.Instance;
                await device.PlayAsync(clip, start, end, progress, request.Token);
                if (_speaker == request && !request.IsCancellationRequested) _playhead = end;
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (_speaker == request && !_owner._disposed) PanelError = DeviceProblem(error);
            }
            finally
            {
                if (_speaker == request)
                {
                    _speaker = null;
                    if (!_owner._disposed) UpdateVoice();
                }
                request.Dispose();
            }
        }

        private void StopPlaying()
        {
            if (_speaker is not { } request) return;
            _speaker = null;
            request.Cancel();
            if (!_owner._disposed) UpdateVoice();
        }

        private async Task TranscribeAudioAsync()
        {
            if (_voiceClip is not { } clip || _owner.Transcriber is not { } service || Session is not { } session ||
                _voicePage is not { } page || NotesSdk.IsPrivatePage(session.Snapshot, page)) return;
            if (VoiceText.Length != 0) { PanelError = "请先保存或清空已有文字。"; return; }
            if (_rangeEnd is not { } end || !clip.IsValidRange(_rangeStart, end))
            { PanelError = "请拖动进度并分别设置片段的起点和终点。"; return; }
            StopPlaying();
            using var request = CancellationTokenSource.CreateLinkedTokenSource(_owner._lifetime.Token);
            _recognitionRequest = request;
            try
            {
                Working = true;
                ProgressText = "正在转录所选片段…";
                var cue = await NotesSdk.TranscribeExcerptAsync(clip, _rangeStart, end, service, request.Token);
                if (_owner._disposed || _recognitionRequest != request || Session != session) return;
                if (_voiceRevision != session.Snapshot.Revision) throw new NotesConflictException("笔记已更改，请重新选择片段。");
                _dictated = true;
                VoiceText = cue.Text;
                UpdateVoice();
                _owner.FocusLibrary("PART_VoiceText");
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
            catch (Exception e) when (e is not OutOfMemoryException) { if (!_owner._disposed) PanelError = e.Message; }
            finally { _recognitionRequest = null; Working = false; }
        }
    }
}
