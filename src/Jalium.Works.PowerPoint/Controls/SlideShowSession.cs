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

[TemplatePart(Name = "PART_ShowMarkup", Type = typeof(SlideShowMarkupLayer))]
[TemplatePart(Name = "PART_ShowControls", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_CaptionPanel", Type = typeof(SlideCaptionPanel))]
public sealed class SlidePlayer : Control
{
    private SlideArtwork? _artwork;
    private SlideMediaPlayback? _media;
    private SlideShowMarkupLayer? _marks;
    private FrameworkElement? _controls;
    private SlideMotion? _motion;
    private SlideObjectFrame? _objects;
    private bool _windowed, _toolsPinned, _nearControls;

    static SlidePlayer() => DefaultStyleKeyProperty.OverrideMetadata(typeof(SlidePlayer), new FrameworkPropertyMetadata(typeof(SlidePlayer)));
    internal SlideShowInteraction? Interaction { get; init; }
    internal bool AllowControls { get; init; }
    internal CaptionOverlay? CaptionDisplay { get; init; }
    internal Func<Guid, bool>? IsAnimationTrigger { get; init; }
    internal event EventHandler<Guid>? AnimationRequested;
    internal event EventHandler<SlideActionInvocation>? ActionRequested;
    internal event EventHandler<SlideMedia>? MediaRequested;
    internal event EventHandler? AdvanceRequested;

    public override void OnApplyTemplate()
    {
        DetachArtwork();
        base.OnApplyTemplate();
        _artwork = GetTemplateChild("PART_AudienceArtwork") as SlideArtwork;
        _media = GetTemplateChild("PART_AudienceMedia") as SlideMediaPlayback;
        _marks = GetTemplateChild("PART_ShowMarkup") as SlideShowMarkupLayer;
        _controls = GetTemplateChild("PART_ShowControls") as FrameworkElement;
        if (_controls is not null) _controls.SizeChanged += ToolbarResized;
        if (_artwork is not null)
        {
            _artwork.IsAnimationTrigger = IsAnimationTrigger;
            _artwork.AnimationTriggered += ForwardAnimation;
            _artwork.ActionInvoked += ForwardAction;
            _artwork.MediaInvoked += ForwardMedia;
            _artwork.AdvanceInvoked += ForwardAdvance;
            _artwork.ShowMotion(_motion);
            _artwork.ShowObjects(_objects);
            if (Interaction is { } interaction) _marks?.Attach(_artwork, interaction);
        }
        UpdateControls();
    }

    internal void DetachArtwork()
    {
        _media?.Select(null, null);
        _media = null;
        _marks?.Detach();
        _marks = null;
        if (_controls is not null) _controls.SizeChanged -= ToolbarResized;
        _controls = null;
        if (_artwork is null) return;
        _artwork.CancelActionPress();
        _artwork.IsAnimationTrigger = null;
        _artwork.AnimationTriggered -= ForwardAnimation;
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

    internal void SetWindowed(bool windowed)
    {
        _windowed = windowed;
        _toolsPinned = _nearControls = false;
        UpdateControls();
    }

    internal void ToggleControls()
    {
        _toolsPinned = !_toolsPinned;
        _nearControls = false;
        UpdateControls();
    }

    internal void UpdateControls()
    {
        if (_controls is not { } controls) return;
        controls.Visibility = UiState.Visible(AllowControls && Interaction?.Screen == SlideShowScreen.Slide &&
            (_windowed || _toolsPinned || _nearControls));
        ReserveControls();
    }

    private void ToolbarResized(object sender, SizeChangedEventArgs args) => ReserveControls();

    private void ReserveControls()
    {
        CaptionDisplay?.ReserveToolbar(_controls is { Visibility: Visibility.Visible } bar ? bar.ActualHeight + 12 : 0);
    }

    protected override void OnPreviewMouseMove(MouseEventArgs args)
    {
        base.OnPreviewMouseMove(args);
        if (!AllowControls || _windowed || _toolsPinned || args.LeftButton == MouseButtonState.Pressed) return;
        var position = args.GetPosition(this);
        double reveal = _controls is { IsVisible: true } controls ? controls.ActualHeight + 28 : 28;
        bool near = position.Y >= ActualHeight - reveal && position.Y <= ActualHeight;
        if (_nearControls == near) return;
        _nearControls = near;
        UpdateControls();
    }

    protected override void OnMouseLeave(MouseEventArgs args)
    {
        base.OnMouseLeave(args);
        _nearControls = false;
        UpdateControls();
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs args)
    {
        base.OnPreviewMouseLeftButtonDown(args);
        if (!args.Handled && Interaction?.Resume() == true) args.Handled = true;
    }

    private void ForwardAnimation(object? sender, Guid id) => AnimationRequested?.Invoke(this, id);
    private void ForwardAction(object? sender, SlideActionInvocation action) => ActionRequested?.Invoke(this, action);
    private void ForwardMedia(object? sender, SlideMedia media) => MediaRequested?.Invoke(this, media);
    private void ForwardAdvance(object? sender, EventArgs args) => AdvanceRequested?.Invoke(this, EventArgs.Empty);
}

[TemplatePart(Name = "PART_ShowMarkup", Type = typeof(SlideShowMarkupLayer))]
[TemplatePart(Name = "PART_CaptionPanel", Type = typeof(SlideCaptionPanel))]
public sealed class SlidePresenter : Control
{
    private TextBox? _number;
    private SlideArtwork? _artwork;
    private SlideMediaPlayback? _media;
    private SlideShowMarkupLayer? _marks;
    private SlideMotion? _motion;
    private SlideObjectFrame? _objects;

    static SlidePresenter() => DefaultStyleKeyProperty.OverrideMetadata(typeof(SlidePresenter), new FrameworkPropertyMetadata(typeof(SlidePresenter)));
    internal SlideShowInteraction? Interaction { get; init; }
    internal Func<Guid, bool>? IsAnimationTrigger { get; init; }
    internal event EventHandler<Guid>? AnimationRequested;
    internal event EventHandler<SlideActionInvocation>? ActionRequested;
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
        _marks = GetTemplateChild("PART_ShowMarkup") as SlideShowMarkupLayer;
        if (_artwork is not null)
        {
            _artwork.IsAnimationTrigger = IsAnimationTrigger;
            _artwork.AnimationTriggered += ForwardAnimation;
            _artwork.ActionInvoked += ForwardAction;
            _artwork.MediaInvoked += ForwardMedia;
            _artwork.AdvanceInvoked += ForwardAdvance;
            _artwork.ShowMotion(_motion);
            _artwork.ShowObjects(_objects);
            if (Interaction is { } interaction) _marks?.Attach(_artwork, interaction);
        }
    }

    internal void DetachArtwork()
    {
        _media?.Select(null, null);
        _media = null;
        _marks?.Detach();
        _marks = null;
        if (_number is not null) _number.KeyDown -= ReadNumber;
        _number = null;
        if (_artwork is null) return;
        _artwork.CancelActionPress();
        _artwork.IsAnimationTrigger = null;
        _artwork.AnimationTriggered -= ForwardAnimation;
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

    private void ForwardAnimation(object? sender, Guid id) => AnimationRequested?.Invoke(this, id);
    private void ForwardAction(object? sender, SlideActionInvocation action) => ActionRequested?.Invoke(this, action);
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
    private readonly SlideShowInteraction _interaction = new();
    private readonly SlideCaptionTools _captions;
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
    private bool _resumeAfterBlank;

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(AudienceModel))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PresenterModel))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PresenterThumbnail))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SlideShowInteraction))]
    internal SlideShowSession(Window owner, PresentationDocument deck, int selected, bool split, bool windowed, Action<string>? report,
        Func<ImmutableArray<SlideRehearsalUpdate>, string?>? commitRehearsal = null, Guid? customShowId = null,
        IPowerPointCaptionProvider? captions = null, IPowerPointCaptionTranslator? translator = null)
    {
        _owner = owner;
        _mediaAssets = deck.MediaAssets;
        _rehearsalCommit = commitRehearsal;
        _slides = deck.Slides.Select((slide, index) => new ShowSlide(index + 1, slide)).ToImmutableArray();
        _timeline = new SlideShowTimeline(deck.Slides, selected, Rehearsing, deck.CustomShows, customShowId, deck.Sections, deck.Width, deck.Height);
        _navigation = _timeline.Navigation;
        _report = report;
        _displays = split && !Rehearsing ? PresentationDisplays.List() : [];
        _playbackTimer = new DispatcherTimer(DispatcherPriority.Render, owner.Dispatcher);
        _playbackTimer.Tick += PlaybackTick;
        Images.Update(deck.Assets);
        VisualAssets = deck.VisualAssets;
        Back = new(Previous, () => !_closed && _navigation.CanBack);
        Next = new(NextEntry, () => !_closed && _navigation.Next >= 0);
        Exit = new(Dispose, () => !_closed);
        _captions = new(owner.Dispatcher, () => _presenter ?? _audience, split, captions, translator, FocusCaptions);
        _audienceModel = new(deck.Width, deck.Height, Images, VisualAssets, Back, Next, Exit, new WorksCommand(PlayFirstMedia),
            _interaction, new WorksCommand(ToggleAudienceWindow), _captions.Output, split ? null : _captions);
        _player = new SlidePlayer
        {
            DataContext = _audienceModel, Interaction = _interaction, AllowControls = !split, IsAnimationTrigger = _timeline.HasObjectAnimationTrigger,
            CaptionDisplay = _captions.Output
        };
        _player.AnimationRequested += TriggerAnimation;
        _player.ActionRequested += Follow;
        _player.MediaRequested += PlayMedia;
        _player.AdvanceRequested += Click;
        _audience = new Window
        {
            Owner = owner,
            Title = split ? "Jalium Works · 观众放映" : "Jalium Works 放映",
            WindowStyle = WindowStyle.SingleBorderWindow,
            TitleBarStyle = WindowTitleBarStyle.Native,
            IsShowTitleBar = true,
            WindowState = split || windowed ? WindowState.Normal : WindowState.FullScreen,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowActivated = !split,
            Width = 760,
            Height = 500,
            MinWidth = 570,
            MinHeight = 330,
            Content = _player
        };
        _audience.PreviewKeyDown += AudienceKey;
        _audience.Activated += AudienceActivated;
        _audience.StateChanged += AudienceStateChanged;
        _audience.Closed += WindowClosed;
        _interaction.ScreenChanged += ScreenChanged;
        AudienceStateChanged(this, EventArgs.Empty);
        if (split)
        {
            _presenterModel = new PresenterModel(this, deck.Width, deck.Height, owner.Dispatcher);
            _speaker = new SlidePresenter
            {
                DataContext = _presenterModel, Interaction = Rehearsing ? null : _interaction, IsAnimationTrigger = _timeline.HasObjectAnimationTrigger
            };
            _speaker.AnimationRequested += TriggerAnimation;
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
    private string Position
    {
        get
        {
            if (Current.Slide.Hidden) return "已跳转到隐藏页";
            if (_navigation.VisibleSlot < 0) return "已跳转到路线外的幻灯片";
            string position = $"{_navigation.VisibleSlot + 1} / {_navigation.Visible.Length}";
            return _navigation.CustomShowName is { } show ? $"{show} · {position}" : position;
        }
    }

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

    private void NextEntry()
    {
        long now = _playbackClock.ElapsedMilliseconds;
        if (!_closed && _navigation.Next >= 0) MoveWithTake(now, () => _timeline.Next(now));
    }

    private void NavigateSlot(int slot)
    {
        long now = _playbackClock.ElapsedMilliseconds;
        if (!_closed) MoveWithTake(now, () => _timeline.VisitSlot(slot, now));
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
            if (!_timeline.IsAnimating(now)) NextEntry();
        }
        else if (_timeline.Click(now)) ChangeSlide(now);
    }

    private void TriggerAnimation(object? sender, Guid id)
    {
        long now = _playbackClock.ElapsedMilliseconds;
        if (!_closed && _playbackClock.IsRunning && _timeline.TryObjectAnimation(id, now)) UpdatePlayback(now);
    }

    private void Step()
    {
        long now = _playbackClock.ElapsedMilliseconds;
        if (_closed || !_playbackClock.IsRunning) return;
        if (_timeline.TryAnimationStep(now)) UpdatePlayback(now);
        else NextEntry();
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

    private void Follow(object? sender, SlideActionInvocation invocation)
    {
        if (_closed) return;
        var action = invocation.Action;
        if (action.Kind == SlideActionKind.EndShow && !_navigation.HasCaller)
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
        SlideZoomOrigin? origin = action.Zoom is { } zoom
            ? new(invocation.Bounds, invocation.Rotation, WorksAppearance.GetReduceMotion(_owner) ? 0 : zoom.TransitionMilliseconds)
            : null;
        MoveWithTake(now, () => _timeline.Follow(action, now, origin));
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
            ? CreateMotion(outgoing, frame, _timeline.Progress(now), _timeline.ZoomFrame(now))
            : null;
        SlideObjectFrame? objects = frame.Opacities.IsEmpty && frame.Transforms.IsEmpty && frame.Parts.IsEmpty
            ? null : new(Current.Slide.Id, frame.Opacities, frame.Transforms, frame.Parts);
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

    private SlideMotion CreateMotion(Slide outgoing, SlideAnimationFrame incoming, double progress, SlideZoomFrame? zoom) =>
        new(outgoing, _timeline.OutgoingOpacity, Current.Slide.Id, _timeline.Settings, progress,
            zoom is null && _timeline.Settings.Kind == SlideTransitionKind.Morph
                ? _morph?.Frame(progress, _timeline.OutgoingOpacity, incoming.Opacities, _timeline.OutgoingTransforms, _timeline.OutgoingParts, incoming.Parts)
                : null,
            zoom, _timeline.OutgoingTransforms, _timeline.OutgoingParts);

    private void PublishSlide()
    {
        _player.PlayMedia(null, null);
        _speaker?.PlayMedia(null, null);
        // The public audience binding graph never contains the source slide's notes.
        _outgoing = _timeline.Outgoing >= 0 ? _slides[_timeline.Outgoing].Slide with { Notes = "" } : null;
        _morph = _outgoing is { } previous && _timeline.Settings.Kind == SlideTransitionKind.Morph ? new(previous, Current.Slide) : null;
        _audienceModel.Update(Current.Slide with { Notes = "" }, Position);
        _presenterModel?.Update();
        _interaction.Visit(Current.Slide.Id);
        Back.Requery();
        Next.Requery();
    }

    private void PlayFirstMedia()
    {
        var frame = _timeline.Frame(_playbackClock.ElapsedMilliseconds, WorksAppearance.GetReduceMotion(_owner));
        var media = Current.Slide.Objects.FirstOrDefault(item => !item.Hidden && item.Media is not null && frame.Opacities.GetValueOrDefault(item.Id, 1) > 0)?.Media;
        if (media is not null) PlayMedia(null, media);
    }

    private void PlayMedia(object? sender, SlideMedia media)
    {
        if (_closed) return;
        var asset = media.EmbeddedAssetId is { } id ? _mediaAssets.GetValueOrDefault(id) : null;
        if (Rehearsing) _speaker?.PlayMedia(media, asset);
        else _player.PlayMedia(media, asset);
    }

    private void FocusCaptions(bool open, bool typing) => _owner.Dispatcher.BeginInvoke(() =>
    {
        if (_closed || open != _captions.IsOpen) return;
        Control host = (Control?)_speaker ?? _player;
        if (!open) { host.Focus(); return; }
        host.UpdateLayout();
        if (host.Template?.FindName("PART_CaptionPanel", host) is SlideCaptionPanel panel)
            panel.FocusPanel(typing);
    });

    private void ScreenChanged(SlideShowScreen previous, SlideShowScreen next)
    {
        _captions.Obscure(next != SlideShowScreen.Slide);
        if (previous == SlideShowScreen.Slide)
        {
            _resumeAfterBlank = _playbackClock.IsRunning;
            _playbackClock.Stop();
        }
        else if (next == SlideShowScreen.Slide && _resumeAfterBlank)
        {
            _playbackClock.Start();
        }
        _player.UpdateControls();
        _presenterModel?.PauseAnimations.Requery();
        UpdatePlayback(_playbackClock.ElapsedMilliseconds);
    }

    private bool HandleShowToolKey(KeyEventArgs args)
    {
        if (Rehearsing || args.OriginalSource is TextBox) return false;
        if (args.KeyboardModifiers == ModifierKeys.Control)
        {
            switch (args.Key)
            {
                case Key.A: _interaction.Arrow.Execute(null); return true;
                case Key.L: _interaction.Laser.Execute(null); return true;
                case Key.P: _interaction.Pen.Execute(null); return true;
                case Key.E: _interaction.Eraser.Execute(null); return true;
                case Key.Z: _interaction.UndoStroke.Execute(null); return true;
            }
        }
        if (args.KeyboardModifiers != ModifierKeys.None) return false;
        switch (args.Key)
        {
            case Key.B: _interaction.BlackScreen.Execute(null); return true;
            case Key.W: _interaction.WhiteScreen.Execute(null); return true;
            case Key.E: _interaction.ClearInk.Execute(null); return true;
            default: return false;
        }
    }

    private void AudienceKey(object sender, KeyEventArgs args)
    {
        if (args.Handled) return;
        if (_presenter is null && _captions.Handle(args)) return;
        if (HandleShowToolKey(args))
        {
            args.Handled = true;
            return;
        }
        if (args.KeyboardModifiers != ModifierKeys.None) return;
        bool navigation = args.Key is Key.Right or Key.Down or Key.Space or Key.Enter or Key.PageDown or Key.N or
            Key.Left or Key.Up or Key.PageUp or Key.P or Key.Back or Key.Home or Key.End;
        if (navigation && _interaction.Resume())
        {
            args.Handled = true;
            return;
        }
        switch (args.Key)
        {
            case Key.Right or Key.Down or Key.N: Step(); break;
            case Key.Space or Key.Enter when args.OriginalSource is not Button: Step(); break;
            case Key.PageDown: Next.Execute(null); break;
            case Key.M: PlayFirstMedia(); break;
            case Key.Left or Key.Up or Key.PageUp or Key.P or Key.Back: Back.Execute(null); break;
            case Key.Home: NavigateSlot(0); break;
            case Key.End: NavigateSlot(_navigation.Visible.Length - 1); break;
            case Key.F2 when _presenter is null: _player.ToggleControls(); break;
            case Key.F11 when _presenter is null: ToggleAudienceWindow(); break;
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

    private void ToggleAudienceWindow()
    {
        if (_closed || _presenter is not null) return;
        _audience.WindowState = _audience.WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen;
        _player.Focus();
    }

    private void AudienceStateChanged(object? sender, EventArgs args)
    {
        bool windowed = _audience.WindowState != WindowState.FullScreen;
        _player.SetWindowed(windowed);
        _audienceModel.UpdateWindowMode(windowed);
    }

    private void AudienceActivated(object? sender, EventArgs args)
    {
        if (_audience.Content is SlidePlayer player) player.Focus();
    }

    private void PresenterKey(object sender, KeyEventArgs args)
    {
        if (args.Handled) return;
        if (!Rehearsing && _captions.Handle(args)) return;
        if (HandleShowToolKey(args))
        {
            args.Handled = true;
            return;
        }
        if (args.KeyboardModifiers != ModifierKeys.None) return;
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
        _captions.Dispose();
        _presenterModel?.Dispose();
        _audience.Closed -= WindowClosed;
        _audience.Activated -= AudienceActivated;
        _audience.StateChanged -= AudienceStateChanged;
        _audience.PreviewKeyDown -= AudienceKey;
        _interaction.ScreenChanged -= ScreenChanged;
        _player.AnimationRequested -= TriggerAnimation;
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
                _speaker.AnimationRequested -= TriggerAnimation;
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
        WorksCommand next, WorksCommand exit, WorksCommand media, SlideShowInteraction tools, WorksCommand toggleWindow,
        CaptionOverlay captions, SlideCaptionTools? panel) : Bindable
    {
        private Slide? _slide;
        private string _position = "";
        private bool _windowed;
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
        public SlideShowInteraction Tools { get; } = tools;
        public CaptionOverlay Captions { get; } = captions;
        public SlideCaptionTools? CaptionPanel { get; } = panel;
        public Visibility CaptionHost => UiState.Visible(CaptionPanel is not null);
        public WorksCommand ToggleWindow { get; } = toggleWindow;
        public string WindowModeLabel => _windowed ? "全屏" : "窗口";
        public Visibility MediaVisibility => UiState.Visible(_slide?.Objects.Any(item => item.Media is not null) == true);

        internal void UpdateWindowMode(bool windowed) => Set(ref _windowed, windowed, nameof(WindowModeLabel));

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
        private ImmutableArray<int> _thumbnailRoute;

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
            PauseAnimations = new(_show.ToggleAnimationClock, () => _show._interaction.Screen == SlideShowScreen.Slide);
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
        public SlideShowInteraction Tools => _show._interaction;
        public SlideCaptionTools CaptionPanel => _show._captions;
        public CaptionOverlay Captions => _show._captions.Output;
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
            set { if (value is not null) _show.NavigateSlot(value.Slot); }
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
            if (first != _firstThumbnail || visible != _thumbnailRoute)
            {
                _firstThumbnail = first;
                _thumbnailRoute = visible;
                _thumbnails = visible.Skip(first).Take(ThumbnailCount)
                    .Select((index, offset) => new PresenterThumbnail(_show._slides[index].Slide, _show._slides[index].Number,
                        first + offset, Width, Height, Images, VisualAssets)).ToArray();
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

    internal sealed class PresenterThumbnail(Slide slide, int number, int slot, double width, double height,
        RasterImageStore images, IReadOnlyDictionary<Guid, SlideVisualAsset> assets)
    {
        public Slide Slide { get; } = slide;
        public string Label { get; } = $"第 {number} 张";
        public double Width { get; } = width;
        public double Height { get; } = height;
        public RasterImageStore Images { get; } = images;
        public IReadOnlyDictionary<Guid, SlideVisualAsset> VisualAssets { get; } = assets;
        internal int Slot { get; } = slot;
        public override string ToString() => Label;
    }
}
