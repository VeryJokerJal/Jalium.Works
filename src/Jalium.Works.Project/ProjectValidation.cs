namespace Jalium.Works.Project;

public static partial class ProjectSdk
{
    private sealed partial class Scheduler
    {
        private void Validate()
        {
            ArgumentNullException.ThrowIfNull(plan);
            if (plan.Format != 2 || plan.Id == Guid.Empty || !ValidName(plan.Name) || plan.Start.Year > 9899 ||
                plan.Revision is < 0 or long.MaxValue || plan.Tasks.IsDefault || plan.Tasks.Length > 3000 ||
                plan.Links.IsDefault || plan.Links.Length > 15000 || plan.Resources.IsDefault || plan.Resources.Length > 1000 ||
                plan.Baselines.IsDefault || plan.Baselines.Length > 11 || plan.Calendar is null)
                throw new InvalidDataException("项目格式、名称、日期或计划规模无效。");
            ValidateCalendar(plan.Calendar);
            foreach (var r in plan.Resources)
            {
                if (r is null || r.Id == Guid.Empty || !resources.TryAdd(r.Id, r) || !ValidName(r.Name) ||
                    r.Capacity is <= 0 or > 10000 || r.Rate is < 0 or > 100000000 || !Enum.IsDefined(r.Kind))
                    throw new InvalidDataException("资源编号、单位或费率无效。");
                ValidateCalendar(r.Calendar);
            }
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var b in plan.Baselines)
            {
                if (b is null || !ValidName(b.Name) || b.Name.Length > 80 || !names.Add(b.Name) ||
                    b.Entries.IsDefault || b.Entries.Length > 3000 ||
                    b.Entries.Any(e => e is null || e.TaskId == Guid.Empty || e.Finish < e.Start || e.Cost < 0) ||
                    b.Entries.DistinctBy(e => e.TaskId).Count() != b.Entries.Length)
                    throw new InvalidDataException("基线名称或任务快照无效。");
            }
            int effort = 0;
            foreach (var task in plan.Tasks)
            {
                if (task is null || task.Id == Guid.Empty || !tasks.TryAdd(task.Id, task) ||
                    !ValidName(task.Name) || task.Duration is < 0 or > 5000 ||
                    task.Progress is < 0 or > 100 || task.Priority is < 0 or > 1000 ||
                    task.FixedCost is < 0 or > 1000000000000 || task.ActualCost is < 0 or > 1000000000000 ||
                    task.ActualHours is < 0 or > 100000000 || !Enum.IsDefined(task.Rule) ||
                    (task.Rule == StartRule.Automatic) != (task.Constraint is null) ||
                    task.Assignments.IsDefault || task.Assignments.Length > 32)
                    throw new InvalidDataException("任务名称、工期、约束、成本或进度无效。");
                ValidateCalendar(task.Calendar);
                if (task.Duration == 0 && !task.Assignments.IsEmpty)
                    throw new InvalidDataException($"里程碑“{task.Name}”不能分配工时或材料。");
                var assigned = new HashSet<Guid>();
                foreach (var a in task.Assignments)
                    if (a is null || !resources.ContainsKey(a.ResourceId) || !assigned.Add(a.ResourceId) ||
                        a.Units is <= 0 or > 10000 || !Enum.IsDefined(a.Profile))
                        throw new InvalidDataException($"“{task.Name}”的资源分配无效或重复。");
                effort += task.Duration * Math.Max(1, task.Assignments.Length);
                if (effort > 250000) throw new InvalidDataException("单个计划最多支持 25 万个任务或资源工作日。");
                Guid parent = task.ParentId ?? Guid.Empty;
                if (!children.TryGetValue(parent, out var list)) children[parent] = list = [];
                list.Add(task.Id);
                incoming.Add(task.Id, []);
                outgoing.Add(task.Id, []);
            }
            foreach (var task in plan.Tasks)
            {
                if (task.ParentId is { } parent && !tasks.ContainsKey(parent))
                    throw new InvalidDataException($"“{task.Name}”引用了不存在的父任务。");
                if (children.ContainsKey(task.Id) && (task.Progress != 0 || task.Rule != StartRule.Automatic ||
                    task.FixedCost != 0 || task.ActualCost is not null || task.ActualHours is not null ||
                    task.Calendar is not null || !task.Assignments.IsEmpty))
                    throw new InvalidDataException($"摘要“{task.Name}”由子任务汇总，请先移除独立进度、分配、约束和成本。");
            }
            Visit(Guid.Empty, "", 0);
            if (outline.Count != tasks.Count) throw new InvalidDataException("父任务层级存在环路，请检查所属摘要。");
            ProjectBoardRules.Validate(plan, children.Keys, token);
            var seen = new HashSet<(Guid, Guid)>();
            foreach (var link in plan.Links)
            {
                if (link is null || !tasks.ContainsKey(link.Predecessor) || !tasks.ContainsKey(link.Successor) ||
                    !seen.Add((link.Predecessor, link.Successor)) || !Enum.IsDefined(link.Type) || Math.Abs((long)link.Lag) > 5000)
                    throw new InvalidDataException("前置关系重复、引用不存在的任务或延迟量超限。");
                if (children.ContainsKey(link.Predecessor) || children.ContainsKey(link.Successor))
                    throw new InvalidDataException("依赖关系请连接到具体任务或里程碑，摘要日期由下级任务推导。");
                incoming[link.Successor].Add(link);
                outgoing[link.Predecessor].Add(link);
            }
        }

        private static bool ValidName(string? name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 200;

        private static void ValidateCalendar(WorkCalendar? calendar)
        {
            if (calendar is null) return;
            if (!ValidName(calendar.Name) || calendar.HoursPerDay is <= 0 or > 24 ||
                calendar.WorkingDays.IsDefaultOrEmpty || calendar.WorkingDays.Length > 7 ||
                calendar.WorkingDays.Any(d => !Enum.IsDefined(d)) ||
                calendar.WorkingDays.Distinct().Count() != calendar.WorkingDays.Length ||
                calendar.Exceptions is null || calendar.Exceptions.Count > 5000 ||
                calendar.Exceptions.Values.Any(h => h is < 0 or > 24))
                throw new InvalidDataException("工作周或例外工时无效，每日工时应在 0 到 24 之间。");
        }

        private void Visit(Guid parent, string prefix, int level)
        {
            if (!children.TryGetValue(parent, out var list)) return;
            if (level >= 32) throw new InvalidDataException("任务分解层级最多为 32 层。");
            for (int i = 0; i < list.Count; i++)
            {
                string label = prefix + (i + 1);
                outline.Add((list[i], label, level));
                Visit(list[i], label + ".", level + 1);
            }
        }

        private List<Guid> OrderTasks()
        {
            var pending = incoming.Where(p => !children.ContainsKey(p.Key)).ToDictionary(p => p.Key, p => p.Value.Count);
            var ready = new Queue<Guid>(pending.Where(p => p.Value == 0).Select(p => p.Key));
            var ordered = new List<Guid>();
            while (ready.TryDequeue(out var id))
            {
                ordered.Add(id);
                foreach (var link in outgoing[id])
                    if (--pending[link.Successor] == 0) ready.Enqueue(link.Successor);
            }
            if (ordered.Count == pending.Count) return ordered;

            // Trace only unresolved incoming edges to isolate an actual cycle from its downstream dependents.
            var trace = new List<Guid>();
            var visited = new HashSet<Guid>();
            var node = pending.First(p => p.Value > 0).Key;
            while (visited.Add(node))
            {
                trace.Add(node);
                node = incoming[node].First(link => pending[link.Predecessor] > 0).Predecessor;
            }
            var cycle = trace.Skip(trace.IndexOf(node)).Append(node).Reverse().Select(id => tasks[id].Name);
            throw new InvalidDataException("前置关系形成环路：" + string.Join(" → ", cycle));
        }
    }
}
