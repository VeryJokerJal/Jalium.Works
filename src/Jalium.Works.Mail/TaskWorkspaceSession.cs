using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jalium.Works.Mail;

public static partial class TasksSdk
{
    public const string ThemeUri = "/Jalium.Works.Mail;component/Themes/Tasks.jalxaml";

    public static async Task<TaskWorkspaceSession> OpenAsync(string storagePath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storagePath);
        if (!Path.IsPathFullyQualified(storagePath)) throw new ArgumentException("本地待办需要绝对目录路径。", nameof(storagePath));
        var session = new TaskWorkspaceSession(Path.GetFullPath(storagePath));
        await session.SnapshotAsync(cancellationToken).ConfigureAwait(false);
        return session;
    }

    public static ImmutableArray<WorkTask> Query(TaskWorkspaceSnapshot snapshot, TaskListKind list, DateTimeOffset now, string viewerZone,
        string? query = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!Enum.IsDefined(list)) throw new ArgumentOutOfRangeException(nameof(list));
        var zone = CalendarClock.Zone(viewerZone);
        var today = CalendarClock.Day(CalendarClock.Convert(now, zone));
        TaskValidation.Text(query ?? "", 256);
        var terms = (query ?? "").Normalize(NormalizationForm.FormKC).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return [.. snapshot.Tasks.Where(MatchesList).Where(MatchesQuery)
            .OrderBy(task => task.Due is null).ThenBy(task => task.Due?.Instant)
            .ThenByDescending(task => task.ModifiedAt).ThenBy(task => task.Id)];

        bool MatchesList(WorkTask task) => list switch
        {
            TaskListKind.Completed => task.IsCompleted || !task.History.IsEmpty,
            TaskListKind.LinkedMail => task.SourceMessageId is not null,
            TaskListKind.MyDay => task.MyDay == today,
            TaskListKind.Scheduled => !task.IsCompleted && task.Due is not null,
            TaskListKind.Overdue => !task.IsCompleted && task.Due?.Instant < now,
            _ => !task.IsCompleted
        };

        bool MatchesQuery(WorkTask task)
        {
            if (terms.Length == 0) return true;
            var fields = new[] { task.Definition.Title, task.Definition.Notes }.Concat(task.Definition.Subtasks.Select(item => item.Title))
                .Select(value => value.Normalize(NormalizationForm.FormKC)).ToArray();
            return terms.All(term => fields.Any(field => field.Contains(term, StringComparison.OrdinalIgnoreCase)));
        }
    }
}

/// <summary>A local revisioned task store. Mail and task controls read the same records.</summary>
public sealed class TaskWorkspaceSession
{
    private const int MaximumManifestBytes = 32 * 1024 * 1024;
    private const int MaximumHistory = 512;
    private static readonly TaskStoreState Empty = new(1, 0, [], []);
    private readonly string _path, _lock;

    internal TaskWorkspaceSession(string path)
    {
        StoragePath = path;
        Directory.CreateDirectory(path);
        _path = Path.Combine(path, "tasks.json");
        _lock = Path.Combine(path, "tasks.lock");
    }

    public string StoragePath { get; }

    public async Task<TaskWorkspaceSnapshot> SnapshotAsync(CancellationToken cancellationToken = default)
    {
        var state = await ReadAsync(cancellationToken).ConfigureAwait(false);
        return new(state.Revision, state.Tasks);
    }

    public async Task<WorkTask?> FindByMailAsync(string messageId, CancellationToken cancellationToken = default)
    {
        TaskValidation.MessageId(messageId);
        var state = await ReadAsync(cancellationToken).ConfigureAwait(false);
        return state.Tasks.FirstOrDefault(task => task.SourceMessageId == messageId);
    }

    public Task<WorkTask> CreateAsync(TaskDefinition definition, CancellationToken cancellationToken = default) =>
        CreateAsync(definition, null, cancellationToken);

    /// <summary>Creates at most one task for the same imported EML identity.</summary>
    public Task<WorkTask> EnsureMailTaskAsync(MailConversationItem message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var messageId = message.Item.Id;
        TaskValidation.MessageId(messageId);
        if (messageId != message.Message.Id) throw new ArgumentException("邮件和来源标识不一致。", nameof(message));
        string title = MailMime.SafeText(message.Message.Subject, 512, singleLine: true).Trim();
        return CreateAsync(new(title.Length == 0 ? "无主题邮件" : title), messageId, cancellationToken);
    }

    private Task<WorkTask> CreateAsync(TaskDefinition definition, string? messageId, CancellationToken token) =>
        ChangeAsync(state =>
        {
            if (messageId is not null && state.Tasks.FirstOrDefault(task => task.SourceMessageId == messageId) is { } old)
                return (state, old);
            TaskValidation.Definition(definition, currentTimeZoneRules: true);
            var item = new WorkTask(Guid.NewGuid(), 1, 1, definition, definition.Start, DateTimeOffset.UtcNow, messageId);
            return (state with { Tasks = state.Tasks.Add(item) }, item);
        }, token);

    public Task<WorkTask> UpdateAsync(Guid id, long expectedRevision, TaskDefinition definition, CancellationToken cancellationToken = default) =>
        EditAsync(id, expectedRevision, task =>
        {
            TaskValidation.Definition(definition, currentTimeZoneRules: false);
            bool timeChanged = task.Definition.Start != definition.Start;
            bool scheduleChanged = timeChanged || !TaskValidation.SameRule(task.Definition.Repeat, definition.Repeat);
            if (scheduleChanged && task.IsCompleted) throw new InvalidOperationException("恢复待办后可修改截止和重复设置。");
            if (timeChanged) TaskValidation.Definition(definition, currentTimeZoneRules: true);
            if (!scheduleChanged && task.Definition.Title == definition.Title && task.Definition.Notes == definition.Notes
                && task.Definition.ReminderMinutes == definition.ReminderMinutes && task.Definition.Subtasks.SequenceEqual(definition.Subtasks)) return task;
            return task with
            {
                Definition = definition,
                Due = scheduleChanged ? definition.Start : task.Due,
                Occurrence = scheduleChanged ? checked(task.Occurrence + 1) : task.Occurrence,
                CompletedSubtasks = [.. task.CompletedSubtasks.Where(subtask => definition.Subtasks.Any(item => item.Id == subtask))]
            };
        }, cancellationToken);

    public Task<WorkTask> SetMyDayAsync(Guid id, long expectedRevision, DateOnly? date, CancellationToken cancellationToken = default) =>
        EditAsync(id, expectedRevision, task => task.MyDay == date ? task : task with { MyDay = date }, cancellationToken);

    public Task<WorkTask> SetSubtaskCompletedAsync(TaskOccurrenceKey key, long expectedRevision, Guid subtaskId, bool completed,
        CancellationToken cancellationToken = default) => EditAsync(key.TaskId, expectedRevision, task =>
    {
        RequireOccurrence(task, key);
        if (task.IsCompleted) throw new InvalidOperationException("恢复待办后可修改子任务状态。");
        if (!task.Definition.Subtasks.Any(item => item.Id == subtaskId)) throw new KeyNotFoundException("找不到所选子任务。");
        if (task.CompletedSubtasks.Contains(subtaskId) == completed) return task;
        return task with { CompletedSubtasks = completed ? task.CompletedSubtasks.Add(subtaskId) : task.CompletedSubtasks.Remove(subtaskId) };
    }, cancellationToken);

    /// <summary>Completing a repeating occurrence advances to its next local date in the same transaction.</summary>
    public Task<WorkTask> SetCompletedAsync(TaskOccurrenceKey key, long expectedRevision, bool completed,
        CancellationToken cancellationToken = default) => EditAsync(key.TaskId, expectedRevision, task =>
    {
        RequireOccurrence(task, key);
        if (task.IsCompleted == completed) return task;
        if (!completed)
            return task with { CompletedAt = null, History = task.History.RemoveAt(task.History.Length - 1) };

        var stamp = DateTimeOffset.UtcNow;
        var history = task.History.Add(new(task.Key, task.Definition.Title, task.Due, stamp, task.CompletedSubtasks));
        if (history.Length > MaximumHistory) history = history.RemoveAt(0);
        var next = NextDue(task, cancellationToken);
        return next is null ? task with { CompletedAt = stamp, History = history } : task with
        {
            Due = next, Occurrence = checked(task.Occurrence + 1), History = history, MyDay = null, CompletedSubtasks = []
        };
    }, cancellationToken);

    public Task DeleteAsync(Guid id, long expectedRevision, CancellationToken cancellationToken = default) =>
        ChangeAsync(state =>
        {
            var item = Find(state, id, expectedRevision);
            return (state with { Tasks = state.Tasks.Remove(item), Reminders = state.Reminders.RemoveAll(value => value.Key.TaskId == id) }, true);
        }, cancellationToken);

    /// <summary>Reconciles due reminders and returns the durable pending inbox. The host supplies its current instant.</summary>
    public Task<ImmutableArray<TaskReminder>> RefreshRemindersAsync(DateTimeOffset now, CancellationToken cancellationToken = default) =>
        ChangeAsync(state =>
        {
            now = now.ToUniversalTime();
            var cutoff = now > DateTimeOffset.MinValue.AddHours(24) ? now.AddHours(-24) : DateTimeOffset.MinValue;
            var claims = state.Reminders.ToDictionary(value => value.Key);
            var changed = false;
            var values = ImmutableArray.CreateBuilder<TaskReminder>();
            foreach (var task in state.Tasks)
            {
                if (task.IsCompleted || task.Due is not { } due || task.Definition.ReminderMinutes is not { } minutes) continue;
                var ready = due.Instant.AddMinutes(-minutes);
                if (!claims.TryGetValue(task.Key, out var stored) && ready <= now && ready >= cutoff)
                {
                    stored = new(task.Key, ready, false);
                    claims.Add(task.Key, stored);
                    changed = true;
                }
                if (stored is { Dismissed: false }) values.Add(new(task.Key, task.Definition.Title, due, stored.RemindAt));
            }
            ImmutableArray<TaskReminder> ordered = [.. values.OrderBy(item => item.RemindAt).ThenBy(item => item.Occurrence.TaskId)];
            return (changed ? state with { Reminders = [.. claims.Values] } : state, ordered);
        }, cancellationToken);

    public Task<bool> DismissReminderAsync(TaskOccurrenceKey key, CancellationToken cancellationToken = default) =>
        ChangeAsync(state =>
        {
            var existing = state.Reminders.FirstOrDefault(value => value.Key == key);
            return existing is null || existing.Dismissed ? (state, false) :
                (state with { Reminders = state.Reminders.Replace(existing, existing with { Dismissed = true }) }, true);
        }, cancellationToken);

    private Task<WorkTask> EditAsync(Guid id, long revision, Func<WorkTask, WorkTask> edit, CancellationToken token) =>
        ChangeAsync(state =>
        {
            var original = Find(state, id, revision);
            var updated = edit(original);
            if (ReferenceEquals(updated, original)) return (state, original);
            updated = updated with { Revision = checked(revision + 1), ModifiedAt = DateTimeOffset.UtcNow };
            var reminders = original.Key == updated.Key ? state.Reminders : state.Reminders.RemoveAll(value => value.Key == original.Key);
            return (state with { Tasks = state.Tasks.Replace(original, updated), Reminders = reminders }, updated);
        }, token);

    private static CalendarWallTime? NextDue(WorkTask task, CancellationToken token)
    {
        if (task.Definition.Repeat is not { } repeat || task.Definition.Start is not { } start || task.Due is not { } current) return null;
        var floor = CalendarClock.Day(current.Local).AddDays(1);
        var schedule = new CalendarSchedule(task.Definition.Title, new(start, start), repeat);
        using var dates = CalendarExpansion.Dates(schedule, floor, CalendarClock.LastDate, token).GetEnumerator();
        return dates.MoveNext() ? CalendarWallTime.Resolve(dates.Current.ToDateTime(TimeOnly.FromDateTime(start.Local)), start.Zone,
            start.Resolution == CalendarWallResolution.LaterOverlap) : null;
    }

    private static void RequireOccurrence(WorkTask task, TaskOccurrenceKey key)
    {
        if (task.Key != key) throw new InvalidOperationException("该待办已切换到新的重复实例。");
    }

    private static WorkTask Find(TaskStoreState state, Guid id, long revision)
    {
        var item = state.Tasks.FirstOrDefault(task => task.Id == id) ?? throw new KeyNotFoundException("找不到此待办。");
        if (item.Revision != revision) throw new MailRevisionException(revision, item.Revision);
        return item;
    }

    private async Task<T> ChangeAsync<T>(Func<TaskStoreState, (TaskStoreState State, T Value)> edit, CancellationToken token)
    {
        await using var handle = await MailLocalFiles.AcquireAsync(_lock, token).ConfigureAwait(false);
        var state = await ReadAsync(token).ConfigureAwait(false);
        var (next, value) = edit(state);
        if (ReferenceEquals(next, state)) return value;
        next = next with { Revision = checked(state.Revision + 1) };
        TaskValidation.State(next);
        await MailLocalFiles.WriteAtomicAsync(_path, async (output, ct) =>
        {
            await JsonSerializer.SerializeAsync(output, next, TaskStoreJson.Default.TaskStoreState, ct).ConfigureAwait(false);
            if (output.Length > MaximumManifestBytes) throw new InvalidDataException("本地待办存储超过 32 MB。");
        }, token).ConfigureAwait(false);
        return value;
    }

    private async Task<TaskStoreState> ReadAsync(CancellationToken token)
    {
        if (!File.Exists(_path)) return Empty;
        await using var input = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 32768, true);
        if (input.Length is <= 0 or > MaximumManifestBytes) throw new InvalidDataException("本地待办索引大小无效。");
        try
        {
            var state = await JsonSerializer.DeserializeAsync(input, TaskStoreJson.Default.TaskStoreState, token).ConfigureAwait(false)
                ?? throw new InvalidDataException("本地待办索引为空。");
            TaskValidation.State(state);
            return state;
        }
        catch (JsonException error) { throw new InvalidDataException("本地待办索引无法读取。", error); }
    }
}

internal sealed record TaskReminderClaim(TaskOccurrenceKey Key, DateTimeOffset RemindAt, bool Dismissed);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record TaskStoreState(int Schema, long Revision, ImmutableArray<WorkTask> Tasks, ImmutableArray<TaskReminderClaim> Reminders);

[JsonSerializable(typeof(TaskStoreState))]
internal partial class TaskStoreJson : JsonSerializerContext;
