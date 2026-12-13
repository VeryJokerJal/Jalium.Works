using System.Collections.Immutable;
using CellKey = (System.Guid Sheet, Jalium.Works.Engine.CellAddress Address);
using RangeKey = (System.Guid Sheet, Jalium.Works.Engine.CellRange Range);

namespace Jalium.Works.Engine;

public readonly record struct WorkbookCalculationStatistics(int EvaluatedFormulas, int CachedFormulas,
    int ReusedFormulas, int InvalidatedFormulas, int CellDependencies, int RangeDependencies)
{
    public int CachedConditionalAppearances { get; init; }
    public int ReusedConditionalAppearances { get; init; }
    public int InvalidatedConditionalAppearances { get; init; }
    public int ReusedConditionalMetrics { get; init; }
}

public sealed partial class WorkbookCalculation
{
    private const int MaximumDependencyCount = 2_000_000;
    private const int MaximumFormulaCellDependencies = 4_096;

    private ImmutableDictionary<CellKey, CachedFormula> _cache = ImmutableDictionary<CellKey, CachedFormula>.Empty;
    private ImmutableDictionary<CellKey, ImmutableHashSet<CellKey>> _cellDependents = ImmutableDictionary<CellKey, ImmutableHashSet<CellKey>>.Empty;
    private ImmutableDictionary<Guid, ImmutableDictionary<CellRange, ImmutableHashSet<CellKey>>> _rangeDependents =
        ImmutableDictionary<Guid, ImmutableDictionary<CellRange, ImmutableHashSet<CellKey>>>.Empty;
    private ImmutableHashSet<CellKey> _clockDependents = ImmutableHashSet<CellKey>.Empty;
    private ImmutableHashSet<CellKey> _filterDependents = ImmutableHashSet<CellKey>.Empty;
    private readonly Dictionary<Guid, CellAddress[]> _orderedCells = [];
    private readonly Dictionary<Guid, CellAddress[]> _columnOrderedCells = [];
    private static readonly IComparer<CellAddress> ColumnOrder = Comparer<CellAddress>.Create((left, right) =>
        left.Column == right.Column ? left.Row.CompareTo(right.Row) : left.Column.CompareTo(right.Column));
    private FormulaTrace? _trace;
    private int _pointCount, _rangeCount, _evaluatedFormulas, _reusedFormulas, _invalidatedFormulas;

    /// <summary>Returns calculation counts for this immutable workbook snapshot.</summary>
    public WorkbookCalculationStatistics DependencyStatistics
    {
        get
        {
            lock (_gate)
                return new(_evaluatedFormulas, _cache.Count, _reusedFormulas, _invalidatedFormulas, _pointCount, _rangeCount)
                {
                    CachedConditionalAppearances = _formatCache.Count,
                    ReusedConditionalAppearances = _reusedConditionalAppearances,
                    InvalidatedConditionalAppearances = _invalidatedConditionalAppearances,
                    ReusedConditionalMetrics = _reusedConditionalMetrics
                };
        }
    }

    /// <summary>Creates a calculation for a new workbook snapshot and reuses independent formula results.</summary>
    public WorkbookCalculation WithDocument(WorkbookDocument workbook)
    {
        ArgumentNullException.ThrowIfNull(workbook);
        var next = new WorkbookCalculation(workbook, _timeProvider);
        // Host grants and their transitive results are valid for one generation only.
        if (_functions is not null) return next;
        lock (_gate)
        {
            bool trackConditional = _formatCache.Count != 0 || _formatStatistics.Count != 0 || _visualLimits.Count != 0;
            if (_cache.IsEmpty && !trackConditional) return next;
            if (SourceWorkbook.Sheets.Any(sheet => !sheet.DataTables.IsEmpty) || workbook.Sheets.Any(sheet => !sheet.DataTables.IsEmpty) ||
                Candidates(SourceWorkbook).Length != 0 || Candidates(workbook).Length != 0 ||
                SourceWorkbook.Sheets.Any(sheet => !sheet.ArrayFormulas.IsEmpty) || workbook.Sheets.Any(sheet => !sheet.ArrayFormulas.IsEmpty) ||
                workbook.LegacyImplicitIntersection != SourceWorkbook.LegacyImplicitIntersection ||
                workbook.CellPalette != SourceWorkbook.CellPalette || workbook.FontTheme != SourceWorkbook.FontTheme ||
                workbook.NamedCellStyles != SourceWorkbook.NamedCellStyles)
            {
                next._invalidatedFormulas = _cache.Count;
                next._invalidatedConditionalAppearances = _formatCache.Count;
                return next;
            }
            if (!ReferenceEquals(SourceWorkbook, workbook) && !SameFormulaStructure(workbook))
            {
                next._invalidatedFormulas = _cache.Count;
                next._invalidatedConditionalAppearances = _formatCache.Count;
                return next;
            }

            var dirty = new HashSet<CellKey>();
            var pending = new Queue<CellKey>();
            if (next._evaluationTime != _evaluationTime)
            {
                foreach (var key in _clockDependents) AddFormula(key);
                foreach (var key in _filterDependents) AddFormula(key);
            }
            HashSet<CellKey>? changed = trackConditional ? [] : null;
            bool cellsChanged = false;
            if (!ReferenceEquals(SourceWorkbook, workbook))
            {
                foreach (var key in ChangedCells(workbook, next._sheets))
                {
                    cellsChanged = true;
                    changed?.Add(key);
                    if (_cache.ContainsKey(key)) AddFormula(key);
                    AddDependents(key);
                }
            }
            if (cellsChanged)
                foreach (var key in _filterDependents) AddFormula(key);
            while (pending.TryDequeue(out var key)) AddDependents(key);

            next._invalidatedFormulas = dirty.Count;
            next._reusedFormulas = _cache.Count - dirty.Count;
            if (changed is not null) ReuseConditions(next, changed, dirty);
            if (next._reusedFormulas == 0) return next;
            next._cache = _cache;
            next._cellDependents = _cellDependents;
            next._rangeDependents = _rangeDependents;
            next._clockDependents = _clockDependents;
            next._filterDependents = _filterDependents;
            next._pointCount = _pointCount;
            next._rangeCount = _rangeCount;
            foreach (var key in dirty) next.RemoveFormula(key);
            return next;

            void AddFormula(CellKey key)
            {
                if (dirty.Add(key)) pending.Enqueue(key);
            }

            void AddDependents(CellKey key)
            {
                if (_cellDependents.TryGetValue(key, out var cells))
                    foreach (var formula in cells) AddFormula(formula);
                if (_rangeDependents.TryGetValue(key.Sheet, out var ranges))
                    foreach (var (range, formulas) in ranges)
                        if (range.Contains(key.Address))
                            foreach (var formula in formulas) AddFormula(formula);
            }
        }
    }

    private bool SameFormulaStructure(WorkbookDocument workbook)
        => workbook.Id == SourceWorkbook.Id && workbook.DateSystem == DateSystem &&
           workbook.PrecisionAsDisplayed == SourceWorkbook.PrecisionAsDisplayed &&
           workbook.DefinedNames.SequenceEqual(SourceWorkbook.DefinedNames) && workbook.Sheets.Length == _sheets.Count &&
           workbook.ExternalLinks == SourceWorkbook.ExternalLinks &&
           workbook.Sheets.Select(sheet => sheet.Id).SequenceEqual(SourceWorkbook.Sheets.Select(sheet => sheet.Id)) &&
           workbook.Sheets.All(sheet => _sheets.TryGetValue(sheet.Id, out var old) && sheet.Name == old.Name && sheet.Kind == old.Kind &&
               sheet.Tables.SequenceEqual(old.Tables) && sheet.AutoFilter == old.AutoFilter && sheet.AdvancedFilter == old.AdvancedFilter &&
               sheet.ManuallyHiddenRows.SequenceEqual(old.ManuallyHiddenRows) && sheet.Outline == old.Outline &&
               sheet.ManuallyHiddenColumns.SequenceEqual(old.ManuallyHiddenColumns) &&
               (sheet.ConditionalFormats == old.ConditionalFormats || !WorksheetFilters.UsesVisuals(sheet)));

    private IEnumerable<CellKey> ChangedCells(WorkbookDocument workbook, Dictionary<Guid, Worksheet> sheets)
    {
        if (WorkbookCellEdits.Between(SourceWorkbook, workbook) is { } edits)
        {
            HashSet<CellKey>? visited = edits.Count > 1 ? [] : null;
            foreach (var edit in edits)
            {
                var previous = _sheets[edit.SheetId].Cells;
                var current = sheets[edit.SheetId].Cells;
                foreach (var address in edit.Addresses)
                    if (previous.GetValueOrDefault(address) != current.GetValueOrDefault(address) &&
                        (visited is null || visited.Add((edit.SheetId, address))))
                        yield return (edit.SheetId, address);
            }
            yield break;
        }

        foreach (var sheet in workbook.Sheets)
        {
            var previous = _sheets[sheet.Id].Cells;
            var current = sheet.Cells;
            if (ReferenceEquals(previous, current)) continue;
            foreach (var (address, cell) in previous)
                if (current.GetValueOrDefault(address) != cell) yield return (sheet.Id, address);
            foreach (var address in current.Keys)
                if (!previous.ContainsKey(address)) yield return (sheet.Id, address);
        }
    }

    private void TrackRange(Guid sheetId, CellRange range)
    {
        if (!_planningSpills) _goalSeekObservation?.Read(sheetId, range);
        _auditRecorder?.TrackArea(sheetId, range);
        if (_trace is not { } trace || !trace.Reusable) return;
        if (range.Count == 1) trace.AddCell((sheetId, range.Start));
        else (trace.Ranges ??= []).Add((sheetId, new CellRange(new(range.Top, range.Left), new(range.Bottom, range.Right))));
    }

    private IEnumerable<FormulaValue> RangeValues(Worksheet sheet, CellRange range)
    {
        foreach (var address in RangeAddresses(sheet, range))
        {
            if (_remaining < 0)
            {
                yield return FormulaValue.Error("#LIMIT!");
                yield break;
            }
            var value = EvaluateCell(sheet, address, track: false);
            yield return value;
            if (value is { Kind: FormulaValueKind.Error, Text: "#LIMIT!" }) yield break;
        }
    }

    private IEnumerable<CellAddress> RangeAddresses(Worksheet sheet, CellRange range)
    {
        if (range.Count <= RangeBudget)
        {
            for (int row = range.Top; row <= range.Bottom; row++)
            for (int column = range.Left; column <= range.Right; column++)
                yield return new CellAddress(row, column);
            yield break;
        }

        // Aggregate callers skip blanks, so visit only populated addresses in worksheet order.
        bool singleColumn = range.Left == range.Right;
        var indexBySheet = singleColumn ? _columnOrderedCells : _orderedCells;
        var order = singleColumn ? ColumnOrder : Comparer<CellAddress>.Default;
        if (_planningSpills || !indexBySheet.TryGetValue(sheet.Id, out var addresses))
        {
            addresses = sheet.Cells.Keys.Concat(CalculatedDestinations(sheet.Id)).Distinct().Order(order).ToArray();
            if (!_planningSpills) indexBySheet[sheet.Id] = addresses;
        }
        int start = Array.BinarySearch(addresses, new CellAddress(range.Top, range.Left), order);
        for (int index = start >= 0 ? start : ~start; index < addresses.Length; index++)
        {
            var address = addresses[index];
            if (address.Row > range.Bottom || singleColumn && address.Column != range.Left) yield break;
            if (--_remaining < 0 || address.Column >= range.Left && address.Column <= range.Right)
                yield return address;
            if (_remaining < 0) yield break;
        }
    }

    private bool CacheFormula(CellKey key, FormulaValue value, FormulaTrace trace)
    {
        int cells = trace.Cells?.Count ?? 0, ranges = trace.Ranges?.Count ?? 0;
        if (_cache.Count >= DocumentValidation.MaximumCells || _pointCount + _rangeCount + cells + ranges > MaximumDependencyCount)
            return false;
        var entry = new CachedFormula(value, trace.Cells?.ToArray() ?? [], trace.Ranges?.ToArray() ?? [], trace.Clock, trace.Filter, trace.ExternalLinks);
        _cache = _cache.Add(key, entry);
        foreach (var cell in entry.Cells) _cellDependents = AddToIndex(_cellDependents, cell, key);
        foreach (var (sheet, range) in entry.Ranges)
        {
            var index = _rangeDependents.GetValueOrDefault(sheet) ?? ImmutableDictionary<CellRange, ImmutableHashSet<CellKey>>.Empty;
            _rangeDependents = _rangeDependents.SetItem(sheet, AddToIndex(index, range, key));
        }
        if (entry.Clock) _clockDependents = _clockDependents.Add(key);
        if (entry.Filter) _filterDependents = _filterDependents.Add(key);
        _pointCount += cells;
        _rangeCount += ranges;
        return true;
    }

    private void RemoveFormula(CellKey key)
    {
        var entry = _cache[key];
        _cache = _cache.Remove(key);
        foreach (var cell in entry.Cells) _cellDependents = RemoveFromIndex(_cellDependents, cell, key);
        foreach (var (sheet, range) in entry.Ranges)
        {
            var index = RemoveFromIndex(_rangeDependents[sheet], range, key);
            _rangeDependents = index.IsEmpty ? _rangeDependents.Remove(sheet) : _rangeDependents.SetItem(sheet, index);
        }
        if (entry.Clock) _clockDependents = _clockDependents.Remove(key);
        if (entry.Filter) _filterDependents = _filterDependents.Remove(key);
        _pointCount -= entry.Cells.Length;
        _rangeCount -= entry.Ranges.Length;
    }

    private static ImmutableDictionary<TKey, ImmutableHashSet<CellKey>> AddToIndex<TKey>(
        ImmutableDictionary<TKey, ImmutableHashSet<CellKey>> index, TKey key, CellKey formula) where TKey : notnull
        => index.SetItem(key, (index.GetValueOrDefault(key) ?? ImmutableHashSet<CellKey>.Empty).Add(formula));

    private static ImmutableDictionary<TKey, ImmutableHashSet<CellKey>> RemoveFromIndex<TKey>(
        ImmutableDictionary<TKey, ImmutableHashSet<CellKey>> index, TKey key, CellKey formula) where TKey : notnull
    {
        var dependents = index[key].Remove(formula);
        return dependents.IsEmpty ? index.Remove(key) : index.SetItem(key, dependents);
    }

    private sealed record CachedFormula(FormulaValue Value, CellKey[] Cells, RangeKey[] Ranges, bool Clock, bool Filter, uint ExternalLinks);

    private sealed class FormulaTrace
    {
        public HashSet<CellKey>? Cells;
        public HashSet<RangeKey>? Ranges;
        public bool Clock, Filter;
        public uint ExternalLinks;
        public bool Reusable = true;

        public void AddCell(CellKey key)
        {
            if (!Reusable) return;
            if ((Cells ??= []).Add(key) && Cells.Count > MaximumFormulaCellDependencies) Reusable = false;
        }
    }
}
