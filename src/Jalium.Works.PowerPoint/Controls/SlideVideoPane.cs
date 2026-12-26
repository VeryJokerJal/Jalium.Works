using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Media.Imaging;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using static Jalium.Works.Sdk.UI.UiState;

namespace Jalium.Works.PowerPoint;

/// <summary>Replaceable workspace for the PowerPoint video export settings, preview and progress.</summary>
[TemplatePart(Name = "PART_VideoSurface", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_VideoBack", Type = typeof(WorkButton))]
[TemplatePart(Name = "PART_VideoTimeline", Type = typeof(Slider))]
public sealed class SlideVideoPane : Control
{
    static SlideVideoPane() =>
        DefaultStyleKeyProperty.OverrideMetadata(typeof(SlideVideoPane), new FrameworkPropertyMetadata(typeof(SlideVideoPane)));

    private FrameworkElement? _surface;
    private static readonly DependencyPropertyKey TemplateStatePropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(TemplateState), typeof(object), typeof(SlideVideoPane), new PropertyMetadata(null));
    public static readonly DependencyProperty TemplateStateProperty = TemplateStatePropertyKey.DependencyProperty;
    public object? TemplateState => GetValue(TemplateStateProperty);

    public override void OnApplyTemplate()
    {
        _surface?.ClearValue(DataContextProperty);
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_VideoSurface") as FrameworkElement;
        if (_surface is not null) _surface.DataContext = TemplateState;
    }

    internal void SetTemplateState(object? state)
    {
        SetValue(TemplateStatePropertyKey, state);
        if (_surface is not null) _surface.DataContext = state;
    }

    internal void FocusWorkspace()
    {
        ApplyTemplate();
        (GetTemplateChild("PART_VideoBack") as FrameworkElement)?.Focus();
    }
}

public partial class PowerPointEditor
{
    /// <summary>Optional embedded media decoder for video export. Defaults to the local Jalium backend.</summary>
    public PowerPointMediaDecoder? VideoDecoder { get; set; }

    private sealed class VideoTools : Bindable, IDisposable
    {
        private readonly PowerPointEditor _owner;
        private readonly LatestUiRequest _preview = new(), _exports = new();
        private LatestUiRequest.Request? _running;
        private DocumentSnapshot? _snapshot;
        private PowerPointVideoPlan? _plan;
        private BitmapImage? _image;
        private string _status = "", _notice = "", _previewStatus = "";
        private bool _timings = true, _audio = true, _posters, _compact, _previewTab, _loading, _canceling;
        private int _size = 1, _rate = 1, _hold = 1, _route, _frame;
        private double _progress;
        private bool _playing;
        private static readonly int[] Rates = [15, 24, 25, 30, 60];
        private static readonly int[] Durations = [2, 4, 6, 10, 15, 30];
        private static readonly (int Width, int Height)[] Dimensions = [(854, 480), (1280, 720), (1920, 1080), (3840, 2160)];

        internal VideoTools(PowerPointEditor owner)
        {
            _owner = owner;
            Open = new(Show, () => !IsOpen && owner.Session is not null);
            Back = new(CloseOrCancel, () => !_canceling);
            Export = new(ChooseFile, () => _plan is not null && !Busy && _notice.Length == 0);
            SwitchTab = new(value =>
            {
                _previewTab = value as string == "Preview";
                NotifyLayout();
                if (_previewTab && _image is null) Preview();
                else if (!_previewTab) StopPreview();
            });
            Step = new(value => Move(value as string == "Next" ? 1 : -1), _ => _plan is not null && !Busy);
            Play = new(TogglePlayback, () => _plan is not null && !Busy);
        }

        public WorksCommand Open { get; }
        public WorksCommand Back { get; }
        public WorksCommand Export { get; }
        public WorksCommand SwitchTab { get; }
        public WorksCommand Step { get; }
        public WorksCommand Play { get; }
        public string PlayLabel => _playing ? "暂停" : "播放";
        public bool IsOpen => _snapshot is not null;
        public Visibility PanelVisibility => Visible(IsOpen);
        public Visibility EditorVisibility => Visible(!IsOpen);
        public Visibility SwitchVisibility => Visible(_compact);
        public Visibility PreviewVisibility => Visible(!_compact || _previewTab);
        public Visibility SettingsVisibility => Visible(!_compact || !_previewTab);
        public bool SettingsSelected => !_previewTab;
        public bool PreviewSelected => _previewTab;
        public double SettingsWidth => _compact ? double.NaN : 330;
        public int SettingsColumn => _compact ? 0 : 1;
        public Thickness ContentMargin => _compact ? new(12, 10, 12, 10) : new(22, 18, 22, 18);
        public string[] Resolutions { get; } = ["854 × 480", "1280 × 720", "1920 × 1080", "3840 × 2160"];
        public string[] FrameRates { get; } = [.. Rates.Select(value => $"{value} 帧/秒")];
        public string[] Holds { get; } = [.. Durations.Select(value => $"{value} 秒")];
        public string[] Routes { get; private set; } = [];
        public int ResolutionIndex { get => _size; set => Option(ref _size, value, Dimensions.Length, nameof(ResolutionIndex)); }
        public int RateIndex { get => _rate; set => Option(ref _rate, value, Rates.Length, nameof(RateIndex)); }
        public int HoldIndex { get => _hold; set => Option(ref _hold, value, Durations.Length, nameof(HoldIndex)); }
        public int RouteIndex { get => _route; set => Option(ref _route, value, Routes.Length, nameof(RouteIndex)); }
        public bool Timings { get => _timings; set { if (!Busy && Set(ref _timings, value)) Prepare(); } }
        public bool Audio { get => _audio; set { if (!Busy && Set(ref _audio, value)) Prepare(); } }
        public bool Posters { get => _posters; set { if (!Busy && Set(ref _posters, value)) Prepare(); } }
        public string Summary => _plan is null ? "检查放映路线" :
            $"{_plan.Segments.Length} 页  ·  {Clock(_plan.EncodedDuration)}  ·  {_plan.FrameCount:N0} 帧";
        public string Encoding => Audio ? "AVI  ·  MJPEG  ·  48 kHz 立体声" : "AVI  ·  MJPEG  ·  无音轨";
        public string TimingDetails => _plan is null ? "" : Timings && _plan.Segments.Any(segment => segment.Rehearsed)
            ? $"其中 {_plan.Segments.Count(segment => segment.Rehearsed)} 页使用排练计时。"
            : "未计时的单击动画自动间隔 0.6 秒。";
        public string Status => _notice.Length > 0 ? _notice : _status;
        public Visibility StatusVisibility => Visible(Status.Length > 0);
        public bool Busy => _running is not null;
        public bool Editable => !Busy;
        public Visibility ProgressVisibility => Visible(Busy);
        public Visibility ExportVisibility => Visible(!Busy);
        public string BackLabel => _canceling ? "正在取消…" : Busy ? "取消导出" : "返回";
        public double Progress => _progress;
        public BitmapImage? Image => _image;
        public string PreviewStatus => _previewStatus;
        public Visibility CaptionVisibility => Visible(_previewStatus.Length != 0);
        public double LastFrame => Math.Max(1, (_plan?.FrameCount ?? 0) - 1);
        public double Position
        {
            get => _frame;
            set
            {
                if (_plan is null || Busy || !double.IsFinite(value)) return;
                int next = (int)Math.Round(Math.Clamp(value, 0, _plan.FrameCount - 1));
                if (Set(ref _frame, next)) Preview();
            }
        }
        public string Page => _plan is null ? "预览" : $"第 {_plan.Segments[_plan.GetFrame(_frame).Segment].SlideNumber} 页";
        public string Time => _plan is null ? "" : $"{Clock(_plan.GetFrame(_frame).Time)}  /  {Clock(_plan.EncodedDuration)}";

        private static string Clock(TimeSpan value) => value.ToString(value.TotalHours >= 1 ? @"hh\:mm\:ss\.ff" : @"mm\:ss\.ff");
        private static string Size(long bytes) => $"{bytes / 1048576d:N1} MiB";

        private void Option(ref int field, int value, int count, string property)
        {
            if (!Busy && !_loading && (uint)value < (uint)count && Set(ref field, value, property)) Prepare();
        }

        internal void Resize(double width)
        {
            bool compact = width is > 0 and < 740;
            if (compact == _compact) return;
            _compact = compact;
            NotifyLayout();
            if (_compact && !_previewTab) StopPreview();
            else if (IsOpen && _image is null) Preview();
        }

        private void NotifyLayout()
        {
            Notify(nameof(SettingsColumn)); Notify(nameof(SettingsWidth)); Notify(nameof(ContentMargin));
            Notify(nameof(SwitchVisibility)); Notify(nameof(PreviewVisibility)); Notify(nameof(SettingsVisibility));
            Notify(nameof(PreviewSelected)); Notify(nameof(SettingsSelected));
        }

        private void Show()
        {
            if (IsOpen || !_owner.TryCommitPendingInput() || _owner.Session is not { } session) return;
            if (_owner.GetTemplateChild("PART_VideoWorkspace") is not SlideVideoPane workspace) return;
            _owner._tools.Media.Close();
            _previewTab = false;
            _status = _notice = "";
            _frame = 0;
            UpdateSource(session.Snapshot, first: true);
            NotifyLayout();
            NotifyMode();
            _owner.Dispatcher.BeginInvoke(() => { if (IsOpen) workspace.FocusWorkspace(); });
        }

        internal void Observe(DocumentSnapshot snapshot)
        {
            if (_snapshot is not null && _snapshot.Revision != snapshot.Revision && !Busy)
                UpdateSource(snapshot, first: false);
        }

        private void UpdateSource(DocumentSnapshot snapshot, bool first)
        {
            _loading = true;
            try
            {
                var prior = _plan?.Options.CustomShowId;
                _snapshot = snapshot;
                var deck = (PresentationDocument)snapshot.Document;
                var selected = first ? deck.DefaultCustomShowId : prior;
                _route = selected is null ? 0 : Array.FindIndex(deck.CustomShows.ToArray(), show => show.Id == selected) + 1;
                Routes = ["全部可见幻灯片", .. deck.CustomShows.Select(show => show.Name)];
                Notify(nameof(Routes));
                Notify(nameof(RouteIndex));
            }
            finally { _loading = false; }
            Prepare();
        }

        private void Prepare()
        {
            if (_snapshot is null || _loading || Busy) return;
            _notice = _status = "";
            try
            {
                var deck = (PresentationDocument)_snapshot.Document;
                var (width, height) = Dimensions[_size];
                var options = new PowerPointVideoOptions(width, height, Rates[_rate], Durations[_hold] * 1000,
                    UseTimings: _timings, IncludeAudio: _audio, UsePostersForMissingMedia: _posters,
                    CustomShowId: _route == 0 ? null : deck.CustomShows[_route - 1].Id, UseDefaultShow: false);
                _plan = new(_snapshot, options, default);
                _frame = Math.Min(_frame, _plan.FrameCount - 1);
                if (!_posters && _plan.Segments.Select(section => section.SlideNumber).Distinct()
                        .SelectMany(number => deck.Slides[number - 1].DrawingObjects)
                        .Any(item => item.Media is { EmbeddedAssetId: null } media &&
                            (media.Kind == SlideMediaKind.Video || _audio && media.Volume > 0)))
                    _notice = "存在未嵌入的媒体。请先嵌入，或选择保留封面并静音。";
                if (_audio && _plan.SampleCount * 4 > options.MaximumBytes)
                    _notice = "音轨已超过 2 GB。请缩短放映时长或关闭音轨。";
            }
            catch (Exception error) when (error is ArgumentException or InvalidDataException or OverflowException)
            {
                _plan = null;
                _notice = error.Message;
                _frame = 0;
            }
            Notify(nameof(Summary)); Notify(nameof(Encoding)); Notify(nameof(TimingDetails));
            Notify(nameof(LastFrame)); Notify(nameof(Position));
            NotifyMode();
            Preview();
        }

        private void Move(int step)
        {
            if (_plan is not { } plan) return;
            int index = Math.Clamp(plan.GetFrame(_frame).Segment + step, 0, plan.Segments.Length - 1);
            Position = (plan.Segments[index].ContentMilliseconds * plan.Options.FramesPerSecond + 999) / 1000;
        }

        private void TogglePlayback()
        {
            if (_playing)
            {
                StopPreview();
                return;
            }
            if (Busy || _plan is not { } plan || _preview.Begin() is not { } request) return;
            _playing = true;
            Notify(nameof(PlayLabel));
            _ = RunPreviewAsync(request, plan, _frame >= plan.FrameCount - 1 ? 0 : _frame, _owner.VideoDecoder ?? JaliumVideoMedia.Open);
        }

        private async Task RunPreviewAsync(LatestUiRequest.Request request, PowerPointVideoPlan plan, int first, PowerPointMediaDecoder decoder)
        {
            using (request)
            {
                try
                {
                    await plan.PlayPreviewAsync(first, decoder, (frame, jpeg, status) =>
                        PublishAsync(_owner.Dispatcher, request, () =>
                        {
                            _frame = frame.Index;
                            Notify(nameof(Position)); Notify(nameof(Page)); Notify(nameof(Time));
                            if (jpeg is not null) ShowFrame(jpeg, status);
                        }), request.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    await PublishAsync(_owner.Dispatcher, request, () => SetPreview(null, error.Message)).ConfigureAwait(false);
                }
                finally
                {
                    await PublishAsync(_owner.Dispatcher, request, () =>
                    {
                        _playing = false;
                        Notify(nameof(PlayLabel));
                    }).ConfigureAwait(false);
                }
            }
        }

        private void StopPreview()
        {
            _preview.Cancel();
            _playing = false;
            Notify(nameof(PlayLabel));
        }

        private void ShowFrame(ReadOnlyMemory<byte> jpeg, string status)
        {
            var bitmap = new BitmapImage();
            try
            {
                using var data = new MemoryStream(jpeg.ToArray(), writable: false);
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = data;
                bitmap.EndInit();
                if (bitmap.PixelWidth <= 0) throw new InvalidDataException("无法打开视频预览。");
                SetPreview(bitmap, status);
            }
            catch { bitmap.Dispose(); throw; }
        }

        private void Preview()
        {
            StopPreview();
            Notify(nameof(Page)); Notify(nameof(Time));
            if (_plan is not { } plan || (_compact && !_previewTab))
            {
                SetPreview(null, "");
                return;
            }
            if (_preview.Begin() is not { } request) return;
            _ = PreviewAsync(request, plan, _frame, _owner.VideoDecoder ?? JaliumVideoMedia.Open);
        }

        private async Task PreviewAsync(LatestUiRequest.Request request, PowerPointVideoPlan plan, int frame, PowerPointMediaDecoder decoder)
        {
            using (request)
            {
                try
                {
                    await Task.Delay(75, request.Token).ConfigureAwait(false);
                    var sample = await plan.RenderPreviewAsync(frame, decoder, request.Token).ConfigureAwait(false);
                    await PublishAsync(_owner.Dispatcher, request, () =>
                        ShowFrame(sample.Jpeg, sample.Warnings.FirstOrDefault() ?? "")).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    await PublishAsync(_owner.Dispatcher, request, () => SetPreview(null, error.Message)).ConfigureAwait(false);
                }
            }
        }

        private void SetPreview(BitmapImage? image, string message)
        {
            var previous = _image;
            _image = image;
            _previewStatus = message;
            Notify(nameof(Image)); Notify(nameof(PreviewStatus)); Notify(nameof(CaptionVisibility));
            previous?.Dispose();
        }

        private void ChooseFile()
        {
            if (!Export.CanExecute(null) || _owner.Session is not { } session || Window.GetWindow(_owner) is not { } window) return;
            try
            {
                var folder = Path.GetDirectoryName(session.Path);
                var name = Path.GetFileNameWithoutExtension(session.Path);
                var dialog = new Microsoft.Win32.SaveFileDialog
                {
                    Title = "导出视频",
                    InitialDirectory = Directory.Exists(folder) ? folder! : "",
                    FileName = (string.IsNullOrWhiteSpace(name) ? "演示文稿" : name) + ".avi",
                    DefaultExt = ".avi", Filter = "AVI 视频 (*.avi)|*.avi", OverwritePrompt = true
                };
                if (dialog.ShowDialog(window) != true || !ReferenceEquals(session, _owner.Session)) return;
                var path = Path.GetFullPath(dialog.FileName);
                if (path.Equals(session.Path, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new IOException("请选择与演示文稿不同的文件名。");
                _ = SaveAsync(path, File.Exists(path));
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                _status = error.Message;
                NotifyMode();
            }
        }

        private sealed class ExportProgress(Action<PowerPointVideoProgress> publish) : IProgress<PowerPointVideoProgress>
        {
            public void Report(PowerPointVideoProgress value) => publish(value);
        }

        internal async Task SaveAsync(string path, bool overwrite)
        {
            if (!Export.CanExecute(null) || _plan is not { } plan || _exports.Begin() is not { } request) return;
            using (request)
            {
                StopPreview();
                _running = request;
                _progress = 0;
                _status = "正在准备视频…";
                NotifyMode();
                var progress = new ExportProgress(value =>
                {
                    if (!request.IsCurrent || _owner.Dispatcher.HasShutdownStarted) return;
                    _owner.Dispatcher.BeginInvoke(() =>
                    {
                        if (!ReferenceEquals(_running, request) || _canceling) return;
                        _progress = value.CompletedFrames * 100d / value.TotalFrames;
                        _status = $"第 {value.SlideNumber} 页  ·  {_progress:N0}%  ·  {Size(value.WrittenBytes)}";
                        Notify(nameof(Progress));
                        Notify(nameof(Status));
                    });
                });
                string message;
                try
                {
                    var receipt = await plan.ExportAsync(path, overwrite, _owner.VideoDecoder ?? JaliumVideoMedia.Open,
                        progress, request.Token).ConfigureAwait(false);
                    message = $"已导出 {Path.GetFileName(path)}  ·  {Size(receipt.Length)}";
                    if (receipt.Warnings.Length > 0)
                        message += $"。有 {receipt.Warnings.Length} 条媒体提示。{receipt.Warnings[0]}";
                }
                catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { message = "已取消，目标文件未更改。"; }
                catch (Exception error) when (error is not OutOfMemoryException) { message = error.Message; }
                await PublishAsync(_owner.Dispatcher, request, () =>
                {
                    _running = null;
                    _canceling = false;
                    if (_owner.Session is { } session) Observe(session.Snapshot);
                    _status = message;
                    NotifyMode();
                    _owner.Report?.Invoke(message);
                }, completeOnCancellation: true).ConfigureAwait(false);
            }
        }

        private void CloseOrCancel()
        {
            if (_running is not null)
            {
                _canceling = true;
                _status = "正在取消并清理临时文件…";
                _running.Cancel();
                NotifyMode();
                return;
            }
            Reset();
            _owner.Dispatcher.BeginInvoke(() =>
            {
                if (!IsOpen && _owner.GetTemplateChild("PART_ExportVideo") is WorkButton launch) launch.Focus();
            });
        }

        private void NotifyMode()
        {
            Notify(nameof(PanelVisibility)); Notify(nameof(EditorVisibility));
            Notify(nameof(Status)); Notify(nameof(StatusVisibility));
            Notify(nameof(BackLabel)); Notify(nameof(Editable)); Notify(nameof(Busy));
            Notify(nameof(Progress)); Notify(nameof(ProgressVisibility)); Notify(nameof(ExportVisibility));
            Open.Requery(); Back.Requery(); Export.Requery(); Step.Requery(); Play.Requery();
        }

        internal void Reset()
        {
            StopPreview();
            _exports.Cancel();
            _running = null;
            _canceling = false;
            _snapshot = null;
            _plan = null;
            _status = _notice = "";
            SetPreview(null, "");
            NotifyMode();
        }

        public void Dispose()
        {
            Reset();
            _preview.Dispose();
            _exports.Dispose();
        }
    }
}
