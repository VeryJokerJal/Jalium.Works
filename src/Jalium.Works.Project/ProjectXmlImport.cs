using System.Collections.Immutable;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace Jalium.Works.Project;

internal sealed partial class ProjectImport
{
    private static readonly XNamespace P = "http://schemas.microsoft.com/project";

    private ProjectTask XmlTask(XElement x, Guid id, Guid? parent, bool summary, int minutes)
    {
        string location = XmlLocation(x);
        string name = Field(x, "Name") ?? location;
        int kind = Number(x, "ConstraintType", 0);
        var date = Day(Field(x, "ConstraintDate"));
        var rule = kind switch
        {
            2 => StartRule.FixedStart, 3 => StartRule.FixedFinish, 4 => StartRule.NotBefore,
            _ => StartRule.Automatic
        };
        if (summary || rule == StartRule.Automatic || date is null)
        {
            if (kind != 0 || date is not null)
                Loss(location, "约束", $"未保留约束类型 {kind} 和约束日期 {date:yyyy-MM-dd}，改为自动排程。");
            rule = StartRule.Automatic;
            date = null;
        }
        if (Flag(x, "Manual")) Loss(location, "手动排程", "手动时间改由排程器推导。");
        if (summary)
        {
            if (Number(x, "CalendarUID", -1) >= 0)
                Loss(location, "任务日历", "摘要从子任务推导日期，不保留独立日历。");
            if (Field(x, "Notes") is not null || Amount(x, "FixedCost") is > 0)
                Loss(location, "摘要", "摘要仅从子任务汇总，未保留说明和独立成本。");
            return new(id, name, ParentId: parent, Deadline: Day(Field(x, "Deadline")));
        }
        int duration = 0;
        if (!Flag(x, "Milestone"))
        {
            if (Field(x, "Duration") is { } length)
            {
                var time = XmlConvert.ToTimeSpan(length);
                if (time < TimeSpan.Zero) throw new InvalidDataException($"{location} 工期不能为负。");
                double days = time.TotalMinutes / minutes;
                duration = checked((int)Math.Ceiling(days));
                if (days != duration) Notice(location, "工期", $"不足整日的工期向上取整为 {duration} 个工作日。");
            }
            else
            {
                duration = 1;
                Notice(location, "工期", "未指定工期，按 1 个工作日排程。");
            }
        }
        decimal? actualHours = Field(x, "ActualWork") is { } actual
            ? (decimal)XmlConvert.ToTimeSpan(actual).TotalHours : null;
        return new(id, name, duration, parent, Number(x, "PercentComplete", 0), rule, date,
            Day(Field(x, "Deadline")), Amount(x, "FixedCost") ?? 0, actualHours, Amount(x, "ActualCost"),
            Number(x, "Priority", 500), CalendarFor(x, "任务日历")) { Card = new() { Notes = Field(x, "Notes") ?? "" } };
    }

    private ImmutableArray<TaskLink> XmlLinks(XElement[] rows, HashSet<Guid> summaries,
        Dictionary<int, Guid> ids, int minutes)
    {
        var result = ImmutableArray.CreateBuilder<TaskLink>();
        foreach (var row in rows)
        {
            var target = ids[Uid(row)];
            foreach (var link in row.Elements(P + "PredecessorLink"))
            {
                token.ThrowIfCancellationRequested();
                int from = Number(link, "PredecessorUID", -1);
                int kind = Number(link, "Type", 1);
                var location = $"{XmlLocation(row)} · 前置 {from}";
                if (Flag(link, "CrossProject") || !ids.TryGetValue(from, out var source) ||
                    summaries.Contains(target) || summaries.Contains(source) || kind is < 0 or > 3)
                {
                    Loss(location, "依赖", "跨项目、摘要、缺失任务或不受支持的依赖未迁移。");
                    continue;
                }
                var type = kind switch
                {
                    0 => LinkType.FinishFinish, 1 => LinkType.FinishStart,
                    2 => LinkType.StartFinish, _ => LinkType.StartStart
                };
                int lag = Number(link, "LinkLag", 0);
                // Project serialises LinkLag as tenths of a minute. Preserve the sign for leads.
                double days = lag / (10d * minutes);
                int rounded = (int)Math.Round(days, MidpointRounding.AwayFromZero);
                if (rounded != days) Notice(location, "延迟", $"延迟量已四舍五入为 {rounded} 个工作日。");
                if (result.Count >= 15000) throw new InvalidDataException("依赖超过 15,000 条。");
                result.Add(new(source, target, type, rounded));
            }
        }
        return result.ToImmutable();
    }

    private void XmlAssignments(XElement root, List<ProjectTask> tasks, HashSet<Guid> summaries,
        Dictionary<int, Guid> ids, Dictionary<int, ProjectResource> resources)
    {
        var indices = tasks.Select((t, i) => (t.Id, i)).ToDictionary(p => p.Id, p => p.i);
        foreach (var x in root.Element(P + "Assignments")?.Elements(P + "Assignment") ?? [])
        {
            token.ThrowIfCancellationRequested();
            int resource = Number(x, "ResourceUID", -1);
            int uid = Number(x, "TaskUID", -1);
            if (resource is 0 or -65535) continue; // Unassigned placeholder.
            if (!ids.TryGetValue(uid, out var id) || !resources.TryGetValue(resource, out var res) ||
                summaries.Contains(id) || tasks[indices[id]].Duration == 0)
            {
                Loss(XmlLocation(x), "资源分配", $"任务 {uid} 与资源 {resource} 的分配无法保留。");
                continue;
            }
            var task = tasks[indices[id]];
            if (task.Assignments.Length >= 32) throw new InvalidDataException($"任务 {uid} 的资源分配超过 32 项。");
            if (x.Element(P + "TimephasedData") is not null || Number(x, "WorkContour", 0) != 0)
                Loss(XmlLocation(x), "资源曲线", "原有分时工量改为均匀分配。");
            tasks[indices[id]] = task with
            {
                Assignments = task.Assignments.Add(new(res.Id, Amount(x, "Units") ?? 1))
            };
        }
    }

    private static string? Field(XElement element, string name)
    {
        var child = element.Element(P + name);
        if (child is null) return null;
        if (child.HasElements || child.ElementsAfterSelf(P + name).Any())
            throw new InvalidDataException($"字段 {name} 重复或包含无效内容。");
        string value = child.Value.Trim();
        return value.Length == 0 ? null : value;
    }

    private static int Number(XElement x, string name, int fallback) =>
        Field(x, name) is { } s ? int.Parse(s, NumberStyles.Integer, Invariant) : fallback;
    private static decimal? Amount(XElement x, string name) => Field(x, name) is { } s
        ? decimal.Parse(s, NumberStyles.Float, Invariant) : null;
    private static bool Flag(XElement x, string name) => Field(x, name) is { } s && XmlConvert.ToBoolean(s);
    private static int Uid(XElement x) => Number(x, "UID", -1);
    private static string XmlLocation(XElement x) => x.Name == P + "Task" ? $"任务 {Uid(x)}" :
        x.Name == P + "Resource" ? $"资源 {Uid(x)}" : x.Name == P + "Assignment" ? $"分配 {Uid(x)}" : "项目";

    private ProjectPlan ReadXml(byte[] input)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
            IgnoreComments = true, IgnoreProcessingInstructions = true, MaxCharactersInDocument = MaxBytes
        };
        using var stream = new MemoryStream(input, false);
        // Bound the tree before materialising any elements, including unsupported extension subtrees.
        using (var probe = XmlReader.Create(stream, settings))
        {
            int nodes = 0;
            while (probe.Read())
            {
                token.ThrowIfCancellationRequested();
                nodes += 1 + probe.AttributeCount;
                if (probe.Depth > 64 || nodes > 600_000)
                    throw new InvalidDataException("Project XML 的深度或节点数量超出限制。");
            }
        }
        stream.Position = 0;
        using var reader = XmlReader.Create(stream, settings);
        var root = XElement.Load(reader);
        if (root.Name != P + "Project") throw new InvalidDataException("请选择带有 Project 命名空间的项目 XML。");
        var all = root.Element(P + "Tasks")?.Elements(P + "Task").ToArray()
            ?? throw new InvalidDataException("项目缺少任务集合。");
        if (all.Length > 3001) throw new InvalidDataException("可迁移的任务数量超过 3,000。");
        foreach (var container in new[] { "Tasks", "Resources", "Assignments", "Calendars" })
            if (root.Elements(P + container).Skip(1).Any()) throw new InvalidDataException($"集合 {container} 重复。");

        var locations = new Dictionary<XElement, string>();
        string LocationOf(XElement node)
        {
            if (!locations.TryGetValue(node, out var value)) locations.Add(node, value = XmlLocation(node));
            return value;
        }
        foreach (var item in root.DescendantsAndSelf())
        {
            token.ThrowIfCancellationRequested();
            string key = item.Name.LocalName;
            if (key.Contains("macro", StringComparison.OrdinalIgnoreCase) ||
                key.Contains("vba", StringComparison.OrdinalIgnoreCase))
                Loss(LocationOf(item.Ancestors().FirstOrDefault(a => a.Name == P + "Task" ||
                    a.Name == P + "Resource") ?? root), "宏", $"{Clean(key)} 未执行，也不会写入新计划。");
            if (item.Name == P + "Baseline" && item.Parent?.Name != P + "Task")
                Loss(LocationOf(item.Parent ?? root), "基线", $"仅迁移任务基线，忽略此处的基线 {Number(item, "Number", 0)}。");
        }
        int minutes = Number(root, "MinutesPerDay", 480);
        if (minutes is < 1 or > 1440) throw new InvalidDataException("每天工作分钟数超出范围。");
        var start = Day(Field(root, "StartDate")) ?? all.Select(t => Day(Field(t, "Start"))).Min()
            ?? throw new InvalidDataException("源计划缺少项目或任务开始日期。");
        var status = Day(Field(root, "StatusDate")) ?? start;
        var plan = ProjectSdk.Create(Field(root, "Title") ?? Field(root, "Name") ?? "导入的项目", start);
        var standard = WorkCalendar.Standard with { HoursPerDay = minutes / 60m };
        ReadCalendars(root, standard);
        var calendar = CalendarFor(root, "项目日历") ?? standard;
        Notice("项目", "排程", $"用{Clean(calendar.Name)}重新排程，按每天 {minutes} 分钟换算工期。仅保留本地日期，分时工量和自定义字段不参与排程。");

        var resources = new Dictionary<int, ProjectResource>();
        foreach (var r in root.Element(P + "Resources")?.Elements(P + "Resource") ?? [])
        {
            token.ThrowIfCancellationRequested();
            int uid = Uid(r);
            string location = XmlLocation(r);
            if (uid == 0 || Flag(r, "IsNull")) continue;
            if (uid < 1 || resources.ContainsKey(uid) || resources.Count >= 1000)
                throw new InvalidDataException($"{location} 编号无效、重复或资源数量超出限制。");
            if (Number(r, "Type", 1) is not (0 or 1))
            {
                Loss(location, "资源类型", "不支持该资源类型，已忽略资源及其分配。");
                if (Number(r, "CalendarUID", -1) >= 0) Loss(location, "资源日历", "该资源的日历未迁移。");
                continue;
            }
            decimal rate = Amount(r, "StandardRate") ?? 0;
            bool material = Number(r, "Type", 1) == 0;
            if (material && rate != 0)
            {
                Loss(location, "材料费率", "材料计价单位无法转换，费率改为零。");
                rate = 0;
            }
            resources.Add(uid, new(Guid.NewGuid(), Field(r, "Name") ?? location, Amount(r, "MaxUnits") ?? 1,
                rate, material ? ResourceKind.Material : ResourceKind.Person, CalendarFor(r, "资源日历")));
        }

        var rows = all.Where(t => Uid(t) != 0 && !Flag(t, "IsNull")).ToArray();
        if (rows.Length == 0) throw new InvalidDataException("未发现可迁移的 Project 任务，请检查任务和命名空间。");
        var ids = new Dictionary<int, Guid>();
        foreach (var row in rows)
            if (Uid(row) < 1 || !ids.TryAdd(Uid(row), Guid.NewGuid()))
                throw new InvalidDataException("任务编号无效或重复。");
        foreach (var skipped in all.Except(rows))
        {
            foreach (var b in skipped.Elements(P + "Baseline"))
                Loss(XmlLocation(skipped), "基线", $"项目摘要或空行的基线 {Number(b, "Number", 0)} 不会迁移。");
            if (Number(skipped, "ConstraintType", 0) != 0 || Field(skipped, "ConstraintDate") is not null)
                Loss(XmlLocation(skipped), "约束", "项目摘要或空行的约束不会迁移。");
        }
        var tasks = new List<ProjectTask>();
        var parents = new Guid[33];
        var baselines = new SortedDictionary<int, Dictionary<Guid, BaselineEntry>>();
        var levels = rows.Select(t => Number(t, "OutlineLevel", 1)).ToArray();
        for (int index = 0; index < rows.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var x = rows[index];
            string location = XmlLocation(x);
            int level = levels[index];
            if (level is < 1 or > 32 || level > (index == 0 ? 1 : levels[index - 1] + 1))
                throw new InvalidDataException($"{location} 大纲层级缺少上级任务或超过 32 层。");
            var id = parents[level] = ids[Uid(x)];
            bool summary = index + 1 < rows.Length && levels[index + 1] > level;
            Guid? parent = level > 1 ? parents[level - 1] : null;
            dates[id] = (location, Day(Field(x, "Start")), Day(Field(x, "Finish")));
            tasks.Add(XmlTask(x, id, parent, summary, minutes));
            foreach (var b in x.Elements(P + "Baseline"))
            {
                int n = Number(b, "Number", 0);
                if (n is < 0 or > 10 || Day(Field(b, "Start")) is not { } from ||
                    Day(Field(b, "Finish")) is not { } to || to < from)
                {
                    Loss(location, "基线", $"基线 {n} 编号或日期无效，无法保留该条目。");
                    continue;
                }
                if (!baselines.TryGetValue(n, out var entries)) baselines[n] = entries = [];
                var cost = Amount(b, "Cost");
                if (cost is null) Loss(location, "基线", $"基线 {n} 没有成本，按零处理。");
                if (!entries.TryAdd(id, new(id, from, to, cost ?? 0)))
                    Loss(location, "基线", $"基线 {n} 重复，保留第一条。");
                if (b.Elements().Any(e => e.Name.LocalName is not ("Number" or "Start" or "Finish" or "Cost")))
                    Loss(location, "基线", $"基线 {n} 仅保留日期和成本，其他字段未迁移。");
            }
        }
        var summaries = tasks.Where(t => t.ParentId.HasValue).Select(t => t.ParentId!.Value).ToHashSet();
        var links = XmlLinks(rows, summaries, ids, minutes);
        XmlAssignments(root, tasks, summaries, ids, resources);
        return plan with
        {
            Calendar = calendar, StatusDate = status, Resources = [.. resources.Values], Tasks = [.. tasks], Links = links,
            Baselines = [.. baselines.Select(p => new ProjectBaseline($"基线 {p.Key}", status, [.. p.Value.Values]))]
        };
    }
}
