using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public enum PivotFieldArea { Row, Column, Value, Filter, Source }

/// <summary>An index in a pivot area's field list, or in the cache fields for the source area.</summary>
public readonly record struct PivotFieldLocation(PivotFieldArea Area, int Index);

/// <summary>Moves a field to a gap in the destination list. The index is measured before removing the source.</summary>
public sealed record PivotFieldMove(PivotFieldLocation From, PivotFieldLocation To);

/// <summary>The four ordered field areas of a worksheet pivot. Edits to this draft leave the document unchanged.</summary>
public sealed record PivotFieldLayout(ImmutableArray<int> Rows, ImmutableArray<int> Columns,
    ImmutableArray<WorkbookPivotMeasure> Values, ImmutableArray<WorkbookPivotFilter> Filters)
{
    public static PivotFieldLayout Empty { get; } = new([], [], [], []);

    public static PivotFieldLayout From(WorkbookPivotDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return new(definition.RowFields, definition.ColumnFields, definition.Measures, definition.Filters);
    }

    public int Count(PivotFieldArea area) => area switch
    {
        PivotFieldArea.Row => Rows.Length,
        PivotFieldArea.Column => Columns.Length,
        PivotFieldArea.Value => Values.Length,
        PivotFieldArea.Filter => Filters.Length,
        _ => 0
    };

    /// <summary>Returns the revised layout and the location of the moved field, if it remains placed.</summary>
    public PivotFieldLayout Move(WorkbookPivotCache cache, PivotFieldMove move, out PivotFieldLocation? selected)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(move);
        ValidateAreas();
        var (from, to) = move;
        if (!Enum.IsDefined(from.Area) || !Enum.IsDefined(to.Area) ||
            (uint)from.Index >= (uint)(from.Area == PivotFieldArea.Source ? cache.Fields.Length : Count(from.Area)) ||
            to.Area != PivotFieldArea.Source && (uint)to.Index > (uint)Count(to.Area))
            throw new WorksheetPivotException("透视表字段的位置已改变，请重新选择字段。");

        selected = null;
        if (to.Area == PivotFieldArea.Source)
            return Remove(from).RetainValueBases();

        int field = from.Area == PivotFieldArea.Source ? from.Index : FieldAt(from);
        if ((uint)field >= (uint)cache.Fields.Length)
            throw new WorksheetPivotException("透视表字段超出当前数据源。");

        if (field >= cache.FirstCalculatedField && to.Area != PivotFieldArea.Value)
            throw new WorksheetPivotException("计算字段可以放入值区域。");

        if (from.Area == to.Area && (to.Index == from.Index || to.Index == from.Index + 1))
        {
            selected = from;
            return this;
        }

        var value = from.Area == PivotFieldArea.Value ? Values[from.Index] : null;
        var filter = from.Area == PivotFieldArea.Filter ? Filters[from.Index] : null;
        var layout = Remove(from);
        int index = to.Index - (from.Area == to.Area && from.Index < to.Index ? 1 : 0);

        if (to.Area == PivotFieldArea.Value)
        {
            if (cache.GroupedMembers.ContainsKey(field)) throw new WorksheetPivotException("日期分组可放入行、列或筛选区域。");
            var measure = value ?? new WorkbookPivotMeasure(field, DefaultAggregate(cache, field));
            int duplicate = value is null
                ? Find(layout.Values, candidate => candidate.Field == field && candidate.Aggregate == measure.Aggregate) : -1;
            if (duplicate >= 0)
            {
                measure = layout.Values[duplicate];
                RemoveExisting(new(to.Area, duplicate));
            }
            if (layout.Values.Length >= WorkbookPivots.MaximumMeasures)
                throw new WorksheetPivotException($"每个透视表最多可放入 {WorkbookPivots.MaximumMeasures} 个汇总值字段。");
            if (value is null && duplicate < 0 && layout.Values.Any(other => string.Equals(WorkbookPivots.Caption(other, cache.Fields),
                WorkbookPivots.Caption(measure, cache.Fields), StringComparison.OrdinalIgnoreCase)))
                throw new WorksheetPivotException("此汇总名称已被使用，请先移除同名值字段。");
            selected = new(to.Area, index);
            return (layout with { Values = layout.Values.Insert(index, measure) }).RetainValueBases();
        }

        if (layout.GroupPlacement(field) is { } existing)
        {
            if (existing.Area == PivotFieldArea.Filter) filter ??= layout.Filters[existing.Index];
            RemoveExisting(existing);
        }
        selected = new(to.Area, index);
        var placed = to.Area switch
        {
            PivotFieldArea.Row => layout with { Rows = layout.Rows.Insert(index, field) },
            PivotFieldArea.Column => layout with { Columns = layout.Columns.Insert(index, field) },
            _ => layout with { Filters = layout.Filters.Insert(index, filter ?? new(field, FormulaValue.Blank) { AllMembers = true }) }
        };
        return placed.RetainValueBases();

        void RemoveExisting(PivotFieldLocation location)
        {
            layout = layout.Remove(location);
            if (location.Area == to.Area && location.Index < index) index--;
        }
    }

    /// <summary>Changes the value calculation for one entry in the draft's Values area.</summary>
    public PivotFieldLayout ShowValuesAs(int measureIndex, WorkbookPivotValueDisplay display, int? baseField = null)
    {
        var measure = ValueAt(measureIndex);
        if (!Enum.IsDefined(display)) throw new WorksheetPivotException("无效的透视表值显示方式。");
        if (display == WorkbookPivotValueDisplay.PercentOfParentTotal)
        {
            if (baseField is not { } field || !HasBaseField(field))
                throw new WorksheetPivotException("父级汇总百分比需要行或列区域中的基准字段。");
        }
        else if (baseField is not null)
            throw new WorksheetPivotException("当前值显示方式使用自动分母，请清除基准字段。");
        return this with { Values = Values.SetItem(measureIndex, measure.ShowValuesAs(display, baseField)) };
    }

    /// <summary>Inserts another copy of the same value field, with a distinct caption.</summary>
    public PivotFieldLayout DuplicateValue(WorkbookPivotCache cache, int measureIndex)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var measure = ValueAt(measureIndex);
        if (Values.Length >= WorkbookPivots.MaximumMeasures)
            throw new WorksheetPivotException($"每个透视表最多可放入 {WorkbookPivots.MaximumMeasures} 个汇总值字段。");
        if (Values.Any(value => value is null || (uint)value.Field >= (uint)cache.Fields.Length))
            throw new WorksheetPivotException("透视表字段超出当前数据源。");
        var captions = Values.Select(value => WorkbookPivots.Caption(value, cache.Fields))
            .Concat(cache.Fields).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string original = WorkbookPivots.Caption(measure, cache.Fields);
        string caption;
        int number = 2;
        do
        {
            string suffix = $" ({number++})";
            int end = Math.Min(original.Length, 255 - suffix.Length);
            if (end > 0 && end < original.Length && char.IsHighSurrogate(original[end - 1])) end--;
            caption = original[..end] + suffix;
        }
        while (captions.Contains(caption));
        return this with { Values = Values.Insert(measureIndex + 1, measure with { Caption = caption }) };
    }

    private WorkbookPivotMeasure ValueAt(int index)
    {
        ValidateAreas();
        if ((uint)index >= (uint)Values.Length || Values[index] is not { } value)
            throw new WorksheetPivotException("请选择一个值字段。");
        return value;
    }

    private bool HasBaseField(int field) => Rows.Contains(field) || Columns.Contains(field);

    private PivotFieldLayout RetainValueBases() =>
        Values.Any(value => value.BaseField is { } field && !HasBaseField(field))
            ? this with
            {
                Values = [.. Values.Select(value => value.BaseField is { } field && !HasBaseField(field)
                    ? value.ShowValuesAs(WorkbookPivotValueDisplay.Normal, null) : value)]
            }
            : this;

    public WorkbookPivotDefinition ApplyTo(WorkbookPivotDefinition definition, WorkbookPivotCache cache)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(cache);
        ValidateAreas();
        var updated = definition with
        {
            RowFields = Rows, ColumnFields = Columns, Measures = Values, Filters = Filters,
            ReportLayout = WorkbookPivots.RetainReportLayout(definition.ReportLayout, Rows)
        };
        var fields = cache.GroupedMembers.IsEmpty && cache.FirstCalculatedField == int.MaxValue
            ? WorkbookPivots.LayoutCache(updated, cache) : cache;
        return updated with
        {
            CollapsedMembers = WorkbookPivots.RetainCollapsedMembers(updated, fields),
            AxisOptions = WorkbookPivots.RetainAxisOptions(definition, updated, fields)
        };
    }

    internal int FieldAt(PivotFieldLocation location) => location.Area switch
    {
        PivotFieldArea.Row => Rows[location.Index],
        PivotFieldArea.Column => Columns[location.Index],
        PivotFieldArea.Value => Values[location.Index].Field,
        PivotFieldArea.Filter => Filters[location.Index].Field,
        _ => location.Index
    };

    private PivotFieldLayout Remove(PivotFieldLocation location) => location.Area switch
    {
        PivotFieldArea.Row => this with { Rows = Rows.RemoveAt(location.Index) },
        PivotFieldArea.Column => this with { Columns = Columns.RemoveAt(location.Index) },
        PivotFieldArea.Value => this with { Values = Values.RemoveAt(location.Index) },
        PivotFieldArea.Filter => this with { Filters = Filters.RemoveAt(location.Index) },
        _ => this
    };

    private PivotFieldLocation? GroupPlacement(int field)
    {
        int index = Rows.IndexOf(field);
        if (index >= 0) return new(PivotFieldArea.Row, index);
        index = Columns.IndexOf(field);
        if (index >= 0) return new(PivotFieldArea.Column, index);
        index = Find(Filters, item => item.Field == field);
        return index >= 0 ? new(PivotFieldArea.Filter, index) : null;
    }

    private void ValidateAreas()
    {
        if (Rows.IsDefault || Columns.IsDefault || Values.IsDefault || Filters.IsDefault)
            throw new WorksheetPivotException("请初始化透视表的行、列、值和筛选区域。");
    }

    private static int Find<T>(ImmutableArray<T> items, Predicate<T> match)
    {
        for (int index = 0; index < items.Length; index++)
            if (match(items[index])) return index;
        return -1;
    }

    private static WorkbookPivotAggregate DefaultAggregate(WorkbookPivotCache cache, int field)
    {
        if (field >= cache.FirstCalculatedField) return WorkbookPivotAggregate.Sum;
        bool number = false;
        foreach (var record in cache.Records)
        {
            switch (record.Values[field].Kind)
            {
                case FormulaValueKind.Blank: break;
                case FormulaValueKind.Number: number = true; break;
                default: return WorkbookPivotAggregate.Count;
            }
        }
        return number ? WorkbookPivotAggregate.Sum : WorkbookPivotAggregate.Count;
    }
}
