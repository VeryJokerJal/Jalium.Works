using System.Collections.Immutable;
using System.Security.Cryptography;
using Jalium.Works.Engine;

namespace Jalium.Works.Project;

public sealed record ProjectBucket(Guid Id, string Name);
public sealed record ProjectSprint(Guid Id, string Name, DateOnly Start, DateOnly Finish);
public sealed record ProjectCheck(Guid Id, string Text, bool Completed = false);
public enum CardStatus { NotStarted, InProgress, Completed }

/// <summary>Inert file content. Export requires a new destination selected by the caller.</summary>
public sealed record ProjectAttachment(Guid Id, string Name, string Sha256, string Base64)
{
    public const int MaxBytes = 2 * 1024 * 1024;
    internal const int TotalBytes = 6 * 1024 * 1024;

    public static ProjectAttachment Create(string name, ReadOnlySpan<byte> bytes)
    {
        CheckName(name);
        if (bytes.Length is 0 or > MaxBytes) throw new InvalidDataException("附件不能为空，单个附件上限 2 MiB。");
        return new(Guid.NewGuid(), name, Convert.ToHexString(SHA256.HashData(bytes)), Convert.ToBase64String(bytes));
    }

    public static async Task<ProjectAttachment> ReadAsync(string path, CancellationToken token = default)
    {
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (input.Length is 0 or > MaxBytes) throw new InvalidDataException("附件不能为空，单个附件上限 2 MiB。");
        var bytes = new byte[(int)input.Length];
        await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return Create(Path.GetFileName(path), bytes);
    }

    public Task SaveCopyAsync(string path, CancellationToken token = default) =>
        AtomicFile.WriteAsync(Path.GetFullPath(path), GetBytes(), false, token);

    public byte[] GetBytes()
    {
        CheckName(Name);
        if (Id == Guid.Empty || string.IsNullOrEmpty(Base64) || Base64.Length > (MaxBytes + 2) / 3 * 4)
            throw new InvalidDataException("附件标识或长度无效。");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(Base64); }
        catch (FormatException error) { throw new InvalidDataException("附件编码无效。", error); }
        if (bytes.Length is 0 or > MaxBytes || Convert.ToHexString(SHA256.HashData(bytes)) != Sha256)
            throw new InvalidDataException("附件内容与校验值不一致。");
        return bytes;
    }

    private static void CheckName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 180 || name is "." or ".." ||
            name.Any(c => char.IsControl(c) || "/\\:*?\"<>|".Contains(c)))
            throw new InvalidDataException("附件名称不能包含路径或非法字符。");
    }
}

public sealed record ProjectCard
{
    public Guid? BucketId { get; init; }
    public Guid? SprintId { get; init; }
    public int? Rank { get; init; }
    public string Notes { get; init; } = "";
    public ImmutableArray<string> Labels { get; init; } = [];
    public ImmutableArray<ProjectCheck> Checklist { get; init; } = [];
    public ImmutableArray<ProjectAttachment> Attachments { get; init; } = [];
}

public sealed record BoardItem(TaskSchedule Schedule, ImmutableArray<ProjectResource> Assignees, ProjectSprint? Sprint)
{
    public ProjectTask Task => Schedule.Task;
    public CardStatus Status => Task.Progress switch { 0 => CardStatus.NotStarted, 100 => CardStatus.Completed, _ => CardStatus.InProgress };
    public bool OutsideSprint => Sprint is not null && (Schedule.Start < Sprint.Start || Schedule.Finish > Sprint.Finish);
}

public sealed record BoardColumn(Guid? Id, string Name, ImmutableArray<BoardItem> Items);
public enum ProjectView { Board, Gantt, Dependencies, Workload, Sprints, Baselines, Portfolio }

public static partial class ProjectSdk
{
    public const string InboxName = "未分组";
    public static ImmutableArray<ProjectView> AvailableViews(bool advanced) =>
        advanced ? [ProjectView.Board, ProjectView.Gantt, ProjectView.Dependencies, ProjectView.Workload,
            ProjectView.Sprints, ProjectView.Baselines, ProjectView.Portfolio] : [ProjectView.Board];

    /// <summary>Projects leaf tasks without changing WBS order. Equal ranks follow stable outline order.</summary>
    public static ImmutableArray<BoardColumn> Board(ProjectSchedule schedule)
    {
        var plan = schedule.Plan;
        var resources = plan.Resources.ToDictionary(r => r.Id);
        var sprints = plan.Sprints.ToDictionary(s => s.Id);
        var items = schedule.Rows.Where(row => !row.Summary).OrderBy(row => row.Task.Card.Rank ?? int.MaxValue)
            .Select(row => new BoardItem(row, [.. row.Task.Assignments.Select(a => resources[a.ResourceId])],
                row.Task.Card.SprintId is { } id ? sprints[id] : null)).ToLookup(item => item.Task.Card.BucketId);
        return [new(null, InboxName, [.. items[null]]), .. plan.Buckets.Select(b => new BoardColumn(b.Id, b.Name, [.. items[b.Id]]))];
    }

    /// <summary>Insert at a zero-based position after excluding the source card. The WBS and task assignments are untouched.</summary>
    public static ProjectPlan MoveCard(ProjectSchedule schedule, Guid taskId, Guid? bucketId, int index)
    {
        var board = Board(schedule);
        var target = board.FirstOrDefault(b => b.Id == bucketId) ?? throw new InvalidDataException("目标分组不存在。");
        var moving = board.SelectMany(b => b.Items).FirstOrDefault(i => i.Task.Id == taskId)
            ?? throw new InvalidDataException("只能移动已存在的非摘要任务。");
        var ids = target.Items.Where(i => i.Task.Id != taskId).Select(i => i.Task.Id).ToList();
        if (index < 0 || index > ids.Count) throw new ArgumentOutOfRangeException(nameof(index));
        ids.Insert(index, taskId);
        if (target.Items.Select(i => i.Task.Id).SequenceEqual(ids)) return schedule.Plan;
        var ranks = ids.Select((id, rank) => (id, rank)).ToDictionary(x => x.id, x => x.rank);
        return schedule.Plan with
        {
            Tasks = [.. schedule.Plan.Tasks.Select(t => ranks.TryGetValue(t.Id, out int rank)
                ? t with { Card = t.Card with { BucketId = bucketId, Rank = rank } } : t)]
        };
    }

    /// <summary>Removing a bucket appends its cards to the inbox, preserving their relative order.</summary>
    public static ProjectPlan RemoveBucket(ProjectSchedule schedule, Guid id)
    {
        var plan = schedule.Plan;
        var board = Board(schedule);
        var bucket = board.FirstOrDefault(b => b.Id == id) ?? throw new InvalidDataException("分组不存在。");
        var ranks = board[0].Items.Concat(bucket.Items).Select((item, rank) => (item.Task.Id, rank))
            .ToDictionary(x => x.Id, x => x.rank);
        return plan with
        {
            Buckets = plan.Buckets.RemoveAll(b => b.Id == id),
            Tasks = [.. plan.Tasks.Select(t => ranks.TryGetValue(t.Id, out int rank)
                ? t with { Card = t.Card with { BucketId = null, Rank = rank } } : t)]
        };
    }

    public static ProjectPlan RemoveSprint(ProjectPlan plan, Guid id)
    {
        if (!plan.Sprints.Any(s => s.Id == id)) throw new InvalidDataException("冲刺不存在。");
        return plan with
        {
            Sprints = plan.Sprints.RemoveAll(s => s.Id == id),
            Tasks = [.. plan.Tasks.Select(t => t.Card.SprintId == id ? t with { Card = t.Card with { SprintId = null } } : t)]
        };
    }
}

internal static class ProjectBoardRules
{
    internal static bool Name(string? value, int limit) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= limit && !value.Any(char.IsControl);

    internal static void Validate(ProjectPlan plan, IEnumerable<Guid> parents, CancellationToken token)
    {
        if (plan.Buckets.IsDefault || plan.Buckets.Length > 64 || plan.Sprints.IsDefault || plan.Sprints.Length > 128)
            throw new InvalidDataException("每个计划最多支持 64 个自定义分组和 128 个冲刺。");
        var buckets = new HashSet<Guid>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ProjectSdk.InboxName };
        foreach (var b in plan.Buckets)
            if (b is null || b.Id == Guid.Empty || !buckets.Add(b.Id) || !Name(b.Name, 60) || !names.Add(b.Name.Trim()))
                throw new InvalidDataException("分组名称或编号无效或重复。");
        var sprints = new HashSet<Guid>();
        names.Clear();
        foreach (var s in plan.Sprints)
            if (s is null || s.Id == Guid.Empty || !sprints.Add(s.Id) || !Name(s.Name, 60) ||
                !names.Add(s.Name.Trim()) || s.Finish < s.Start)
                throw new InvalidDataException("冲刺名称、编号或日期无效。");
        var summary = parents.ToHashSet();
        int bytes = 0;
        foreach (var t in plan.Tasks)
        {
            token.ThrowIfCancellationRequested();
            var card = t.Card;
            if (card is null || card.Rank is < 0 or > 2999 || card.Notes is null || card.Notes.Length > 8000 ||
                card.BucketId is { } bucket && !buckets.Contains(bucket) ||
                card.SprintId is { } sprint && !sprints.Contains(sprint) ||
                card.Labels.IsDefault || card.Labels.Length > 12 ||
                card.Labels.Any(l => !Name(l, 32) || l.Contains(',') || l.Contains('，')) ||
                card.Labels.Distinct(StringComparer.OrdinalIgnoreCase).Count() != card.Labels.Length ||
                card.Checklist.IsDefault || card.Checklist.Length > 100 ||
                card.Checklist.Any(c => c is null || c.Id == Guid.Empty || !Name(c.Text, 256)) ||
                card.Checklist.DistinctBy(c => c.Id).Count() != card.Checklist.Length ||
                card.Attachments.IsDefault || card.Attachments.Length > 12 ||
                card.Attachments.Any(a => a is null) || card.Attachments.DistinctBy(a => a.Id).Count() != card.Attachments.Length)
                throw new InvalidDataException($"“{t.Name}”的分组、冲刺、标签、清单或附件无效。");
            if (summary.Contains(t.Id) && (card.BucketId is not null || card.SprintId is not null ||
                card.Notes.Length != 0 || !card.Labels.IsEmpty || !card.Checklist.IsEmpty || !card.Attachments.IsEmpty))
                throw new InvalidDataException($"请先清空“{t.Name}”的看板内容，再将其用作摘要。");
            foreach (var a in card.Attachments)
            {
                bytes += a.GetBytes().Length;
                if (bytes > ProjectAttachment.TotalBytes) throw new InvalidDataException("计划中的附件总量超过 6 MiB。");
            }
        }
        ProjectBoardAudit.Validate(plan);
    }
}
