using System.Collections.Immutable;

namespace Jalium.Works.Mail;

internal sealed record CalendarInboxEntry(CalendarOccurrenceKey Key, DateTimeOffset Due);

public sealed partial class CalendarWorkspaceSession
{
    private const int MaximumInboxEntries = 2_048;

    /// <summary>Atomically makes due reminders available for display after a restart. Claims are shared with ClaimDueRemindersAsync.</summary>
    public Task<ImmutableArray<CalendarReminder>> RefreshReminderInboxAsync(DateTimeOffset after, DateTimeOffset through,
        string viewerZone, CancellationToken cancellationToken = default)
    {
        var zone = CalendarClock.Zone(viewerZone);
        return ChangeAsync(state =>
        {
            var (claimed, due) = ClaimReminders(state, after, through, cancellationToken);
            var recent = state.Inbox.Where(item => item.Due > through.AddDays(-31));
            var entries = recent.Concat(due.Select(value => new CalendarInboxEntry(value.Occurrence.Key, value.Due)))
                .OrderByDescending(value => value.Due).ThenBy(value => value.Key.SeriesId).ThenBy(value => value.Key.OriginalDate)
                .Take(MaximumInboxEntries);
            var series = claimed.Events.ToDictionary(value => value.Id);
            var inbox = ImmutableArray.CreateBuilder<CalendarInboxEntry>();
            var visible = ImmutableArray.CreateBuilder<CalendarReminder>();
            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!series.TryGetValue(entry.Key.SeriesId, out var item) || CalendarExpansion.Resolve(item, entry.Key.OriginalDate, zone) is not { } current ||
                    current.Occurrence.ReminderMinutes is not { } minutes || current.Occurrence.Timing.Start.Instant.AddMinutes(-minutes) != entry.Due)
                    continue;
                inbox.Add(entry);
                if (entry.Due <= through) visible.Add(new(current.Occurrence, entry.Due));
            }
            var retained = inbox.ToImmutable();
            if (!claimed.Inbox.SequenceEqual(retained)) claimed = claimed with { Inbox = retained };
            return (claimed, visible.ToImmutable());
        }, cancellationToken);
    }

    /// <summary>Removes the pending reminder and retains the original occurrence claim for deduplication.</summary>
    public Task<bool> DismissReminderAsync(CalendarOccurrenceKey occurrence, CancellationToken cancellationToken = default) =>
        ChangeAsync(state =>
        {
            var entry = state.Inbox.FirstOrDefault(value => value.Key == occurrence);
            return entry is null ? (state, false) : (state with { Inbox = state.Inbox.Remove(entry) }, true);
        }, cancellationToken);

    private static void ValidateInbox(CalendarStoreState state)
    {
        if (state.Inbox.IsDefault || state.Inbox.Length > MaximumInboxEntries || state.Schema == 1 && !state.Inbox.IsEmpty)
            throw new InvalidDataException("日历提醒索引无效。");
        if (state.Inbox.IsEmpty) return;
        var claims = state.Claims.ToHashSet();
        var keys = new HashSet<CalendarOccurrenceKey>();
        if (state.Inbox.Any(item => item is null || item.Key.SeriesId == Guid.Empty || !claims.Contains(item.Key) ||
            !keys.Add(item.Key) || item.Due.Offset != TimeSpan.Zero))
            throw new InvalidDataException("日历提醒包含无效或重复记录。");
    }

    private static CalendarEventContext? ResolveEvent(CalendarStoreState state, CalendarOccurrenceKey key, TimeZoneInfo zone)
    {
        var series = state.Events.FirstOrDefault(value => value.Id == key.SeriesId);
        return series is null ? null : CalendarExpansion.Resolve(series, key.OriginalDate, zone);
    }
}
