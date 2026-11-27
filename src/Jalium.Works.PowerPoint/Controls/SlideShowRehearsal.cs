using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

internal sealed partial class SlideShowSession
{
    private readonly Func<ImmutableArray<SlideRehearsalUpdate>, string?>? _rehearsalCommit;
    private readonly Dictionary<Guid, SlideRehearsal> _takes = [];
    private bool _capturingTake;
    private bool Rehearsing => _rehearsalCommit is not null;

    private void StartTake()
    {
        if (!Rehearsing || _closed) return;
        _capturingTake = true;
        _presenterModel?.RehearsalNotice("");
        _playbackClock.Start();
        ReplayAnimations();
        _presenterModel?.RefreshRehearsal();
    }

    private bool FinishTake()
    {
        if (!_capturingTake) return true;
        if (!TryReadTake(_playbackClock.ElapsedMilliseconds, out var take)) return false;
        _takes[Current.Slide.Id] = take;
        _capturingTake = false;
        _playbackClock.Start();
        UpdatePlayback(_playbackClock.ElapsedMilliseconds);
        _presenterModel?.RefreshRehearsal();
        return true;
    }

    private bool TryReadTake(long now, out SlideRehearsal take)
    {
        try
        {
            if (_timeline.IsAnimating(now))
                throw new InvalidDataException("请等待进入本页的切换完成。");
            take = _timeline.CaptureRehearsal(now);
            _presenterModel?.RehearsalNotice("");
            return true;
        }
        catch (InvalidDataException error)
        {
            _presenterModel?.RehearsalNotice(error.Message);
            take = null!;
            return false;
        }
    }

    private void MoveWithTake(long now, Func<bool> move)
    {
        SlideRehearsal? take = null;
        var previous = Current.Slide.Id;
        if (_capturingTake && !TryReadTake(now, out take)) return;
        if (!move()) return;
        if (take is not null)
        {
            _takes[previous] = take;
            _playbackClock.Start();
        }
        ChangeSlide(now);
    }

    private void PauseTake()
    {
        if (!_capturingTake) return;
        ToggleAnimationClock();
        _presenterModel?.RefreshRehearsal();
    }

    private void DiscardTake()
    {
        if (!_capturingTake) return;
        _capturingTake = false;
        _playbackClock.Start();
        _presenterModel?.RehearsalNotice("");
        ReplayAnimations();
        _presenterModel?.RefreshRehearsal();
    }

    private void SaveTakes()
    {
        if (_rehearsalCommit is null || !FinishTake() || _takes.Count == 0) return;
        var updates = _slides.Where(item => _takes.ContainsKey(item.Slide.Id))
            .Select(item => new SlideRehearsalUpdate(item.Slide.Id, _takes[item.Slide.Id])).ToImmutableArray();
        if (_rehearsalCommit(updates) is { } error)
        {
            _presenterModel?.RehearsalNotice(error);
            return;
        }
        Dispose();
    }
}
