using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Project;

public sealed partial class ProjectWorkspace
{
    private sealed partial class View
    {
        private static readonly string[] LinkCodes = ["FS", "SS", "FF", "SF"];
        private readonly Dictionary<string, string> fields = [];
        private int ruleIndex, kindIndex, profileIndex;
        private bool filling;
        private string initialPeople = "", initialHolidays = "", initialLinks = "";
        private string Read([CallerMemberName] string key = "") => fields.GetValueOrDefault(key, "");
        private void Edit(string? value, [CallerMemberName] string key = "")
        {
            value ??= "";
            if (Read(key) == value) return;
            fields[key] = value;
            MarkDirty();
            Notify(key);
        }

        private void MarkDirty()
        {
            if (filling || Dirty || Session is null) return;
            Dirty = true;
            Message = "更改尚未应用";
            NotifyMany(nameof(CanUndo), nameof(CanRedo), nameof(CanLevel), nameof(CanBaseline));
        }

        public int RuleIndex
        {
            get => ruleIndex;
            set { if (value >= 0 && Set(ref ruleIndex, value)) MarkDirty(); }
        }
        public int KindIndex
        {
            get => kindIndex;
            set { if (value >= 0 && Set(ref kindIndex, value)) MarkDirty(); }
        }
        public int ProfileIndex
        {
            get => profileIndex;
            set { if (value >= 0 && Set(ref profileIndex, value)) MarkDirty(); }
        }
        public string ResourceName { get => Read(); set => Edit(value); }
        public string Capacity { get => Read(); set => Edit(value); }
        public string Rate { get => Read(); set => Edit(value); }
        public string Priority { get => Read(); set => Edit(value); }
        public string TaskName { get => Read(); set => Edit(value); }
        public string Duration { get => Read(); set => Edit(value); }
        public string Progress { get => Read(); set { Edit(value); Notify(nameof(StatusLabel)); } }
        public string Parent { get => Read(); set => Edit(value); }
        public string Predecessors { get => Read(); set => Edit(value); }
        public string People { get => Read(); set => Edit(value); }
        public string Deadline { get => Read(); set => Edit(value); }
        public string Constraint { get => Read(); set => Edit(value); }
        public string Amount { get => Read(); set => Edit(value); }
        public string Hours { get => Read(); set => Edit(value); }
        public string Paid { get => Read(); set => Edit(value); }
        public string PlanName { get => Read(); set => Edit(value); }
        public string StartDate { get => Read(); set => Edit(value); }
        public string StatusDate { get => Read(); set => Edit(value); }
        public string Holidays { get => Read(); set => Edit(value); }

        private void FillFields()
        {
            filling = true;
            try
            {
                PlanName = Plan.Name;
                StartDate = Date(Plan.Start);
                StatusDate = Date(Plan.StatusDate);
                Holidays = initialHolidays = string.Join(", ", Plan.Calendar.Exceptions.Where(p => p.Value == 0)
                    .OrderBy(p => p.Key).Select(p => Date(p.Key)));
                if (Resource is { } resource)
                {
                    ResourceName = resource.Name;
                    Capacity = Number(resource.Capacity);
                    Rate = Number(resource.Rate);
                    KindIndex = (int)resource.Kind;
                }
                FillBoardFields();
                if (Current is not { } row) return;
                var task = row.Task;
                Priority = task.Priority.ToString();
                ProfileIndex = 0;
                TaskName = task.Name;
                Duration = row.Duration.ToString();
                Progress = task.Progress.ToString();
                RuleIndex = (int)task.Rule;
                Parent = Schedule.Rows.FirstOrDefault(r => r.Task.Id == task.ParentId)?.Outline ?? "";
                Constraint = Date(task.Constraint);
                Deadline = Date(task.Deadline);
                Amount = Number(task.FixedCost);
                Hours = Number(task.ActualHours);
                Paid = Number(task.ActualCost);
                Predecessors = initialLinks = string.Join(", ", Plan.Links.Where(link => link.Successor == selected)
                    .Select(link => Schedule.Rows.First(r => r.Task.Id == link.Predecessor).Outline +
                        LinkCodes[(int)link.Type] + (link.Lag == 0 ? "" : link.Lag.ToString("+0;-0"))));
                People = initialPeople = string.Join(", ", task.Assignments.Select(a =>
                    Plan.Resources.First(r => r.Id == a.ResourceId).Name + (a.Units == 1 ? "" : "@" + Number(a.Units))));
            }
            finally { filling = Dirty = false; }
        }

        private static string Date(DateOnly? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";
        private static string Number(decimal? amount) => amount?.ToString(CultureInfo.InvariantCulture) ?? "";
        private static DateOnly? ParseDate(string value, string name)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            return DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                ? date : throw new InvalidDataException($"{name}请使用 yyyy-MM-dd 格式。");
        }

        private static decimal? ParseNumber(string value, string name)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            return decimal.TryParse(value.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount)
                ? amount : throw new InvalidDataException($"{name}请填写非负数。");
        }

        private static string[] Split(string value) => value.Split([',', '，'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        private Guid Find(string code) => Schedule.Rows.FirstOrDefault(row => row.Outline == code)?.Task.Id
            ?? throw new InvalidDataException($"找不到编号为 {code} 的任务。");

        private TaskLink ParseLink(string text, Guid successor)
        {
            string value = text.Replace(" ", "").ToUpperInvariant();
            int length = 0;
            while (length < value.Length && (char.IsAsciiDigit(value[length]) || value[length] == '.')) length++;
            Guid predecessor = Find(value[..length]);
            if (length == value.Length) return new(predecessor, successor);
            if (length + 2 > value.Length) throw new InvalidDataException("关系可用 FS、SS、FF 或 SF。");
            int type = Array.IndexOf(LinkCodes, value.Substring(length, 2));
            string tail = value[(length + 2)..];
            int lag = 0;
            if (type < 0 || tail.Length > 0 && (tail[0] is not ('+' or '-') || !int.TryParse(tail, out lag)))
                throw new InvalidDataException($"前置关系“{text}”无效，例如 1.2FS+1。");
            return new(predecessor, successor, (LinkType)type, lag);
        }

        private Task<ProjectSchedule> Commit()
        {
            var plan = Plan;
            if (BoardCurrent && !settings && tool != BoardTool.Card) return CommitBoardTool();
            if (settings)
            {
                var calendar = plan.Calendar;
                if (Holidays != initialHolidays)
                {
                    var dates = calendar.Exceptions.RemoveRange(calendar.Exceptions.Where(p => p.Value == 0).Select(p => p.Key));
                    foreach (string day in Split(Holidays)) dates = dates.SetItem(ParseDate(day, "休息日")!.Value, 0);
                    calendar = calendar with { Exceptions = dates };
                }
                return Session!.ApplyAsync(plan with
                {
                    Name = PlanName.Trim(), Start = ParseDate(StartDate, "开始日期") ?? throw new InvalidDataException("请填写开始日期。"),
                    StatusDate = ParseDate(StatusDate, "状态日期") ?? throw new InvalidDataException("请填写状态日期。"),
                    Calendar = calendar
                }, token);
            }

            if (Resource is { } edited)
            {
                string name = ResourceName.Trim();
                if (name != edited.Name && (name.IndexOfAny([',', '，', '@']) >= 0 || plan.Resources.Any(r => r.Name == name)))
                    throw new InvalidDataException("资源名称需唯一，不能包含逗号或 @。");
                var updated = edited with
                {
                    Name = name, Capacity = ParseNumber(Capacity, "容量") ?? 0,
                    Rate = ParseNumber(Rate, "费率") ?? 0, Kind = (ResourceKind)KindIndex
                };
                return Session!.ApplyAsync(plan with { Resources = plan.Resources.Replace(edited, updated) }, token);
            }
            var row = Current ?? throw new InvalidOperationException("请选择一项任务。");
            var task = row.Task with { Name = TaskName.Trim(), ParentId = string.IsNullOrWhiteSpace(Parent) ? null : Find(Parent.Trim()) };
            if (!row.Summary)
            {
                if (!int.TryParse(Duration, out int days) || !int.TryParse(Progress, out int percent))
                    throw new InvalidDataException("工期和进度请填写整数。");
                if (!int.TryParse(Priority, out int priority) || priority is < 0 or > 1000)
                    throw new InvalidDataException("调平优先级请填写 0 至 1000 的整数。");
                task = task with
                {
                    Duration = days, Progress = percent, Rule = (StartRule)RuleIndex, Priority = priority,
                    Constraint = RuleIndex == 0 ? null : ParseDate(Constraint, "约束日期"),
                    Deadline = ParseDate(Deadline, "截止日期"), FixedCost = ParseNumber(Amount, "固定成本") ?? 0,
                    ActualHours = ParseNumber(Hours, "实际工时"), ActualCost = ParseNumber(Paid, "实际成本")
                };
                if (People != initialPeople)
                {
                    var allocations = ImmutableArray.CreateBuilder<Assignment>();
                    foreach (var entry in Split(People))
                    {
                        string[] parts = entry.Split('@', StringSplitOptions.TrimEntries);
                        if (parts.Length > 2 || parts[0].Length == 0) throw new InvalidDataException("资源分配示例为 设计@0.5, 开发。");
                        decimal units = parts.Length == 1 ? 1 : ParseNumber(parts[1], "资源单位") ?? 1;
                        var matches = plan.Resources.Where(r => r.Name == parts[0]).ToArray();
                        if (matches.Length > 1) throw new InvalidDataException("有多项资源同名，无法确定分配对象。");
                        var resource = matches.FirstOrDefault() ?? new ProjectResource(Guid.NewGuid(), parts[0]);
                        if (matches.Length == 0) plan = plan with { Resources = plan.Resources.Add(resource) };
                        var previous = task.Assignments.FirstOrDefault(a => a.ResourceId == resource.Id);
                        allocations.Add(new(resource.Id, units, previous?.Profile ?? WorkProfile.Uniform));
                    }
                    task = task with { Assignments = allocations.ToImmutable() };
                }
                if (ProfileIndex > 0) task = task with
                {
                    Assignments = [.. task.Assignments.Select(a => a with { Profile = (WorkProfile)(ProfileIndex - 1) })]
                };
                if (Predecessors != initialLinks) plan = plan with
                {
                    Links = [.. plan.Links.Where(link => link.Successor != task.Id),
                        .. Split(Predecessors).Select(item => ParseLink(item, task.Id))]
                };
            }
            if (BoardCurrent) task = ReadCard(task);
            return Session!.ApplyAsync(plan with { Tasks = plan.Tasks.Replace(row.Task, task) }, token);
        }

        private async Task<ProjectSchedule> AddTask(Guid? bucket = null)
        {
            var added = new ProjectTask(Guid.NewGuid(), $"新任务 {Plan.Tasks.Length + 1}")
            {
                Card = new() { BucketId = bucket, SprintId = BoardCurrent ? sprintFilter : null }
            };
            var result = await Session!.ApplyAsync(Plan with { Tasks = Plan.Tasks.Add(added) }, token);
            selected = added.Id;
            if (!BoardCurrent) mode = 0;
            else { BoardSearch = ""; RevealTask(result, added.Id); }
            page = (result.Rows.Length - 1) / PageSize;
            return result;
        }

        private Task<ProjectSchedule> RemoveTask()
        {
            var task = Current is { Summary: false } row ? row.Task : throw new InvalidOperationException("请选择具体任务。");
            return Session!.ApplyAsync(Plan with
            {
                Tasks = Plan.Tasks.Remove(task),
                Links = Plan.Links.RemoveAll(link => link.Predecessor == task.Id || link.Successor == task.Id)
            }, token);
        }

        private async Task<ProjectSchedule> LoadSample()
        {
            if (!Plan.Tasks.IsEmpty || !Plan.Resources.IsEmpty || !Plan.Baselines.IsEmpty || !Plan.Buckets.IsEmpty || !Plan.Sprints.IsEmpty)
                throw new InvalidOperationException("仅可在空计划中载入示例。");
            var studio = new ProjectResource(Guid.NewGuid(), "设计组", Rate: 120);
            var developer = new ProjectResource(Guid.NewGuid(), "工程组", Rate: 160);
            var stage = new ProjectTask(Guid.NewGuid(), "产品发布");
            var kickoff = new ProjectTask(Guid.NewGuid(), "确认范围", 2, stage.Id, 100) { Assignments = [new(studio.Id)] };
            var design = new ProjectTask(Guid.NewGuid(), "交互与视觉", 4, stage.Id, 65) { Assignments = [new(studio.Id)] };
            var build = new ProjectTask(Guid.NewGuid(), "核心功能开发", 6, stage.Id, 35) { Assignments = [new(developer.Id)] };
            var guide = new ProjectTask(Guid.NewGuid(), "发布指南", 3, stage.Id) { Assignments = [new(studio.Id)] };
            var review = new ProjectTask(Guid.NewGuid(), "体验验收", 2, stage.Id) { Assignments = [new(studio.Id)] };
            var launch = new ProjectTask(Guid.NewGuid(), "正式发布", 0, stage.Id);
            var active = new ProjectBucket(Guid.NewGuid(), "正在推进");
            var delivery = new ProjectBucket(Guid.NewGuid(), "验收与交付");
            var sprint = new ProjectSprint(Guid.NewGuid(), "第一轮", Plan.Start, Plan.Start.AddDays(13));
            kickoff = kickoff with { Card = new() { BucketId = delivery.Id, Labels = ["需求"], SprintId = sprint.Id } };
            design = design with { Card = new()
            {
                BucketId = active.Id, SprintId = sprint.Id, Labels = ["设计", "体验"],
                Checklist = [new(Guid.NewGuid(), "确认交互流程", true), new(Guid.NewGuid(), "检查视觉细节")],
                Notes = "验收前整理关键页面和交互说明。"
            } };
            build = build with { Card = new() { BucketId = active.Id, SprintId = sprint.Id, Labels = ["开发"] } };
            guide = guide with { Card = new() { Labels = ["内容"], SprintId = sprint.Id } };
            review = review with { Card = new() { BucketId = delivery.Id, Labels = ["测试"] } };
            launch = launch with { Card = new() { Labels = ["里程碑"] } };
            var example = Plan with
            {
                Buckets = [active, delivery], Sprints = [sprint],
                Name = "产品发布计划", StatusDate = Plan.Start.AddDays(6), Resources = [studio, developer],
                Tasks = [stage, kickoff, design, build, guide, review, launch],
                Links = [new(kickoff.Id, design.Id), new(design.Id, build.Id, LinkType.StartStart, 1),
                    new(design.Id, guide.Id, Lag: -1), new(build.Id, review.Id), new(guide.Id, review.Id), new(review.Id, launch.Id)]
            };
            var result = await Session!.ApplyAsync(example, token);
            selected = design.Id;
            if (!BoardCurrent) mode = 0;
            page = 0;
            return result;
        }
    }
}
