using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jalium.Works.Mail;

public static partial class CalendarSdk
{
    public const string ThemeUri = "/Jalium.Works.Mail;component/Themes/Calendar.jalxaml";
    public static readonly Guid LocalCalendarId = new("43a68822-684f-43e5-8229-499b4d48bd69");

    public static async Task<CalendarWorkspaceSession> OpenAsync(string storagePath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storagePath);
        if (!Path.IsPathFullyQualified(storagePath)) throw new ArgumentException("本地日历需要绝对目录路径。", nameof(storagePath));
        var session = new CalendarWorkspaceSession(Path.GetFullPath(storagePath));
        await session.SnapshotAsync(cancellationToken).ConfigureAwait(false);
        return session;
    }
}

/// <summary>A revisioned local calendar with a cross-process transaction lock beside its manifest.</summary>
public sealed partial class CalendarWorkspaceSession
{
    private const int MaximumStoreBytes = 16 * 1024 * 1024;
    private const int MaximumEvents = 1000;
    private const int MaximumVersions = 2000;
    private const int MaximumClaims = 100_000;
    private static readonly CalendarStoreState Empty = new(2, 0, [new(CalendarSdk.LocalCalendarId, "本地日历")], [], [], [])
    {
        Inbox = [], Imports = []
    };
    private readonly string _path, _lock;

    internal CalendarWorkspaceSession(string path)
    {
        StoragePath = path;
        Directory.CreateDirectory(path);
        _path = Path.Combine(path, "calendar.json");
        _lock = Path.Combine(path, "calendar.lock");
    }

    public string StoragePath { get; }

    public async Task<CalendarSnapshot> SnapshotAsync(CancellationToken cancellationToken = default)
    {
        var state = await LoadAsync(cancellationToken).ConfigureAwait(false);
        return new(state.Revision, state.Calendars, state.Events);
    }

    public async Task<ImmutableArray<CalendarOccurrence>> GetOccurrencesAsync(CalendarViewRange range, string viewerZone,
        IEnumerable<Guid>? calendarIds = null, CancellationToken cancellationToken = default)
    {
        var state = await LoadAsync(cancellationToken).ConfigureAwait(false);
        var selected = calendarIds?.ToHashSet();
        return CalendarExpansion.Expand(state.Events.Where(value => selected is null || selected.Contains(value.CalendarId)),
            range, viewerZone, cancellationToken);
    }

    public async Task<CalendarEventContext?> GetEventAsync(CalendarOccurrenceKey key, string viewerZone,
        CancellationToken cancellationToken = default)
    {
        var zone = CalendarClock.Zone(viewerZone);
        var state = await LoadAsync(cancellationToken).ConfigureAwait(false);
        return ResolveEvent(state, key, zone);
    }

    public Task<CalendarDefinition> CreateCalendarAsync(string name, string color = "#226349", CancellationToken cancellationToken = default)
    {
        var calendar = new CalendarDefinition(Guid.NewGuid(), name, color);
        ValidateCalendar(calendar);
        return ChangeAsync(state =>
        {
            if (state.Calendars.Length >= 32) throw new InvalidDataException("本地日历已达到 32 个的上限。");
            return (state with { Calendars = state.Calendars.Add(calendar) }, calendar);
        }, cancellationToken);
    }

    public Task<CalendarSeries> CreateEventAsync(Guid calendarId, CalendarSchedule schedule, CancellationToken cancellationToken = default)
    {
        CalendarValidation.Schedule(schedule);
        return ChangeAsync(state =>
        {
            RequireCalendar(state, calendarId);
            var series = NewSeries(calendarId, $"{Guid.NewGuid():N}@jalium.invalid", schedule);
            return (state with { Events = state.Events.Add(series) }, series);
        }, cancellationToken);
    }

    public Task<CalendarSeries> UpdateSeriesAsync(Guid seriesId, long expectedRevision, CalendarSchedule schedule,
        CancellationToken cancellationToken = default)
    {
        CalendarValidation.Schedule(schedule);
        return ChangeAsync(state =>
        {
            var existing = FindEditable(state, seriesId, expectedRevision);
            var updated = existing with { Segments = [For(schedule)] };
            return Replace(state, existing, updated);
        }, cancellationToken);
    }

    /// <summary>Updates only one scheduled identity. Null persists a deletion tombstone.</summary>
    public Task<CalendarSeries> SetOccurrenceAsync(CalendarOccurrenceKey key, long expectedRevision, CalendarSchedule? replacement,
        CancellationToken cancellationToken = default)
    {
        if (replacement is not null)
        {
            CalendarValidation.Schedule(replacement);
            if (replacement.Recurrence is not null) throw new ArgumentException("单次例外不能包含重复规则。", nameof(replacement));
        }
        return ChangeAsync(state =>
        {
            var existing = FindEditable(state, key.SeriesId, expectedRevision);
            if (!CalendarExpansion.Contains(existing, key.OriginalDate) && !existing.Changes.Any(change => change.OriginalDate == key.OriginalDate))
                throw new KeyNotFoundException("未找到此重复实例。");
            var changes = existing.Changes.Where(change => change.OriginalDate != key.OriginalDate).Append(new(key.OriginalDate, replacement))
                .OrderBy(change => change.OriginalDate).ToImmutableArray();
            return Replace(state, existing, existing with { Changes = changes });
        }, cancellationToken);
    }

    /// <summary>Replaces a series from a scheduled local date forward while retaining its earlier segments and exceptions.</summary>
    public Task<CalendarSeries> SplitFutureAsync(CalendarOccurrenceKey key, long expectedRevision, CalendarSchedule future,
        CancellationToken cancellationToken = default)
    {
        CalendarValidation.Schedule(future);
        if (CalendarClock.Day(future.Timing.Start.Local) != key.OriginalDate)
            throw new ArgumentException("新分支须从所选实例的原定日期开始。", nameof(future));
        return ChangeAsync(state =>
        {
            var existing = FindEditable(state, key.SeriesId, expectedRevision);
            if (!CalendarExpansion.Contains(existing, key.OriginalDate)) throw new KeyNotFoundException("未找到此重复分支的起始实例。");
            var segments = existing.Segments.Where(value => value.FromDate < key.OriginalDate).Append(For(future)).ToImmutableArray();
            return Replace(state, existing, existing with { Segments = segments });
        }, cancellationToken);
    }

    public Task<CalendarInvitationResult> ApplyInvitationAsync(Guid calendarId, CalendarInvitation invitation,
        CancellationToken cancellationToken = default)
    {
        ValidateInvitation(invitation);
        return ChangeAsync(state => ApplyInvitation(state, calendarId, invitation), cancellationToken);
    }

    /// <summary>Claims due local reminders atomically. A second claim for the same occurrence will return no duplicate.</summary>
    public Task<ImmutableArray<CalendarReminder>> ClaimDueRemindersAsync(DateTimeOffset after, DateTimeOffset through,
        CancellationToken cancellationToken = default)
        => ChangeAsync(state => ClaimReminders(state, after, through, cancellationToken), cancellationToken);

    private static (CalendarStoreState State, ImmutableArray<CalendarReminder> Value) ClaimReminders(CalendarStoreState state,
        DateTimeOffset after, DateTimeOffset through, CancellationToken cancellationToken)
    {
        if (after > through || through - after > TimeSpan.FromDays(31)) throw new ArgumentOutOfRangeException(nameof(through));
        var afterDate = CalendarClock.Day(after.UtcDateTime);
        var throughDate = CalendarClock.Day(through.UtcDateTime);
        if (afterDate < CalendarClock.FirstDate || throughDate > CalendarClock.LastDate) throw new ArgumentOutOfRangeException(nameof(through));
        var start = afterDate > CalendarClock.FirstDate ? afterDate.AddDays(-1) : afterDate;
        var end = DateOnly.FromDayNumber(Math.Min(throughDate.DayNumber + 9, CalendarClock.LastDate.DayNumber + 1));
        var claimed = state.Claims.ToHashSet();
        var notices = ImmutableArray.CreateBuilder<CalendarReminder>();
        var schedules = state.Events.Where(series => series.Segments.Any(part => part.Schedule.ReminderMinutes.HasValue) ||
            series.Changes.Any(change => change.Replacement?.ReminderMinutes is not null));
        foreach (var occurrence in CalendarExpansion.Expand(schedules, new(start, end), "UTC", cancellationToken))
        {
            if (occurrence.ReminderMinutes is not { } minutes) continue;
            var due = occurrence.Timing.Start.Instant.AddMinutes(-minutes);
            if (due > after && due <= through && claimed.Add(occurrence.Key)) notices.Add(new(occurrence, due));
        }
        if (notices.Count == 0) return (state, []);
        return (state with { Claims = claimed.OrderBy(key => key.OriginalDate).ThenBy(key => key.SeriesId).ToImmutableArray() },
            notices.OrderBy(notice => notice.Due).ToImmutableArray());
    }

    private async Task<T> ChangeAsync<T>(Func<CalendarStoreState, (CalendarStoreState State, T Value)> update, CancellationToken token)
    {
        await using var handle = await AcquireAsync(token).ConfigureAwait(false);
        var state = await LoadAsync(token).ConfigureAwait(false);
        var (next, result) = update(state);
        if (!ReferenceEquals(state, next))
        {
            next = next with { Schema = 2, Revision = checked(state.Revision + 1) };
            ValidateState(next);
            await SaveAsync(next, token).ConfigureAwait(false);
        }
        return result;
    }

    private Task<FileStream> AcquireAsync(CancellationToken token) => MailLocalFiles.AcquireAsync(_lock, token);

    private async Task<CalendarStoreState> LoadAsync(CancellationToken token)
    {
        if (!File.Exists(_path)) return Empty;
        await using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 32768, true);
        if (stream.Length is <= 0 or > MaximumStoreBytes) throw new InvalidDataException("本地日历索引大小无效。");
        try
        {
            var state = await JsonSerializer.DeserializeAsync(stream, CalendarStoreJson.Default.CalendarStoreState, token).ConfigureAwait(false)
                ?? throw new InvalidDataException("本地日历索引为空。");
            if (state.Schema == 1) state = state with { Inbox = state.Inbox.IsDefault ? [] : state.Inbox,
                Imports = state.Imports.IsDefault ? [] : state.Imports };
            ValidateState(state);
            return state;
        }
        catch (JsonException error) { throw new InvalidDataException("本地日历索引无法读取。", error); }
    }

    private Task SaveAsync(CalendarStoreState state, CancellationToken token) => MailLocalFiles.WriteAtomicAsync(_path, async (output, ct) =>
    {
        await JsonSerializer.SerializeAsync(output, state, CalendarStoreJson.Default.CalendarStoreState, ct).ConfigureAwait(false);
        if (output.Length > MaximumStoreBytes) throw new InvalidDataException("本地日历超出 16 MB 容量。");
    }, token);

    private static CalendarSeries Find(CalendarStoreState state, Guid id, long revision)
    {
        var series = state.Events.FirstOrDefault(value => value.Id == id) ?? throw new KeyNotFoundException("未找到日历事件。");
        if (series.Revision != revision) throw new MailRevisionException(revision, series.Revision);
        return series;
    }

    private static (CalendarStoreState, CalendarSeries) Replace(CalendarStoreState state, CalendarSeries previous, CalendarSeries current)
    {
        if (previous == current) return (state, previous);
        var adjusted = current with { Revision = checked(previous.Revision + 1) };
        return (state with { Events = state.Events.Replace(previous, adjusted) }, adjusted);
    }

    private static CalendarSeries NewSeries(Guid calendarId, string uid, CalendarSchedule schedule, string? organizer = null,
        ImmutableArray<CalendarParticipant> participants = default) => new(Guid.NewGuid(), calendarId, uid, 1, [For(schedule)], [], organizer, participants);

    private static CalendarSegment For(CalendarSchedule schedule) => new(CalendarClock.Day(schedule.Timing.Start.Local), schedule);
    private static void RequireCalendar(CalendarStoreState state, Guid id)
    {
        if (!state.Calendars.Any(value => value.Id == id)) throw new KeyNotFoundException("未找到本地日历。");
    }

    private static void ValidateState(CalendarStoreState state)
    {
        if (state.Schema is not (1 or 2) || state.Revision < 0 || state.Calendars.IsDefaultOrEmpty || state.Calendars.Length > 32 || state.Events.IsDefault ||
            state.Events.Length > MaximumEvents || state.Versions.IsDefault || state.Versions.Length > MaximumVersions || state.Claims.IsDefault ||
            state.Claims.Length > MaximumClaims || state.Claims.Distinct().Count() != state.Claims.Length)
            throw new InvalidDataException("本地日历格式、版本或容量无效。");
        ValidateInbox(state);
        var calendars = new HashSet<Guid>();
        foreach (var entry in state.Calendars)
        {
            ValidateCalendar(entry);
            if (!calendars.Add(entry.Id)) throw new InvalidDataException("本地日历标识重复。");
        }
        var ids = new HashSet<Guid>();
        var uids = new HashSet<(Guid, string)>();
        foreach (var entry in state.Events)
        {
            if (entry is null || entry.Id == Guid.Empty || !ids.Add(entry.Id) || !calendars.Contains(entry.CalendarId) ||
                !ValidUid(entry.Uid) || !uids.Add((entry.CalendarId, entry.Uid)) || entry.Revision < 1 || entry.Segments.IsDefaultOrEmpty ||
                entry.Segments.Length > 32 || entry.Changes.IsDefault || entry.Changes.Length > 2048 ||
                entry.Organizer is not null && !ValidAddress(entry.Organizer) ||
                entry.CancelledFrom is { } stop && (state.Schema == 1 || stop < CalendarClock.FirstDate || stop > CalendarClock.LastDate))
                throw new InvalidDataException("日历事件索引无效。");
            DateOnly? last = null;
            foreach (var segment in entry.Segments)
            {
                if (segment is null || last is { } prior && segment.FromDate <= prior) throw new InvalidDataException("日历分支日期无效。");
                CalendarValidation.Schedule(segment.Schedule, verifyCurrentRules: false);
                if (segment.FromDate != CalendarClock.Day(segment.Schedule.Timing.Start.Local)) throw new InvalidDataException("日历分支起点无效。");
                last = segment.FromDate;
            }
            var changeDates = new HashSet<DateOnly>();
            foreach (var change in entry.Changes)
            {
                if (change is null || !changeDates.Add(change.OriginalDate)) throw new InvalidDataException("日历例外日期重复。");
                if (change.Replacement is { } replacement)
                {
                    CalendarValidation.Schedule(replacement, verifyCurrentRules: false);
                    if (replacement.Recurrence is not null) throw new InvalidDataException("日历单次例外包含重复规则。");
                }
            }
            ValidateParticipants(entry.Participants);
        }
        var versions = new HashSet<(Guid, string)>();
        if (state.Versions.Any(value => value is null || !calendars.Contains(value.CalendarId) || !ValidUid(value.Uid) ||
            !ValidAddress(value.Organizer) || value.Sequence < 0 || !versions.Add((value.CalendarId, value.Uid))))
            throw new InvalidDataException("本地邀请版本无效。");
        ValidateScheduling(state);
        var imports = new HashSet<(Guid, string)>();
        if (state.Imports.IsDefault || state.Imports.Length > MaximumVersions || state.Schema == 1 && !state.Imports.IsEmpty ||
            state.Imports.Any(value => value is null || !calendars.Contains(value.CalendarId) || !ValidUid(value.Uid) ||
                value.Sequence < 0 || value.Digest is not { Length: 64 } || !value.Digest.All(char.IsAsciiHexDigit) ||
                !imports.Add((value.CalendarId, value.Uid))))
            throw new InvalidDataException("导入版本记录无效。");
    }

    private static void ValidateCalendar(CalendarDefinition value)
    {
        if (value is null || value.Id == Guid.Empty || !CalendarValidation.Text(value.Name, 80, required: true) ||
            value.Color is not { Length: 7 } color || color[0] != '#' || !color.AsSpan(1).ToString().All(char.IsAsciiHexDigit))
            throw new InvalidDataException("本地日历名称或颜色无效。");
    }

    private static bool ValidUid(string? uid) => CalendarValidation.Text(uid, 512, required: true) && !uid!.Any(char.IsControl);
    private static bool ValidAddress(string? address) => address is { Length: > 2 and <= 320 } && address.Contains('@') &&
        !address.Any(character => char.IsWhiteSpace(character) || char.IsControl(character) || character is '<' or '>' or ';' or ',');

    private static void ValidateParticipants(ImmutableArray<CalendarParticipant> participants)
    {
        if (participants.IsDefaultOrEmpty) return;
        if (participants.Length > 200 || participants.Any(value => value is null || !ValidAddress(value.Address) ||
                !CalendarValidation.Text(value.Name, 256) || !Enum.IsDefined(value.Role) || !Enum.IsDefined(value.Response)) ||
            participants.Select(value => value.Address).Distinct(StringComparer.OrdinalIgnoreCase).Count() != participants.Length)
            throw new InvalidDataException("邀请参与者无效或重复。");
    }
}

internal sealed record CalendarOrganizerVersion(Guid CalendarId, string Uid, string Organizer, int Sequence, DateTimeOffset Stamp, bool Cancelled);
internal sealed record CalendarStoreState(int Schema, long Revision, ImmutableArray<CalendarDefinition> Calendars,
    ImmutableArray<CalendarSeries> Events, ImmutableArray<CalendarOrganizerVersion> Versions, ImmutableArray<CalendarOccurrenceKey> Claims)
{
    public ImmutableArray<CalendarInboxEntry> Inbox { get; init; }
    public ImmutableArray<CalendarImportMark> Imports { get; init; }
}

[JsonSerializable(typeof(CalendarStoreState))]
[JsonSerializable(typeof(CalendarIcsItem[]), TypeInfoPropertyName = "CalendarIcsGroup")]
internal partial class CalendarStoreJson : JsonSerializerContext;
