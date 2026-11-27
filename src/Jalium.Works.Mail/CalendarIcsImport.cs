using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace Jalium.Works.Mail;

internal sealed record CalendarImportMark(Guid CalendarId, string Uid, int Sequence, DateTimeOffset? Stamp, string Digest);

public sealed partial class CalendarWorkspaceSession
{
    /// <summary>Imports an offline ICS transaction into the selected calendar. Floating times use the supplied zone.</summary>
    public async Task<CalendarImportResult> ImportIcsAsync(Stream source, Guid calendarId, string floatingZone = "UTC",
        CancellationToken cancellationToken = default)
    {
        var document = await CalendarIcsReader.ReadAsync(source, floatingZone, cancellationToken).ConfigureAwait(false);
        return await ChangeAsync(state => Import(state, calendarId, document), cancellationToken).ConfigureAwait(false);
    }

    private static (CalendarStoreState, CalendarImportResult) Import(CalendarStoreState state, Guid calendarId, CalendarIcs document)
    {
        RequireCalendar(state, calendarId);
        var selected = ImmutableArray.CreateBuilder<Guid>();
        int ignored = 0;
        if (document.Method is "REQUEST" or "REPLY" or "CANCEL")
        {
            foreach (var item in document.Items)
            {
                if (item.RecurrenceId is not null || !item.Excluded.IsEmpty)
                    throw new InvalidDataException("当前支持系列级会议邀请。带实例更新的日历可作为普通 ICS 事件导入。");
                CalendarInvitationMethod method = document.Method switch
                {
                    "REQUEST" => CalendarInvitationMethod.Request, "REPLY" => CalendarInvitationMethod.Reply, _ => CalendarInvitationMethod.Cancel
                };
                if (item.Organizer is not { } organizer || item.Stamp is not { } stamp ||
                    method == CalendarInvitationMethod.Reply && item.Participants.Length != 1)
                    throw new InvalidDataException("ICS 邀请需要组织者、版本时间和匹配的回复人。");
                var invitation = new CalendarInvitation(method, item.Uid, organizer, item.Sequence, stamp,
                    method == CalendarInvitationMethod.Request ? item.Schedule : null,
                    method == CalendarInvitationMethod.Request ? item.Participants : [],
                    method == CalendarInvitationMethod.Reply ? item.Participants[0] : null);
                ValidateInvitation(invitation);
                var (next, result) = ApplyInvitation(state, calendarId, invitation);
                state = next;
                if (result.SeriesId is { } id) selected.Add(id);
                if (result.Disposition != CalendarInvitationDisposition.Applied) ignored++;
            }
        }
        else
        {
            foreach (var group in document.Items.GroupBy(item => item.Uid, StringComparer.Ordinal))
            {
                if (!ValidUid(group.Key)) throw new InvalidDataException("ICS 事件的 UID 无效。");
                var existing = state.Events.FirstOrDefault(value => value.CalendarId == calendarId && value.Uid == group.Key);
                if (state.Versions.Any(value => value.CalendarId == calendarId && value.Uid == group.Key))
                {
                    // Organizer-owned scheduling records only change through their versioned invitation path.
                    if (existing is not null) selected.Add(existing.Id);
                    ignored += group.Count();
                    continue;
                }
                var roots = group.Where(item => item.RecurrenceId is null).Take(2).ToArray();
                if (roots.Length > 1 || roots.Length == 0 && existing is null) throw new InvalidDataException("ICS 缺少唯一的重复主事件。");
                var root = roots.FirstOrDefault();
                var source = group.OrderBy(item => item.RecurrenceId?.Time.Local).ToArray();
                var latest = source.MaxBy(item => (item.Sequence, item.Stamp));
                string digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(source, CalendarStoreJson.Default.CalendarIcsGroup)));
                var mark = new CalendarImportMark(calendarId, group.Key, latest!.Sequence, latest.Stamp, digest);
                var priorSource = state.Imports.FirstOrDefault(value => value.CalendarId == calendarId && value.Uid == group.Key);
                if (existing is not null && priorSource is not null && (mark.Digest == priorSource.Digest || mark.Sequence < priorSource.Sequence ||
                    mark.Sequence == priorSource.Sequence && mark.Stamp is { } stamp && priorSource.Stamp is { } priorStamp && stamp < priorStamp))
                {
                    selected.Add(existing.Id);
                    ignored += source.Length;
                    continue;
                }
                var timing = root?.Schedule?.Timing ?? existing?.Segments[0].Schedule.Timing;
                if (timing is null) throw new InvalidDataException("ICS 事件缺少开始时间。");
                if (root is { Schedule: null, Cancelled: false }) throw new InvalidDataException("ICS 主事件缺少开始时间。");
                var saved = existing ?? NewSeries(calendarId, group.Key, root!.Schedule!, root.Organizer, root.Participants);
                var parts = root?.Schedule is { } master ? new List<CalendarSegment> { For(master) } : saved.Segments.ToList();
                var changes = saved.Changes.ToDictionary(value => value.OriginalDate);
                if (root is not null)
                    foreach (var date in root.Excluded.Select(value => value.IdentityDate(timing))) changes[date] = new(date, null);
                var overrides = new HashSet<DateOnly>();
                foreach (var item in group.Where(item => item.RecurrenceId is not null))
                {
                    var date = item.RecurrenceId!.Value.IdentityDate(timing);
                    if (!overrides.Add(date)) throw new InvalidDataException("ICS 的同一实例包含多个例外。");
                    if (item.Future)
                    {
                        if (item.Cancelled || item.Schedule is not { } branch || CalendarClock.Day(branch.Timing.Start.Local) != date)
                            throw new InvalidDataException("此后事件分支需要在实例原定日期开始的新安排。");
                        parts.RemoveAll(value => value.FromDate == date);
                        parts.Add(For(branch));
                    }
                    else if (item.Cancelled) changes[date] = new(date, null);
                    else if (item.Schedule is not { Recurrence: null } replacement) throw new InvalidDataException("单次例外需要一个明确的安排。");
                    else if (!changes.TryGetValue(date, out var prior) || prior.Replacement is not null) changes[date] = new(date, replacement);
                }
                var updated = saved with
                {
                    Segments = parts.OrderBy(value => value.FromDate).ToImmutableArray(),
                    Changes = changes.Values.OrderBy(value => value.OriginalDate).ToImmutableArray(),
                    Organizer = root?.Organizer ?? saved.Organizer, Participants = root?.Participants ?? saved.Participants,
                    IsCancelled = root?.Cancelled ?? saved.IsCancelled
                };
                if (existing is null) state = state with { Events = state.Events.Add(updated) };
                else if (Same(existing, updated)) ignored += group.Count();
                else (state, updated) = Replace(state, existing, updated);
                state = state with { Imports = priorSource is null ? state.Imports.Add(mark) : state.Imports.Replace(priorSource, mark) };
                selected.Add(updated.Id);
            }
        }
        return (state, new(selected.Distinct().ToImmutableArray(), ignored, document.Notices));
    }

    private static bool Same(CalendarSeries left, CalendarSeries right) => left.IsCancelled == right.IsCancelled && left.Organizer == right.Organizer &&
        Normalize(left.Participants).SequenceEqual(Normalize(right.Participants)) && left.Segments.Length == right.Segments.Length &&
        left.Segments.Zip(right.Segments).All(pair => pair.First.FromDate == pair.Second.FromDate && SameSchedule(pair.First.Schedule, pair.Second.Schedule)) &&
        left.Changes.Length == right.Changes.Length && left.Changes.Zip(right.Changes).All(pair =>
            pair.First.OriginalDate == pair.Second.OriginalDate && SameSchedule(pair.First.Replacement, pair.Second.Replacement));

    private static bool SameSchedule(CalendarSchedule? left, CalendarSchedule? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null || left with { Recurrence = null } != right with { Recurrence = null }) return false;
        var first = left.Recurrence;
        var second = right.Recurrence;
        return first == second || first is not null && second is not null &&
            first with { Weekdays = default, Months = default } == second with { Weekdays = default, Months = default } &&
            Normalize(first.Weekdays).SequenceEqual(Normalize(second.Weekdays)) && Normalize(first.Months).SequenceEqual(Normalize(second.Months));
    }

    private static ImmutableArray<T> Normalize<T>(ImmutableArray<T> array) => array.IsDefault ? [] : array;
}
