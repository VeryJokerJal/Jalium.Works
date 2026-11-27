using System.Collections.Immutable;

namespace Jalium.Works.Mail;

public sealed partial class CalendarWorkspaceSession
{
    /// <summary>Deletes a locally owned occurrence, remaining occurrences, or the series using a fresh revision.</summary>
    public Task<CalendarSeries> DeleteLocalEventAsync(CalendarOccurrenceKey key, long expectedRevision, CalendarEditScope scope,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(scope)) throw new ArgumentOutOfRangeException(nameof(scope));
        return ChangeAsync(state =>
        {
            var series = Find(state, key.SeriesId, expectedRevision);
            if (series.Organizer is not null) throw new InvalidOperationException("外部组织者的日程由会议邀请更新。");
            if (CalendarExpansion.Resolve(series, key.OriginalDate, TimeZoneInfo.Utc) is null)
                throw new KeyNotFoundException("未找到可删除的日程。");
            var updated = scope switch
            {
                CalendarEditScope.Occurrence => series with { Changes = DeleteOccurrence(series, key.OriginalDate) },
                CalendarEditScope.Following => series with { CancelledFrom = key.OriginalDate },
                _ => series with { IsCancelled = true }
            };
            return Replace(state, series, updated);
        }, cancellationToken);
    }

    private static ImmutableArray<CalendarOccurrenceChange> DeleteOccurrence(CalendarSeries series, DateOnly date) =>
        series.Changes.Where(value => value.OriginalDate != date).Append(new(date, null)).OrderBy(value => value.OriginalDate).ToImmutableArray();
}
