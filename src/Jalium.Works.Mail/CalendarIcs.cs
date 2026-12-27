using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Xml;

namespace Jalium.Works.Mail;

public sealed record CalendarImportResult(ImmutableArray<Guid> SeriesIds, int Ignored, ImmutableArray<string> Notices);

internal sealed record CalendarIcsItem(string Uid, string? Organizer, int Sequence, DateTimeOffset? Stamp, CalendarSchedule? Schedule,
    ImmutableArray<CalendarParticipant> Participants, CalendarIcsDate? RecurrenceId, bool Future, bool Cancelled,
    ImmutableArray<CalendarIcsDate> Excluded);
internal sealed record CalendarIcs(string? Method, ImmutableArray<CalendarIcsItem> Items, ImmutableArray<string> Notices);
internal readonly record struct CalendarIcsDate(CalendarWallTime Time, bool AllDay, bool Floating, bool HasZone)
{
    internal DateOnly IdentityDate(CalendarTiming basis)
    {
        if (AllDay != basis.IsAllDay) throw new InvalidDataException("例外的时间类型与主事件不一致。");
        if (AllDay || !HasZone || Time.Zone == basis.Start.Zone) return CalendarClock.Day(Time.Local);
        return CalendarClock.Day(CalendarClock.Convert(Time.Instant, CalendarClock.Zone(basis.Start.Zone)));
    }
}

internal static class CalendarIcsReader
{
    private const int MaximumBytes = 2 * 1024 * 1024;
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    internal static async Task<CalendarIcs> ReadAsync(Stream input, string floatingZone, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(input);
        _ = CalendarClock.Zone(floatingZone);
        using var bytes = new MemoryStream();
        byte[] buffer = new byte[32 * 1024];
        int count;
        while ((count = await input.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
        {
            if (bytes.Length + count > MaximumBytes) throw new InvalidDataException("ICS 文件超过 2 MB。");
            bytes.Write(buffer, 0, count);
        }
        string text;
        try { text = new UTF8Encoding(false, true).GetString(bytes.GetBuffer().AsSpan(0, (int)bytes.Length)).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException error) { throw new InvalidDataException("ICS 需要有效的 UTF-8 内容。", error); }

        var stack = new Stack<string>();
        var notices = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        var items = ImmutableArray.CreateBuilder<CalendarIcsItem>();
        List<Property>? eventFields = null, alarm = null;
        var alarms = new List<List<Property>>();
        string? method = null, version = null;
        bool complete = false;
        foreach (var line in Unfold(text))
        {
            token.ThrowIfCancellationRequested();
            var property = Property.Parse(line);
            if (complete) throw new InvalidDataException("VCALENDAR 之后存在多余的内容。");
            if (property.Name == "BEGIN")
            {
                var component = property.Value.ToUpperInvariant();
                if (stack.Count >= 16 || (stack.Count == 0) != (component == "VCALENDAR")) throw new InvalidDataException("ICS 组件嵌套无效。");
                if (component == "VEVENT" && stack.TryPeek(out var parent) && parent == "VCALENDAR")
                {
                    eventFields = [];
                    alarms.Clear();
                }
                else if (component == "VALARM" && eventFields is not null && stack.TryPeek(out parent) && parent == "VEVENT") alarm = [];
                else if (component is "VTODO" or "VJOURNAL" or "VFREEBUSY") notices.Add("ICS 中的非事件日历组件已跳过。");
                stack.Push(component);
                continue;
            }
            if (property.Name == "END")
            {
                if (!stack.TryPop(out var component) || component != property.Value.ToUpperInvariant()) throw new InvalidDataException("ICS 组件未正确结束。");
                if (component == "VCALENDAR") complete = true;
                else if (component == "VALARM" && alarm is not null)
                {
                    alarms.Add(alarm);
                    alarm = null;
                }
                else if (component == "VEVENT" && eventFields is not null)
                {
                    if (items.Count >= 500) throw new InvalidDataException("ICS 文件中事件超过 500 个。");
                    items.Add(ReadItem(eventFields, alarms, floatingZone, notices));
                    eventFields = null;
                }
                continue;
            }
            if (!stack.TryPeek(out var active)) throw new InvalidDataException("ICS 缺少 VCALENDAR 组件。");
            if (active == "VCALENDAR")
            {
                if (property.Name == "METHOD") method = property.Value.ToUpperInvariant();
                if (property.Name == "VERSION") version = property.Value;
            }
            else if (active == "VEVENT") eventFields?.Add(property);
            else if (active == "VALARM") alarm?.Add(property);
        }
        if (!complete || stack.Count != 0 || version != "2.0" || items.Count == 0)
            throw new InvalidDataException("需要包含 VEVENT 的完整 iCalendar 2.0 文件。");
        if (method is not (null or "PUBLISH" or "REQUEST" or "REPLY" or "CANCEL"))
            throw new InvalidDataException($"当前本地日历无法应用 ICS 方法 {method}。");
        return new(method, items.ToImmutable(), notices.Order(StringComparer.Ordinal).ToImmutableArray());
    }

    private static CalendarIcsItem ReadItem(List<Property> fields, List<List<Property>> alarms, string floatingZone,
        ImmutableHashSet<string>.Builder notices)
    {
        if (fields.Any(field => field.Name is "RDATE" or "EXRULE")) throw new InvalidDataException("ICS 含未支持的 RDATE 或 EXRULE 重复项。");
        if (fields.Any(field => field.Name == "ATTACH")) notices.Add("事件附件不会加载，会议正文仍可查看。");
        var start = Single(fields, "DTSTART");
        string uid = Single(fields, "UID")?.Value ?? throw new InvalidDataException("日历事件缺少 UID。");
        string? organizer = Single(fields, "ORGANIZER") is { } owner ? Address(owner.Value) : null;
        int sequence = Single(fields, "SEQUENCE") is { } order ? Number(order.Value, "SEQUENCE") : 0;
        DateTimeOffset? stamp = Single(fields, "DTSTAMP") is { } time ? Utc(time.Value, "DTSTAMP") : null;
        var people = fields.Where(field => field.Name == "ATTENDEE").Select(field => new CalendarParticipant(Address(field.Value),
            field.Parameter("CN") ?? "", field.Parameter("CUTYPE") is "RESOURCE" or "ROOM" ? CalendarParticipantRole.Resource :
                field.Parameter("ROLE") == "OPT-PARTICIPANT" ? CalendarParticipantRole.Optional : CalendarParticipantRole.Required,
            field.Parameter("PARTSTAT") switch
            {
                "ACCEPTED" => CalendarResponse.Accepted, "TENTATIVE" => CalendarResponse.Tentative, "DECLINED" => CalendarResponse.Declined,
                _ => CalendarResponse.NeedsAction
            })).ToImmutableArray();
        string zone = floatingZone;
        CalendarSchedule? schedule = null;
        if (start is not null)
        {
            var first = Date(start, floatingZone);
            zone = first.Time.Zone;
            CalendarTiming timing;
            var ending = Single(fields, "DTEND");
            var duration = Single(fields, "DURATION");
            if (ending is not null && duration is not null) throw new InvalidDataException("DTEND 和 DURATION 不能同时出现。");
            if (ending is not null)
            {
                var finish = Date(ending, zone);
                if (first.AllDay != finish.AllDay) throw new InvalidDataException("事件开始和结束的时间类型不一致。");
                timing = new(first.Time, finish.Time, first.AllDay, first.Floating);
            }
            else
            {
                var length = duration is null ? first.AllDay ? TimeSpan.FromDays(1) : TimeSpan.Zero : Duration(duration.Value);
                if (length < TimeSpan.Zero || length > TimeSpan.FromDays(366) || first.AllDay && length.Ticks % TimeSpan.TicksPerDay != 0)
                    throw new InvalidDataException("ICS 事件时长无效。");
                var end = first.AllDay ? CalendarWallTime.Resolve(first.Time.Local.AddDays(length.TotalDays), zone)
                    : CalendarWallTime.FromInstant(first.Time.Instant + length, zone);
                timing = new(first.Time, end, first.AllDay, first.Floating);
            }
            var recurrence = Single(fields, "RRULE") is { } rule ? Rule(rule.Value, zone) : null;
            schedule = new(Decode(Single(fields, "SUMMARY")?.Value ?? "无标题事件"), timing, recurrence,
                Decode(Single(fields, "LOCATION")?.Value ?? ""), Decode(Single(fields, "DESCRIPTION")?.Value ?? ""), Alarm(alarms, notices))
            {
                ShowAsFree = Single(fields, "TRANSP")?.Value.Equals("TRANSPARENT", StringComparison.OrdinalIgnoreCase) == true
            };
            CalendarValidation.Schedule(schedule);
        }
        var recurrenceId = Single(fields, "RECURRENCE-ID");
        string? range = recurrenceId?.Parameter("RANGE");
        if (range is not (null or "THISANDFUTURE")) throw new InvalidDataException("此 ICS 重复例外范围未受支持。");
        var exclusions = fields.Where(field => field.Name == "EXDATE")
            .SelectMany(field => field.Value.Split(',').Select(value => Date(field with { Value = value }, zone))).ToImmutableArray();
        return new(uid, organizer, sequence, stamp, schedule, people, recurrenceId is not null ? Date(recurrenceId, zone) : null,
            range == "THISANDFUTURE", Single(fields, "STATUS")?.Value.Equals("CANCELLED", StringComparison.OrdinalIgnoreCase) == true, exclusions);
    }

    private static int? Alarm(List<List<Property>> alarms, ImmutableHashSet<string>.Builder notices)
    {
        int? reminder = null;
        foreach (var alarm in alarms)
        {
            var trigger = Single(alarm, "TRIGGER");
            if (reminder is null && Single(alarm, "ACTION")?.Value == "DISPLAY" && trigger?.Parameter("RELATED") is null or "START" &&
                trigger is { Value.Length: > 0 } && (trigger.Value.StartsWith('-') || trigger.Value == "PT0S"))
            {
                var duration = Duration(trigger.Value);
                if (-duration.TotalMinutes is >= 0 and <= 10_080 && duration.Ticks % TimeSpan.TicksPerMinute == 0)
                {
                    reminder = (int)-duration.TotalMinutes;
                    continue;
                }
            }
            notices.Add("只保留一个相对于开始时间的本地显示提醒，其他闹钟已跳过。");
        }
        return reminder;
    }

    private static CalendarRecurrence Rule(string text, string zone)
    {
        var data = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in text.Split(';'))
        {
            int division = item.IndexOf('=');
            if (division <= 0 || !data.TryAdd(item[..division], item[(division + 1)..])) throw new InvalidDataException("RRULE 语法或规则键无效。");
        }
        if (data.Keys.Any(key => key.ToUpperInvariant() is not ("FREQ" or "INTERVAL" or "COUNT" or "UNTIL" or "BYDAY" or "BYMONTHDAY" or "BYMONTH" or "WKST")))
            throw new InvalidDataException("ICS 含受支持范围之外的重复规则字段。");
        var frequency = data.GetValueOrDefault("FREQ")?.ToUpperInvariant() switch
        {
            "DAILY" => CalendarFrequency.Daily, "WEEKLY" => CalendarFrequency.Weekly, "MONTHLY" => CalendarFrequency.Monthly,
            "YEARLY" => CalendarFrequency.Yearly, _ => throw new InvalidDataException("ICS 重复频率未受支持。")
        };
        var weekdays = ImmutableArray<DayOfWeek>.Empty;
        DayOfWeek? ordinalDay = null;
        int? ordinal = null;
        if (data.TryGetValue("BYDAY", out var byDay))
        {
            if (frequency == CalendarFrequency.Weekly) weekdays = byDay.Split(',').Select(Day).ToImmutableArray();
            else
            {
                if (byDay.Length < 3) throw new InvalidDataException("每月或每年 BYDAY 需要一个带序数的星期，例如 2MO。");
                ordinalDay = Day(byDay[^2..]);
                ordinal = Number(byDay[..^2], "BYDAY");
            }
        }
        DateOnly? untilDate = null;
        DateTimeOffset? untilInstant = null;
        if (data.TryGetValue("UNTIL", out var until))
        {
            var stop = Date(new("UNTIL", until, []), zone);
            if (stop.AllDay) untilDate = CalendarClock.Day(stop.Time.Local);
            else untilInstant = stop.Time.Instant;
        }
        return new(frequency, data.TryGetValue("INTERVAL", out var interval) ? Number(interval, "INTERVAL") : 1,
            data.TryGetValue("COUNT", out var count) ? Number(count, "COUNT") : null, untilDate, untilInstant, weekdays,
            data.TryGetValue("BYMONTHDAY", out var monthday) ? Number(monthday, "BYMONTHDAY") : null, ordinalDay, ordinal,
            data.TryGetValue("BYMONTH", out var month) ? month.Split(',').Select(value => Number(value, "BYMONTH")).ToImmutableArray() : [],
            data.TryGetValue("WKST", out var start) ? Day(start) : DayOfWeek.Monday);
    }

    private static CalendarIcsDate Date(Property field, string fallback)
    {
        string value = field.Value;
        bool dateOnly = value.Length == 8 || field.Parameter("VALUE") == "DATE";
        bool utc = value.EndsWith('Z');
        var zone = field.Parameter("TZID");
        if (utc && (dateOnly || zone is not null) || dateOnly && zone is not null)
            throw new InvalidDataException("ICS 时间的时区标记不正确。");
        string format = dateOnly ? "yyyyMMdd" : utc ? "yyyyMMdd'T'HHmmss'Z'" : "yyyyMMdd'T'HHmmss";
        if (!DateTime.TryParseExact(value, format, Culture, DateTimeStyles.None, out var local))
            throw new InvalidDataException($"ICS 时间字段 {field.Name} 无效。");
        return new(CalendarWallTime.Resolve(local, utc ? "UTC" : zone ?? fallback), dateOnly, !dateOnly && !utc && zone is null, utc || zone is not null);
    }

    private static DateTimeOffset Utc(string input, string name)
    {
        if (!input.EndsWith('Z')) throw new InvalidDataException($"{name} 需要 UTC 时间。");
        return Date(new(name, input, []), "UTC").Time.Instant;
    }

    private static TimeSpan Duration(string source)
    {
        if (source.EndsWith('W'))
        {
            bool negative = source.StartsWith('-');
            int amount = Number(source[(negative ? 2 : 1)..^1], "DURATION");
            if (!(negative ? source.StartsWith("-P", StringComparison.Ordinal) : source.StartsWith('P')) || amount is < 0 or > 52)
                throw new InvalidDataException("ICS 周时长无效。");
            return TimeSpan.FromDays((negative ? -7 : 7) * amount);
        }
        if (source.IndexOf('Y') >= 0 || source.Split('T')[0].Contains('M')) throw new InvalidDataException("ICS 时长不能使用年或月。");
        try { return XmlConvert.ToTimeSpan(source); }
        catch (Exception error) when (error is FormatException or OverflowException) { throw new InvalidDataException("ICS 时长无效。", error); }
    }

    private static string Address(string value) => value.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
        ? Uri.UnescapeDataString(value[7..]) : throw new InvalidDataException("邀请仅支持邮件地址作为参与者标识。");
    private static int Number(string value, string name) => int.TryParse(value, NumberStyles.AllowLeadingSign, Culture, out int number) ? number :
        throw new InvalidDataException($"ICS 字段 {name} 的整数无效。");
    private static DayOfWeek Day(string day) => day.ToUpperInvariant() switch
    {
        "SU" => DayOfWeek.Sunday, "MO" => DayOfWeek.Monday, "TU" => DayOfWeek.Tuesday, "WE" => DayOfWeek.Wednesday,
        "TH" => DayOfWeek.Thursday, "FR" => DayOfWeek.Friday, "SA" => DayOfWeek.Saturday, _ => throw new InvalidDataException("ICS 星期无效。")
    };

    private static string Decode(string source)
    {
        var text = new StringBuilder(source.Length);
        for (int index = 0; index < source.Length; index++)
        {
            char value = source[index];
            if (value == '\\' && index + 1 < source.Length) value = source[++index] is var next && next is 'n' or 'N' ? '\n' : next;
            text.Append(value);
        }
        return text.ToString();
    }

    private static Property? Single(IEnumerable<Property> fields, string name)
    {
        var found = fields.Where(field => field.Name == name).Take(2).ToArray();
        if (found.Length > 1) throw new InvalidDataException($"ICS 字段 {name} 出现多次。");
        return found.FirstOrDefault();
    }

    private static IEnumerable<string> Unfold(string source)
    {
        var pending = new StringBuilder();
        foreach (var line in source.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.Length == 0) continue;
            if (line[0] is ' ' or '\t')
            {
                if (pending.Length == 0) throw new InvalidDataException("ICS 行折叠缺少前置字段。");
                pending.Append(line.AsSpan(1));
            }
            else
            {
                if (pending.Length != 0) yield return pending.ToString();
                pending.Clear().Append(line);
            }
            if (pending.Length > 80_000) throw new InvalidDataException("ICS 单个字段超出容量。");
        }
        if (pending.Length != 0) yield return pending.ToString();
    }

    private sealed record Property(string Name, string Value, ImmutableArray<KeyValuePair<string, string>> Parameters)
    {
        internal string? Parameter(string name) => Parameters.FirstOrDefault(item => item.Key == name).Value;

        internal static Property Parse(string line)
        {
            var fields = new List<string>();
            bool quoted = false;
            int start = 0, colon = -1;
            for (int index = 0; index < line.Length; index++)
            {
                char value = line[index];
                if (value == '"') quoted = !quoted;
                if (quoted) continue;
                if (value is not (';' or ':')) continue;
                fields.Add(line[start..index]);
                if (value == ':') { colon = index; break; }
                start = index + 1;
            }
            if (colon <= 0 || fields.Count > 32) throw new InvalidDataException("ICS 属性语法或长度无效。");
            var parameters = ImmutableArray.CreateBuilder<KeyValuePair<string, string>>();
            foreach (var field in fields.Skip(1))
            {
                int split = field.IndexOf('=');
                if (split <= 0) throw new InvalidDataException("ICS 参数语法无效。");
                parameters.Add(KeyValuePair.Create(field[..split].ToUpperInvariant(), field[(split + 1)..].Trim('"')));
            }
            return new(fields[0].ToUpperInvariant(), line[(colon + 1)..], parameters.ToImmutable());
        }
    }
}
