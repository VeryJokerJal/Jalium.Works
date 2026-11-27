using System.Collections.Immutable;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.UI.Threading;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public sealed class SlidePlayer : Control
{
    private SlideArtwork? _artwork;
    private SlideMediaPlayback? _media;
    private SlideMotion? _motion;
    private SlideObjectFrame? _objects;

    static SlidePlayer() => DefaultStyleKeyProperty.OverrideMetadata(typeof(SlidePlayer), new FrameworkPropertyMetadata(typeof(SlidePlayer)));
    internal event EventHandler<SlideAction>? ActionRequested;
    internal event EventHandler<SlideMedia>? MediaRequested;
    internal event EventHandler? AdvanceRequested;

    public override void OnApplyTemplate()
    {
        DetachArtwork();
        base.OnApplyTemplate();
        _artwork = GetTemplateChild("PART_AudienceArtwork") as SlideArtwork;
        _media = GetTemplateChild("PART_AudienceMedia") as SlideMediaPlayback;
        if (_artwork is not null)
        {
            _artwork.ActionInvoked += ForwardAction;
            _artwork.MediaInvoked += ForwardMedia;
            _artwork.AdvanceInvoked += ForwardAdvance;
            _artwork.ShowMotion(_motion);
            _artwork.ShowObjects(_objects);
        }
    }

    internal void DetachArtwork()
    {
        _media?.Select(null, null);
        _media = null;
        if (_artwork is null) return;
        _artwork.CancelActionPress();
        _artwork.ActionInvoked -= ForwardAction;
        _artwork.MediaInvoked -= ForwardMedia;
        _artwork.AdvanceInvoked -= ForwardAdvance;
        _artwork = null;
    }

    internal void PlayMedia(SlideMedia? media, SlideMediaAsset? asset) => _media?.Select(media, asset, play: media is not null);

    internal void ShowFrame(SlideMotion? motion, SlideObjectFrame? objects)
    {
        _motion = motion;
        _objects = objects;
        _artwork?.ShowMotion(motion);
        _artwork?.ShowObjects(objects);
    }

    private void ForwardAction(object? sender, SlideAction action) => ActionRequested?.Invoke(this, action);
    private void ForwardMedia(object? sender, SlideMedia media) => MediaRequested?.Invoke(this, media);
    private void ForwardAdvance(object? sender, EventArgs args) => AdvanceRequested?.Invoke(this, EventArgs.Empty);
}

public sealed class SlidePresenter : Control
{
    private TextBox? _number;
    private SlideArtwork? _artwork;
    private SlideMediaPlayback? _media;
    private SlideMotion? _motion;
    private SlideObjectFrame? _objects;

    static SlidePresenter() => DefaultStyleKeyProperty.OverrideMetadata(typeof(SlidePresenter), new FrameworkPropertyMetadata(typeof(SlidePresenter)));
    internal event EventHandler<SlideAction>? ActionRequested;
    internal event EventHandler<SlideMedia>? MediaRequested;
    internal event EventHandler? AdvanceRequested;

    public override void OnApplyTemplate()
    {
        DetachArtwork();
        base.OnApplyTemplate();
        _number = GetTemplateChild("PART_SlideNumber") as TextBox;
        if (_number is not null) _number.KeyDown += ReadNumber;
        _artwork = GetTemplateChild("PART_CurrentPreview") as SlideArtwork;
        _media = GetTemplateChild("PART_PresenterMedia") as SlideMediaPlayback;
        if (_artwork is not null)
        {
            _artwork.ActionInvoked += ForwardAction;
            _artwork.MediaInvoked += ForwardMedia;
            _artwork.AdvanceInvoked += ForwardAdvance;
            _artwork.ShowMotion(_motion);
            _artwork.ShowObjects(_objects);
        }
    }

    internal void DetachArtwork()
    {
        _media?.Select(null, null);
        _media = null;
        if (_number is not null) _number.KeyDown -= ReadNumber;
        _number = null;
        if (_artwork is null) return;
        _artwork.CancelActionPress();
        _artwork.ActionInvoked -= ForwardAction;
        _artwork.MediaInvoked -= ForwardMedia;
        _artwork.AdvanceInvoked -= ForwardAdvance;
        _artwork = null;
    }

    internal void PlayMedia(SlideMedia? media, SlideMediaAsset? asset) => _media?.Select(media, asset, play: media is not null);

    internal void ShowFrame(SlideMotion? motion, SlideObjectFrame? objects)
    {
        _motion = motion;
        _objects = objects;
        _artwork?.ShowMotion(motion);
        _artwork?.ShowObjects(objects);
    }

    private void ForwardAction(object? sender, SlideAction action) => ActionRequested?.Invoke(this, action);
    private void ForwardMedia(object? sender, SlideMedia media) => MediaRequested?.Invoke(this, media);
    private void ForwardAdvance(object? sender, EventArgs args) => AdvanceRequested?.Invoke(this, EventArgs.Empty);

    private void ReadNumber(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Enter || _number is null || DataContext is not SlideShowSession.PresenterModel presenter)
            return;
        if (!presenter.Jump(_number.Text)) _number.SelectAll();
        args.Handled = true;
    }
}

internal sealed partial class SlideShowSession : IDisposable
{
    private readonly ImmutableArray<ShowSlide> _slides;
    private readonly SlideShowTimeline _timeline;
    private readonly SlideShowNavigation _navigation;
    private readonly Window _owner;
    private readonly Window _audience;
    private readonly Window? _presenter;
    private readonly AudienceModel _audienceModel;
    private readonly PresenterModel? _presenterModel;
    private readonly IReadOnlyList<PresentationDisplays.Display> _displays;
    private readonly Action<string>? _report;
    private readonly SlidePlayer _player;
    private readonly SlidePresenter? _speaker;
    private readonly ImmutableDictionary<Guid, SlideMediaAsset> _mediaAssets;
    private readonly Stopwatch _playbackClock = new();
    private readonly DispatcherTimer _playbackTimer;
    private Slide? _outgoing;
    private SlideMorphPlan? _morph;
    private bool _closed;

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(AudienceModel))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PresenterModel))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PresenterThumbnail))]
    internal SlideShowSession(Window owner, PresentationDocument deck, int selected, bool split, Action<string>? report,
        Func<ImmutableArray<SlideRehearsalUpdate>, string?>? commitRehearsal = null)
    {
        _owner = owner;
        _mediaAssets = deck.MediaAssets;
        _rehearsalCommit = commitRehearsal;
        _slides = deck.Slides.Select((slide, index) => new ShowSlide(index + 1, slide)).ToImmutableArray();
        _timeline = new SlideShowTimeline(deck.Slides, selected, Rehearsing);
        _navigation = _timeline.Navigation;
        _report = report;
        _displays = split && !Rehearsing ? PresentationDisplays.List() : [];
        _playbackTimer = new DispatcherTimer(DispatcherPriority.Render, owner.Dispatcher);
        _playbackTimer.Tick += PlaybackTick;
        Images.Update(deck.Assets);
        VisualAssets = deck.VisualAssets;
        Back = new(Previous, () => !_closed && _navigation.CanBack);
        Next = new(() => Navigate(_navigation.Next), () => !_closed && _navigation.Next >= 0);
        Exit = new(Dispose, () => !_closed);
        _audienceModel = new(deck.Width, deck.Height, Images, VisualAssets, Back, Next, Exit, new WorksCommand(PlayFirstMedia), !split);
        _player = new SlidePlayer { DataContext = _audienceModel };
        _player.ActionRequested += Follow;
        _player.MediaRequested += PlayMedia;
        _player.AdvanceRequested += Click;
        _audience = new Window
        {
            Owner = owner,
            Title = split ? "Jalium Works · 观众放映" : "Jalium Works 放映",
            WindowStyle = split ? WindowStyle.SingleBorderWindow : WindowStyle.None,
            TitleBarStyle = WindowTitleBarStyle.Native,
            IsShowTitleBar = split,
            WindowState = split ? WindowState.Normal : WindowState.FullScreen,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowActivated = !split,
            Width = 760,
            Height = 500,
            Content = _player
        };
        _audience.PreviewKeyDown += AudienceKey;
        _audience.Activated += AudienceActivated;
        _audience.Closed += WindowClosed;
        if (split)
        {
            _presenterModel = new PresenterModel(this, deck.Width, deck.Height, owner.Dispatcher);
            _speaker = new SlidePresenter { DataContext = _presenterModel };
            _speaker.ActionRequested += Follow;
            _speaker.MediaRequested += PlayMedia;
            _speaker.AdvanceRequested += Click;
            _presenter = new Window
            {
                Owner = owner,
                Title = Rehearsing ? "Jalium Works · 排练计时" : "Jalium Works · 演讲者视图",
                TitleBarStyle = WindowTitleBarStyle.Native,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Width = 1160,
                Height = 770,
                MinWidth = 660,
                MinHeight = 530,
                Content = _speaker
            };
            _presenter.PreviewKeyDown += PresenterKey;
            _presenter.Closed += WindowClosed;
        }
        _owner.Closed += WindowClosed;
        PublishSlide();
        UpdatePlayback(0);
    }

    internal event EventHandler? Closed;
    private RasterImageStore Images { get; } = new();
    private IReadOnlyDictionary<Guid, SlideVisualAsset> VisualAssets { get; }
    private WorksCommand Back { get; }
    private WorksCommand Next { get; }
    private WorksCommand Exit { get; }
    private ShowSlide Current => _slides[_navigation.Current];
    private ShowSlide? Upcoming => _navigation.Next is >= 0 and var next ? _slides[next] : null;
    private string Position => Current.Slide.Hidden ? "已跳转到隐藏页" : $"{_navigation.VisibleSlot + 1} / {_navigation.Visible.Length}";

    internal void Show()
    {
        if (!Rehearsing) _audience.Show();
        if (_presenter is not null)
        {
            _presenter.Show();
            if (!Rehearsing) ArrangeWindows(PresentationDisplays.List());
            _presenterModel!.StartClock();
        }
        _playbackClock.Start();
        UpdatePlayback(0);
    }

    internal void Activate() => (_presenter ?? _audience).Activate();

    private void Navigate(int index)
    {
        long now = _playbackClock.ElapsedMilliseconds;
        if (_closed || index == _navigation.Current || (uint)index >= (uint)_slides.Length) return;
        MoveWithTake(now, () => _timeline.Visit(index, now));
    }

    private void Previous()
    {
        long now = _playbackClock.ElapsedMilliseconds;
        if (!_closed && _navigation.CanBack) MoveWithTake(now, () => _timeline.Back(now));
    }

    private void Click(object? sender, EventArgs args)
    {
        long now = _playbackClock.ElapsedMilliseconds;
        if (_closed || !_playbackClock.IsRunning) return;
        if (_timeline.TryAnimationStep(now)) UpdatePlayback(now);
        else if (Rehearsing)
        {
            if (!_timeline.IsAnimating(now)) Navigate(_navigation.Next);
        }
        else if (_timeline.Click(now)) ChangeSlide(now);
    }

    private void Step()
    {
        long now = _playbackClock.ElapsedMilliseconds;
        if (_closed || !_playbackClock.IsRunning) return;
        if (_timeline.TryAnimationStep(now)) UpdatePlayback(now);
        else Navigate(_navigation.Next);
    }

    private void ReplayAnimations()
    {
        long now = _playbackClock.ElapsedMilliseconds;
        _timeline.Replay(now);
        _outgoing = null;
        UpdatePlayback(now);
    }

    private void ToggleAnimationClock()
    {
        if (_playbackClock.IsRunning) _playbackClock.Stop();
        else _playbackClock.Start();
        UpdatePlayback(_playbackClock.ElapsedMilliseconds);
    }

    private void Follow(object? sender, SlideAction action)
    {
        if (_closed) return;
        if (action.Kind == SlideActionKind.EndShow)
        {
            if (Rehearsing) FinishTake();
            else Dispose();
            return;
        }
        if (action.Kind == SlideActionKind.External)
        {
            if (!action.TryBrowserTarget(out var target) || target is null)
            {
                _report?.Invoke("该地址不能在放映中打开。");
                return;
            }
            try { Process.Start(new ProcessStartInfo(target.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
            catch (System.ComponentModel.Win32Exception) { _report?.Invoke("系统没有可打开此地址的应用。"); }
            return;
        }
        long now = _playbackClock.ElapsedMilliseconds;
        MoveWithTake(now, () => _timeline.Follow(action, now));
    }

    private void ChangeSlide(long now)
    {
        PublishSlide();
        UpdatePlayback(now);
    }

    private void PlaybackTick(object? sender, EventArgs args)
    {
        if (_closed) return;
        long now = _playbackClock.ElapsedMilliseconds;
        if (_timeline.Advance(now)) PublishSlide();
        UpdatePlayback(now);
    }

    private void UpdatePlayback(long now)
    {
        bool reduced = WorksAppearance.GetReduceMotion(_owner);
        _player.SetValue(WorksAppearance.ReduceMotionProperty, reduced);
        _speaker?.SetValue(WorksAppearance.ReduceMotionProperty, reduced);
        bool animating = !reduced && _timeline.IsAnimating(now);
        var frame = _timeline.Frame(now, reduced);
        SlideMotion? motion = animating && _outgoing is { } outgoing
            ? CreateMotion(outgoing, frame, _timeline.Progress(now))
            : null;
        SlideObjectFrame? objects = frame.Opacities.IsEmpty ? null : new(Current.Slide.Id, frame.Opacities);
        _player.ShowFrame(motion, objects);
        _speaker?.ShowFrame(motion, objects);
        _presenterModel?.UpdateAnimations(frame.RemainingClicks);

        long? due = _timeline.NextFrameAt(frame);
        if (_timeline.AdvanceAt is { } nextSlide)
            due = due is { } nextFrame ? Math.Min(nextSlide, nextFrame) : nextSlide;
        if (!_playbackClock.IsRunning || (!animating && !frame.IsInterpolating && due is null))
        {
            _playbackTimer.Stop();
            return;
        }
        long delay = animating || frame.IsInterpolating ? 16 : Math.Clamp(due!.Value - now, 1, int.MaxValue);
        var interval = TimeSpan.FromMilliseconds(delay);
        if (_playbackTimer.Interval != interval) _playbackTimer.Interval = interval;
        if (!_playbackTimer.IsEnabled) _playbackTimer.Start();
    }

    private SlideMotion CreateMotion(Slide outgoing, SlideAnimationFrame incoming, double progress) =>
        new(outgoing, _timeline.OutgoingOpacity, Current.Slide.Id, _timeline.Settings, progress,
            _timeline.Settings.Kind == SlideTransitionKind.Morph ? _morph?.Frame(progress, _timeline.OutgoingOpacity, incoming.Opacities) : null);

    private void PublishSlide()
    {
        _player.PlayMedia(null, null);
        _speaker?.PlayMedia(null, null);
        // The public audience binding graph never contains the source slide's notes.
        _outgoing = _timeline.Outgoing >= 0 ? _slides[_timeline.Outgoing].Slide with { Notes = "" } : null;
        _morph = _outgoing is { } previous && _timeline.Settings.Kind == SlideTransitionKind.Morph ? new(previous, Current.Slide) : null;
        _audienceModel.Update(Current.Slide with { Notes = "" }, Position);
        _presenterModel?.Update();
        Back.Requery();
        Next.Requery();
    }

    private void PlayFirstMedia()
    {
        var frame = _timeline.Frame(_playbackClock.ElapsedMilliseconds, WorksAppearance.GetReduceMotion(_owner));
        var media = Current.Slide.Objects.FirstOrDefault(item => item.Media is not null && frame.Opacities.GetValueOrDefault(item.Id, 1) > 0)?.Media;
        if (media is not null) PlayMedia(null, media);
    }

    private void PlayMedia(object? sender, SlideMedia media)
    {
        if (_closed) return;
        var asset = media.EmbeddedAssetId is { } id ? _mediaAssets.GetValueOrDefault(id) : null;
        if (Rehearsing) _speaker?.PlayMedia(media, asset);
        else _player.PlayMedia(media, asset);
    }

    private void AudienceKey(object sender, KeyEventArgs args)
    {
        switch (args.Key)
        {
            case Key.Right or Key.Down or Key.Space: Step(); break;
            case Key.PageDown: Next.Execute(null); break;
            case Key.M: PlayFirstMedia(); break;
            case Key.Left or Key.Up or Key.PageUp: Back.Execute(null); break;
            case Key.F11 when _presenter is not null:
                _presenterModel!.DisplayIndex = 0;
                ApplyDisplay(0);
                _presenter.Activate();
                break;
            case Key.Escape: Dispose(); break;
            default: return;
        }
        args.Handled = true;
    }

    private void AudienceActivated(object? sender, EventArgs args)
    {
        if (_audience.Content is SlidePlayer player) player.Focus();
    }

    private void PresenterKey(object sender, KeyEventArgs args)
    {
        switch (args.Key)
        {
            case Key.PageDown: Next.Execute(null); break;
            case Key.PageUp: Back.Execute(null); break;
            case Key.M when args.OriginalSource is not TextBox: PlayFirstMedia(); break;
            case Key.Escape: Dispose(); break;
            default: return;
        }
        args.Handled = true;
    }

    private string ApplyDisplay(int index)
    {
        if (_presenter is null || _closed || Rehearsing) return "";
        var available = PresentationDisplays.List();
        if (index == 0)
        {
            _audience.WindowState = WindowState.Normal;
            ArrangeWindows(available);
            return "";
        }
        var target = available.FirstOrDefault(item => item.Handle == _displays[index - 1].Handle);
        if (target.Handle == 0) return "所选显示器已断开。可继续使用观众窗口。";

        nint presenterDisplay = PresentationDisplays.Of(_presenter);
        if (target.Handle == presenterDisplay && available.Count > 1)
        {
            nint previous = PresentationDisplays.Of(_audience);
            var privateDisplay = available.FirstOrDefault(item => item.Handle == previous && item.Handle != target.Handle);
            if (privateDisplay.Handle == 0) privateDisplay = available.First(item => item.Handle != target.Handle);
            if (!PresentationDisplays.Place(_presenter, privateDisplay.WorkArea.Center(1160, 770)))
                return "无法移动演讲者窗口。";
        }

        _audience.WindowState = WindowState.Normal;
        if (!PresentationDisplays.Place(_audience, target.WorkArea.Center(760, 500)))
            return "无法将观众窗口移至所选显示器。";
        _audience.WindowState = WindowState.FullScreen;
        if (available.Count == 1) _audience.Activate();
        return "";
    }

    private void ArrangeWindows(IReadOnlyList<PresentationDisplays.Display> available)
    {
        if (_presenter is null || available.Count == 0) return;
        nint handle = PresentationDisplays.Of(_presenter);
        var display = available.FirstOrDefault(item => item.Handle == handle);
        if (display.Handle == 0) display = available[0];
        var work = display.WorkArea;
        if (work.Width < 1430)
        {
            PresentationDisplays.Place(_audience, work.Center(690, 460));
            return;
        }
        const int gap = 16;
        int speakerWidth = Math.Min(1160, (work.Width - 3 * gap) * 3 / 5);
        int audienceWidth = Math.Min(880, work.Width - speakerWidth - 3 * gap);
        int speakerHeight = Math.Min(770, work.Height - 2 * gap);
        int audienceHeight = Math.Min(550, work.Height - 2 * gap);
        int left = work.Left + (work.Width - speakerWidth - audienceWidth - gap) / 2;
        PresentationDisplays.Place(_presenter,
            PresentationDisplays.Area.FromSize(left, work.Top + (work.Height - speakerHeight) / 2, speakerWidth, speakerHeight));
        PresentationDisplays.Place(_audience, PresentationDisplays.Area.FromSize(left + speakerWidth + gap,
            work.Top + (work.Height - audienceHeight) / 2, audienceWidth, audienceHeight));
    }

    private void WindowClosed(object? sender, EventArgs args) => Close(sender as Window);

    public void Dispose() => Close(null);

    private void Close(Window? closedWindow)
    {
        if (_closed) return;
        _closed = true;
        _playbackTimer.Stop();
        _playbackTimer.Tick -= PlaybackTick;
        _owner.Closed -= WindowClosed;
        _presenterModel?.Dispose();
        _audience.Closed -= WindowClosed;
        _audience.Activated -= AudienceActivated;
        _audience.PreviewKeyDown -= AudienceKey;
        _player.ActionRequested -= Follow;
        _player.MediaRequested -= PlayMedia;
        _player.AdvanceRequested -= Click;
        _player.DetachArtwork();
        if (closedWindow != _audience && _audience.Handle != 0) _audience.Close();
        if (_presenter is not null)
        {
            _presenter.Closed -= WindowClosed;
            _presenter.PreviewKeyDown -= PresenterKey;
            if (_speaker is not null)
            {
                _speaker.ActionRequested -= Follow;
                _speaker.MediaRequested -= PlayMedia;
                _speaker.AdvanceRequested -= Click;
                _speaker.DetachArtwork();
            }
            if (closedWindow != _presenter && _presenter.Handle != 0) _presenter.Close();
        }
        Images.Dispose();
        Closed?.Invoke(this, EventArgs.Empty);
    }

    private readonly record struct ShowSlide(int Number, Slide Slide);

    private sealed class AudienceModel(double width, double height, RasterImageStore images, IReadOnlyDictionary<Guid, SlideVisualAsset> assets, WorksCommand back,
        WorksCommand next, WorksCommand exit, WorksCommand media, bool controls) : Bindable
    {
        private Slide? _slide;
        private string _position = "";
        public Slide? Slide => _slide;
        public string Position => _position;
        public double Width { get; } = width;
        public double Height { get; } = height;
        public RasterImageStore Images { get; } = images;
        public IReadOnlyDictionary<Guid, SlideVisualAsset> VisualAssets { get; } = assets;
        public WorksCommand Back { get; } = back;
        public WorksCommand Next { get; } = next;
        public WorksCommand Exit { get; } = exit;
        public WorksCommand Media { get; } = media;
        public Visibility MediaVisibility => UiState.Visible(_slide?.Objects.Any(item => item.Media is not null) == true);
        public Visibility ControlsVisibility => UiState.Visible(controls);
        public double Inset => controls ? 22 : 0;

        internal void Update(Slide slide, string position)
        {
            if (Set(ref _slide, slide, nameof(Slide))) Notify(nameof(MediaVisibility));
            Set(ref _position, position, nameof(Position));
        }
    }

    internal sealed class PresenterModel : Bindable, IDisposable
    {
        private const int ThumbnailCount = 5;
        private readonly SlideShowSession _show;
        private readonly DispatcherTimer _timer;
        private readonly Stopwatch _clock = new();
        private string _elapsed = "00:00:00", _number = "", _notice = "";
        private string _takeClock = "00:00.0";
        private int _remainingAnimationClicks;
        private bool _animationRunning;
        private int _displayIndex, _firstThumbnail = -1;
        private PresenterThumbnail[] _thumbnails = [];

        internal PresenterModel(SlideShowSession show, double width, double height, Dispatcher dispatcher)
        {
            _show = show;
            Width = width;
            Height = height;
            _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMilliseconds(240) };
            _timer.Tick += Tick;
            PauseTimer = new(ToggleClock);
            ResetTimer = new(() => { if (_clock.IsRunning) _clock.Restart(); else _clock.Reset(); Tick(this, EventArgs.Empty); });
            ApplyDisplay = new(() => Notice = _show.ApplyDisplay(DisplayIndex));
            AnimationStep = new(_show.Step, () => _animationRunning && _remainingAnimationClicks > 0);
            ReplayAnimations = new(_show.ReplayAnimations);
            PauseAnimations = new(_show.ToggleAnimationClock);
            StartTake = new(_show.StartTake, () => _show.Rehearsing);
            PauseTake = new(_show.PauseTake, () => _show._capturingTake);
            FinishTake = new(() => _show.FinishTake(), () => _show._capturingTake);
            DiscardTake = new(_show.DiscardTake, () => _show._capturingTake);
            SaveTakes = new(_show.SaveTakes, () => _show._capturingTake || _show._takes.Count > 0);
            DisplayNames = ["观众窗口", .. show._displays.Select((d, index) =>
                $"显示器 {index + 1}{(d.Primary ? " · 主屏" : "")} · {d.Bounds.Width} × {d.Bounds.Height}")];
        }

        public Slide CurrentSlide => _show.Current.Slide;
        public Slide? NextSlide => _show.Upcoming?.Slide;
        public string CurrentLabel => $"当前 · 第 {_show.Current.Number} 张";
        public string NextLabel => _show.Upcoming is { } entry ? $"下一张 · 第 {entry.Number} 张" : "下一张";
        public Visibility NextVisibility => UiState.Visible(NextSlide is not null);
        public Visibility EndingVisibility => UiState.Visible(NextSlide is null);
        public string Notes => CurrentSlide.Notes.Length > 0 ? CurrentSlide.Notes : "此页没有演讲备注。";
        public string Position => _show.Position;
        public double Width { get; }
        public double Height { get; }
        public RasterImageStore Images => _show.Images;
        public IReadOnlyDictionary<Guid, SlideVisualAsset> VisualAssets => _show.VisualAssets;
        public WorksCommand Back => _show.Back;
        public WorksCommand Next => _show.Next;
        public WorksCommand Exit => _show.Exit;
        public WorksCommand PauseTimer { get; }
        public WorksCommand ResetTimer { get; }
        public WorksCommand ApplyDisplay { get; }
        public WorksCommand AnimationStep { get; }
        public WorksCommand ReplayAnimations { get; }
        public WorksCommand PauseAnimations { get; }
        public WorksCommand StartTake { get; }
        public WorksCommand PauseTake { get; }
        public WorksCommand FinishTake { get; }
        public WorksCommand DiscardTake { get; }
        public WorksCommand SaveTakes { get; }
        public Visibility RehearsalVisibility => UiState.Visible(_show.Rehearsing);
        public Visibility NormalShowVisibility => UiState.Visible(!_show.Rehearsing);
        public string StartTakeLabel => _show._capturingTake || _show._takes.ContainsKey(CurrentSlide.Id) || CurrentSlide.Rehearsal is not null
            ? "重录本页" : "开始记录本页";
        public string TakePauseLabel => _show._playbackClock.IsRunning ? "暂停记录" : "继续记录";
        public string TakeClock => _takeClock;
        public string TakeSummary => _show._capturingTake ? ("正在记录" + (_show._playbackClock.IsRunning ? "" : " · 已暂停"))
            : _show._takes.ContainsKey(CurrentSlide.Id) ? "本页已记录" : "选择一张幻灯片开始";
        public string TakeCount => $"{_show._takes.Count} 页待应用";
        public Visibility AnimationVisibility => UiState.Visible(!CurrentSlide.Animations.IsEmpty);
        public string AnimationClockLabel => _animationRunning ? "暂停动画" : "继续动画";
        public string[] DisplayNames { get; }
        public string Elapsed => _elapsed;
        public string TimerAction => _clock.IsRunning ? "暂停" : "继续";
        public string Number { get => _number; set => Set(ref _number, value); }
        public string Notice
        {
            get => _notice;
            private set { if (Set(ref _notice, value)) Notify(nameof(NoticeVisibility)); }
        }
        public Visibility NoticeVisibility => UiState.Visible(Notice.Length > 0);
        public PresenterThumbnail[] Thumbnails => _thumbnails;
        public PresenterThumbnail? SelectedThumbnail
        {
            get
            {
                int slot = _show._navigation.VisibleSlot - _firstThumbnail;
                return (uint)slot < (uint)_thumbnails.Length ? _thumbnails[slot] : null;
            }
            set { if (value is not null) _show.Navigate(value.Index); }
        }
        public int DisplayIndex
        {
            get => _displayIndex;
            set { if (value >= 0 && value < DisplayNames.Length) Set(ref _displayIndex, value); }
        }

        internal bool Jump(string text)
        {
            if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int number))
            {
                if (number >= 1 && number <= _show._slides.Length)
                {
                    Notice = "";
                    Number = number.ToString(CultureInfo.InvariantCulture);
                    _show.Navigate(number - 1);
                    return true;
                }
            }
            Notice = "请输入可放映的幻灯片编号。";
            return false;
        }

        internal void Update()
        {
            Number = _show.Current.Number.ToString(CultureInfo.InvariantCulture);
            Notify(nameof(CurrentSlide)); Notify(nameof(NextSlide)); Notify(nameof(CurrentLabel)); Notify(nameof(NextLabel));
            Notify(nameof(NextVisibility)); Notify(nameof(EndingVisibility)); Notify(nameof(Notes)); Notify(nameof(Position));
            Notify(nameof(AnimationVisibility));
            RefreshRehearsal();
            var visible = _show._navigation.Visible;
            int slot = _show._navigation.VisibleSlot;
            int first = Math.Clamp((slot < 0 ? ~slot : slot) - ThumbnailCount / 2, 0, Math.Max(0, visible.Length - ThumbnailCount));
            if (first != _firstThumbnail)
            {
                _firstThumbnail = first;
                _thumbnails = visible.Skip(first).Take(ThumbnailCount)
                    .Select(index => new PresenterThumbnail(_show._slides[index].Slide, _show._slides[index].Number,
                        index, Width, Height, Images, VisualAssets)).ToArray();
                Notify(nameof(Thumbnails));
            }
            Notify(nameof(SelectedThumbnail));
        }

        internal void StartClock()
        {
            _clock.Start();
            _timer.Start();
            Notify(nameof(TimerAction));
        }

        internal void UpdateAnimations(int clicks)
        {
            bool running = _show._playbackClock.IsRunning;
            if (_remainingAnimationClicks == clicks && _animationRunning == running) return;
            _remainingAnimationClicks = clicks;
            if (Set(ref _animationRunning, running)) Notify(nameof(AnimationClockLabel));
            AnimationStep.Requery();
        }

        internal void RehearsalNotice(string message) => Notice = message;

        internal void RefreshRehearsal()
        {
            if (!_show.Rehearsing) return;
            Notify(nameof(StartTakeLabel)); Notify(nameof(TakePauseLabel)); Notify(nameof(TakeSummary)); Notify(nameof(TakeCount));
            StartTake.Requery(); PauseTake.Requery(); FinishTake.Requery(); DiscardTake.Requery(); SaveTakes.Requery();
            UpdateTakeClock();
        }

        private void ToggleClock()
        {
            if (_clock.IsRunning) { _clock.Stop(); _timer.Stop(); }
            else { _clock.Start(); _timer.Start(); }
            Tick(this, EventArgs.Empty);
            Notify(nameof(TimerAction));
        }

        private void Tick(object? sender, EventArgs args)
        {
            var time = _clock.Elapsed;
            Set(ref _elapsed, $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}", nameof(Elapsed));
            UpdateTakeClock();
        }

        private void UpdateTakeClock()
        {
            if (!_show.Rehearsing) return;
            long milliseconds = _show._capturingTake ? _show._timeline.RehearsalElapsed(_show._playbackClock.ElapsedMilliseconds)
                : _show._takes.GetValueOrDefault(CurrentSlide.Id)?.DurationMilliseconds ?? CurrentSlide.Rehearsal?.DurationMilliseconds ?? 0;
            Set(ref _takeClock, $"{milliseconds / 60_000:00}:{milliseconds / 1000 % 60:00}.{milliseconds / 100 % 10}", nameof(TakeClock));
        }

        public void Dispose()
        {
            _timer.Stop();
            _timer.Tick -= Tick;
            _clock.Stop();
        }
    }

    internal sealed class PresenterThumbnail(Slide slide, int number, int index, double width, double height,
        RasterImageStore images, IReadOnlyDictionary<Guid, SlideVisualAsset> assets)
    {
        public Slide Slide { get; } = slide;
        public string Label { get; } = $"第 {number} 张";
        public double Width { get; } = width;
        public double Height { get; } = height;
        public RasterImageStore Images { get; } = images;
        public IReadOnlyDictionary<Guid, SlideVisualAsset> VisualAssets { get; } = assets;
        internal int Index { get; } = index;
        public override string ToString() => Label;
    }
}
