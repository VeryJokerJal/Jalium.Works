using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

// The queue gate serializes selection and recorded dispatches.
internal sealed class ConversionScheduling
{
    private static readonly TimeSpan AgingInterval = TimeSpan.FromSeconds(15);
    private readonly Dictionary<Guid, long> _tenantTurns = [];
    private readonly Dictionary<(Guid TenantId, Guid SubjectId), long> _subjectTurns = [];
    private long _turn;

    internal (JobRecord? Job, DateTimeOffset? NextAttemptAt) Select(IEnumerable<JobRecord> jobs, DateTimeOffset now)
    {
        var active = new HashSet<(Guid TenantId, Guid SubjectId)>();
        var ready = new Dictionary<Guid, (JobRecord Job, (int Priority, long SubjectTurn, DateTimeOffset QueuedAt, Guid Id) Order)>();
        DateTimeOffset? nextAttemptAt = null;
        foreach (var job in jobs)
        {
            var status = job.Status;
            if (!IsActive(status.State)) continue;
            var owner = (job.TenantId, job.SubjectId);
            Observe(owner, active);
            if (status.State != WorksJobState.Queued) continue;

            if (status.NextAttemptAt is { } due && due > now)
            {
                if (nextAttemptAt is not { } next || due < next) nextAttemptAt = due;
                continue;
            }

            var candidate = (-EffectivePriority(status, now), _subjectTurns[owner], status.UpdatedAt, status.Id);
            if (!ready.TryGetValue(job.TenantId, out var current) || candidate.CompareTo(current.Order) < 0)
                ready[job.TenantId] = (job, candidate);
        }
        Prune(active);

        JobRecord? selected = null;
        (int Priority, long TenantTurn, DateTimeOffset QueuedAt, Guid Id) order = default;
        foreach (var (tenant, choice) in ready)
        {
            var candidate = (choice.Order.Priority, _tenantTurns[tenant], choice.Order.QueuedAt, choice.Order.Id);
            if (selected is null || candidate.CompareTo(order) < 0)
            {
                selected = choice.Job;
                order = candidate;
            }
        }
        return (selected, nextAttemptAt);
    }

    internal void RecordDispatch(JobRecord job, IEnumerable<JobRecord> jobs)
    {
        var active = new HashSet<(Guid TenantId, Guid SubjectId)>();
        foreach (var entry in jobs)
            if (IsActive(entry.Status.State))
                Observe((entry.TenantId, entry.SubjectId), active);

        var owner = (job.TenantId, job.SubjectId);
        Observe(owner, active);
        long turn = ++_turn;
        _tenantTurns[job.TenantId] = turn;
        _subjectTurns[owner] = turn;
        Prune(active);
    }

    private void Observe((Guid TenantId, Guid SubjectId) owner, HashSet<(Guid TenantId, Guid SubjectId)> active)
    {
        active.Add(owner);
        // Fresh participants join the current tail, preventing arrivals from jumping a waiting owner indefinitely.
        _tenantTurns.TryAdd(owner.TenantId, _turn);
        _subjectTurns.TryAdd(owner, _turn);
    }

    private void Prune(HashSet<(Guid TenantId, Guid SubjectId)> active)
    {
        foreach (var owner in _subjectTurns.Keys.Where(owner => !active.Contains(owner)).ToArray())
            _subjectTurns.Remove(owner);
        var tenants = active.Select(owner => owner.TenantId).ToHashSet();
        foreach (var tenant in _tenantTurns.Keys.Where(tenant => !tenants.Contains(tenant)).ToArray())
            _tenantTurns.Remove(tenant);
    }

    private static int EffectivePriority(WorksJob status, DateTimeOffset now)
    {
        var readySince = status.NextAttemptAt is { } due && due > status.UpdatedAt ? due : status.UpdatedAt;
        long waitIntervals = now > readySince ? (now - readySince).Ticks / AgingInterval.Ticks : 0;
        return (int)Math.Clamp((int)status.Priority + waitIntervals, (int)WorksJobPriority.Low, (int)WorksJobPriority.High);
    }

    private static bool IsActive(WorksJobState state) =>
        state is WorksJobState.Queued or WorksJobState.Running or WorksJobState.CancelRequested;
}
