using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

/// <summary>The first row is the header. Column indices are relative to the left edge of the range.</summary>
public sealed record WorksheetFilter(CellRange Range, ImmutableArray<WorksheetFilterColumn> Columns);
public sealed record WorksheetFilterColumn(int Column, WorksheetFilterCriteria Criteria);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(WorksheetValueFilter), "values")]
[JsonDerivedType(typeof(WorksheetComparisonFilter), "comparisons")]
public abstract record WorksheetFilterCriteria;
public sealed record WorksheetValueFilter(ImmutableArray<string> Values, bool IncludeBlank = false) : WorksheetFilterCriteria;
public sealed record WorksheetComparisonFilter(ImmutableArray<WorksheetFilterComparison> Comparisons, bool MatchAll = false) : WorksheetFilterCriteria;
public sealed record WorksheetFilterComparison(WorksheetFilterOperator Operator, string Value);
public enum WorksheetFilterOperator { Equal, NotEqual, Less, LessOrEqual, Greater, GreaterOrEqual }

public sealed record SetWorksheetFilter(Guid SheetId, WorksheetFilter? Filter) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook)
            throw new InvalidOperationException("当前文档不是工作簿。");
        int index = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == SheetId);
        var sheet = workbook.Sheets[index];
        WorksheetFilters.Validate(Filter, sheet.ManuallyHiddenRows);
        return WorksheetFilters.Equal(sheet.AutoFilter, Filter) ? workbook :
            workbook with { Sheets = workbook.Sheets.SetItem(index, sheet with { AutoFilter = Filter }) };
    }
}

/// <summary>Projects original row addresses onto the visible row sequence without reordering records.</summary>
public sealed class WorksheetRowVisibility : WorksheetAxisVisibility
{
    public static WorksheetRowVisibility All { get; } = new([], [], true);
    internal WorksheetRowVisibility(ImmutableArray<int> filtered, ImmutableArray<int> manuallyHidden, bool complete,
        ImmutableArray<int> collapsed = default)
        : base(CellAddress.RowCount, Combine(filtered, manuallyHidden, collapsed.IsDefault ? [] : collapsed))
    {
        FilteredRows = filtered;
        IsComplete = complete;
    }

    public ImmutableArray<int> FilteredRows { get; }
    public ImmutableArray<int> HiddenRows => Hidden;
    public bool IsComplete { get; }
    public new bool IsVisible(int row) => base.IsVisible(row);
    public new int CountBefore(int row) => base.CountBefore(row);
    public int RowAt(int visibleIndex) => IndexAt(visibleIndex);
}

public sealed class WorksheetColumnVisibility : WorksheetAxisVisibility
{
    public static WorksheetColumnVisibility All { get; } = new([]);
    private WorksheetColumnVisibility(ImmutableArray<int> hidden) : base(CellAddress.ColumnCount, hidden) { }

    internal static WorksheetColumnVisibility For(Worksheet sheet)
    {
        var collapsed = sheet.Outline?.CollapsedPositions(WorksheetAxis.Column) ?? [];
        return collapsed.IsEmpty && sheet.ManuallyHiddenColumns.IsEmpty ? All :
            new WorksheetColumnVisibility(Combine(sheet.ManuallyHiddenColumns, collapsed, []));
    }

    public int ColumnAt(int index) => IndexAt(index);
}

/// <summary>Maps original worksheet coordinates and visible ranks without reordering source cells.</summary>
public abstract class WorksheetAxisVisibility
{
    private readonly int _limit;
    internal WorksheetAxisVisibility(int limit, ImmutableArray<int> hidden)
    {
        _limit = limit;
        Hidden = hidden;
    }
    public ImmutableArray<int> Hidden { get; }
    public bool IsVisible(int index) => index >= 0 && index < _limit && Hidden.BinarySearch(index) < 0;

    public int CountBefore(int index)
    {
        int position = Math.Clamp(index, 0, _limit);
        int hidden = Hidden.BinarySearch(position);
        return position - (hidden >= 0 ? hidden : ~hidden);
    }

    internal int IndexAt(int visibleIndex)
    {
        if (visibleIndex < 0 || visibleIndex >= _limit - Hidden.Length)
            throw new ArgumentOutOfRangeException(nameof(visibleIndex));
        if (Hidden.IsEmpty) return visibleIndex;
        int low = visibleIndex, high = visibleIndex + Hidden.Length;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (CountBefore(middle + 1) <= visibleIndex) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    internal static ImmutableArray<int> Combine(ImmutableArray<int> first, ImmutableArray<int> second,
        ImmutableArray<int> third)
    {
        if (third.IsEmpty)
        {
            if (first.IsEmpty) return second;
            if (second.IsEmpty) return first;
        }
        return [.. first.Concat(second).Concat(third).Distinct().Order()];
    }
}

internal static class WorksheetFilters
{
    internal const int MaximumValues = 10_000;
    internal const int MaximumComparisons = 2;
    internal const int MaximumCriteriaApplications = 2_000_000;

    internal static bool Fits(WorksheetFilter filter)
    {
        var range = filter.Range;
        return range.Start.IsValid && range.End.IsValid && !filter.Columns.IsDefault &&
            (long)(range.Bottom - range.Top) * filter.Columns.Length <= MaximumCriteriaApplications;
    }

    internal static bool Valid(WorksheetFilterColumn column) => column.Criteria switch
    {
        WorksheetValueFilter values => !values.Values.IsDefault && values.Values.Length <= MaximumValues &&
            (values.IncludeBlank || !values.Values.IsEmpty) && values.Values.All(ValidOperand) &&
            values.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count() == values.Values.Length,
        WorksheetComparisonFilter comparisons => !comparisons.Comparisons.IsDefault &&
            comparisons.Comparisons.Length is >= 1 and <= MaximumComparisons &&
            comparisons.Comparisons.All(item => item is not null && Enum.IsDefined(item.Operator) && ValidOperand(item.Value)),
        _ => false
    };

    private static bool ValidOperand(string value) => value is { Length: <= 32_767 };

    internal static void Validate(WorksheetFilter? filter, ImmutableArray<int> manuallyHidden)
    {
        if (manuallyHidden.IsDefault)
            throw new InvalidDataException("隐藏行为空。");
        int previous = -1;
        foreach (int row in manuallyHidden)
        {
            if (row <= previous || row >= CellAddress.RowCount)
                throw new InvalidDataException("隐藏行需要有效且按升序排列。");
            previous = row;
        }

        if (filter is null) return;
        if (!Fits(filter))
            throw new InvalidDataException("工作表筛选范围无效或超出计算预算。");
        var seen = new HashSet<int>();
        foreach (var column in filter.Columns)
            if (column is null || column.Column < 0 || column.Column > filter.Range.Right - filter.Range.Left ||
                !seen.Add(column.Column) || !Valid(column))
                throw new InvalidDataException("工作表筛选列或条件无效。");
    }

    internal static bool Equal(WorksheetFilter? first, WorksheetFilter? second)
    {
        if (ReferenceEquals(first, second)) return true;
        if (first is null || second is null || first.Range != second.Range || first.Columns.Length != second.Columns.Length)
            return false;
        return first.Columns.Zip(second.Columns).All(pair => pair.First.Column == pair.Second.Column &&
            (pair.First.Criteria, pair.Second.Criteria) switch
            {
                (WorksheetValueFilter a, WorksheetValueFilter b) => a.IncludeBlank == b.IncludeBlank &&
                    a.Values.SequenceEqual(b.Values, StringComparer.OrdinalIgnoreCase),
                (WorksheetComparisonFilter a, WorksheetComparisonFilter b) => a.MatchAll == b.MatchAll &&
                    a.Comparisons.SequenceEqual(b.Comparisons),
                _ => false
            });
    }
}
