namespace Jalium.Works.PowerPoint;

public sealed record PowerPointVideoPosition(TimeSpan Position, PowerPointVideoFrame Frame, long AudioSampleFrame,
    bool Playing, bool Ended);

/// <summary>A monotonic presentation transport. Frame and PCM positions are sampled from the same timestamp.</summary>
public sealed class PowerPointVideoClock
{
    private readonly PowerPointVideoPlan _plan;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private TimeSpan _origin;
    private long? _started;

    public PowerPointVideoClock(PowerPointVideoPlan plan, TimeProvider? timeProvider = null)
    {
        _plan = plan ?? throw new ArgumentNullException(nameof(plan));
        _time = timeProvider ?? TimeProvider.System;
    }

    public void Play()
    {
        lock (_gate)
        {
            if (_started.HasValue && Now() < _plan.EncodedDuration) return;
            if (_origin == _plan.EncodedDuration) _origin = TimeSpan.Zero;
            _started = _time.GetTimestamp();
        }
    }

    public void Pause()
    {
        lock (_gate)
        {
            _origin = Now();
            _started = null;
        }
    }

    public void Seek(TimeSpan position)
    {
        if (position < TimeSpan.Zero || position > _plan.EncodedDuration)
            throw new ArgumentOutOfRangeException(nameof(position));
        lock (_gate)
        {
            _origin = position;
            if (position == _plan.EncodedDuration) _started = null;
            else if (_started.HasValue) _started = _time.GetTimestamp();
        }
    }

    public PowerPointVideoPosition Sample()
    {
        TimeSpan position;
        bool playing;
        lock (_gate)
        {
            position = Now();
            playing = _started.HasValue;
        }
        bool ended = position == _plan.EncodedDuration;
        var frame = ended ? _plan.GetFrame(_plan.FrameCount - 1) : _plan.Seek(position);
        long sample = ended ? _plan.SampleCount :
            ((position.Ticks + 1) * PowerPointVideoPlan.SampleRate - 1) / TimeSpan.TicksPerSecond;
        return new(position, frame, sample, playing, ended);
    }

    private TimeSpan Now()
    {
        if (_started is not { } start) return _origin;
        var elapsed = _time.GetElapsedTime(start, _time.GetTimestamp());
        if (elapsed >= _plan.EncodedDuration - _origin)
        {
            _started = null;
            return _origin = _plan.EncodedDuration;
        }
        return _origin + elapsed;
    }
}
