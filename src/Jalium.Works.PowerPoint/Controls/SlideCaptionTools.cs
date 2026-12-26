using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.UI.Threading;
using Jalium.Works.Sdk;
using static Jalium.Works.Sdk.UI.UiState;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor
{
    /// <summary>Optional live source. Only the Start command in the show can activate it.</summary>
    public IPowerPointCaptionProvider? CaptionProvider { get; set; }
    /// <summary>Optional service for translating final caption words. Disabled by default.</summary>
    public IPowerPointCaptionTranslator? CaptionTranslator { get; set; }
}

[TemplatePart(Name = "PART_CaptionEntry", Type = typeof(TextBox))]
[TemplatePart(Name = "PART_CaptionClose", Type = typeof(WorkButton))]
public sealed class SlideCaptionPanel : Control
{
    static SlideCaptionPanel() =>
        DefaultStyleKeyProperty.OverrideMetadata(typeof(SlideCaptionPanel), new FrameworkPropertyMetadata(typeof(SlideCaptionPanel)));

    internal void FocusPanel(bool typing)
    {
        ApplyTemplate();
        if (GetTemplateChild(typing ? "PART_CaptionEntry" : "PART_CaptionClose") is FrameworkElement element)
            element.Focus();
    }
}

/// <summary>The audience receives only these display values, never the editable draft or file name.</summary>
internal sealed class CaptionOverlay : Bindable
{
    private string _words = "", _translation = "";
    private VerticalAlignment _edge = VerticalAlignment.Bottom;
    private double _clearance;
    private string _alert = "";
    public string Alert { get => _alert; internal set { if (Set(ref _alert, value)) Notify(nameof(AlertVisibility)); } }
    public Visibility AlertVisibility => Visible(_alert.Length != 0 && _clearance == 0);
    public VerticalAlignment AlertEdge => _edge == VerticalAlignment.Bottom ? VerticalAlignment.Top : VerticalAlignment.Bottom;
    public string Words => _words;
    public string Translation => _translation;
    public Visibility Content => Visible(_words.Length > 0);
    public Visibility TranslationVisibility => Visible(_translation.Length > 0);
    public VerticalAlignment Edge => _edge;
    public Thickness Offset => new(16, 16, 16, 16 + _clearance);

    internal void Show(PowerPointCaptionFrame? frame, PowerPointCaptionPosition position)
    {
        if (Set(ref _words, frame?.Text ?? "", nameof(Words))) Notify(nameof(Content));
        if (Set(ref _translation, frame?.Translation ?? "", nameof(Translation))) Notify(nameof(TranslationVisibility));
        if (Set(ref _edge, position == PowerPointCaptionPosition.Top ? VerticalAlignment.Top : VerticalAlignment.Bottom, nameof(Edge)))
            Notify(nameof(AlertEdge));
    }

    internal void ReserveToolbar(double height)
    {
        if (height != _clearance) { _clearance = height; Notify(nameof(Offset)); Notify(nameof(AlertVisibility)); }
    }
}

internal sealed class SlideCaptionTools : Bindable, IDisposable
{
    private enum Input { File, Live, Manual }

    private readonly IPowerPointCaptionProvider? _provider;
    private readonly IPowerPointCaptionTranslator? _translator;
    private readonly Func<Window?> _window;
    private readonly Action<bool, bool> _focus;
    private readonly bool _privatePanel;
    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _watch = new();
    private readonly CancellationTokenSource _lifetime = new();
    private PowerPointCaptionSession? _session;
    private TimedTextTrack? _track;
    private Input _input;
    private PowerPointCaptionPosition _position;
    private TimeSpan _origin;
    private bool _open, _translated, _picking, _obscured, _resumeFile, _disposed;
    private string _file = "", _draft = "", _status = "", _badge = "字幕", _feedback = "";

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SlideCaptionTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CaptionOverlay))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor, typeof(SlideCaptionPanel))]
    internal SlideCaptionTools(Dispatcher dispatcher, Func<Window?> window, bool privatePanel,
        IPowerPointCaptionProvider? provider, IPowerPointCaptionTranslator? translator, Action<bool, bool> focus)
    {
        _window = window;
        _focus = focus;
        _privatePanel = privatePanel;
        _provider = provider;
        _translator = translator;
        _input = provider is null ? Input.File : Input.Live;
        Source = new("原文", "zh-CN", _ => OptionsChanged());
        Target = new("译文", "en-US", _ => OptionsChanged());
        Source.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(Source.IsExpanded) && Source.IsExpanded) Target.Expand(false); };
        Target.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(Target.IsExpanded) && Target.IsExpanded) Source.Expand(false); };
        _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMilliseconds(100) };
        _timer.Tick += Refresh;
        Toggle = new(() => SetOpen(!_open));
        Act = new(value => { if (value is string key) Execute(key); });
    }

    public WorksCommand Toggle { get; }
    public WorksCommand Act { get; }
    public CaptionOverlay Output { get; } = new();
    public SpeechLanguages Source { get; }
    public SpeechLanguages Target { get; }
    public bool Active => _session is not null;
    public bool Ready => !Active && !_picking;
    public bool AtTop => _position == PowerPointCaptionPosition.Top;
    public bool AtBottom => !AtTop;
    public bool Live => _input == Input.Live;
    public bool Local => _input == Input.File;
    public bool Manual => _input == Input.Manual;
    public bool Translate => _translated;
    public bool CanStart => Ready && (!_translated || Source.Tag != Target.Tag) && (!Local || _track is not null);
    public Visibility Panel => Visible(_open);
    public Visibility Controls => Visible(!Active);
    public Visibility Actions => Visible(Active);
    public Visibility Timeline => Visible(Active && Local);
    public Visibility FilePicker => Visible(Local && !Active);
    public Visibility ManualEntry => Visible(Manual && Active);
    public Visibility ManualChoice => Visible(_privatePanel);
    public Visibility TranslationChoice => Visible(_translator is not null);
    public Visibility TranslationTarget => Visible(_translated);
    public Visibility Notice => Visible(Feedback.Length != 0);
    public string Badge { get => _badge; private set => Set(ref _badge, value); }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public string Feedback { get => _feedback; private set { if (Set(ref _feedback, value)) Notify(nameof(Notice)); } }
    public string Draft { get => _draft; set => Set(ref _draft, value ?? ""); }
    public string FileDetails => _track is null ? "UTF-8 字幕，最大 1 MiB" : $"{_file} · {_track.Cues.Length} 段 · {Stamp(_track.Duration)}";
    public string Clock => _track is null ? "" : $"{Stamp(Position)} / {Stamp(_track.Duration)}";
    public string PlayLabel => _watch.IsRunning ? "暂停" : "继续";
    public string TranslationLabel => _translated ? "双语 · 开" : "双语 · 关";
    public string SourceHint => Live
        ? _provider is null ? "未连接实时字幕服务。可导入本地字幕。" : "点击开始后，宿主的实时字幕服务将接收语音。"
        : Manual ? "在此输入并发送。观众只能看到已发送的文字。"
        : _provider is null ? "未连接实时服务。可播放本地字幕，换页不影响进度。" : "从点击播放时计时。换页不重置字幕。";
    public string Privacy => _translated
        ? "翻译服务仅接收已定稿的字幕文字和所选语言。"
        : _translator is null ? "未连接翻译服务，显示原文。" : "翻译已关闭，显示原文。";
    public string LanguageSummary => _translated ? $"{Source.Caption}   /   {Target.Caption}" : Source.Caption;
    public string StartLabel => Live ? "开始实时字幕" : Local ? "播放字幕" : "开始手动字幕";
    public bool HasLive => _provider is not null;
    public bool IsOpen => _open;

    private TimeSpan Position => _track is not null && _origin + _watch.Elapsed >= _track.Duration ? _track.Duration : _origin + _watch.Elapsed;
    private static string Stamp(TimeSpan time) => FormattableString.Invariant($"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}");

    private void SetOpen(bool value)
    {
        if (_disposed || _obscured) return;
        _open = value;
        Source.Expand(false);
        Target.Expand(false);
        Notify(nameof(Panel)); Notify(nameof(IsOpen));
        _focus(value, Active && Manual);
    }

    internal bool Handle(KeyEventArgs e)
    {
        if (_disposed || _obscured) return false;
        if (!_open)
        {
            if (e.OriginalSource is TextBox || e.Key != Key.C || e.KeyboardModifiers != ModifierKeys.None) return false;
            SetOpen(true);
            e.Handled = true;
            return true;
        }
        if (InputMethod.IsComposing || e.KeyboardModifiers != ModifierKeys.None) return true;
        if (e.Key == Key.Escape)
        {
            if (Source.IsExpanded || Target.IsExpanded) { Source.Expand(false); Target.Expand(false); }
            else SetOpen(false);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && e.OriginalSource is TextBox && Active && Manual)
        {
            Execute("Send");
            e.Handled = true;
        }
        return true;
    }

    private void OptionsChanged()
    {
        Feedback = _translated && Source.Tag == Target.Tag ? "请为译文选择另一种语言。" : "";
        Notify(nameof(CanStart)); Notify(nameof(LanguageSummary));
    }

    private void Execute(string key)
    {
        if (_disposed || _obscured || _picking || InputMethod.IsComposing) return;
        Feedback = "";
        try
        {
            switch (key)
            {
                case "File" when Ready: _input = Input.File; break;
                case "Live" when Ready && HasLive: _input = Input.Live; break;
                case "Manual" when Ready && _privatePanel: _input = Input.Manual; break;
                case "Import" when Ready: _ = ImportAsync(); break;
                case "Top": _position = PowerPointCaptionPosition.Top; break;
                case "Bottom": _position = PowerPointCaptionPosition.Bottom; break;
                case "Translate" when Ready && _translator is not null: _translated = !_translated; break;
                case "Start" when CanStart: Start(); break;
                case "Stop": Stop(); break;
                case "Pause" when Active && Local:
                    if (_watch.IsRunning) _watch.Stop();
                    else
                    {
                        if (Position >= _track!.Duration) { _origin = TimeSpan.Zero; _watch.Reset(); }
                        _watch.Start();
                    }
                    break;
                case "Earlier" when Active && Local: Seek(TimeSpan.FromSeconds(-5)); break;
                case "Later" when Active && Local: Seek(TimeSpan.FromSeconds(5)); break;
                case "Restart" when Active && Local: _origin = TimeSpan.Zero; _watch.Restart(); break;
                case "Send" when Active && Manual:
                    if (string.IsNullOrWhiteSpace(Draft)) { Feedback = "请先输入要发送的字幕。"; return; }
                    _session!.Publish(Draft);
                    Draft = "";
                    _focus(true, true);
                    break;
                case "Clear" when Active && Manual: _session!.Publish(""); break;
            }
            Source.Expand(false);
            Target.Expand(false);
            if (key is "Translate" or "File" or "Live" or "Manual") OptionsChanged();
            Update();
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or InvalidDataException)
        {
            Feedback = error.Message;
        }
    }

    private void Start()
    {
        var options = new PowerPointCaptionOptions(Source.Tag, _translated ? Target.Tag : null, _position);
        _session = _input switch
        {
            Input.File => PowerPointCaptionSession.FromTrack(_track!, options, _translator),
            Input.Manual => PowerPointCaptionSession.Manual(options, _translator),
            _ => PowerPointCaptionSession.StartLive(_provider!, options, _translator)
        };
        _origin = TimeSpan.Zero;
        if (Local) _watch.Restart();
        _timer.Start();
        SetOpen(Manual);
    }

    private void Stop()
    {
        _session?.Dispose();
        _session = null;
        _timer.Stop();
        _watch.Reset();
        _origin = TimeSpan.Zero;
        _resumeFile = false;
        Output.Show(null, _position);
        Output.Alert = "";
        Badge = "字幕";
        Status = "";
    }

    private void Seek(TimeSpan delta)
    {
        bool resume = _watch.IsRunning;
        _origin = TimeSpan.FromTicks(Math.Clamp((Position + delta).Ticks, 0, _track!.Duration.Ticks));
        _watch.Reset();
        if (resume && _origin < _track.Duration) _watch.Start();
    }

    internal void Obscure(bool obscured)
    {
        if (_obscured == obscured) return;
        if (obscured)
        {
            if (_open) SetOpen(false);
            if (Active && Local)
            {
                _resumeFile = _watch.IsRunning;
                _watch.Stop();
                _timer.Stop();
            }
            else if (Active)
            {
                Stop();
                Feedback = "遮屏时已结束字幕。准备好后可重新开始。";
            }
            Output.Show(null, _position);
        }
        else if (Active && Local)
        {
            if (_resumeFile) _watch.Start();
            _timer.Start();
        }
        _obscured = obscured;
        Update();
    }

    private void Refresh(object? sender, EventArgs args)
    {
        if (_obscured || _session is null) return;
        var frame = _session.GetFrame(Local ? Position : TimeSpan.Zero);
        Output.Show(frame, _position);
        if (Local)
        {
            if (_watch.IsRunning && frame.State == PowerPointCaptionState.Completed)
            {
                _watch.Stop();
                Notify(nameof(PlayLabel));
            }
            Notify(nameof(Clock));
        }
        string status = frame.State switch
        {
            PowerPointCaptionState.Connecting => "正在连接字幕服务…",
            PowerPointCaptionState.Delayed => "实时字幕延迟",
            PowerPointCaptionState.Disconnected => "字幕连接中断，请停止后重新开始。",
            PowerPointCaptionState.Completed => "字幕已播完",
            _ when Local && !_watch.IsRunning => "字幕已暂停",
            _ when Manual => "手动字幕",
            _ when Local => "正在播放本地字幕",
            _ => "正在接收实时字幕"
        };
        string translation = frame.TranslationState switch
        {
            PowerPointTranslationState.Waiting => " · 翻译中",
            PowerPointTranslationState.Delayed => " · 翻译延迟",
            PowerPointTranslationState.Unavailable => " · 翻译不可用，已保留原文",
            _ => ""
        };
        Status = status + translation;
        Badge = frame.State switch
        {
            PowerPointCaptionState.Disconnected => "字幕断开",
            PowerPointCaptionState.Delayed => "字幕延迟",
            PowerPointCaptionState.Connecting => "字幕连接中",
            PowerPointCaptionState.Completed => "字幕结束",
            _ when frame.TranslationState == PowerPointTranslationState.Unavailable => "翻译不可用",
            _ when frame.TranslationState == PowerPointTranslationState.Delayed => "翻译延迟",
            _ when Local && !_watch.IsRunning => "字幕暂停",
            _ => "字幕 · 开"
        };
        Output.Alert = !_privatePanel && (frame.State is PowerPointCaptionState.Disconnected or PowerPointCaptionState.Delayed ||
            frame.TranslationState is PowerPointTranslationState.Unavailable or PowerPointTranslationState.Delayed) ? Badge : "";
    }

    internal void UseTrack(TimedTextTrack track, string file)
    {
        if (!Ready || _disposed) return;
        _track = track;
        _file = file;
        _input = Input.File;
        Update();
    }

    private async Task ImportAsync()
    {
        if (_window() is not { } window) return;
        _picking = true;
        var token = _lifetime.Token;
        try
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Title = "加载放映字幕", Filter = "UTF-8 字幕|*.vtt;*.srt" };
            if (dialog.ShowDialog(window) != true || token.IsCancellationRequested) return;
            await using var input = new FileStream(dialog.FileName, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (input.Length is <= 0 or > TimedTextTrack.MaximumBytes)
                throw new InvalidDataException("请选择不超过 1 MiB 的非空字幕文件。");
            byte[] buffer = new byte[(int)input.Length];
            await input.ReadExactlyAsync(buffer, token);
            if (token.IsCancellationRequested) return;
            _picking = false;
            UseTrack(TimedTextTrack.Read(buffer), Path.GetFileName(dialog.FileName));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (!_disposed) Feedback = error is InvalidDataException ? error.Message : "无法读取字幕文件。请检查文件和访问权限。";
        }
        finally { _picking = false; if (!_disposed) Update(); }
    }

    private void Update()
    {
        Notify(nameof(Active)); Notify(nameof(Ready)); Notify(nameof(Controls)); Notify(nameof(Actions));
        Notify(nameof(AtTop)); Notify(nameof(AtBottom)); Notify(nameof(Manual)); Notify(nameof(Local)); Notify(nameof(Live));
        Notify(nameof(ManualEntry)); Notify(nameof(StartLabel)); Notify(nameof(FilePicker)); Notify(nameof(FileDetails));
        Notify(nameof(Timeline)); Notify(nameof(PlayLabel)); Notify(nameof(CanStart)); Notify(nameof(Translate));
        Notify(nameof(TranslationLabel)); Notify(nameof(TranslationTarget)); Notify(nameof(LanguageSummary));
        Notify(nameof(SourceHint)); Notify(nameof(Privacy));
        Refresh(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _timer.Tick -= Refresh;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _track = null;
        _file = "";
        Draft = "";
    }
}
