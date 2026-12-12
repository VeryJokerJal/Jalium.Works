using System.Diagnostics.CodeAnalysis;

namespace Jalium.Works.Output;

/// <summary>Limits for retained rendering data. A zero limit disables retention without disabling rendering.</summary>
public readonly record struct RenderCacheBudget
{
    public RenderCacheBudget(int maximumEntries, long maximumBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximumEntries);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumBytes);
        MaximumEntries = maximumEntries;
        MaximumBytes = maximumBytes;
    }

    public int MaximumEntries { get; }
    public long MaximumBytes { get; }
    public bool Enabled => MaximumEntries != 0 && MaximumBytes != 0;
    public static RenderCacheBudget Disabled => default;
}

/// <summary>Point-in-time occupancy and cumulative activity since the cache was created.
/// Bytes cover retained payloads, excluding active frames, native driver allocations and process overhead.</summary>
public readonly record struct RenderCacheStatistics(
    RenderCacheBudget Budget, int RetainedEntries, long EstimatedRetainedBytes, long PeakRetainedBytes,
    long Hits, long Misses, long EntryLimitEvictions, long ByteLimitEvictions, long ContentInvalidations,
    long ClearedEntries, long OversizedEntries, long DisabledEntries)
{
    /// <summary>Fraction of completed lookups satisfied from this cache, or zero before the first lookup.</summary>
    public double HitRate => Hits + Misses == 0 ? 0 : (double)Hits / (Hits + Misses);
    public long Evictions => EntryLimitEvictions + ByteLimitEvictions;
}

// The owner serializes access so several caches can be inspected or trimmed as a unit.
internal sealed class RenderCache<TKey, TValue>(RenderCacheBudget budget, Action<TValue>? release = null,
    IEqualityComparer<TKey>? comparer = null) where TKey : notnull
{
    private readonly record struct Entry(TKey Key, TValue Value, long Bytes);
    private readonly Dictionary<TKey, LinkedListNode<Entry>> _index = new(comparer);
    private readonly LinkedList<Entry> _recent = [];
    private long _bytes, _peak, _hits, _misses, _byCount, _byBytes, _invalid, _cleared, _oversized, _disabled;

    internal RenderCacheStatistics Statistics => new(budget, _index.Count, _bytes, _peak, _hits, _misses,
        _byCount, _byBytes, _invalid, _cleared, _oversized, _disabled);

    // A speculative graphics probe must not count as reuse if rendering falls back to another backend.
    internal bool TryGet(TKey key, [MaybeNullWhen(false)] out TValue value, Func<TValue, bool>? accepts = null, bool peek = false)
    {
        if (_index.TryGetValue(key, out var node) && (accepts is null || accepts(node.Value.Value)))
        {
            if (!peek)
            {
                _hits++;
                _recent.Remove(node);
                _recent.AddFirst(node);
            }
            value = node.Value.Value;
            return true;
        }
        if (!peek) _misses++;
        value = default;
        return false;
    }

    internal bool Store(TKey key, TValue value, long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        if (_index.TryGetValue(key, out var previous))
        {
            Remove(previous);
            _invalid++;
        }
        if (!budget.Enabled) { _disabled++; return false; }
        if (bytes > budget.MaximumBytes) { _oversized++; return false; }
        Trim(1, bytes);
        _index.Add(key, _recent.AddFirst(new Entry(key, value, bytes)));
        _bytes += bytes;
        _peak = Math.Max(_peak, _bytes);
        return true;
    }

    internal void Configure(RenderCacheBudget limits)
    {
        budget = limits;
        Trim(0, 0);
    }

    internal void InvalidateWhere(Func<TValue, bool> invalidate)
    {
        for (var node = _recent.Last; node is not null;)
        {
            var previous = node.Previous;
            if (invalidate(node.Value.Value))
            {
                Remove(node);
                _invalid++;
            }
            node = previous;
        }
    }

    internal void Clear()
    {
        _cleared += _index.Count;
        if (release is not null)
            foreach (var entry in _recent) release(entry.Value);
        _recent.Clear();
        _index.Clear();
        _index.TrimExcess();
        _bytes = 0;
    }

    private void Trim(int additionalEntries, long additionalBytes)
    {
        while (_recent.Last is { } last)
        {
            if (_index.Count > budget.MaximumEntries - additionalEntries) _byCount++;
            else if (!budget.Enabled || _bytes > budget.MaximumBytes - additionalBytes) _byBytes++;
            else break;
            Remove(last);
        }
    }

    private void Remove(LinkedListNode<Entry> node)
    {
        _index.Remove(node.Value.Key);
        _recent.Remove(node);
        _bytes -= node.Value.Bytes;
        release?.Invoke(node.Value.Value);
    }
}
