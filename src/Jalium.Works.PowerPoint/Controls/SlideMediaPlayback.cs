using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Threading;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

/// <summary>A replaceable template for local slide media playback and source recovery.</summary>
public sealed class SlideMediaPlayback : Control
{
    private static readonly DependencyPropertyKey TemplateStateKey = DependencyProperty.RegisterReadOnly(
        nameof(TemplateState), typeof(object), typeof(SlideMediaPlayback), new PropertyMetadata(null));
    public static readonly DependencyProperty TemplateStateProperty = TemplateStateKey.DependencyProperty;
    public object? TemplateState => GetValue(TemplateStateProperty);
    public static readonly DependencyProperty DismissOnCloseProperty = DependencyProperty.Register(nameof(DismissOnClose), typeof(bool),
        typeof(SlideMediaPlayback), new PropertyMetadata(true));
    public bool DismissOnClose { get => (bool)GetValue(DismissOnCloseProperty)!; set => SetValue(DismissOnCloseProperty, value); }

    private readonly PlaybackTools _tools;
    private readonly DispatcherTimer _progress;
    private FrameworkElement? _surface;
    private MediaElement? _element;
    private SlideMedia? _media;
    private SlideMediaAsset? _asset;
    private CancellationTokenSource? _preparation;
    private string? _temporaryFile;
    private bool _ready;
    private double _end;
    private bool Opening => _preparation is not null || !_ready && _temporaryFile is not null;

    static SlideMediaPlayback() => DefaultStyleKeyProperty.OverrideMetadata(typeof(SlideMediaPlayback),
        new FrameworkPropertyMetadata(typeof(SlideMediaPlayback)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PlaybackTools))]
    public SlideMediaPlayback()
    {
        _tools = new(this);
        SetValue(TemplateStateKey, _tools);
        _progress = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(80) };
        _progress.Tick += UpdatePosition;
        Unloaded += (_, _) => Select(null, null);
    }

    public override void OnApplyTemplate()
    {
        ClosePlayback();
        _surface?.ClearValue(DataContextProperty);
        if (_element is not null)
        {
            _element.MediaOpened -= Opened;
            _element.MediaEnded -= Ended;
            _element.MediaFailed -= Failed;
        }
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_PlaybackSurface") as FrameworkElement;
        if (_surface is not null) _surface.DataContext = _tools;
        _element = GetTemplateChild("PART_Media") as MediaElement;
        if (_element is not null)
        {
            _element.LoadedBehavior = MediaState.Manual;
            _element.UnloadedBehavior = MediaState.Close;
            _element.MediaOpened += Opened;
            _element.MediaEnded += Ended;
            _element.MediaFailed += Failed;
        }
        RefreshStatus();
    }

    internal void Select(SlideMedia? media, SlideMediaAsset? asset, bool play = false)
    {
        if (media == _media && ReferenceEquals(asset, _asset) && !play) return;
        ClosePlayback();
        _media = media;
        _asset = asset;
        RefreshStatus();
        if (play && asset is not null) _ = StartAsync();
    }

    private void RefreshStatus()
    {
        _tools.Status = _media is null ? "" : _asset is not null ? "准备播放" : _media.LinkedSource is not null
            ? "请选择本机媒体以播放链接。" : "找不到媒体。请选择本机文件以预览。";
        _tools.Position = "";
        _tools.Refresh();
    }

    private void StopOrDismiss()
    {
        if (DismissOnClose) Select(null, null);
        else
        {
            ClosePlayback();
            RefreshStatus();
        }
    }

    private void Toggle()
    {
        if (_element is not { } player) return;
        if (!_ready) { _ = StartAsync(); return; }
        if (player.IsPlaying)
        {
            player.Pause();
            _progress.Stop();
            _tools.Status = "已暂停";
        }
        else
        {
            player.Play();
            _progress.Start();
            _tools.Status = "正在播放";
        }
        _tools.Refresh();
    }

    private async Task StartAsync(string? replacement = null)
    {
        if (_media is not { } media || Opening) return;
        ApplyTemplate();
        if (_element is not { } player)
        {
            _tools.Status = "当前控件模板缺少播放区域。";
            return;
        }
        ClosePlayback();
        _tools.Status = "正在打开媒体…";
        using var operation = new CancellationTokenSource();
        _preparation = operation;
        _tools.Refresh();
        string? temporary = null;
        try
        {
            var content = replacement is null ? _asset : await SlideMediaAsset.OpenAsync(replacement, operation.Token);
            if (content is null || content.Kind != media.Kind)
                throw new InvalidDataException(media.Kind == SlideMediaKind.Audio ? "请选择匹配的音频文件。" : "请选择匹配的 MP4 视频文件。");
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JaliumWorks", "MediaPlayback");
            Directory.CreateDirectory(directory);
            temporary = Path.Combine(directory, $"{Guid.NewGuid():N}{content.Extension}");
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65_536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                await stream.WriteAsync(content.Bytes.AsMemory(), operation.Token);
            if (operation.IsCancellationRequested || !ReferenceEquals(_element, player)) return;
            _temporaryFile = temporary;
            temporary = null;
            player.Volume = media.Volume;
            player.Source = SlideMediaAsset.LocalFileUri(_temporaryFile);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or InvalidDataException or ArgumentException)
        {
            if (ReferenceEquals(_preparation, operation))
            {
                ClosePlayback();
                _tools.Status = error.Message;
            }
        }
        finally
        {
            DeleteTemporary(temporary);
            if (ReferenceEquals(_preparation, operation)) _preparation = null;
            _tools.Refresh();
        }
    }

    private void ChooseFile()
    {
        if (Window.GetWindow(this) is not { } owner || _media is null) return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择用于播放的本机媒体",
            Filter = _media.Kind == SlideMediaKind.Audio ? "音频|*.wav;*.mp3;*.m4a" : "MP4 视频|*.mp4;*.m4v"
        };
        if (dialog.ShowDialog(owner) == true) _ = StartAsync(dialog.FileName);
    }

    private void Opened(object sender, RoutedEventArgs args)
    {
        if (_element is not { } player || _media is not { } media || _temporaryFile is null) return;
        if (media.Kind == SlideMediaKind.Video && !player.HasVideo || media.Kind == SlideMediaKind.Audio && !player.HasAudio)
        {
            ShowFailure("无法解码此媒体。请选择可播放的本机文件。");
            return;
        }
        var duration = player.NaturalDuration;
        _end = duration.HasTimeSpan ? duration.TimeSpan.TotalMilliseconds - media.TrimEndMilliseconds : double.PositiveInfinity;
        if (_end <= media.TrimStartMilliseconds || !duration.HasTimeSpan && (media.TrimStartMilliseconds > 0 || media.TrimEndMilliseconds > 0))
        {
            ShowFailure("裁剪范围超出媒体长度。请调整播放设置后重试。");
            return;
        }
        _ready = true;
        if (media.ShowCaptions && player.SubtitleTracks.Count > 0) player.SelectedSubtitleTrackIndex = 0;
        player.Position = TimeSpan.FromMilliseconds(media.TrimStartMilliseconds);
        player.Play();
        _tools.Status = media.ShowCaptions && player.SubtitleTracks.Count == 0 ? "正在播放 · 媒体没有内嵌字幕轨" : "正在播放";
        _progress.Start();
        _tools.Refresh();
    }

    private void UpdatePosition(object? sender, EventArgs args)
    {
        if (_element is not { } player || !_ready) return;
        if (player.Position.TotalMilliseconds >= _end)
        {
            Ended(this, new RoutedEventArgs());
            return;
        }
        var elapsed = player.Position;
        _tools.Position = $"{(int)elapsed.TotalMinutes}:{elapsed.Seconds:00}";
    }

    private void Ended(object sender, RoutedEventArgs args)
    {
        if (_element is not { } player || _media is not { } media || !_ready) return;
        player.Stop();
        player.Position = TimeSpan.FromMilliseconds(media.TrimStartMilliseconds);
        if (media.Loop) player.Play();
        else
        {
            _progress.Stop();
            _tools.Status = "播放结束";
            _tools.Refresh();
        }
    }

    private void Failed(object? sender, ExceptionRoutedEventArgs args) =>
        ShowFailure("无法播放此媒体。解码器或声频设备可能不可用，可重新选择本机文件。");

    private void ShowFailure(string status)
    {
        ClosePlayback();
        _tools.Status = status;
        _tools.Refresh();
    }

    private void ClosePlayback()
    {
        _preparation?.Cancel();
        _preparation = null;
        _progress.Stop();
        _ready = false;
        if (_element is not { } player || _temporaryFile is not { } path) return;
        _temporaryFile = null;
        player.Source = null;
        _ = DisposeSourceAsync(player, path);
    }

    private static async Task DisposeSourceAsync(MediaElement player, string path)
    {
        try { await player.CloseAsync().ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or InvalidOperationException) { }
        finally { DeleteTemporary(path); }
    }

    private static void DeleteTemporary(string? path)
    {
        if (path is null) return;
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private sealed class PlaybackTools : Bindable
    {
        private readonly SlideMediaPlayback _owner;
        private string _status = "", _position = "";

        internal PlaybackTools(SlideMediaPlayback owner)
        {
            _owner = owner;
            Toggle = new(owner.Toggle, () => !owner.Opening && (owner._ready || owner._asset is not null));
            Choose = new(owner.ChooseFile, () => owner._media is not null && !owner.Opening);
            Close = new(owner.StopOrDismiss);
        }

        public string Title => _owner._media?.Name ?? "";
        public string Status { get => _status; set => Set(ref _status, value); }
        public string Position { get => _position; set => Set(ref _position, value); }
        public string ToggleLabel => _owner._element?.IsPlaying == true ? "暂停" : "播放";
        public Visibility Visibility => UiState.Visible(_owner._media is not null);
        public Visibility VideoVisibility => UiState.Visible(_owner._ready && _owner._media?.Kind == SlideMediaKind.Video);
        public WorksCommand Toggle { get; }
        public WorksCommand Choose { get; }
        public WorksCommand Close { get; }

        internal void Refresh()
        {
            Notify(nameof(Title)); Notify(nameof(Visibility)); Notify(nameof(VideoVisibility)); Notify(nameof(ToggleLabel));
            Toggle.Requery(); Choose.Requery();
        }
    }
}
