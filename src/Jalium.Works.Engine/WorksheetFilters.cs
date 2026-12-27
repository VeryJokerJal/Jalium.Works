using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

/// <summary>The first row is the header. Column indices are relative to the left edge of the range.</summary>
public sealed record WorksheetFilter(CellRange Range, ImmutableArray<WorksheetFilterColumn> Columns);
public sealed record WorksheetFilterColumn(int Column, WorksheetFilterCriteria Criteria);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(WorksheetValueFilter), "values")]
[JsonDerivedType(typeof(WorksheetComparisonFilter), "comparisons")]
[JsonDerivedType(typeof(WorksheetRankFilter), "rank")]
[JsonDerivedType(typeof(WorksheetColorFilter), "color")]
[JsonDerivedType(typeof(WorksheetIconFilter), "icon")]
[JsonDerivedType(typeof(WorksheetDynamicFilter), "dynamic")]
public abstract record WorksheetFilterCriteria;
public sealed record WorksheetValueFilter(ImmutableArray<string> Values, bool IncludeBlank = false) : WorksheetFilterCriteria
{
    public ImmutableArray<WorksheetFilterDateGroup> DateGroups { get; init; } = [];
}
public readonly record struct WorksheetFilterDateGroup(int Year, int? Month = null, int? Day = null, int? Hour = null,
    int? Minute = null, int? Second = null)
{
    [JsonIgnore]
    public WorksheetFilterDateLevel Level => Second.HasValue ? WorksheetFilterDateLevel.Second : Minute.HasValue ? WorksheetFilterDateLevel.Minute :
        Hour.HasValue ? WorksheetFilterDateLevel.Hour : Day.HasValue ? WorksheetFilterDateLevel.Day :
        Month.HasValue ? WorksheetFilterDateLevel.Month : WorksheetFilterDateLevel.Year;
}
public enum WorksheetFilterDateLevel { Year, Month, Day, Hour, Minute, Second }
public sealed record WorksheetRankFilter(int Count, bool Top = true, bool Percent = false) : WorksheetFilterCriteria;
public enum WorksheetFilterVisualKind { FillColor, FontColor, Icon }
/// <summary>Matches the resolved fill or font color. Null selects no fill or automatic font color.</summary>
public sealed record WorksheetColorFilter(WorksheetFilterVisualKind Target, string? Color) : WorksheetFilterCriteria;
/// <summary>Matches an icon by its zero-based set index. Null selects rows with no icon.</summary>
public sealed record WorksheetIconFilter(WorksheetIconSet Set, int? Index) : WorksheetFilterCriteria;
public sealed record WorksheetFilterVisualOptions(ImmutableArray<WorksheetFilterCriteria> Choices, bool IsComplete);
public sealed record WorksheetDynamicFilter(WorksheetDynamicFilterKind Kind) : WorksheetFilterCriteria;
public enum WorksheetDynamicFilterKind
{
    AboveAverage, BelowAverage, Today, Yesterday, Tomorrow, LastWeek, ThisWeek, NextWeek,
    LastMonth, ThisMonth, NextMonth, LastQuarter, ThisQuarter, NextQuarter, LastYear, ThisYear, NextYear, YearToDate,
    Quarter1, Quarter2, Quarter3, Quarter4,
    January, February, March, April, May, June, July, August, September, October, November, December
}

internal readonly record struct WorksheetFilterBounds(double Minimum, double? Maximum = null);
public sealed record WorksheetFilterDateOptions(ImmutableArray<WorksheetFilterDateGroup> Groups, bool IsComplete);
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
        WorksheetFilters.CheckBudget(sheet with { AutoFilter = Filter });
        var advanced = sheet.AdvancedFilter is { } state ? WorksheetAdvancedFilters.Clear(state) : null;
        return WorksheetFilters.Equal(sheet.AutoFilter, Filter) && advanced == sheet.AdvancedFilter ? workbook :
            workbook with { Sheets = workbook.Sheets.SetItem(index, sheet with { AutoFilter = Filter, AdvancedFilter = advanced }) };
    }
}

/// <summary>Sets the filter conditions owned by a structured table. Empty columns clear its conditions.</summary>
public sealed record SetWorkbookTableFilter(Guid SheetId, Guid TableId, ImmutableArray<WorksheetFilterColumn> Columns) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId, TableId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook) throw new InvalidOperationException("当前文档不是工作簿。");
        int index = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == SheetId);
        var sheet = workbook.Sheets[index];
        int tableIndex = DocumentValidation.IndexOf(sheet.Tables, table => table.Id == TableId);
        var table = sheet.Tables[tableIndex];
        var next = new WorksheetFilter(table.FilterRange, Columns);
        WorksheetFilters.Validate(next, []);
        var advanced = sheet.AdvancedFilter is { IsActive: true } state && !Columns.IsEmpty && state.Source.Intersects(table.FilterRange)
            ? WorksheetAdvancedFilters.Clear(state) : sheet.AdvancedFilter;
        if (WorksheetFilters.Equal(new WorksheetFilter(table.FilterRange, table.FilterColumns), next) && advanced == sheet.AdvancedFilter)
            return workbook;
        var replacement = sheet with
        {
            AdvancedFilter = advanced,
            Tables = sheet.Tables.SetItem(tableIndex, table with { FilterColumns = Columns,
                ShowFilterButtons = table.ShowFilterButtons || !Columns.IsEmpty })
        };
        WorksheetFilters.CheckBudget(replacement);
        var updated = workbook with { Sheets = workbook.Sheets.SetItem(index, replacement) };
        WorkbookCellEdits.KeepStructuralBase(workbook, updated);
        return updated;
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

    internal static bool HasActive(Worksheet sheet) => sheet.AdvancedFilter is { IsActive: true } || HasColumnFilters(sheet);

    internal static bool HasColumnFilters(Worksheet sheet) => sheet.AutoFilter is { Columns.IsEmpty: false } ||
        sheet.Tables.Any(table => !table.FilterColumns.IsEmpty);

    internal static bool UsesVisuals(Worksheet sheet) =>
        Active(sheet).Any(filter => filter.Columns.Any(column => column.Criteria is WorksheetColorFilter or WorksheetIconFilter));

    internal static IEnumerable<WorksheetFilter> Active(Worksheet sheet)
    {
        if (sheet.AutoFilter is { Columns.IsEmpty: false } filter) yield return filter;
        foreach (var table in sheet.Tables)
            if (!table.FilterColumns.IsEmpty) yield return new(table.FilterRange, table.FilterColumns);
    }

    internal static void CheckBudget(Worksheet sheet)
    {
        if (!FitsBudget(sheet))
            throw new InvalidDataException("筛选条件超出工作表计算预算。");
    }

    internal static bool FitsBudget(Worksheet sheet) => Active(sheet).Sum(filter => Cost(filter)) <= MaximumCriteriaApplications;

    private static long Cost(WorksheetFilter filter) => (long)(filter.Range.Bottom - filter.Range.Top) * filter.Columns.Length;

    internal static bool Fits(WorksheetFilter filter)
    {
        var range = filter.Range;
        return range.Start.IsValid && range.End.IsValid && !filter.Columns.IsDefault &&
            Cost(filter) <= MaximumCriteriaApplications;
    }

    internal static bool Valid(WorksheetFilterColumn column) => column.Criteria switch
    {
        WorksheetValueFilter values => !values.Values.IsDefault && !values.DateGroups.IsDefault &&
            values.Values.Length + (long)values.DateGroups.Length <= MaximumValues &&
            (values.IncludeBlank || !values.Values.IsEmpty || !values.DateGroups.IsEmpty) && values.Values.All(ValidOperand) &&
            values.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count() == values.Values.Length &&
            values.DateGroups.All(ValidDate) && values.DateGroups.Distinct().Count() == values.DateGroups.Length,
        WorksheetComparisonFilter comparisons => !comparisons.Comparisons.IsDefault &&
            comparisons.Comparisons.Length is >= 1 and <= MaximumComparisons &&
            comparisons.Comparisons.All(item => item is not null && Enum.IsDefined(item.Operator) && ValidOperand(item.Value)),
        WorksheetRankFilter rank => rank.Count >= 1 && rank.Count <= (rank.Percent ? 100 : 500),
        WorksheetColorFilter color => color.Target is WorksheetFilterVisualKind.FillColor or WorksheetFilterVisualKind.FontColor &&
            WorksheetConditionalFormats.IsColor(color.Color),
        WorksheetIconFilter icon => Enum.IsDefined(icon.Set) && (icon.Index is null || WorksheetIconSets.Contains(new(icon.Set, icon.Index.Value))),
        WorksheetDynamicFilter dynamic => Enum.IsDefined(dynamic.Kind),
        _ => false
    };

    private static bool ValidOperand(string value) => value is { Length: <= 32_767 };

    private static bool ValidDate(WorksheetFilterDateGroup date)
    {
        if (date.Year is < 1 or > 9999) return false;
        if (date.Month is not { } month) return date.Day is null && date.Hour is null && date.Minute is null && date.Second is null;
        if (month is < 1 or > 12) return false;
        if (date.Day is not { } day) return date.Hour is null && date.Minute is null && date.Second is null;
        int days = date.Year == 1900 && month == 2 ? 29 : DateTime.DaysInMonth(date.Year, month);
        return day >= 1 && day <= days && (date.Hour is >= 0 and <= 23 || date.Hour is null && date.Minute is null) &&
            (date.Minute is >= 0 and <= 59 || date.Minute is null && date.Second is null) && date.Second is null or >= 0 and <= 59;
    }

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
        if (!Valid(filter))
            throw new InvalidDataException("工作表筛选范围无效或超出计算预算。");
    }

    internal static bool Valid(WorksheetFilter filter)
    {
        if (!Fits(filter)) return false;
        var seen = new HashSet<int>();
        foreach (var column in filter.Columns)
            if (column is null || column.Column < 0 || column.Column > filter.Range.Right - filter.Range.Left ||
                !seen.Add(column.Column) || !Valid(column))
                return false;
        return true;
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
                    a.Values.SequenceEqual(b.Values, StringComparer.OrdinalIgnoreCase) && a.DateGroups.SequenceEqual(b.DateGroups),
                (WorksheetComparisonFilter a, WorksheetComparisonFilter b) => a.MatchAll == b.MatchAll &&
                    a.Comparisons.SequenceEqual(b.Comparisons),
                (WorksheetRankFilter a, WorksheetRankFilter b) => a == b,
                (WorksheetColorFilter a, WorksheetColorFilter b) => a == b,
                (WorksheetIconFilter a, WorksheetIconFilter b) => a == b,
                (WorksheetDynamicFilter a, WorksheetDynamicFilter b) => a == b,
                _ => false
            });
    }
}
