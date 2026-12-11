using System.Collections.Immutable;
using System.Globalization;

namespace Jalium.Works.Engine;

public enum SortDirection { Ascending, Descending }
public enum WorksheetSortOrientation { Rows, Columns }
public enum WorksheetSortTextOrder { Ordinal, Regional, Pinyin, Stroke }

/// <summary>A zero-based column key for a row sort, or a row key for a column sort.</summary>
public sealed record SheetSortKey(int Column, SortDirection Direction = SortDirection.Ascending)
{
    /// <summary>A fill, font color or conditional icon to place first (Ascending) or last (Descending).</summary>
    public WorksheetFilterCriteria? Appearance { get; init; }
    public ImmutableArray<string> CustomList { get; init; } = [];
    public bool TreatNumericTextAsNumber { get; init; }
}

public sealed record WorksheetSortOptions(WorksheetSortOrientation Orientation = WorksheetSortOrientation.Rows,
    WorksheetSortTextOrder TextOrder = WorksheetSortTextOrder.Ordinal, string? CultureName = null, bool MatchCase = false);

/// <summary>The last applied sort. Range describes the data and excludes headings and totals.</summary>
public sealed record WorksheetSortState(CellRange Range, ImmutableArray<SheetSortKey> Keys, WorksheetSortOptions Options);

/// <summary>Reorders visible records within a rectangular range. Headings and notes stay associated with their data.</summary>
public sealed record SortRows(Guid SheetId, CellRange Range, ImmutableArray<SheetSortKey> Keys, bool FirstRowIsHeader = false) : DocumentEdit
{
    public const int MaximumKeys = 64;
    public const int MaximumCells = 250_000;

    public WorksheetSortOptions Options { get; init; } = new();
    public bool FirstColumnIsHeader { get; init; }
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal CellRange? DataRange()
    {
        bool byColumn = Options?.Orientation == WorksheetSortOrientation.Columns;
        int top = Range.Top + (!byColumn && FirstRowIsHeader ? 1 : 0);
        int left = Range.Left + (byColumn && FirstColumnIsHeader ? 1 : 0);
        return top > Range.Bottom || left > Range.Right ? null : new(new(top, left), Range.End);
    }

    internal WorksheetSortTarget? ValidateStructure(WorkbookDocument workbook, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!WorksheetAdvancedFilters.ValidRange(Range) || Range.Count > MaximumCells)
            throw new InvalidDataException($"一次排序最多支持 {MaximumCells:N0} 个有效单元格。");
        if (!WorksheetSorting.Valid(new(Range, Keys, Options!), cancellationToken))
            throw new ArgumentException("排序键、目标列或行、外观条件或自定义列表无效。", nameof(Keys));
        if (DataRange() is not { } data) return null;

        int sheetIndex = DocumentValidation.IndexOf(workbook.Sheets, candidate => candidate.Id == SheetId);
        var sheet = workbook.Sheets[sheetIndex];
        WorkbookDataTables.GuardRegion(sheet, data);
        foreach (var merge in sheet.Merges)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (merge.Range.Intersects(Range))
                throw new WorksheetMergeException(merge.Range, "选区包含合并单元格。请先取消合并再排序。");
        }

        var options = WorksheetSorting.Resolve(Options);
        bool byColumn = options.Orientation == WorksheetSortOrientation.Columns;
        var rangeFilter = sheet.AutoFilter?.Range;
        var advancedFilter = sheet.AdvancedFilter is { IsActive: true } advanced ? advanced.Source : (CellRange?)null;
        foreach (var filter in new[] { rangeFilter, advancedFilter }.OfType<CellRange>())
            if (data.Intersects(filter) && (byColumn || data.Left > filter.Left || data.Right < filter.Right || data.Top <= filter.Top))
                throw new WorksheetSortConstraintException("SORT_FILTER_RANGE",
                    "筛选区域必须一起移动完整的可见记录，标题行需留在原位。", filter);

        var table = sheet.Tables.FirstOrDefault(item => item.Range.Intersects(data));
        if (table is not null && (byColumn || WorksheetSorting.TableData(table) != data))
            throw new WorksheetSortConstraintException("SORT_TABLE_RANGE",
                "请对整张结构化表格的数据行排序。表头和汇总行会留在原位。", table.Range);
        cancellationToken.ThrowIfCancellationRequested();
        return new(data, options, sheet, sheetIndex, table);
    }

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook)
            throw new InvalidOperationException("当前文档不是工作簿。");
        var sortWriteRegion = WorksheetProtectionPolicy.SortWriteRegion.Authorize(workbook, this);
        if (ValidateStructure(workbook) is not { } target) return workbook;
        var (data, options, sheet, sheetIndex, table) = target;
        bool byColumn = options.Orientation == WorksheetSortOrientation.Columns;

        var calculation = new WorkbookCalculation(workbook);
        int first = byColumn ? data.Left : data.Top;
        int last = byColumn ? data.Right : data.Bottom;
        var rowVisibility = byColumn ? WorksheetRowVisibility.All : calculation.GetRowVisibility(SheetId);
        if (!rowVisibility.IsComplete)
            throw new InvalidDataException("无法取得完整的筛选结果。请先缩小筛选范围再排序。");
        var columnVisibility = byColumn ? calculation.GetColumnVisibility(SheetId) : WorksheetColumnVisibility.All;
        int[] positions = Enumerable.Range(first, last - first + 1)
            .Where(position => byColumn ? columnVisibility.IsVisible(position) : rowVisibility.IsVisible(position)).ToArray();
        if (positions.Length < 2) return workbook;
        if ((long)positions.Length * Keys.Length > WorksheetFilters.MaximumCriteriaApplications)
            throw new InvalidDataException("排序记录数与排序键的组合超出计算预算。");

        var culture = WorksheetSorting.Culture(options);
        var comparer = options.TextOrder == WorksheetSortTextOrder.Ordinal ?
            (options.MatchCase ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase) : StringComparer.Create(culture, !options.MatchCase);
        var values = calculation.EvaluateSortKeys(sheet, positions, Keys, byColumn, culture, comparer);
        int[] order = Enumerable.Range(0, positions.Length).ToArray();
        Array.Sort(order, (left, right) =>
        {
            for (int key = 0; key < Keys.Length; key++)
            {
                int comparison = WorksheetSorting.Compare(values[key][left], values[key][right], Keys[key], comparer);
                if (comparison != 0) return comparison;
            }
            return left.CompareTo(right);
        });

        var state = new WorksheetSortState(data, Keys, options);
        var changes = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
        var moves = new Dictionary<int, int>();
        for (int index = 0; index < order.Length; index++)
        {
            int origin = positions[order[index]], destination = positions[index];
            if (origin == destination) continue;
            moves.Add(origin, destination);
            int from = byColumn ? data.Top : data.Left;
            int to = byColumn ? data.Bottom : data.Right;
            for (int field = from; field <= to; field++)
            {
                var address = byColumn ? new CellAddress(field, destination) : new CellAddress(destination, field);
                var cell = sheet.Cells.GetValueOrDefault(byColumn ? new(field, origin) : new(origin, field));
                var prior = sheet.Cells.GetValueOrDefault(address);
                var replacement = cell is { IsFormula: true } ? cell with
                {
                    Input = WorkbookReferences.Relocate(cell.Input, byColumn ? 0 : destination - origin, byColumn ? destination - origin : 0),
                    ImportedCache = null, ImportedCacheKind = null
                } : cell;
                if (replacement is not null && sheet.Protection is { AllowFormatting: false })
                    replacement = replacement with { Style = prior?.Style };
                if (replacement != prior) changes[address] = replacement;
            }
        }

        var updated = changes.Count == 0 ? workbook : new SetCells(SheetId, changes.ToImmutable()).ApplySortTo(workbook, sortWriteRegion);
        var sorted = WorksheetNotes.Sort(updated.Sheets[sheetIndex], data, moves, byColumn);
        var existing = table is null ? sorted.SortState : table.SortState;
        if (!WorksheetSorting.Same(existing, state))
        {
            if (table is null) sorted = sorted with { SortState = state };
            else
            {
                int index = DocumentValidation.IndexOf(sorted.Tables, item => item.Id == table.Id);
                sorted = sorted with { Tables = sorted.Tables.SetItem(index, sorted.Tables[index] with { SortState = state }) };
            }
        }
        var result = ReferenceEquals(sorted, updated.Sheets[sheetIndex]) ? updated : updated with { Sheets = updated.Sheets.SetItem(sheetIndex, sorted) };
        return WorkbookCoordinateHistory.Sort(workbook, result, sheet.Id, data, moves, byColumn);
    }
}

internal readonly record struct WorksheetSortTarget(CellRange Data, WorksheetSortOptions Options, Worksheet Sheet, int SheetIndex,
    WorkbookTable? Table);

internal sealed class WorksheetSortConstraintException(string code, string message, CellRange? range = null)
    : InvalidOperationException(message)
{
    internal string Code { get; } = code;
    internal CellRange? Range { get; } = range;
}

internal readonly record struct WorksheetSortValue(FormulaValue Value, int Priority);

internal static class WorksheetSorting
{
    internal static bool Valid(WorksheetSortState state, CancellationToken cancellationToken = default)
    {
        if (!WorksheetAdvancedFilters.ValidRange(state.Range) || state.Options is not { } options ||
            !Enum.IsDefined(options.Orientation) || !Enum.IsDefined(options.TextOrder) ||
            options.CultureName is { } name && (name.Length > 84 || !name.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_')) ||
            state.Keys.IsDefaultOrEmpty || state.Keys.Length > SortRows.MaximumKeys)
            return false;

        bool byColumn = options.Orientation == WorksheetSortOrientation.Columns;
        int first = byColumn ? state.Range.Top : state.Range.Left;
        int last = byColumn ? state.Range.Bottom : state.Range.Right;
        var criteria = new HashSet<(int, WorksheetFilterCriteria?)>();
        foreach (var key in state.Keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (key is null || key.Column < first || key.Column > last || !Enum.IsDefined(key.Direction) || key.CustomList.IsDefault ||
                key.CustomList.Length > 1024 || key.CustomList.Any(item => string.IsNullOrEmpty(item) || item.Length > 255 ||
                    item.Contains(',') || item.Any(char.IsControl)) ||
                key.CustomList.Sum(item => item.Length + 1) > 32767 || key.Appearance is not null &&
                    (!key.CustomList.IsEmpty || key.TreatNumericTextAsNumber || !IsAppearance(key.Appearance)) ||
                !criteria.Add((key.Column, key.Appearance)))
                return false;
        }
        return true;
    }

    internal static bool IsAppearance(WorksheetFilterCriteria filter) => filter is WorksheetColorFilter or WorksheetIconFilter &&
        WorksheetFilters.Valid(new WorksheetFilterColumn(0, filter));

    internal static WorksheetSortOptions Resolve(WorksheetSortOptions options) =>
        options.TextOrder == WorksheetSortTextOrder.Regional && options.CultureName is null
            ? options with { CultureName = CultureInfo.CurrentCulture.Name } : options;

    internal static CultureInfo Culture(WorksheetSortOptions options)
    {
        if (options.TextOrder == WorksheetSortTextOrder.Stroke)
            return CultureInfo.GetCultureInfo(OperatingSystem.IsWindows() ? "zh-CN_stroke" : "zh-CN-u-co-stroke");
        if (options.TextOrder == WorksheetSortTextOrder.Pinyin) return CultureInfo.GetCultureInfo("zh-CN");
        return options.CultureName is { } name ? CultureInfo.GetCultureInfo(name) : CultureInfo.InvariantCulture;
    }

    internal static bool Same(WorksheetSortState? existing, WorksheetSortState state)
        => existing is not null && existing.Range == state.Range && existing.Options == state.Options && existing.Keys.Length == state.Keys.Length &&
            existing.Keys.Zip(state.Keys).All(pair => pair.First.Column == pair.Second.Column && pair.First.Direction == pair.Second.Direction &&
                pair.First.Appearance == pair.Second.Appearance && pair.First.TreatNumericTextAsNumber == pair.Second.TreatNumericTextAsNumber &&
                pair.First.CustomList.SequenceEqual(pair.Second.CustomList));

    internal static CellRange? TableData(WorkbookTable table) => table.FirstDataRow <= table.LastDataRow
        ? new(new(table.FirstDataRow, table.Range.Left), new(table.LastDataRow, table.Range.Right)) : null;

    internal static WorksheetSortState? ForTable(WorksheetSortState? state, WorkbookTable table)
        => state is { Options.Orientation: WorksheetSortOrientation.Rows } && TableData(table) is { } data
            ? state with { Range = data } : null;

    internal static WorksheetSortState? Rebase(WorksheetSortState? state, WorksheetStructureChange change)
    {
        if (state is null) return null;
        var old = state.Range;
        if (change.MoveRange(change.Coordinate(old.Start), change.Coordinate(old.End), requireContiguous: false) is not { } moved)
            return null;
        var range = new CellRange(change.At(old.Start, moved.First), change.At(old.End, moved.Last));
        var fieldAxis = state.Options.Orientation == WorksheetSortOrientation.Rows ? WorksheetAxis.Column : WorksheetAxis.Row;
        bool keysMove = change.Axis == fieldAxis;
        var keys = keysMove ? state.Keys.Select(key => (Key: key, NewIndex: change.MoveCoordinate(key.Column)))
            .Where(item => item.NewIndex.HasValue).Select(item => item.Key with { Column = item.NewIndex!.Value }).ToImmutableArray() : state.Keys;
        var updated = state with { Range = range, Keys = keys };
        return Valid(updated) ? updated : null;
    }

    internal static int Compare(WorksheetSortValue a, WorksheetSortValue b, SheetSortKey key, StringComparer comparer)
    {
        if (key.Appearance is null && (a.Value.Kind == FormulaValueKind.Blank || b.Value.Kind == FormulaValueKind.Blank))
            return (a.Value.Kind == FormulaValueKind.Blank).CompareTo(b.Value.Kind == FormulaValueKind.Blank);
        if (key.Direction == SortDirection.Descending) (a, b) = (b, a);
        int priority = a.Priority.CompareTo(b.Priority);
        if (priority != 0 || key.Appearance is not null || a.Priority < int.MaxValue) return priority;
        if (a.Value.Kind != b.Value.Kind) return a.Value.Kind.CompareTo(b.Value.Kind);
        return a.Value.Kind switch
        {
            FormulaValueKind.Text => comparer.Compare(a.Value.Text, b.Value.Text),
            FormulaValueKind.Error => 0,
            _ => a.Value.Number.CompareTo(b.Value.Number)
        };
    }
}

public sealed partial class WorkbookCalculation
{
    internal WorksheetSortValue[][] EvaluateSortKeys(Worksheet sheet, int[] positions, ImmutableArray<SheetSortKey> keys,
        bool byColumn, CultureInfo culture, StringComparer comparer)
    {
        lock (_gate)
        {
            EnsureSpillPlan();
            _remaining = WorksheetFilters.MaximumCriteriaApplications * 4;
            var result = new WorksheetSortValue[keys.Length][];
            for (int column = 0; column < keys.Length; column++)
            {
                var key = keys[column];
                var list = new Dictionary<string, int>(comparer);
                for (int rank = 0; rank < key.CustomList.Length; rank++) list.TryAdd(key.CustomList[rank], rank);
                var values = result[column] = new WorksheetSortValue[positions.Length];
                for (int index = 0; index < positions.Length; index++)
                {
                    var address = byColumn ? new CellAddress(key.Column, positions[index]) : new CellAddress(positions[index], key.Column);
                    if (key.Appearance is { } appearance)
                    {
                        bool matches = MatchesVisualFilter(FilterAppearance(sheet, address), appearance);
                        values[index] = new(default, matches ? 0 : 1);
                    }
                    else
                    {
                        var value = EvaluateCell(sheet, address);
                        var style = sheet.Cells.GetValueOrDefault(address)?.Style;
                        int rank = list.Count != 0 && value.Kind is not (FormulaValueKind.Blank or FormulaValueKind.Error)
                            ? list.GetValueOrDefault(value.Display(style, culture, DateSystem), int.MaxValue) : int.MaxValue;
                        if (key.TreatNumericTextAsNumber && value.Kind == FormulaValueKind.Text &&
                            double.TryParse(value.Text, NumberStyles.Float | NumberStyles.AllowThousands, culture, out double number) && double.IsFinite(number))
                            value = FormulaValue.Numeric(number);
                        values[index] = new(value, rank);
                    }
                    if (--_remaining < 0 || values[index].Value is { Kind: FormulaValueKind.Error, Text: "#LIMIT!" })
                        throw new InvalidDataException("选区中的公式或条件格式超出排序计算预算。");
                }
            }
            return result;
        }
    }
}
