using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum WorkbookPivotAxis { Row, Column }

/// <summary>A typed field member. Its expansion state applies wherever it occurs in that field.</summary>
public sealed record WorkbookPivotMember(int Field, FormulaValue Value);

/// <summary>A visible expandable label. The path locates the occurrence within its parent group.</summary>
public sealed record WorkbookPivotBranch(WorkbookPivotAxis Axis, CellAddress Address, WorkbookPivotMember Member,
    ImmutableArray<FormulaValue> Path, bool IsExpanded);

/// <summary>The saved display order and header positions of an imported worksheet pivot.</summary>
public sealed record WorkbookPivotNativeView(int FirstHeaderRow, int HeaderRows,
    ImmutableArray<ImmutableArray<FormulaValue>> Rows, ImmutableArray<ImmutableArray<FormulaValue>> Columns)
{
    /// <summary>The item order used by the imported Excel field lists when refreshing the pivot.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<ImmutableArray<FormulaValue>> FieldMembers { get; init; }
}

/// <summary>Expands or collapses one member, or every member of a field when Member is null.</summary>
public sealed record SetWorksheetPivotDetails(Guid SheetId, Guid PivotId, int Field, FormulaValue? Member, bool Expanded) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId, PivotId];

    internal override OfficeDocument Apply(OfficeDocument document) => document is WorkbookDocument workbook
        ? WorkbookPivots.ChangeDetails(workbook, this) : throw new InvalidOperationException("当前文档不是工作簿。");
}

public static partial class WorkbookPivots
{
    public static ImmutableArray<WorkbookPivotBranch> Branches(WorkbookPivotTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        var definition = table.Definition;
        if (definition.RowFields.Length < 2 && definition.ColumnFields.Length < 2) return [];
        var state = Project(definition, table.Cache, table.NativeView, slicerCriteria: table.SlicerCriteria);
        var collapsed = CollapsedByField(definition.CollapsedMembers);
        var result = ImmutableArray.CreateBuilder<WorkbookPivotBranch>();
        bool compact = definition.ReportLayout?.Form == WorkbookPivotReportForm.Compact;
        bool stacked = definition.ReportLayout?.Form is WorkbookPivotReportForm.Compact or WorkbookPivotReportForm.Outline;
        ImmutableArray<FormulaValue> previous = [];
        for (int row = 0; row < state.RowLines.Length; row++)
        {
            var line = state.RowLines[row];
            if (line.Kind == PivotRowKind.Subtotal) continue;
            var key = line.Key;
            int start = stacked ? Math.Max(0, key.Length - 1) : CommonPrefix(previous, key);
            for (int level = start; level < key.Length && level < definition.RowFields.Length - 1; level++)
                Add(WorkbookPivotAxis.Row, new(table.Output.Top + state.FilterRows + state.HeaderRows + row,
                    table.Output.Left + (compact ? 0 : level)), definition.RowFields[level], key, level);
            previous = key;
        }
        previous = [];
        for (int column = 0; column < state.ColumnGroups.Length; column++)
        {
            var key = state.ColumnGroups[column].Key;
            for (int level = CommonPrefix(previous, key); level < key.Length && level < definition.ColumnFields.Length - 1; level++)
                Add(WorkbookPivotAxis.Column, new(table.Output.Top + state.FilterRows + state.FirstHeaderRow + level,
                    table.Output.Left + state.LabelColumns + column * definition.Measures.Length),
                    definition.ColumnFields[level], key, level);
            previous = key;
        }
        return result.ToImmutable();

        void Add(WorkbookPivotAxis axis, CellAddress address, int field, ImmutableArray<FormulaValue> key, int level)
        {
            var member = key[level];
            bool expanded = !collapsed.TryGetValue(field, out var values) || !values.Contains(member);
            result.Add(new(axis, address, new(field, member), key[..(level + 1)], expanded));
        }
    }

    internal static WorkbookDocument ChangeDetails(WorkbookDocument workbook, SetWorksheetPivotDetails edit)
    {
        var table = Find(workbook, edit.SheetId, edit.PivotId);
        var definition = table.Definition;
        if (!BranchFields(definition).Contains(edit.Field))
            throw new WorksheetPivotException("请选择有下级字段的行或列分组。");
        var available = MembersFor(LayoutCache(definition, table.Cache), edit.Field, ShowsMissingMembers(definition, edit.Field));
        if (edit.Member is { } single && !available.Contains(single, Members))
            throw new WorksheetPivotException("找不到要展开或折叠的透视表成员。");
        var prior = definition.CollapsedMembers;
        var requested = edit.Member is { } member ? available.Where(value => Members.Equals(value, member)) : available;
        var next = prior.Where(item => item.Field != edit.Field || edit.Member is { } value && !Members.Equals(item.Value, value));
        if (!edit.Expanded) next = next.Concat(requested.Select(value => new WorkbookPivotMember(edit.Field, value)));
        var updated = next.ToImmutableArray();
        var previous = CollapsedByField(prior);
        var current = CollapsedByField(updated);
        if (previous.Count == current.Count && previous.All(item =>
            current.TryGetValue(item.Key, out var values) && item.Value.SetEquals(values))) return workbook;
        return Save(workbook, edit.SheetId, definition with { CollapsedMembers = updated });
    }

    internal static ImmutableArray<WorkbookPivotMember> RetainCollapsedMembers(WorkbookPivotDefinition definition, WorkbookPivotCache cache)
    {
        if (definition.CollapsedMembers.IsDefaultOrEmpty) return [];
        cache = cache with { CalculatedItems = definition.CalculatedItems };
        var fields = BranchFields(definition).ToHashSet();
        var available = new Dictionary<int, HashSet<FormulaValue>>();
        return [.. definition.CollapsedMembers.Where(item => fields.Contains(item.Field) && Available(item.Field).Contains(item.Value))];

        HashSet<FormulaValue> Available(int field)
        {
            if (!available.TryGetValue(field, out var values))
                available.Add(field, values = MembersFor(cache, field, ShowsMissingMembers(definition, field)).ToHashSet(Members));
            return values;
        }
    }

    internal static IEnumerable<int> BranchFields(WorkbookPivotDefinition definition) =>
        definition.RowFields.Take(Math.Max(0, definition.RowFields.Length - 1))
            .Concat(definition.ColumnFields.Take(Math.Max(0, definition.ColumnFields.Length - 1)));

    internal static Dictionary<int, HashSet<FormulaValue>> CollapsedByField(ImmutableArray<WorkbookPivotMember> collapsed)
    {
        var result = new Dictionary<int, HashSet<FormulaValue>>();
        foreach (var item in collapsed)
        {
            if (!result.TryGetValue(item.Field, out var values)) result.Add(item.Field, values = new(Members));
            values.Add(item.Value);
        }
        return result;
    }

    private static bool ContainsValidCollapseState(WorkbookPivotDefinition definition, WorkbookPivotCache cache)
    {
        var collapsed = definition.CollapsedMembers;
        if (collapsed.IsDefaultOrEmpty) return !collapsed.IsDefault;
        if (collapsed.Length > MaximumCacheCells) return false;
        var fields = BranchFields(definition).ToHashSet();
        if (collapsed.Any(item => item is null || !fields.Contains(item.Field) || !ValidValue(item.Value))) return false;
        var byField = CollapsedByField(collapsed);
        return byField.Sum(field => field.Value.Count) == collapsed.Length &&
            byField.All(field => field.Value.IsSubsetOf(MembersFor(cache, field.Key, ShowsMissingMembers(definition, field.Key))));
    }

    private static WorkbookPivotNativeView? CompatibleNativeView(WorkbookPivotTable? pivot, WorkbookPivotDefinition definition)
    {
        if (pivot?.NativeView is not { } view || pivot.Definition.Source != definition.Source ||
            !pivot.Definition.RowFields.SequenceEqual(definition.RowFields) ||
            !pivot.Definition.ColumnFields.SequenceEqual(definition.ColumnFields) ||
            !EqualDateGroups(pivot.Definition.DateGroups, definition.DateGroups, compareMembers: false)) return null;
        bool sameHeaders = (pivot.Definition.ReportLayout is null) == (definition.ReportLayout is null) &&
            pivot.Definition.Measures.Length == definition.Measures.Length;
        if (!view.FieldMembers.IsDefault && pivot.Definition.CalculatedFields.Length != definition.CalculatedFields.Length)
        {
            int first = view.FieldMembers.Length - pivot.Definition.CalculatedFields.Length;
            view = view with { FieldMembers = view.FieldMembers[..first].AddRange(
                Enumerable.Repeat(ImmutableArray<FormulaValue>.Empty, definition.CalculatedFields.Length)) };
        }
        return sameHeaders ? view :
            view with { FirstHeaderRow = FirstHeaderRowFor(definition), HeaderRows = HeaderRowsFor(definition) };
    }

    private static bool ValidNativeView(WorkbookPivotTable pivot)
    {
        if (pivot.NativeView is not { } view) return true;
        var definition = pivot.Definition;
        if (view.FirstHeaderRow < 0 || view.HeaderRows is < 1 or > MaximumLayoutFields + 2 ||
            view.FirstHeaderRow > view.HeaderRows - definition.ColumnFields.Length ||
            view.Rows.IsDefault || view.Columns.IsDefault ||
            view.Rows.Length > MaximumOutputCells || view.Columns.Length > MaximumOutputCells) return false;
        if (!ValidKeys(view.Rows, definition.RowFields.Length) || !ValidKeys(view.Columns, definition.ColumnFields.Length)) return false;
        if (!view.FieldMembers.IsDefault && (view.FieldMembers.Length != pivot.Cache.Fields.Length + definition.DateGroups.Count(group => !group.InSourceField) +
            definition.CalculatedFields.Length ||
            view.FieldMembers.Any(items => items.IsDefault || items.Length > MaximumCacheCells ||
                !items.All(ValidValue) || items.Distinct().Count() != items.Length) ||
            view.FieldMembers.Sum(items => items.Length) > MaximumCacheCells)) return false;
        try { return Project(definition, pivot.Cache, view, slicerCriteria: pivot.SlicerCriteria).Projection.Range == pivot.Output; }
        catch (WorksheetPivotException) { return false; }

        static bool ValidKeys(ImmutableArray<ImmutableArray<FormulaValue>> keys, int fields) =>
            keys.All(key => !key.IsDefault && key.Length <= fields && (fields == 0 || !key.IsEmpty) && key.All(ValidValue));
    }
}
