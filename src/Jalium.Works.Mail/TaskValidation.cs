using System.Collections.Immutable;
using System.Text;

namespace Jalium.Works.Mail;

internal static class TaskValidation
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static void State(TaskStoreState state)
    {
        if (state.Schema != 1 || state.Revision < 0) throw Invalid("本地待办索引版本无效。");
        Items(state.Tasks, 4000);
        Items(state.Reminders, 4000);
        var ids = new HashSet<Guid>();
        var messages = new HashSet<string>(StringComparer.Ordinal);
        var occurrences = new HashSet<TaskOccurrenceKey>();
        foreach (var task in state.Tasks)
        {
            if (task.Id == Guid.Empty || !ids.Add(task.Id) || task.Revision <= 0 || task.Occurrence <= 0 ||
                task.SourceMessageId is { } mail && !messages.Add(mail) || !Utc(task.ModifiedAt) ||
                task.MyDay is { } styled && !ValidDay(styled)) throw Invalid("待办标识、来源或修订无效。");
            if (task.SourceMessageId is { } messageId) MessageId(messageId);
            Definition(task.Definition, currentTimeZoneRules: false);
            if (task.Due is { } due) Deadline(due);
            if (task.Definition.Start is not { } start ? task.Due is not null : task.Due is null ||
                (task.Definition.Repeat is null ? task.Due != start : task.Due.Local < start.Local || task.Due.Zone != start.Zone ||
                    task.Due.Local.TimeOfDay != start.Local.TimeOfDay)) throw Invalid("待办截止时间和重复规则不一致。");

            SubtaskIds(task.CompletedSubtasks);
            var defined = task.Definition.Subtasks.Select(item => item.Id).ToHashSet();
            if (task.CompletedSubtasks.Any(id => !defined.Contains(id))) throw Invalid("未找到已完成的子任务。");
            Items(task.History, 512);
            long lastOccurrence = 0;
            foreach (var completion in task.History)
            {
                if (completion.Occurrence.TaskId != task.Id || completion.Occurrence.Number <= lastOccurrence ||
                    completion.Occurrence.Number > task.Occurrence || !Utc(completion.CompletedAt))
                    throw Invalid("待办完成记录无效。");
                Text(completion.Title, 512, required: true);
                SubtaskIds(completion.CompletedSubtasks);
                if (completion.Due is { } oldDue) Deadline(oldDue);
                lastOccurrence = completion.Occurrence.Number;
            }
            if (task.IsCompleted ? lastOccurrence != task.Occurrence || task.History[^1].CompletedAt != task.CompletedAt : lastOccurrence >= task.Occurrence)
                throw Invalid("待办和最后的完成记录不一致。");
            occurrences.Add(task.Key);
        }
        foreach (var claim in state.Reminders)
            if (!occurrences.Remove(claim.Key) || !Utc(claim.RemindAt)) throw Invalid("待办提醒领取记录无效。");
    }

    internal static void Definition(TaskDefinition? definition, bool currentTimeZoneRules)
    {
        if (definition is null) throw Invalid("缺少待办定义。");
        Text(definition.Title, 512, required: true);
        Text(definition.Notes, 16_384, multiline: true);
        Items(definition.Subtasks, 100);
        var ids = new HashSet<Guid>();
        foreach (var item in definition.Subtasks)
        {
            Text(item.Title, 300, required: true);
            if (item.Id == Guid.Empty || !ids.Add(item.Id)) throw Invalid("子任务标识重复或无效。");
        }
        if (definition.Start is not { } start)
        {
            if (definition.Repeat is not null || definition.ReminderMinutes is not null)
                throw Invalid("设置重复或提醒前需要填写截止时间。");
            return;
        }
        CalendarValidation.Schedule(new(definition.Title, new(start, start), definition.Repeat, ReminderMinutes: definition.ReminderMinutes),
            verifyCurrentRules: currentTimeZoneRules);
        var repeat = definition.Repeat;
        if (repeat?.UntilDateInclusive is { } date && (date < CalendarClock.Day(start.Local) || !ValidDay(date)) ||
            repeat?.UntilInstantInclusive is { } instant && (instant < start.Instant || !ValidDay(CalendarClock.Day(instant.UtcDateTime))))
            throw Invalid("重复规则的结束时间无效。");
    }

    internal static bool SameRule(CalendarRecurrence? first, CalendarRecurrence? second)
    {
        if (first is null || second is null) return first is null && second is null;
        return first with { Weekdays = default, Months = default } == second with { Weekdays = default, Months = default }
            && Values(first.Weekdays).SequenceEqual(Values(second.Weekdays)) && Values(first.Months).SequenceEqual(Values(second.Months));

        static ImmutableArray<T> Values<T>(ImmutableArray<T> items) => items.IsDefault ? [] : items;
    }

    internal static void MessageId(string? value)
    {
        if (value is not { Length: 64 } || !value.All(char.IsAsciiHexDigitUpper)) throw Invalid("邮件来源标识无效。");
    }

    internal static void Text(string? value, int maximum, bool required = false, bool multiline = false)
    {
        if (value is null || value.Length > maximum || required && string.IsNullOrWhiteSpace(value) ||
            value.Any(character => char.IsControl(character) && !(multiline && character is '\r' or '\n' or '\t')))
            throw Invalid("待办字段为空、过长或包含控制字符。");
        try { _ = Utf8.GetByteCount(value); }
        catch (EncoderFallbackException error) { throw new InvalidDataException("待办字段包含无效的 Unicode 字符。", error); }
    }

    private static void Deadline(CalendarWallTime due)
    {
        if (due.Local.Kind != DateTimeKind.Unspecified || !Enum.IsDefined(due.Resolution) || !Utc(due.Instant) ||
            !ValidDay(CalendarClock.Day(due.Local)) || Math.Abs((due.Instant.UtcDateTime - due.Local).TotalHours) > 14)
            throw Invalid("待办截止时间无效。");
        Text(due.Zone, 128, required: true);
    }

    private static bool ValidDay(DateOnly date) => date >= CalendarClock.FirstDate && date <= CalendarClock.LastDate;
    private static bool Utc(DateTimeOffset stamp) => stamp.Offset == TimeSpan.Zero && stamp != default;

    private static void SubtaskIds(ImmutableArray<Guid> values)
    {
        Items(values, 100);
        if (values.Any(id => id == Guid.Empty) || values.Distinct().Count() != values.Length)
            throw Invalid("已完成的子任务标识无效或重复。");
    }

    private static void Items<T>(ImmutableArray<T> items, int limit)
    {
        if (items.IsDefault || items.Length > limit || items.Any(item => item is null)) throw Invalid("待办记录缺失或超过容量。");
    }

    private static InvalidDataException Invalid(string message) => new(message);
}
