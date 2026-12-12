using System.Collections.Immutable;
using System.Text.Json;

namespace Jalium.Works.Project;

internal sealed partial class ProjectImport
{
    private static JsonElement Property(JsonElement item, string name)
    {
        if (item.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return default;
        if (item.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Planner 条目必须为 JSON 对象。");
        return item.TryGetProperty(name, out var value) ? value : default;
    }

    private static string? Text(JsonElement item, string name) => Property(item, name) switch
    {
        { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null } => null,
        { ValueKind: JsonValueKind.String } s => s.GetString(),
        _ => throw new InvalidDataException($"Planner 的 {Clean(name)} 应为字符串。")
    };

    private static int Integer(JsonElement item, string name, int fallback) => Property(item, name) switch
    {
        { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null } => fallback,
        { ValueKind: JsonValueKind.Number } n when n.TryGetInt32(out int value) => value,
        _ => throw new InvalidDataException($"Planner 的 {name} 应为整数。")
    };

    private static string Key(JsonElement item) => Text(item, "id") is { } id && ProjectBoardRules.Name(id, 150)
        ? id : throw new InvalidDataException("Planner 的任务或分组缺少有效编号。");

    private static IEnumerable<JsonProperty> Members(JsonElement item)
    {
        if (item.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) yield break;
        if (item.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Planner 的字段映射必须为对象。");
        foreach (var p in item.EnumerateObject())
            if (!p.Name.StartsWith('@') && !p.Name.Contains("@odata.", StringComparison.Ordinal)) yield return p;
    }

    private static IEnumerable<JsonElement> Collection(JsonElement collection, int limit)
    {
        if (collection.ValueKind == JsonValueKind.Object) collection = Property(collection, "value");
        if (collection.ValueKind != JsonValueKind.Array || collection.GetArrayLength() > limit)
            throw new InvalidDataException($"Planner 列表应为数组，最多 {limit} 项。");
        return collection.EnumerateArray().OrderBy(e => Text(e, "orderHint") ?? "", StringComparer.Ordinal);
    }

    private void ValidateJson(JsonElement value, ref int count)
    {
        if (++count > 250_000) throw new InvalidDataException("Planner 文件内容过多。");
        if (count % 1024 == 0) token.ThrowIfCancellationRequested();
        if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) ValidateJson(item, ref count);
        if (value.ValueKind != JsonValueKind.Object) return;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in value.EnumerateObject())
        {
            if (p.Name.Length > 1024 || !seen.Add(p.Name))
                throw new InvalidDataException("Planner JSON 字段名过长或重复。");
            if (p.Name == "@odata.nextLink" && p.Value.ValueKind != JsonValueKind.Null)
                throw new InvalidDataException("源数据包含未读取的分页，请先合并全部页面。");
            ValidateJson(p.Value, ref count);
        }
    }

    private ProjectPlan ReadPlanner(ReadOnlyMemory<byte> input)
    {
        if (input.Span.StartsWith("\uFEFF"u8)) input = input[3..];
        using var json = JsonDocument.Parse(input, new() { MaxDepth = 32 });
        var root = json.RootElement;
        int count = 0;
        ValidateJson(root, ref count);
        var list = Property(root, "tasks");
        var rows = Collection(list.ValueKind == JsonValueKind.Undefined ? root : list, 3000).ToArray();
        if (rows.Length == 0) throw new InvalidDataException("没有可以迁移的 Planner 任务。");
        var plan = Property(root, "plan");
        string? planId = Text(plan, "id") ?? rows.Select(t => Text(t, "planId")).FirstOrDefault(s => s is not null);
        if (!ProjectBoardRules.Name(planId, 150)) throw new InvalidDataException("需要 Planner 计划编号或任务的 planId。");
        string scope = "planner/" + planId;
        var start = Day(Text(root, "startDate")) ?? rows.Select(t => Day(Text(t, "startDateTime"))).Min();
        if (start is null)
        {
            start = DateOnly.FromDateTime(DateTime.Today);
            Notice("计划", "开始日期", $"未提供开始日期，采用本机日期 {start:yyyy-MM-dd}。");
        }
        var buckets = new Dictionary<string, ProjectBucket>(StringComparer.Ordinal);
        var bucketList = Property(root, "buckets");
        if (bucketList.ValueKind != JsonValueKind.Undefined)
            foreach (var b in Collection(bucketList, 64))
            {
                string key = Key(b);
                if (Text(b, "planId") is { } owner && owner != planId ||
                    !buckets.TryAdd(key, new(Id(scope + "/bucket", key), Text(b, "name") ?? key)))
                    throw new InvalidDataException("分组编号重复或分组不属于当前计划。");
            }
        var userNames = Members(Property(root, "users")).ToDictionary(p => p.Name,
            p => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! :
                throw new InvalidDataException("users 应将用户编号映射为名称。"));
        var categories = Property(root, "categoryDescriptions");
        if (Members(categories).Take(101).Count() > 100)
            throw new InvalidDataException("Planner 类别说明超过 100 项。");
        var resources = new Dictionary<string, ProjectResource>(StringComparer.Ordinal);
        var tasks = new List<ProjectTask>();
        Notice("计划", "排程", "每项任务先分配 1 个工作日。开始日期为最早开始限制，到期日为截止日期，使用源时间戳的当地日期。");
        foreach (var item in rows)
        {
            token.ThrowIfCancellationRequested();
            string key = Key(item), location = $"任务 {Clean(key)}";
            if (Text(item, "planId") is { } owner && owner != planId)
                throw new InvalidDataException($"{location} 属于其他计划。");
            string? bucketKey = Text(item, "bucketId");
            Guid? bucket = null;
            if (bucketKey is not null)
            {
                if (!buckets.TryGetValue(bucketKey, out var target))
                {
                    if (!ProjectBoardRules.Name(bucketKey, 150) || buckets.Count >= 64)
                        throw new InvalidDataException("分组编号无效或分组数超过 64。");
                    target = new(Id(scope + "/bucket", bucketKey), $"分组 {buckets.Count + 1}");
                    buckets.Add(bucketKey, target);
                    Notice(location, "分组名称", $"缺少分组定义，使用“{target.Name}”。");
                }
                bucket = target.Id;
            }
            var assignees = ImmutableArray.CreateBuilder<Assignment>();
            foreach (var member in Members(Property(item, "assignments")))
            {
                if (member.Value.ValueKind == JsonValueKind.Null) continue;
                if (!ProjectBoardRules.Name(member.Name, 150) || member.Value.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException($"{location} 的指派无效。");
                if (!resources.TryGetValue(member.Name, out var person))
                {
                    if (!userNames.TryGetValue(member.Name, out string? name))
                    {
                        name = member.Name;
                        Notice(location, "指派", "缺少显示名称，使用原用户编号。");
                    }
                    person = new(Id("planner/user", member.Name), name);
                    resources.Add(member.Name, person);
                }
                assignees.Add(new(person.Id));
            }
            var date = Day(Text(item, "startDateTime"));
            int priority = Integer(item, "priority", 5);
            if (priority is < 0 or > 10) throw new InvalidDataException($"{location} 的优先级超出范围。");
            var id = Id(scope + "/task", key);
            if (!dates.TryAdd(id, (location, date, null))) throw new InvalidDataException($"{location} 的编号重复。");
            tasks.Add(new(id, Text(item, "title") ?? location, Progress: Integer(item, "percentComplete", 0),
                Priority: (10 - priority) * 100, Deadline: Day(Text(item, "dueDateTime")),
                Rule: date.HasValue ? StartRule.NotBefore : StartRule.Automatic, Constraint: date)
            {
                Assignments = assignees.ToImmutable(),
                Card = PlannerCard(item, location, categories, id) with { BucketId = bucket, Rank = tasks.Count }
            });
        }
        return new(Id("planner/plan", planId!), Text(plan, "title") ?? "Planner 计划", start.Value, start.Value)
        {
            Tasks = [.. tasks], Buckets = [.. buckets.Values], Resources = [.. resources.Values]
        };
    }

    private ProjectCard PlannerCard(JsonElement item, string location, JsonElement categories, Guid id)
    {
        var labels = new List<string>();
        foreach (var c in Members(Property(item, "appliedCategories")))
        {
            if (c.Value.ValueKind is JsonValueKind.False or JsonValueKind.Null) continue;
            if (c.Value.ValueKind != JsonValueKind.True) throw new InvalidDataException($"{location} 的标签标记无效。");
            string label = Text(categories, c.Name) ?? c.Name;
            if (labels.Count >= 12 || !ProjectBoardRules.Name(label, 32) || label.Contains(',') ||
                label.Contains('，') || labels.Contains(label, StringComparer.OrdinalIgnoreCase))
                Loss(location, "标签", $"未保留重复、格式不符或超出数量限制的标签 {Clean(c.Name)}。");
            else labels.Add(label);
        }
        var details = Property(item, "details");
        if (Text(details, "id") is { } detailId && detailId != Key(item))
            throw new InvalidDataException($"{location} 的详细信息属于其他任务。");
        var checks = new List<ProjectCheck>();
        foreach (var entry in Members(Property(details, "checklist"))
            .OrderBy(c => Text(c.Value, "orderHint") ?? "", StringComparer.Ordinal))
        {
            if (entry.Value.ValueKind == JsonValueKind.Null) continue;
            var state = Property(entry.Value, "isChecked").ValueKind;
            if (state is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Undefined))
                throw new InvalidDataException($"{location} 的检查项状态无效。");
            checks.Add(new(Id(id.ToString("N"), entry.Name),
                Text(entry.Value, "title") ?? throw new InvalidDataException($"{location} 的检查项缺少标题。"),
                state == JsonValueKind.True));
        }
        if (Integer(item, "checklistItemCount", checks.Count) != checks.Count)
            Loss(location, "检查清单", $"源计数与明细不一致，仅保留 {checks.Count} 条明细。");
        if (Integer(item, "referenceCount", 0) > 0 || Members(Property(details, "references")).Any())
            Loss(location, "外部附件", "未访问或下载外部引用，附件内容未迁移。");
        if (Text(item, "conversationThreadId") is not null)
            Loss(location, "讨论", "讨论串及其历史不包含在本地计划中。");
        string notes = Text(details, "description") ?? "";
        if (Property(item, "hasDescription").ValueKind == JsonValueKind.True && notes.Length == 0)
            Loss(location, "任务说明", "未提供任务说明正文。");
        return new() { Notes = notes, Labels = [.. labels], Checklist = [.. checks] };
    }
}
