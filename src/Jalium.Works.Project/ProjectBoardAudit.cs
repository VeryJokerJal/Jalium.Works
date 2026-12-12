using System.Collections.Immutable;

namespace Jalium.Works.Project;

public enum BoardOperation { Apply, Undo, Redo }

[Flags]
public enum BoardChange
{
    None = 0, Created = 1, Removed = 2, Moved = 4, Reassigned = 8, Progress = 16,
    Sprint = 32, Details = 64, Checklist = 128, Attachments = 256
}

public sealed record BoardActivity(long Revision, DateTimeOffset At, string Actor, BoardOperation Operation,
    BoardChange Change, Guid TaskId, string TaskName, string? From, int FromIndex, string? To, int ToIndex,
    ImmutableArray<Guid> Assignees);

internal static class ProjectBoardAudit
{
    internal const int Limit = 2048;
    private sealed record Entry(Guid? Bucket, string Name, int Index, ProjectTask Task);

    internal static void Validate(ProjectPlan plan)
    {
        if (plan.BoardHistory.IsDefault || plan.BoardHistory.Length > Limit)
            throw new InvalidDataException("看板活动数量超出限制。");
        long revision = 0;
        foreach (var entry in plan.BoardHistory)
        {
            if (entry is null || entry.Revision < 1 || entry.Revision < revision || entry.Revision > plan.Revision ||
                !ProjectBoardRules.Name(entry.Actor, 100) || entry.TaskId == Guid.Empty ||
                string.IsNullOrWhiteSpace(entry.TaskName) || entry.TaskName.Length > 200 ||
                !Enum.IsDefined(entry.Operation) || (int)entry.Change is <= 0 or > 511 ||
                entry.FromIndex is < -1 or >= 3000 || entry.ToIndex is < -1 or >= 3000 ||
                entry.From is { } from && !ProjectBoardRules.Name(from, 60) ||
                entry.To is { } to && !ProjectBoardRules.Name(to, 60) ||
                entry.Assignees.IsDefault || entry.Assignees.Length > 32 || entry.Assignees.Contains(Guid.Empty))
                throw new InvalidDataException("看板活动记录无效。");
            revision = entry.Revision;
        }
    }

    private static Dictionary<Guid, Entry> Entries(ProjectSchedule schedule) =>
        ProjectSdk.Board(schedule).SelectMany(b => b.Items.Select((item, i) => new Entry(b.Id, b.Name, i, item.Task)))
            .ToDictionary(e => e.Task.Id);

    internal static ProjectSchedule Append(ProjectSchedule before, ProjectSchedule after, BoardOperation operation, string actor)
    {
        if (!ProjectBoardRules.Name(actor, 100)) throw new InvalidDataException("请提供有效的操作人。");
        var old = Entries(before);
        var current = Entries(after);
        var history = before.Plan.BoardHistory.ToBuilder();
        var now = DateTimeOffset.UtcNow;
        // Compare the relative order of surviving members only. Inserting a card must not log its neighbours as moves.
        var moved = new HashSet<Guid>();
        foreach (var group in current.Values.GroupBy(e => e.Bucket))
        {
            var common = group.Where(e => old.TryGetValue(e.Task.Id, out var was) && was.Bucket == e.Bucket)
                .OrderBy(e => e.Index).ToArray();
            var prior = common.OrderBy(e => old[e.Task.Id].Index).ToArray();
            for (int i = 0; i < common.Length; i++)
                if (common[i].Task.Id != prior[i].Task.Id) moved.Add(common[i].Task.Id);
        }

        foreach (Guid id in current.Keys.Union(old.Keys))
        {
            var first = old.GetValueOrDefault(id);
            var last = current.GetValueOrDefault(id);
            var task = (last ?? first!).Task;
            BoardChange change;
            if (first is null) change = BoardChange.Created;
            else if (last is null) change = BoardChange.Removed;
            else
            {
                var prev = first.Task;
                change = BoardChange.None;
                if (first.Bucket != last.Bucket || moved.Contains(id)) change |= BoardChange.Moved;
                if (!prev.Assignments.SequenceEqual(task.Assignments)) change |= BoardChange.Reassigned;
                if (prev.Progress != task.Progress) change |= BoardChange.Progress;
                if (prev.Card.SprintId != task.Card.SprintId) change |= BoardChange.Sprint;
                if (prev.Name != task.Name || prev.Deadline != task.Deadline || prev.Card.Notes != task.Card.Notes ||
                    !prev.Card.Labels.SequenceEqual(task.Card.Labels)) change |= BoardChange.Details;
                if (!prev.Card.Checklist.SequenceEqual(task.Card.Checklist)) change |= BoardChange.Checklist;
                if (!prev.Card.Attachments.SequenceEqual(task.Card.Attachments)) change |= BoardChange.Attachments;
            }
            if (change != BoardChange.None)
                history.Add(new(after.Plan.Revision, now, actor.Trim(), operation, change, id, task.Name,
                    first?.Name, first?.Index ?? -1, last?.Name, last?.Index ?? -1, [.. task.Assignments.Select(a => a.ResourceId)]));
        }
        if (history.Count > Limit) history.RemoveRange(0, history.Count - Limit);
        return after with { Plan = after.Plan with { BoardHistory = history.ToImmutable() } };
    }
}
