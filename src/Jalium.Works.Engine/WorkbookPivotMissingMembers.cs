using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public static partial class WorkbookPivots
{
    public const int MaximumMissingItemsPerField = CellAddress.RowCount;

    /// <summary>Changes source-member retention and the fields that display entries without data.</summary>
    public static WorkbookPivotDefinition ConfigureMissingItems(WorkbookPivotDefinition definition, int? retainPerField,
        ImmutableArray<int> showItemsWithoutData)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (retainPerField is < 0 or > MaximumMissingItemsPerField)
            throw new WorksheetPivotException("请输入有效的每字段保留项目数。");
        if (showItemsWithoutData.IsDefault || showItemsWithoutData.Distinct().Count() != showItemsWithoutData.Length ||
            showItemsWithoutData.Any(field => !definition.RowFields.Contains(field) && !definition.ColumnFields.Contains(field)))
            throw new WorksheetPivotException("仅行区和列区的字段可显示无数据的项目。");
        var options = (definition.AxisOptions ?? new()) with { ShowItemsWithoutData = showItemsWithoutData };
        return definition with { MissingItemsLimit = retainPerField, AxisOptions = options.IsEmpty ? null : options };
    }

    private static bool ShowsMissingMembers(WorkbookPivotDefinition definition, int field)
    {
        if (definition.AxisOptions is not { ShowItemsWithoutData.IsEmpty: false } options) return false;
        var axis = definition.RowFields.Contains(field) ? definition.RowFields : definition.ColumnFields;
        return axis.Take(axis.IndexOf(field) + 1).Any(options.ShowItemsWithoutData.Contains);
    }

    internal static int CacheCellCount(WorkbookPivotCache cache) =>
        cache.Records.Length * cache.Fields.Length + cache.RetainedMembers.Length;

    private static WorkbookPivotCache RetainMissingMembers(WorkbookPivotCache current, WorkbookPivotCache previous, int? limit, int budget)
    {
        if (limit == 0 || budget <= 0) return current;
        budget = Math.Min(budget, MaximumCacheCells);
        int maximum = limit ?? MaximumMissingItemsPerField;
        int availableText = MaximumCacheText - current.Records.Sum(record => record.Values.Sum(value => value.Text?.Length ?? 0));
        var history = ImmutableArray.CreateBuilder<WorkbookPivotMember>();
        for (int field = 0; field < current.Fields.Length && history.Count < budget; field++)
        {
            var alive = current.Records.Select(record => record.Values[field]).ToHashSet(Members);
            // Keep newly removed entries first, in the order in which they appeared in the source cache.
            bool dates = previous.DateFields.Contains(field);
            int count = 0;
            foreach (var value in MembersFor(previous, field, includeMissing: true))
            {
                if ((dates && value.Kind == FormulaValueKind.Number) || !alive.Add(value)) continue;
                int length = value.Text?.Length ?? 0;
                if (length > availableText) continue;
                history.Add(new(field, value));
                availableText -= length;
                if (++count == maximum || history.Count == budget) break;
            }
        }
        return history.Count == 0 ? current : current with { RetainedMembers = history.ToImmutable() };
    }

    private static bool ValidRetainedMembers(WorkbookPivotCache cache, int text)
    {
        if (cache.RetainedMembers.IsDefault || cache.RetainedMembers.Length > MaximumCacheCells) return false;
        if (cache.RetainedMembers.IsEmpty) return true;
        if (cache.RetainedMembers.Any(item => item is null || (uint)item.Field >= (uint)cache.Fields.Length || !ValidValue(item.Value)))
            return false;
        var fields = CollapsedByField(cache.RetainedMembers);
        return fields.Sum(field => field.Value.Count) == cache.RetainedMembers.Length &&
            fields.All(field => !cache.Records.Any(record => field.Value.Contains(record.Values[field.Key]))) &&
            text + cache.RetainedMembers.Sum(item => (long)(item.Value.Text?.Length ?? 0)) <= MaximumCacheText;
    }

    private static WorkbookPivotDefinition ReconcileRefreshedMembers(WorkbookPivotDefinition definition,
        WorkbookPivotCache previous, WorkbookPivotCache current)
    {
        if (definition.Filters.IsEmpty && definition.AxisOptions is not { HiddenMembers.IsEmpty: false } &&
            definition.AxisOptions?.Sorts.Any(sort => !sort.OppositeAxisPath.IsEmpty) != true) return definition;

        var grouped = definition.DateGroups.Where(group => group.InSourceField).Select(group => group.SourceField).ToHashSet();
        var cache = new Dictionary<int, (HashSet<FormulaValue> Before, HashSet<FormulaValue> After)>();
        var filters = definition.Filters.Select(filter => !filter.AllMembers && Expired(filter.Field, filter.Member)
            ? new WorkbookPivotFilter(filter.Field, FormulaValue.Blank) { AllMembers = true } : filter).ToImmutableArray();
        var axis = definition.AxisOptions;
        if (axis is not null)
        {
            axis = axis with
            {
                HiddenMembers = [.. axis.HiddenMembers.Where(item => !Expired(item.Field, item.Value))],
                Sorts = [.. axis.Sorts.Select(ResetExpiredSortScope)]
            };
        }
        return definition with { Filters = filters, AxisOptions = axis?.IsEmpty == true ? null : axis };

        bool Expired(int field, FormulaValue value)
        {
            if ((uint)field >= (uint)current.Fields.Length || grouped.Contains(field) ||
                definition.CalculatedItems.Any(item => item.Field == field && Members.Equals(FormulaValue.String(item.Name), value))) return false;
            if (!cache.TryGetValue(field, out var members))
            {
                members = (MembersFor(previous, field, includeMissing: true).ToHashSet(Members), MembersFor(current, field, includeMissing: true).ToHashSet(Members));
                cache.Add(field, members);
            }
            return members.Before.Contains(value) && !members.After.Contains(value);
        }

        WorkbookPivotSort ResetExpiredSortScope(WorkbookPivotSort sort)
        {
            var opposite = definition.RowFields.Contains(sort.Field) ? definition.ColumnFields : definition.RowFields;
            return sort.OppositeAxisPath.Where((value, depth) => Expired(opposite[depth], value)).Any()
                ? sort with { OppositeAxisPath = [] } : sort;
        }
    }
}
