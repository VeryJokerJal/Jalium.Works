using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum WorkbookPivotDateUnit { Seconds, Minutes, Hours, Days, Months, Quarters, Years }

/// <summary>A calendar field derived from a zero-based column of the pivot source.</summary>
public sealed record WorkbookPivotDateGroup(int SourceField, WorkbookPivotDateUnit Unit, string Name)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? Start { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? End { get; init; }
    public int DayInterval { get; init; } = 1;

    /// <summary>Maps a grouped field back to its original index when reading Excel's in-place groups.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool InSourceField { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkbookPivotDateMembers? SavedMembers { get; init; }
}

/// <summary>The cached date bounds and the captions for the groups at those bounds.</summary>
public sealed record WorkbookPivotDateMembers(DateTime Start, DateTime End, ImmutableArray<string> Labels);

public static partial class WorkbookPivots
{
    internal sealed record PivotDateField(int Index, WorkbookPivotDateGroup Group, WorkbookPivotDateMembers Members)
    {
        internal FormulaValue ValueAt(DateTime? value)
        {
            if (value is not { } date) return FormulaValue.String(Members.Labels[0]);
            return FormulaValue.String(Members.Labels[ItemIndex(Group, Members, date)]);
        }
    }

    internal sealed record PivotDateLayout(WorkbookPivotCache Values, ImmutableArray<PivotDateField> Fields);

    /// <summary>Builds the fields and record keys used by a field-layout draft. The stored source cache remains unchanged.</summary>
    public static WorkbookPivotCache LayoutCache(WorkbookPivotDefinition definition, WorkbookPivotCache source)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(source);
        return IncludeCalculatedFields(definition, PrepareDates(definition.DateGroups, source).Values);
    }

    internal static PivotDateLayout PrepareDates(ImmutableArray<WorkbookPivotDateGroup> groups, WorkbookPivotCache cache, bool refresh = false)
    {
        if (groups.IsDefault) throw new WorksheetPivotException("透视表日期分组集合无效。");
        if (groups.IsEmpty) return new(cache, []);
        if (cache.Fields.IsDefaultOrEmpty || cache.Records.IsDefault ||
            groups.Length > MaximumFields || cache.Fields.Length + groups.Count(item => item is { InSourceField: false }) > MaximumLayoutFields ||
            !cache.GroupedMembers.IsEmpty || !Enum.IsDefined(cache.DateSystem))
            throw new WorksheetPivotException("透视表日期分组超出字段范围。");

        var fieldNames = cache.Fields.ToBuilder();
        var fields = ImmutableArray.CreateBuilder<PivotDateField>(groups.Length);
        var names = cache.Fields.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<(int Field, WorkbookPivotDateUnit Unit)>();
        var sourceSlots = new HashSet<int>();
        var input = new Dictionary<int, DateColumn>();
        int nextField = cache.Fields.Length, labelCount = 0;
        foreach (var group in groups)
        {
            if (group is null || (uint)group.SourceField >= (uint)cache.Fields.Length || !Enum.IsDefined(group.Unit) ||
                string.IsNullOrWhiteSpace(group.Name) || group.Name.Length > 255 || group.Name.Any(char.IsControl) ||
                (group.InSourceField ? !sourceSlots.Add(group.SourceField) || group.Name != cache.Fields[group.SourceField] : !names.Add(group.Name)) ||
                !seen.Add((group.SourceField, group.Unit)) || group.DayInterval is < 1 or > 32767 ||
                group.Unit != WorkbookPivotDateUnit.Days && group.DayInterval != 1 ||
                !ValidDateBound(group.Start, cache.DateSystem) || !ValidDateBound(group.End, cache.DateSystem))
                throw new WorksheetPivotException("透视表日期字段、名称或分组区间无效。");

            if (!input.TryGetValue(group.SourceField, out var dates))
            {
                dates = ReadDateColumn(cache, group.SourceField);
                input.Add(group.SourceField, dates);
            }
            var members = ResolveDateMembers(group, dates.First, dates.Last, cache.DateSystem, refresh);
            labelCount += members.Labels.Length;
            if (labelCount > MaximumCacheCells)
                throw new WorksheetPivotException("透视表的日期分组项目超过缓存预算。");

            int index = group.InSourceField ? group.SourceField : nextField++;
            if (!group.InSourceField) fieldNames.Add(group.Name);
            fields.Add(new(index, group, members));
        }

        var effective = fields.MoveToImmutable();
        long cells = (long)cache.Records.Length * fieldNames.Count;
        if (cells > MaximumWorkbookCacheCells)
            throw new WorksheetPivotException("透视表的日期分组超出可计算的记录预算。");
        var values = ImmutableArray.CreateBuilder<WorkbookPivotSourceRecord>(cache.Records.Length);
        for (int row = 0; row < cache.Records.Length; row++)
        {
            var original = cache.Records[row];
            var record = ImmutableArray.CreateBuilder<FormulaValue>(fieldNames.Count);
            record.AddRange(original.Values);
            foreach (var field in effective)
            {
                var key = original.Values.AsSpan().ContainsAnyValue()
                    ? field.ValueAt(input[field.Group.SourceField].Rows[row]) : FormulaValue.Blank;
                if (field.Group.InSourceField) record[field.Index] = key;
                else record.Add(key);
            }
            values.Add(original with { Values = record.MoveToImmutable() });
        }

        return new(cache with
        {
            Fields = fieldNames.ToImmutable(), Records = values.MoveToImmutable(),
            GroupedMembers = effective.ToImmutableDictionary(field => field.Index,
                field => field.Members.Labels.Select(FormulaValue.String).ToImmutableArray())
        }, effective);
    }

    private sealed record DateColumn(DateTime First, DateTime Last, DateTime?[] Rows);

    private static DateColumn ReadDateColumn(WorkbookPivotCache cache, int field)
    {
        var dates = new DateTime?[cache.Records.Length];
        DateTime first = DateTime.MaxValue, last = DateTime.MinValue;
        for (int index = 0; index < cache.Records.Length; index++)
        {
            var row = cache.Records[index];
            if (row is null || row.Values.IsDefault || row.Values.Length != cache.Fields.Length)
                throw new WorksheetPivotException("透视表日期缓存缺少源值。");
            var value = row.Values[field];
            if (value.Kind == FormulaValueKind.Blank) continue;
            if (value.Kind != FormulaValueKind.Number || !TryPivotDate(value.Number, cache.DateSystem, out var date))
                throw new WorksheetPivotException($"字段「{cache.Fields[field]}」包含无法分组的日期或文本。");
            dates[index] = date;
            if (date < first) first = date;
            if (date > last) last = date;
        }

        if (last == DateTime.MinValue)
            throw new WorksheetPivotException($"字段「{cache.Fields[field]}」没有可用于分组的日期。");
        return new(first, last, dates);
    }

    internal static bool TryPivotDate(double serial, WorkbookDateSystem system, out DateTime date)
    {
        date = default;
        if (!WorkbookCalendar.TryDateParts(serial, system, out var parts) || parts.Day == 0 ||
            parts is (1900, 2, 29)) return false;
        long ticks = (long)Math.Round((serial - Math.Floor(serial)) * TimeSpan.TicksPerDay / TimeSpan.TicksPerMillisecond)
            * TimeSpan.TicksPerMillisecond;
        date = new DateTime(parts.Year, parts.Month, parts.Day).AddTicks(Math.Min(ticks, TimeSpan.TicksPerDay - 1));
        return true;
    }

    private static bool ValidDateBound(DateTime? value, WorkbookDateSystem system) =>
        value is not { } date || date.Kind == DateTimeKind.Unspecified &&
        WorkbookCalendar.TryGetSerial(DateOnly.FromDateTime(date), TimeOnly.FromDateTime(date), system, out _);

    private static WorkbookPivotDateMembers ResolveDateMembers(WorkbookPivotDateGroup group, DateTime first, DateTime last,
        WorkbookDateSystem system, bool refresh)
    {
        var saved = group.SavedMembers;
        if (saved is not null &&
            (!ValidDateBound(saved.Start, system) || !ValidDateBound(saved.End, system) || saved.Start > saved.End ||
                group.Start is { } startAt && startAt != saved.Start || group.End is { } endAt && endAt != saved.End ||
                saved.Labels.IsDefault || saved.Labels.Length != DateItemCount(group, saved.Start, saved.End) ||
                saved.Labels.Any(label => string.IsNullOrWhiteSpace(label) || label.Length > 255 || label.Any(char.IsControl)) ||
                saved.Labels.Distinct(StringComparer.OrdinalIgnoreCase).Count() != saved.Labels.Length))
            throw new WorksheetPivotException("已保存的日期分组项目与来源范围不匹配。");
        if (saved is not null && !refresh) return saved;

        DateTime start = group.Start ?? first;
        DateTime end = group.End ?? (last.Date == DateTime.MaxValue.Date ? DateTime.MaxValue : last.Date.AddDays(1));
        if (end < start) throw new WorksheetPivotException("日期分组的起始时间不能晚于结束时间。");
        if (saved is not null && start == saved.Start && end == saved.End) return saved;

        int count = DateItemCount(group, start, end);
        if (count > MaximumCacheCells) throw new WorksheetPivotException("日期分组的区间过多，请使用更大的天数间隔。");
        var labels = ImmutableArray.CreateBuilder<string>(count);
        labels.Add(saved is not null && start == saved.Start ? saved.Labels[0] : "<" + DateText(start));
        for (int index = 1; index < count - 1; index++)
            labels.Add(DateItemLabel(group, start, end, index, saved));
        labels.Add(saved is not null && end == saved.End ? saved.Labels[^1] : ">" + DateText(end));
        return new(start, end, labels.MoveToImmutable());
    }

    private static int DateItemCount(WorkbookPivotDateGroup group, DateTime start, DateTime end) => 2 + (group.Unit switch
    {
        WorkbookPivotDateUnit.Seconds or WorkbookPivotDateUnit.Minutes => 60,
        WorkbookPivotDateUnit.Hours => 24,
        WorkbookPivotDateUnit.Days when group.DayInterval > 1 => (end.Date - start.Date).Days / group.DayInterval + 1,
        WorkbookPivotDateUnit.Days => 366,
        WorkbookPivotDateUnit.Months => 12,
        WorkbookPivotDateUnit.Quarters => 4,
        _ => end.Year - start.Year + 1
    });

    private static string DateItemLabel(WorkbookPivotDateGroup group, DateTime start, DateTime end, int index,
        WorkbookPivotDateMembers? saved)
    {
        if (group.Unit == WorkbookPivotDateUnit.Years)
        {
            int year = start.Year + index - 1;
            if (saved is not null)
            {
                if (year >= saved.Start.Year && year <= saved.End.Year)
                    return saved.Labels[year - saved.Start.Year + 1];
                string original = saved.Start.Year.ToString(CultureInfo.InvariantCulture);
                string label = saved.Labels[1];
                if (label.Contains(original, StringComparison.Ordinal))
                    return label.Replace(original, year.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
            }
            return FormattableString.Invariant($"{year}年");
        }
        if (group.Unit == WorkbookPivotDateUnit.Days && group.DayInterval > 1)
        {
            var begin = start.Date.AddDays((index - 1) * group.DayInterval);
            int remaining = (end.Date - begin).Days;
            var finish = begin.AddDays(Math.Min(group.DayInterval - 1, remaining));
            if (saved is not null && saved.Start.Date == start.Date && index < saved.Labels.Length - 1 &&
                (finish < saved.End.Date || finish == saved.End.Date && end.Date == saved.End.Date))
                return saved.Labels[index];
            return $"{DateText(begin)} - {DateText(finish)}";
        }
        if (saved is not null) return saved.Labels[index];
        return group.Unit switch
        {
            WorkbookPivotDateUnit.Seconds => FormattableString.Invariant($"{index - 1}秒"),
            WorkbookPivotDateUnit.Minutes => FormattableString.Invariant($"{index - 1}分"),
            WorkbookPivotDateUnit.Hours => FormattableString.Invariant($"{index - 1}时"),
            WorkbookPivotDateUnit.Days => new DateTime(2000, 1, 1).AddDays(index - 1).ToString("M'月'd'日'", CultureInfo.InvariantCulture),
            WorkbookPivotDateUnit.Months => FormattableString.Invariant($"{index}月"),
            _ => new[] { "第一季", "第二季", "第三季", "第四季" }[index - 1]
        };
    }

    private static int ItemIndex(WorkbookPivotDateGroup group, WorkbookPivotDateMembers members, DateTime date)
    {
        if (date < members.Start) return 0;
        if (date > members.End) return members.Labels.Length - 1;
        return group.Unit switch
        {
            WorkbookPivotDateUnit.Seconds => date.Second + 1,
            WorkbookPivotDateUnit.Minutes => date.Minute + 1,
            WorkbookPivotDateUnit.Hours => date.Hour + 1,
            WorkbookPivotDateUnit.Days when group.DayInterval > 1 => (date.Date - members.Start.Date).Days / group.DayInterval + 1,
            WorkbookPivotDateUnit.Days => new DateOnly(2000, date.Month, date.Day).DayOfYear,
            WorkbookPivotDateUnit.Months => date.Month,
            WorkbookPivotDateUnit.Quarters => (date.Month - 1) / 3 + 1,
            _ => date.Year - members.Start.Year + 1
        };
    }

    private static string DateText(DateTime date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static IReadOnlyDictionary<int, Dictionary<FormulaValue, int>>? DateOrder(PivotDateLayout layout, WorkbookPivotNativeView? view)
    {
        if (layout.Fields.IsEmpty) return null;
        var result = new Dictionary<int, Dictionary<FormulaValue, int>>();
        foreach (var field in layout.Fields)
        {
            var canonical = field.Members.Labels.Select(FormulaValue.String).ToImmutableArray();
            var order = canonical.Select((value, index) => (value, index)).ToDictionary(item => item.value, item => item.index, Members);
            if (view is { FieldMembers.IsDefault: false } && field.Index < view.FieldMembers.Length)
            {
                var saved = view.FieldMembers[field.Index].Where(order.ContainsKey).ToArray();
                if (!saved.Select(value => order[value]).SequenceEqual(saved.Select(value => order[value]).Order()))
                    order = saved.Concat(canonical).Distinct(Members).Select((value, index) => (value, index))
                        .ToDictionary(item => item.value, item => item.index, Members);
            }
            result.Add(field.Index, order);
        }
        return result;
    }

    private static ImmutableArray<WorkbookPivotFilter> RetainDateFilters(ImmutableArray<WorkbookPivotFilter> filters, PivotDateLayout layout)
    {
        if (filters.IsDefaultOrEmpty) return filters;
        var byField = layout.Fields.ToDictionary(field => field.Index);
        var result = filters;
        for (int index = 0; index < filters.Length; index++)
        {
            var filter = filters[index];
            if (filter is null || filter.AllMembers ||
                !byField.TryGetValue(filter.Field, out var field) ||
                filter.Member.Text is { } label && field.Members.Labels.Contains(label, StringComparer.OrdinalIgnoreCase))
                continue;
            result = result.SetItem(index, filter with { Member = FormulaValue.Blank, AllMembers = true });
        }
        return result;
    }

    private static bool EqualDateGroups(ImmutableArray<WorkbookPivotDateGroup> left, ImmutableArray<WorkbookPivotDateGroup> right,
        bool compareMembers = true)
    {
        if (left.Length != right.Length) return false;
        for (int index = 0; index < left.Length; index++)
        {
            var a = left[index];
            var b = right[index];
            if (a with { SavedMembers = null } != b with { SavedMembers = null }) return false;
            if (!compareMembers || ReferenceEquals(a.SavedMembers, b.SavedMembers)) continue;
            if (a.SavedMembers is not { } first || b.SavedMembers is not { } second || first.Start != second.Start ||
                first.End != second.End || !first.Labels.SequenceEqual(second.Labels)) return false;
        }
        return true;
    }
}
