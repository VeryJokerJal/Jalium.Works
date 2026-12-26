using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

/// <summary>Constant-rate motion JPEG with optional stereo PCM. Times are in milliseconds.</summary>
public sealed record PowerPointVideoOptions(int Width = 1280, int Height = 720, int FramesPerSecond = 24,
    int DefaultSlideMilliseconds = 4000, int ClickDelayMilliseconds = 600, bool UseTimings = true,
    bool IncludeAudio = true, bool UsePostersForMissingMedia = false, Guid? CustomShowId = null,
    bool UseDefaultShow = true, long MaximumBytes = 2_000_000_000);

public sealed record PowerPointVideoSegment(int SlideNumber, Guid SlideId, long StartMilliseconds,
    long ContentMilliseconds, long EndMilliseconds, SlideTransition Transition, bool Rehearsed);

public sealed record PowerPointVideoFrame(int Index, TimeSpan Time, int Segment, double TransitionProgress,
    SlideAnimationFrame Animation, long FirstAudioSample, int AudioSampleCount);

public static partial class PowerPointSdk
{
    /// <summary>Freeze the show route, rehearsal cues and document revision before opening an output file.</summary>
    public static PowerPointVideoPlan PrepareVideo(WorksSession session, PowerPointVideoOptions? options = null,
        long? revision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return new(session.GetSnapshot(revision), options ?? new(), cancellationToken);
    }
}

/// <summary>A random-access, fixed-revision timeline independent of the UI render clock.</summary>
public sealed partial class PowerPointVideoPlan
{
    public const int SampleRate = 48_000;
    private const int MaximumFrames = 1_000_000;
    private readonly DocumentSnapshot _snapshot;
    private readonly PresentationDocument _deck;
    private readonly ImmutableArray<CueSheet> _cues;
    public PowerPointVideoOptions Options { get; }
    public long Revision => _snapshot.Revision;
    public Guid DocumentId => _deck.Id;
    public ImmutableArray<PowerPointVideoSegment> Segments { get; }
    public int FrameCount { get; }
    public TimeSpan ShowDuration => TimeSpan.FromMilliseconds(Segments[^1].EndMilliseconds);
    public TimeSpan EncodedDuration => TimeAt(FrameCount);
    public long SampleCount => SampleAt(FrameCount);

    internal PowerPointVideoPlan(DocumentSnapshot snapshot, PowerPointVideoOptions options, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _snapshot = snapshot;
        _deck = snapshot.Document as PresentationDocument ?? throw new ArgumentException("请使用演示文稿会话。", nameof(snapshot));
        if (options.Width is < 64 or > 3840 || options.Height is < 64 or > 3840 ||
            options.Width * options.Height > 3840 * 2160 || options.FramesPerSecond is < 1 or > 60 ||
            options.DefaultSlideMilliseconds is < 1 or > 3_600_000 || options.ClickDelayMilliseconds is < 0 or > 3_600_000 ||
            options.MaximumBytes is < 1024 or > 2_000_000_000)
            throw new ArgumentOutOfRangeException(nameof(options), "请检查画面尺寸、帧率、放映时间或文件大小上限。");
        Options = options;
        var route = options.CustomShowId ?? (options.UseDefaultShow ? _deck.DefaultCustomShowId : null);
        var navigation = new SlideShowNavigation(_deck.Slides, 0, _deck.CustomShows, route);
        var segments = ImmutableArray.CreateBuilder<PowerPointVideoSegment>(navigation.Visible.Length);
        var cues = ImmutableArray.CreateBuilder<CueSheet>(navigation.Visible.Length);
        var plans = new Dictionary<int, CueSheet>();
        long start = 0;
        foreach (int index in navigation.Visible)
        {
            token.ThrowIfCancellationRequested();
            var slide = _deck.Slides[index];
            if (!plans.TryGetValue(index, out var sheet))
            {
                sheet = CueSheet.Create(_deck, slide, options);
                plans.Add(index, sheet);
            }
            var transition = start == 0 ? new SlideTransition() : slide.Transition ?? new();
            long content = checked(start + (transition.Kind == SlideTransitionKind.Cut ? 0 : transition.DurationMilliseconds));
            long end = checked(content + sheet.Duration);
            if (end > 24 * 60 * 60 * 1000L || (end * options.FramesPerSecond + 999) / 1000 > MaximumFrames)
                throw new InvalidDataException("单次导出最多 24 小时和 1,000,000 帧，请缩短放映路线或降低帧率。");
            segments.Add(new(index + 1, slide.Id, start, content, end, transition, sheet.Rehearsed));
            cues.Add(sheet);
            start = end;
        }
        Segments = segments.MoveToImmutable();
        _cues = cues.MoveToImmutable();
        FrameCount = checked((int)((start * options.FramesPerSecond + 999) / 1000));
    }

    private TimeSpan TimeAt(int index) => TimeSpan.FromTicks((long)index * TimeSpan.TicksPerSecond / Options.FramesPerSecond);
    private long SampleAt(int index) => (long)index * SampleRate / Options.FramesPerSecond;

    public PowerPointVideoFrame GetFrame(int index)
    {
        if ((uint)index >= (uint)FrameCount) throw new ArgumentOutOfRangeException(nameof(index));
        long ms = (long)index * 1000 / Options.FramesPerSecond;
        int current = SegmentAt(ms);
        var slide = Segments[current];
        double progress = ms >= slide.ContentMilliseconds ? 1 :
            ((long)index * 1000 - slide.StartMilliseconds * Options.FramesPerSecond) /
            (double)((slide.ContentMilliseconds - slide.StartMilliseconds) * Options.FramesPerSecond);
        long first = SampleAt(index);
        return new(index, TimeAt(index), current, progress, _cues[current].At(ms - slide.ContentMilliseconds),
            first, checked((int)(SampleAt(index + 1) - first)));
    }

    /// <summary>Seek to the frame visible at the specified instant, including non-divisor frame rates.</summary>
    public PowerPointVideoFrame Seek(TimeSpan time)
    {
        if (time < TimeSpan.Zero || time >= EncodedDuration) throw new ArgumentOutOfRangeException(nameof(time));
        return GetFrame((int)(((time.Ticks + 1) * Options.FramesPerSecond - 1) / TimeSpan.TicksPerSecond));
    }

    private int SegmentAt(long ms)
    {
        int left = 0, right = Segments.Length - 1;
        while (left < right)
        {
            int mid = left + (right - left) / 2;
            if (Segments[mid].EndMilliseconds <= ms) left = mid + 1;
            else right = mid;
        }
        return left;
    }

    private sealed record CueSheet(SlideAnimationPlan Plan, long[] Clicks, ImmutableArray<SlideObjectAnimationCue> Triggers,
        long Duration, bool Rehearsed)
    {
        internal SlideAnimationFrame At(long milliseconds) =>
            Plan.Evaluate(Math.Max(-1, milliseconds), Clicks, objectCues: Triggers.AsSpan());

        internal static CueSheet Create(PresentationDocument deck, Slide slide, PowerPointVideoOptions options)
        {
            var plan = new SlideAnimationPlan(slide, deck.Width, deck.Height);
            if (options.UseTimings && slide.Rehearsal is { } take)
            {
                _ = take.AdvanceDelay(slide.Animations);
                return new(plan, [.. take.AnimationClicks.Select(value => (long)value)], plan.ReadObjectClicks(take.ObjectClicks),
                    take.DurationMilliseconds, true);
            }

            var clicks = new long[plan.ClickCount];
            for (int i = 0; i < clicks.Length; i++)
                clicks[i] = checked(plan.NextClickAt(clicks.AsSpan(0, i)) + options.ClickDelayMilliseconds);
            long completed = plan.CompletionTime(clicks) ?? throw new InvalidDataException("无法确定动画结束时间。");
            long hold = options.UseTimings && slide.Transition?.AdvanceAfterMilliseconds is { } delay
                ? delay : options.DefaultSlideMilliseconds;
            return new(plan, clicks, [], Math.Max(1, checked(completed + hold)), false);
        }
    }
}
