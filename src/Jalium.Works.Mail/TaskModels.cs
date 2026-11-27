using System.Collections.Immutable;

namespace Jalium.Works.Mail;

public enum TaskListKind { Open, MyDay, Scheduled, Overdue, LinkedMail, Completed }

/// <summary>A recurring task keeps this identity across host time zones and restarts.</summary>
public readonly record struct TaskOccurrenceKey(Guid TaskId, long Number);

public sealed record TaskSubtask(Guid Id, string Title);

/// <summary>The due time is the original recurrence anchor in its own time zone.</summary>
public sealed record TaskDefinition(string Title, CalendarWallTime? Start = null, CalendarRecurrence? Repeat = null,
    int? ReminderMinutes = null, string Notes = "")
{
    public ImmutableArray<TaskSubtask> Subtasks { get; init; } = [];
}

public sealed record TaskCompletion(TaskOccurrenceKey Occurrence, string Title, CalendarWallTime? Due, DateTimeOffset CompletedAt,
    ImmutableArray<Guid> CompletedSubtasks);

public sealed record WorkTask(Guid Id, long Revision, long Occurrence, TaskDefinition Definition, CalendarWallTime? Due,
    DateTimeOffset ModifiedAt, string? SourceMessageId = null, DateOnly? MyDay = null, DateTimeOffset? CompletedAt = null)
{
    public ImmutableArray<Guid> CompletedSubtasks { get; init; } = [];
    public ImmutableArray<TaskCompletion> History { get; init; } = [];
    public TaskOccurrenceKey Key => new(Id, Occurrence);
    public bool IsCompleted => CompletedAt.HasValue;
}

public sealed record TaskReminder(TaskOccurrenceKey Occurrence, string Title, CalendarWallTime Due, DateTimeOffset RemindAt);

public sealed record TaskWorkspaceSnapshot(long Revision, ImmutableArray<WorkTask> Tasks);
