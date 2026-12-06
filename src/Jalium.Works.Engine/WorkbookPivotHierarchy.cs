using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public enum WorkbookPivotAxis { Row, Column }

/// <summary>A typed field member. Its expansion state applies wherever it occurs in that field.</summary>
public sealed record WorkbookPivotMember(int Field, FormulaValue Value);

/// <summary>A visible expandable label. The path locates the occurrence within its parent group.</summary>
public sealed record WorkbookPivotBranch(WorkbookPivotAxis Axis, CellAddress Address, WorkbookPivotMember Member,
    ImmutableArray<FormulaValue> Path, bool IsExpanded);

/// <summary>The saved display order and header positions of an imported tabular pivot.</summary>
public sealed record WorkbookPivotNativeView(int FirstHeaderRow, int HeaderRows,
    ImmutableArray<ImmutableArray<FormulaValue>> Rows, ImmutableArray<ImmutableArray<FormulaValue>> Columns);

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
        var state = Project(definition, table.Cache, table.NativeView);
        var collapsed = CollapsedByField(definition.CollapsedMembers);
        var result = ImmutableArray.CreateBuilder<WorkbookPivotBranch>();
        Add(WorkbookPivotAxis.Row, definition.RowFields, state.RowGroups);
        Add(WorkbookPivotAxis.Column, definition.ColumnFields, state.ColumnGroups);
        return result.ToImmutable();

        void Add(WorkbookPivotAxis axis, ImmutableArray<int> fields, ImmutableArray<Group> groups)
        {
            ImmutableArray<FormulaValue> previous = [];
            for (int index = 0; index < groups.Length; index++)
            {
                var key = groups[index].Key;
                bool beginsGroup = false;
                for (int level = 0; level < key.Length && level < fields.Length - 1; level++)
                {
                    beginsGroup |= level >= previous.Length || !Members.Equals(key[level], previous[level]);
                    if (!beginsGroup) continue;
                    int field = fields[level];
                    var member = key[level];
                    bool expanded = !collapsed.TryGetValue(field, out var values) || !values.Contains(member);
                    var address = axis == WorkbookPivotAxis.Row
                        ? new CellAddress(table.Output.Top + state.FilterRows + state.HeaderRows + index, table.Output.Left + level)
                        : new CellAddress(table.Output.Top + state.FilterRows + (table.NativeView?.FirstHeaderRow ?? 0) + level,
                            table.Output.Left + state.LabelColumns + index * definition.Measures.Length);
                    result.Add(new(axis, address, new(field, member), key[..(level + 1)], expanded));
                }
                previous = key;
            }
        }
    }

    internal static WorkbookDocument ChangeDetails(WorkbookDocument workbook, SetWorksheetPivotDetails edit)
    {
        var table = Find(workbook, edit.SheetId, edit.PivotId);
        var definition = table.Definition;
        if (!BranchFields(definition).Contains(edit.Field))
            throw new WorksheetPivotException("请选择有下级字段的行或列分组。");
        var available = MembersFor(table.Cache, edit.Field);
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
        var fields = BranchFields(definition).ToHashSet();
        var available = new Dictionary<int, HashSet<FormulaValue>>();
        return [.. definition.CollapsedMembers.Where(item => fields.Contains(item.Field) && Available(item.Field).Contains(item.Value))];

        HashSet<FormulaValue> Available(int field)
        {
            if (!available.TryGetValue(field, out var values))
                available.Add(field, values = MembersFor(cache, field).ToHashSet(Members));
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
            byField.All(field => field.Value.IsSubsetOf(MembersFor(cache, field.Key)));
    }

    private static WorkbookPivotNativeView? CompatibleNativeView(WorkbookPivotTable? pivot, WorkbookPivotDefinition definition) =>
        pivot?.NativeView is { } view && pivot.Definition.RowFields.SequenceEqual(definition.RowFields) &&
        pivot.Definition.ColumnFields.SequenceEqual(definition.ColumnFields) &&
        pivot.Definition.Measures.Length == definition.Measures.Length ? view : null;

    private static bool ValidNativeView(WorkbookPivotTable pivot)
    {
        if (pivot.NativeView is not { } view) return true;
        var definition = pivot.Definition;
        if (view.FirstHeaderRow < 0 || view.HeaderRows is < 1 or > MaximumFields + 2 ||
            view.FirstHeaderRow > view.HeaderRows - Math.Max(1, definition.ColumnFields.Length) ||
            view.Rows.IsDefault || view.Columns.IsDefault ||
            view.Rows.Length > MaximumOutputCells || view.Columns.Length > MaximumOutputCells) return false;
        bool totalDown = definition.ColumnTotals && !definition.RowFields.IsEmpty;
        bool totalAcross = definition.RowTotals && !definition.ColumnFields.IsEmpty;
        int filterRows = definition.Filters.IsEmpty ? 0 : definition.Filters.Length + 1;
        if (pivot.Output.Bottom - pivot.Output.Top + 1 != filterRows + view.HeaderRows + view.Rows.Length + (totalDown ? 1 : 0) ||
            pivot.Output.Right - pivot.Output.Left + 1 != Math.Max(filterRows == 0 ? 1 : 2, Math.Max(1, definition.RowFields.Length) +
                (view.Columns.Length + (totalAcross ? 1 : 0)) * definition.Measures.Length) ||
            !ValidKeys(view.Rows, definition.RowFields.Length) || !ValidKeys(view.Columns, definition.ColumnFields.Length)) return false;
        try { return Project(definition, pivot.Cache, view).Projection.Range == pivot.Output; }
        catch (WorksheetPivotException) { return false; }

        static bool ValidKeys(ImmutableArray<ImmutableArray<FormulaValue>> keys, int fields) =>
            keys.All(key => !key.IsDefault && key.Length <= fields && (fields == 0 || !key.IsEmpty) && key.All(ValidValue));
    }
}
