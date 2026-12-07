using System.Collections.Immutable;

namespace Jalium.Works.Engine;

/// <summary>Calendar periods and optional fixed bounds for a pivot source field.</summary>
public sealed record WorkbookPivotDateGrouping(ImmutableArray<WorkbookPivotDateUnit> Units)
{
    public DateTime? Start { get; init; }
    public DateTime? End { get; init; }
    public int DayInterval { get; init; } = 1;
}

public static partial class WorkbookPivots
{
    /// <summary>Groups a physical date column in a draft. Pass null to return to the original date field.</summary>
    public static WorkbookPivotDefinition ConfigureDateGrouping(WorkbookPivotDefinition definition, WorkbookPivotCache cache,
        int sourceField, WorkbookPivotDateGrouping? grouping)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(cache);
        if ((uint)sourceField >= (uint)cache.Fields.Length || !cache.GroupedMembers.IsEmpty || definition.DateGroups.IsDefault)
            throw new WorksheetPivotException("请选择有效的透视表日期源字段。");
        if (grouping is { } choice && (choice.Units.IsDefaultOrEmpty || choice.Units.Any(unit => !Enum.IsDefined(unit)) ||
            choice.Units.Distinct().Count() != choice.Units.Length || choice.DayInterval is < 1 or > 32767 ||
            choice.DayInterval > 1 && (choice.Units.Length != 1 || choice.Units[0] != WorkbookPivotDateUnit.Days)))
            throw new WorksheetPivotException("请选择分组单位。单独按天分组时可设置 1 至 32767 天的间隔。");

        var before = DateFieldSlots(definition.DateGroups, cache.Fields.Length);
        var selected = before.Where(item => item.Value.SourceField == sourceField).ToDictionary(item => item.Key, item => item.Value);
        var oldUnits = selected.Values.ToDictionary(group => group.Unit);
        if (grouping is null ? selected.Count == 0 : grouping.Units.Length == selected.Count &&
            grouping.Units.All(unit => oldUnits.TryGetValue(unit, out var old) && old.Start == grouping.Start &&
                old.End == grouping.End && old.DayInterval == (unit == WorkbookPivotDateUnit.Days ? grouping.DayInterval : 1)))
            return definition;

        var changed = NewDateGroups(definition.DateGroups, [.. cache.Fields.Concat(definition.CalculatedFields.Select(field => field.Name))],
            sourceField, grouping, oldUnits);
        var after = DateFieldSlots(changed, cache.Fields.Length);
        var byUnit = after.ToDictionary(item => (item.Value.SourceField, item.Value.Unit), item => item.Key);
        int originalLayoutCount = cache.Fields.Length + before.Values.Count(group => !group.InSourceField);
        int calculatedOffset = after.Values.Count(group => !group.InSourceField) - (originalLayoutCount - cache.Fields.Length);
        int Map(int index) => before.TryGetValue(index, out var old) ? byUnit.GetValueOrDefault((old.SourceField, old.Unit), -1) : index;
        bool Selected(int index) => selected.Count == 0 ? index == sourceField : selected.ContainsKey(index);

        int rowAnchor = FirstDateField(definition.RowFields, Selected);
        int columnAnchor = FirstDateField(definition.ColumnFields, Selected);
        bool putInRows = rowAnchor >= 0 || columnAnchor < 0;
        var axes = (Rows: RemapAxis(definition.RowFields), Columns: RemapAxis(definition.ColumnFields));
        var filters = definition.Filters.Where(filter => Map(filter.Field) >= 0)
            .Select(filter => filter with { Field = Map(filter.Field) }).ToImmutableArray();
        if (grouping is not null)
        {
            var additions = after.Where(item => item.Value.SourceField == sourceField && !oldUnits.ContainsKey(item.Value.Unit))
                .OrderByDescending(item => item.Value.Unit).Select(item => item.Key);
            if (putInRows) axes.Rows = PlacePeriods(axes.Rows, rowAnchor, additions);
            else axes.Columns = PlacePeriods(axes.Columns, columnAnchor, additions);
        }
        else if (!axes.Rows.Contains(sourceField) && !axes.Columns.Contains(sourceField) && !filters.Any(filter => filter.Field == sourceField))
        {
            int page = Array.FindIndex(definition.Filters.ToArray(), filter => Selected(filter.Field));
            if (rowAnchor >= 0) axes.Rows = axes.Rows.Insert(Math.Min(rowAnchor, axes.Rows.Length), sourceField);
            else if (columnAnchor >= 0) axes.Columns = axes.Columns.Insert(Math.Min(columnAnchor, axes.Columns.Length), sourceField);
            else if (page >= 0) filters = filters.Insert(Math.Min(page, filters.Length), new(sourceField, FormulaValue.Blank) { AllMembers = true });
        }

        var report = definition.ReportLayout;
        if (report is not null)
            report = RetainReportLayout(report with
            {
                RowFields = [.. report.RowFields.Where(item => Map(item.Field) >= 0)
                    .Select(item => item with { Field = Map(item.Field) })]
            }, axes.Rows);
        var updated = definition with
        {
            RowFields = axes.Rows, ColumnFields = axes.Columns, Filters = filters, DateGroups = changed, ReportLayout = report,
            Measures = [.. definition.Measures.Select(RemapBase)],
            CollapsedMembers = [.. definition.CollapsedMembers.Where(member => Map(member.Field) >= 0)
                .Select(member => member with { Field = Map(member.Field) })]
        };
        var dates = PrepareDates(updated.DateGroups, cache);
        updated = updated with
        {
            Filters = RetainDateFilters(updated.Filters, dates),
            CollapsedMembers = RetainCollapsedMembers(updated, dates.Values),
            AxisOptions = RetainAxisOptions(definition, updated, IncludeCalculatedFields(updated, dates.Values), Map)
        };
        return updated with { AxisOptions = RetainGroupedAxisMembers(updated, dates) };

        ImmutableArray<int> RemapAxis(ImmutableArray<int> fields) =>
            [.. fields.Where(index => !(grouping is not null && selected.Count == 0 && index == sourceField))
                .Select(Map).Where(index => index >= 0)];

        ImmutableArray<int> PlacePeriods(ImmutableArray<int> axis, int anchor, IEnumerable<int> additions)
        {
            int next = anchor < 0 ? axis.Length : Math.Min(anchor, axis.Length);
            foreach (int index in additions)
            {
                int slot = next;
                for (int position = 0; position < axis.Length; position++)
                {
                    if (!after.TryGetValue(axis[position], out var sibling) || sibling.SourceField != sourceField) continue;
                    slot = position;
                    if (sibling.Unit < after[index].Unit) break;
                    slot++;
                }
                axis = axis.Insert(slot, index);
                next = slot + 1;
            }
            return axis;
        }

        WorkbookPivotMeasure RemapBase(WorkbookPivotMeasure measure)
        {
            if (measure.Field >= originalLayoutCount)
                measure = measure with { Field = measure.Field + calculatedOffset };
            if (measure.BaseField is not { } oldBase) return measure;
            int index = Map(oldBase);
            return axes.Rows.Contains(index) || axes.Columns.Contains(index) ? measure with { BaseField = index }
                : measure.ShowValuesAs(WorkbookPivotValueDisplay.Normal, null);
        }
    }

    internal static Dictionary<int, WorkbookPivotDateGroup> DateFieldSlots(ImmutableArray<WorkbookPivotDateGroup> groups, int rawFields)
    {
        var slots = new Dictionary<int, WorkbookPivotDateGroup>();
        foreach (var group in groups)
            slots.Add(group.InSourceField ? group.SourceField : rawFields++, group);
        return slots;
    }

    private static int FirstDateField(ImmutableArray<int> axis, Predicate<int> match)
    {
        for (int index = 0; index < axis.Length; index++)
            if (match(axis[index])) return index;
        return -1;
    }

    private static ImmutableArray<WorkbookPivotDateGroup> NewDateGroups(ImmutableArray<WorkbookPivotDateGroup> groups,
        ImmutableArray<string> rawFields, int sourceField, WorkbookPivotDateGrouping? grouping,
        Dictionary<WorkbookPivotDateUnit, WorkbookPivotDateGroup> previous)
    {
        var next = groups.Where(group => group.SourceField != sourceField).ToImmutableArray().ToBuilder();
        if (grouping is null) return next.ToImmutable();
        var reserved = rawFields.Concat(groups.Select(group => group.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var unit in grouping.Units.Order())
        {
            var old = previous.GetValueOrDefault(unit);
            int days = unit == WorkbookPivotDateUnit.Days ? grouping.DayInterval : 1;
            if (old is not null && old.Start == grouping.Start && old.End == grouping.End && old.DayInterval == days)
            {
                next.Add(old);
                continue;
            }
            string name = old?.Name ?? NewDateGroupName(unit, rawFields[sourceField], reserved);
            next.Add(new(sourceField, unit, name)
            {
                Start = grouping.Start, End = grouping.End, DayInterval = days, InSourceField = old?.InSourceField == true
            });
        }
        return next.ToImmutable();
    }

    private static string NewDateGroupName(WorkbookPivotDateUnit unit, string source, HashSet<string> reserved)
    {
        string period = unit switch
        {
            WorkbookPivotDateUnit.Seconds => "秒", WorkbookPivotDateUnit.Minutes => "分钟", WorkbookPivotDateUnit.Hours => "小时",
            WorkbookPivotDateUnit.Days => "天", WorkbookPivotDateUnit.Months => "月", WorkbookPivotDateUnit.Quarters => "季度", _ => "年"
        };
        for (int index = 1; ; index++)
        {
            string suffix = index == 1 ? ")" : $") ({index})";
            int length = Math.Min(source.Length, 254 - period.Length - suffix.Length);
            if (length > 0 && char.IsHighSurrogate(source[length - 1])) length--;
            string name = period + "(" + source[..length] + suffix;
            if (reserved.Add(name)) return name;
        }
    }
}
