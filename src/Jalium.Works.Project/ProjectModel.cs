using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Project;

public enum LinkType { FinishStart, StartStart, FinishFinish, StartFinish }
public enum ResourceKind { Person, Equipment, Material }
public enum WorkProfile { Uniform, FrontLoaded, BackLoaded }
public enum StartRule { Automatic, NotBefore, FixedStart, FixedFinish }

/// <summary>Hours in the planning time zone. Dated overrides take precedence over the weekly pattern.</summary>
public sealed record WorkCalendar(string Name, ImmutableArray<DayOfWeek> WorkingDays,
    decimal HoursPerDay, ImmutableDictionary<DateOnly, decimal> Exceptions)
{
    public static WorkCalendar Standard { get; } = new("标准工作周",
        [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday],
        8m, ImmutableDictionary<DateOnly, decimal>.Empty);

    public decimal Hours(DateOnly date) => Exceptions.TryGetValue(date, out var hours) ? hours :
        WorkingDays.Contains(date.DayOfWeek) ? HoursPerDay : 0;
}

public sealed record ProjectResource(Guid Id, string Name, decimal Capacity = 1, decimal Rate = 0,
    ResourceKind Kind = ResourceKind.Person, WorkCalendar? Calendar = null);
public sealed record Assignment(Guid ResourceId, decimal Units = 1, WorkProfile Profile = WorkProfile.Uniform);
public sealed record TaskLink(Guid Predecessor, Guid Successor, LinkType Type = LinkType.FinishStart, int Lag = 0);

/// <summary>Duration is measured in working days. Zero denotes a milestone. Parents are roll-ups only.</summary>
public sealed record ProjectTask(Guid Id, string Name, int Duration = 1, Guid? ParentId = null,
    int Progress = 0, StartRule Rule = StartRule.Automatic, DateOnly? Constraint = null,
    DateOnly? Deadline = null, decimal FixedCost = 0, decimal? ActualHours = null, decimal? ActualCost = null,
    int Priority = 500, WorkCalendar? Calendar = null)
{
    public ImmutableArray<Assignment> Assignments { get; init; } = [];
    public ProjectCard Card { get; init; } = new();
}

public sealed record BaselineEntry(Guid TaskId, DateOnly Start, DateOnly Finish, decimal Cost);
public sealed record ProjectBaseline(string Name, DateOnly StatusDate, ImmutableArray<BaselineEntry> Entries);
public sealed record ProjectPlan(Guid Id, string Name, DateOnly Start, DateOnly StatusDate)
{
    public int Format { get; init; } = 2;
    public long Revision { get; init; }
    public WorkCalendar Calendar { get; init; } = WorkCalendar.Standard;
    public ImmutableArray<ProjectTask> Tasks { get; init; } = [];
    public ImmutableArray<TaskLink> Links { get; init; } = [];
    public ImmutableArray<ProjectResource> Resources { get; init; } = [];
    public ImmutableArray<ProjectBaseline> Baselines { get; init; } = [];
    public ImmutableArray<ProjectBucket> Buckets { get; init; } = [];
    public ImmutableArray<ProjectSprint> Sprints { get; init; } = [];
    public ImmutableArray<BoardActivity> BoardHistory { get; init; } = [];
}

public sealed record TaskSchedule(ProjectTask Task, string Outline, int Depth, bool Summary,
    DateOnly Start, DateOnly Finish, int Duration, int RemainingDays, decimal Progress,
    int TotalFloat, int FreeFloat, decimal WorkHours, decimal ActualHours, decimal Budget,
    decimal PlannedValue, decimal EarnedValue, decimal ActualCost, BaselineEntry? Baseline)
{
    public bool Critical => !Summary && TotalFloat <= 0;
    public int? StartVariance => Baseline is null ? null : Start.DayNumber - Baseline.Start.DayNumber;
    public int? FinishVariance => Baseline is null ? null : Finish.DayNumber - Baseline.Finish.DayNumber;
    public decimal? CostVariance => Budget - Baseline?.Cost;
    public bool MissedDeadline => Task.Deadline is { } deadline && Finish > deadline;
}

public sealed record DayAllocation(Guid TaskId, decimal Units, decimal Hours, decimal Cost);
public sealed record ResourceDay(ProjectResource Resource, DateOnly Date, ImmutableArray<DayAllocation> Allocations)
{
    public decimal Units => Allocations.Sum(item => item.Units);
    public bool Overallocated => Units > Resource.Capacity;
}
public sealed record ProjectSchedule(ProjectPlan Plan, DateOnly Finish, ImmutableArray<TaskSchedule> Rows,
    ImmutableArray<ResourceDay> Usage, decimal Budget, decimal PlannedValue, decimal EarnedValue, decimal ActualCost)
{
    public decimal? ScheduleIndex => PlannedValue == 0 ? null : EarnedValue / PlannedValue;
    public decimal? CostIndex => ActualCost == 0 ? null : EarnedValue / ActualCost;
    public IEnumerable<ResourceDay> Conflicts => Usage.Where(day => day.Overallocated);
}

public static partial class ProjectSdk
{
    public const string ThemeUri = "/Jalium.Works.Project;component/Themes/Project.jalxaml";

#if WORKS_JALIUM_UI
    public static Jalium.UI.ResourceDictionary CreateTheme() =>
        Jalium.Works.Sdk.UI.WorksTheme.Load(typeof(ProjectWorkspace), ThemeUri);
#endif

    public static ProjectPlan Create(string name, DateOnly start) => new(Guid.NewGuid(), name, start, start);

    public static ProjectPlan CaptureBaseline(ProjectSchedule schedule, string name)
    {
        var plan = schedule.Plan;
        if (plan.Baselines.Length >= 11 || string.IsNullOrWhiteSpace(name) || name.Length > 80 ||
            plan.Baselines.Any(b => StringComparer.OrdinalIgnoreCase.Equals(b.Name, name.Trim())))
            throw new InvalidDataException("基线名称需唯一，最多可保存 11 条基线。");
        return plan with
        {
            Baselines = plan.Baselines.Add(new(name.Trim(), plan.StatusDate,
                [.. schedule.Rows.Select(row => new BaselineEntry(row.Task.Id, row.Start, row.Finish, row.Budget))]))
        };
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(ProjectPlan))]
internal sealed partial class ProjectJson : JsonSerializerContext;
