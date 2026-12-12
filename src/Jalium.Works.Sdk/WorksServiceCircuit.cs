namespace Jalium.Works.Sdk;

public enum WorksCircuitState { Ready, CoolingDown, ProbeReady, Probing, Paused }

/// <summary>A local observation. No request, credentials, document identity or exception is retained.</summary>
public readonly record struct WorksCircuitSnapshot(WorksCircuitState State, int ConsecutiveFailures, TimeSpan RetryAfter)
{
    public bool CanAttempt => State is WorksCircuitState.Ready or WorksCircuitState.ProbeReady;
}

/// <summary>
/// One circuit per independent service operation and account. A call is executed at most once.
/// The caller decides whether the operation is safe to repeat. A failed probe extends the delay.
/// </summary>
public sealed class WorksServiceCircuit
{
    private readonly object _gate = new();
    private readonly TimeProvider _time;
    private readonly TimeSpan _initial, _maximum;
    private readonly int? _retryLimit;
    private long _epoch, _changedAt;
    private int _failures;
    private bool _probing, _paused, _probeRequired;
    private TimeSpan _delay;

    /// <param name="retryLimit">Number of recovery attempts before manual resumption. Null permits a probe after each cooldown.</param>
    /// <param name="initialDelay">Delay after the first transient failure.</param>
    /// <param name="maximumDelay">Upper bound for the exponentially increasing delay.</param>
    /// <param name="timeProvider">Clock for measuring elapsed time.</param>
    public WorksServiceCircuit(int? retryLimit = 3, TimeSpan? initialDelay = null, TimeSpan? maximumDelay = null,
        TimeProvider? timeProvider = null)
    {
        if (retryLimit is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(retryLimit));
        _initial = initialDelay ?? TimeSpan.FromSeconds(4);
        _maximum = maximumDelay ?? TimeSpan.FromMinutes(1);
        if (_initial <= TimeSpan.Zero || _initial > TimeSpan.FromHours(1)) throw new ArgumentOutOfRangeException(nameof(initialDelay));
        if (_maximum < _initial || _maximum > TimeSpan.FromHours(1)) throw new ArgumentOutOfRangeException(nameof(maximumDelay));
        _retryLimit = retryLimit;
        _time = timeProvider ?? TimeProvider.System;
    }

    public WorksCircuitSnapshot Snapshot
    {
        get { lock (_gate) return Inspect(); }
    }

    /// <summary>Stop future operations, including recovery probes. Does not cancel work that is already running.</summary>
    public void Pause()
    {
        lock (_gate)
        {
            _epoch++;
            _paused = true;
            _probing = false;
        }
    }

    /// <summary>Allow a single immediate probe from a paused circuit. Only a successful call restores normal operation.</summary>
    public void Resume()
    {
        lock (_gate)
        {
            if (!_paused) return;
            _paused = false;
            _failures = 0;
            _delay = TimeSpan.Zero;
            _probeRequired = true;
        }
    }

    private WorksCircuitSnapshot Inspect()
    {
        if (_paused) return new(WorksCircuitState.Paused, _failures, TimeSpan.Zero);
        if (_probing) return new(WorksCircuitState.Probing, _failures, TimeSpan.Zero);
        if (!_probeRequired) return new(WorksCircuitState.Ready, 0, TimeSpan.Zero);
        var remaining = _delay == TimeSpan.Zero ? TimeSpan.Zero : _delay - _time.GetElapsedTime(_changedAt);
        return remaining > TimeSpan.Zero
            ? new(WorksCircuitState.CoolingDown, _failures, remaining)
            : new(WorksCircuitState.ProbeReady, _failures, TimeSpan.Zero);
    }

    public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken = default)
        => ExecuteAsync(action, IsTransient, cancellationToken);

    internal static bool IsTransient(Exception error) => error switch
    {
        WorksSdkException ex => ex.Diagnostic.Retryable && ex.Diagnostic.Code != "SERVICE_COOLDOWN",
        HttpRequestException ex => ex.StatusCode is not { } status || status is System.Net.HttpStatusCode.RequestTimeout
            or System.Net.HttpStatusCode.TooManyRequests || (int)status >= 500,
        TimeoutException or OperationCanceledException => true,
        _ => false
    };

    internal async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> action, Func<Exception, bool> transient,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(action);
        token.ThrowIfCancellationRequested();
        long epoch;
        lock (_gate)
        {
            var state = Inspect();
            if (state.State == WorksCircuitState.Paused)
                throw WorksSdk.Error("SERVICE_PAUSED", "service", "此操作已暂停。", "请手动恢复后再试。");
            if (!state.CanAttempt)
                throw WorksSdk.Error("SERVICE_COOLDOWN", "service", "正在等待服务恢复。", "稍后重试此操作。", retryable: true);
            _probing = state.State == WorksCircuitState.ProbeReady;
            epoch = _epoch;
        }

        try
        {
            T result = await action(token).ConfigureAwait(false);
            lock (_gate)
            {
                if (epoch == _epoch && _probing)
                {
                    _epoch++;
                    _failures = 0;
                    _probeRequired = _probing = false;
                    _delay = TimeSpan.Zero;
                }
            }
            return result;
        }
        catch (Exception error)
        {
            lock (_gate)
            {
                // A completion from before a failure or manual pause cannot undo a newer decision.
                if (epoch == _epoch)
                {
                    _probing = false;
                    if (!token.IsCancellationRequested && transient(error))
                    {
                        _epoch++;
                        _probeRequired = true;
                        _failures = Math.Min(_failures + 1, int.MaxValue - 1);
                        _changedAt = _time.GetTimestamp();
                        _delay = _failures == 1 ? _initial : TimeSpan.FromTicks(Math.Min(_maximum.Ticks, _delay.Ticks * 2));
                        _paused = _retryLimit is int limit && _failures > limit;
                    }
                }
            }
            throw;
        }
    }
}
