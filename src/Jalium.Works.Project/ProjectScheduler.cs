using System.Collections.Immutable;

namespace Jalium.Works.Project;

public static partial class ProjectSdk
{
    /// <summary>Schedules work in project-local days. Finish dates are inclusive, milestones consume no days.</summary>
    public static ProjectSchedule Schedule(ProjectPlan plan, string? baseline = null, CancellationToken token = default)
        => new Scheduler(plan, token).Calculate(baseline);

    /// <summary>Delays whole tasks, preserving fixed dates, reported work and deadlines. Does not edit the input.</summary>
    public static ProjectPlan SuggestLeveling(ProjectPlan plan, int maxMoves = 32, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxMoves, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxMoves, 100);
        var original = plan;
        var schedule = Schedule(plan, token: token);
        var initialExcess = schedule.Conflicts.Sum(Excess);
        for (int move = 0; move < maxMoves && schedule.Conflicts.FirstOrDefault() is { } conflict; move++)
        {
            var involved = conflict.Allocations.Select(a => a.TaskId).ToHashSet();
            var candidates = schedule.Rows.Where(r => involved.Contains(r.Task.Id) &&
                !Started(r.Task) && r.Task.Rule is StartRule.Automatic or StartRule.NotBefore)
                .OrderBy(r => r.Task.Priority).ThenByDescending(r => r.TotalFloat).ThenByDescending(r => r.Start);
            bool found = false;
            foreach (var row in candidates.Take(16))
            {
                token.ThrowIfCancellationRequested();
                if (conflict.Allocations.Single(a => a.TaskId == row.Task.Id).Units > conflict.Resource.Capacity)
                    continue;
                var delayed = row.Task with { Rule = StartRule.NotBefore, Constraint = row.Start.AddDays(1) };
                var candidate = plan with { Tasks = plan.Tasks.Replace(row.Task, delayed) };
                ProjectSchedule next;
                try { next = Schedule(candidate, token: token); }
                catch (InvalidDataException) { continue; }
                if (next.Rows.Where((r, i) =>
                    r.MissedDeadline && r.Finish > schedule.Rows[i].Finish ||
                    Started(r.Task) && r.Start != schedule.Rows[i].Start).Any()) continue;
                if (next.Conflicts.Any(d => d.Date < conflict.Date)) continue;
                plan = candidate;
                schedule = next;
                found = true;
                break;
            }
            if (!found) break;
        }
        return schedule.Conflicts.Sum(Excess) < initialExcess ? plan : original;

        static decimal Excess(ResourceDay day) => day.Units - day.Resource.Capacity;
        static bool Started(ProjectTask task) => task.Progress > 0 || task.ActualHours > 0 || task.ActualCost > 0;
    }

    private sealed partial class Scheduler(ProjectPlan plan, CancellationToken token, List<ExternalBound>? external = null)
    {
        private readonly Dictionary<Guid, ProjectTask> tasks = [];
        private readonly Dictionary<Guid, ProjectResource> resources = [];
        private readonly Dictionary<Guid, List<Guid>> children = [];
        private readonly Dictionary<Guid, List<TaskLink>> incoming = [], outgoing = [];
        private readonly Dictionary<Guid, SpanDays> spans = [];
        private readonly Dictionary<Guid, TaskSchedule> rows = [];
        private readonly Dictionary<(Guid Resource, int Day), List<DayAllocation>> loads = [];
        private readonly List<DateOnly> days = [];
        private readonly List<(Guid Id, string Outline, int Depth)> outline = [];
        private int budget = 5_000_000;
        private int horizon;
        private readonly record struct SpanDays(int Start, int End);

        public ProjectSchedule Calculate(string? baseline)
        {
            token.ThrowIfCancellationRequested();
            Validate();
            var order = OrderTasks();
            var handoffs = external?.ToLookup(b => b.TaskId);
            if (external?.Any(b => !tasks.ContainsKey(b.TaskId) || children.ContainsKey(b.TaskId)) == true)
                throw new InvalidDataException("跨项目依赖需要可用的叶子任务。");
            var selected = baseline is null ? plan.Baselines.LastOrDefault() :
                plan.Baselines.FirstOrDefault(b => b.Name == baseline) ?? throw new InvalidDataException("找不到指定的基线。");
            var entries = selected?.Entries.ToDictionary(b => b.TaskId) ?? [];
            for (int i = 0; i < 36525; i++)
            {
                var date = plan.Start.AddDays(i);
                if (plan.Calendar.Hours(date) > 0) days.Add(date);
            }
            if (days.Count == 0) throw new InvalidDataException("项目日历中没有工作日。");

            // Use half-open boundaries internally so FS starts on the next working day.
            foreach (var id in order)
            {
                var task = tasks[id];
                int start = 0;
                if (task.Constraint is { } date)
                {
                    int index = Index(date);
                    if (task.Rule == StartRule.FixedFinish)
                        start = Previous(task, index + (task.Duration == 0 ? 0 : 1), task.Duration);
                    else start = index;
                }
                if (handoffs is not null)
                    foreach (var bound in handoffs[id])
                        start = Math.Max(start, RequiredStart(task, ExternalIndex(bound), bound.ToFinish));
                foreach (var link in incoming[id])
                {
                    var predecessor = spans[link.Predecessor];
                    int bound = (FromFinish(link) ? predecessor.End : predecessor.Start) + link.Lag;
                    start = Math.Max(start, RequiredStart(task, bound, ToFinish(link)));
                }
                start = Next(task, Math.Max(start, 0));
                int end = start;
                for (int d = 0; d < task.Duration; d++) end = Next(task, end) + 1;
                if (task.Rule == StartRule.FixedStart && task.Constraint != days[start] ||
                    task.Rule == StartRule.FixedFinish && task.Constraint != days[Math.Max(start, end - 1)])
                    throw new InvalidDataException($"“{task.Name}”的固定日期 {task.Constraint:yyyy-MM-dd} 与项目起点、前置关系或工作日历冲突。");
                spans.Add(id, new(start, end));
                horizon = Math.Max(horizon, end);
            }

            var latest = new Dictionary<Guid, int>();
            foreach (var id in order.AsEnumerable().Reverse())
            {
                var task = tasks[id];
                var span = spans[id];
                int total = Latest(task, latest);
                int free = Latest(task, null);
                latest[id] = total;
                rows[id] = Leaf(task, span, total - span.Start, free - span.Start, entries.GetValueOrDefault(id));
            }
            for (int i = outline.Count - 1; i >= 0; i--)
            {
                var (id, label, depth) = outline[i];
                if (children.TryGetValue(id, out var nested))
                {
                    var parts = nested.Select(key => rows[key]).ToArray();
                    int start = nested.Min(key => spans[key].Start), end = nested.Max(key => spans[key].End);
                    spans[id] = new(start, end);
                    decimal cost = parts.Sum(r => r.Budget), earned = parts.Sum(r => r.EarnedValue);
                    decimal progress = cost > 0 ? 100 * earned / cost :
                        parts.Sum(r => r.Progress * Math.Max(1, r.Duration)) / parts.Sum(r => Math.Max(1, r.Duration));
                    int remaining = parts.Max(r => r.RemainingDays);
                    rows[id] = new(tasks[id], label, depth, true, days[start], parts.Max(r => r.Finish),
                        end - start, remaining, progress, parts.Min(r => r.TotalFloat), parts.Min(r => r.FreeFloat),
                        parts.Sum(r => r.WorkHours), parts.Sum(r => r.ActualHours), cost,
                        parts.Sum(r => r.PlannedValue), earned, parts.Sum(r => r.ActualCost), entries.GetValueOrDefault(id));
                }
                else rows[id] = rows[id] with { Outline = label, Depth = depth };
            }
            var roots = rows.Values.Where(row => row.Task.ParentId is null).ToArray();
            return new(plan, roots.Length == 0 ? plan.Start : roots.Max(row => row.Finish),
                [.. outline.Select(item => rows[item.Id])],
                [.. loads.OrderBy(pair => pair.Key.Day).ThenBy(pair => pair.Key.Resource)
                    .Select(pair => new ResourceDay(resources[pair.Key.Resource], days[pair.Key.Day], [.. pair.Value]))],
                roots.Sum(r => r.Budget), roots.Sum(r => r.PlannedValue),
                roots.Sum(r => r.EarnedValue), roots.Sum(r => r.ActualCost));
        }

        private int RequiredStart(ProjectTask task, int bound, bool toFinish) =>
            toFinish && task.Duration > 0 && bound > 0
                ? Previous(task, Next(task, bound - 1) + 1, task.Duration) : bound;

        private int ExternalIndex(ExternalBound bound)
        {
            if (bound.Boundary > days[^1].AddDays(1))
                throw new InvalidDataException("跨项目依赖超出排程范围。");
            if (bound.Boundary >= plan.Start) return Index(bound.Boundary) + bound.Lag;
            // A handoff may predate the recipient project. Consume its lag before clamping to project start.
            int lag = bound.Lag;
            for (var d = bound.Boundary; d < plan.Start && lag > 0; d = d.AddDays(1))
            {
                if ((d.DayNumber & 127) == 0) token.ThrowIfCancellationRequested();
                if (plan.Calendar.Hours(d) > 0) lag--;
            }
            return lag;
        }

        private int Latest(ProjectTask task, Dictionary<Guid, int>? latest)
        {
            // Project completion and finish links bound the exclusive finish. Start links bound the start.
            int limit = Previous(task, horizon, task.Duration);
            foreach (var link in outgoing[task.Id])
            {
                var successor = tasks[link.Successor];
                int bound = latest?[successor.Id] ?? spans[successor.Id].Start;
                if (ToFinish(link))
                {
                    if (latest is null) bound = spans[successor.Id].End;
                    else for (int d = 0; d < successor.Duration; d++) bound = Next(successor, bound) + 1;
                }
                bound -= link.Lag;
                limit = Math.Min(limit, FromFinish(link) ? Previous(task, Math.Min(days.Count, bound), task.Duration) : bound);
            }
            if (task.Rule is StartRule.FixedStart or StartRule.FixedFinish) limit = spans[task.Id].Start;
            return Previous(task, Math.Min(limit + 1, days.Count), 1);
        }

        private static bool FromFinish(TaskLink link) => link.Type is LinkType.FinishStart or LinkType.FinishFinish;
        private static bool ToFinish(TaskLink link) => link.Type is LinkType.StartFinish or LinkType.FinishFinish;

        private int Index(DateOnly date)
        {
            int index = days.BinarySearch(date);
            return index < 0 ? ~index : index;
        }

        private decimal Hours(ProjectTask task, int index)
        {
            if (--budget < 0) throw new InvalidDataException("排程计算量超出上限，请缩小计划或调整日历。");
            if ((budget & 1023) == 0) token.ThrowIfCancellationRequested();
            DateOnly date = days[index];
            decimal hours = plan.Calendar.Hours(date);
            if (task.Calendar is { } personal) hours = Math.Min(hours, personal.Hours(date));
            foreach (var assignment in task.Assignments)
                if (resources[assignment.ResourceId].Calendar is { } calendar)
                    hours = Math.Min(hours, calendar.Hours(date));
            return hours;
        }

        private int Next(ProjectTask task, int day)
        {
            while (day < days.Count && Hours(task, day) == 0) day++;
            return day < days.Count ? day : throw new InvalidDataException($"“{task.Name}”在项目起点后 100 年内没有可用工作日。");
        }

        private int Previous(ProjectTask task, int boundary, int count)
        {
            int day = Math.Min(days.Count, boundary);
            while (day > 0 && count > 0)
                if (Hours(task, --day) > 0) count--;
            return day;
        }

        private TaskSchedule Leaf(ProjectTask task, SpanDays span, int total, int free, BaselineEntry? baseline)
        {
            decimal portion = task.Progress / 100m;
            decimal work = 0, cost = task.FixedCost;
            int elapsed = 0;
            decimal planned = 0;
            int day = span.Start;
            for (int d = 0; d < task.Duration; d++, day++)
            {
                day = Next(task, day);
                bool due = days[day] <= plan.StatusDate;
                if (due) elapsed++;
                foreach (var a in task.Assignments)
                {
                    var resource = resources[a.ResourceId];
                    decimal units = a.Units * (a.Profile switch
                    {
                        WorkProfile.FrontLoaded => 2m * (task.Duration - d) / (task.Duration + 1),
                        WorkProfile.BackLoaded => 2m * (d + 1) / (task.Duration + 1),
                        _ => 1m
                    });
                    decimal hours = resource.Kind == ResourceKind.Material ? 0 : units * Hours(task, day);
                    decimal price = (resource.Kind == ResourceKind.Material ? units : hours) * resource.Rate;
                    if (!loads.TryGetValue((resource.Id, day), out var usage)) loads[(resource.Id, day)] = usage = [];
                    usage.Add(new(task.Id, units, hours, price));
                    work += hours;
                    cost += price;
                    if (due) planned += price;
                }
            }
            decimal progress = task.Duration == 0 ? (days[span.Start] <= plan.StatusDate ? 1 : 0) : (decimal)elapsed / task.Duration;
            planned += task.FixedCost * progress;
            return new(task, "", 0, false, days[span.Start], days[Math.Max(span.Start, span.End - 1)],
                task.Duration, (int)decimal.Ceiling(task.Duration * (1 - portion)), task.Progress, total, free, work,
                task.ActualHours ?? work * portion, cost, planned, cost * portion, task.ActualCost ?? cost * portion, baseline);
        }
    }
}
