using CellKey = (System.Guid Sheet, Jalium.Works.Engine.CellAddress Address);
using RuleKey = (System.Guid Sheet, System.Guid Rule);
using RangeKey = (System.Guid Sheet, Jalium.Works.Engine.CellRange Range);

namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private int _conditionalDependencyCount, _reusedConditionalAppearances, _invalidatedConditionalAppearances, _reusedConditionalMetrics;

    private T ReadConditionalMetric<T>(Dictionary<RuleKey, ConditionalMetric<T>> cache, Worksheet sheet,
        WorksheetConditionalFormat rule, Func<WorkbookCalculation, Worksheet, WorksheetConditionalFormat, T> evaluate)
    {
        var key = (sheet.Id, rule.Id);
        if (cache.TryGetValue(key, out var stored)) return stored.Value;
        var previous = _trace;
        var trace = _ignoreFilters ? null : new FormulaTrace();
        if (trace is not null) _trace = trace;
        try
        {
            if (trace is not null)
                foreach (var area in rule.Areas) TrackRange(sheet.Id, area);
            var value = evaluate(this, sheet, rule);
            cache.Add(key, new(value, _remaining < 0 ? null : RetainConditionalTrace(trace, 0)));
            return value;
        }
        finally { _trace = previous; }
    }

    private FormulaTrace? RetainConditionalTrace(FormulaTrace? trace, int metrics)
    {
        if (trace is not { Reusable: true }) return null;
        int count = TraceSize(trace) + metrics;
        if (count > MaximumDependencyCount - _conditionalDependencyCount) return null;
        _conditionalDependencyCount += count;
        return trace;
    }

    private void ReuseConditions(WorkbookCalculation next, HashSet<CellKey> changed,
        HashSet<CellKey> formulas)
    {
        bool cellsEdited = changed.Count != 0;
        changed.UnionWith(formulas);
        bool timeChanged = next._evaluationTime != _evaluationTime;
        bool dateChanged = next._evaluationTime.Date != _evaluationTime.Date;
        var retainedSheets = _sheets.Values.Where(sheet => next._sheets.TryGetValue(sheet.Id, out var later) &&
            later.ConditionalFormats == sheet.ConditionalFormats && later.RightToLeft == sheet.RightToLeft &&
            later.PivotTables == sheet.PivotTables).Select(sheet => sheet.Id).ToHashSet();
        Dictionary<Guid, CellAddress[]>? changedBySheet = null;
        var rangeChanges = new Dictionary<RangeKey, bool>();

        TransferMetrics(_formatStatistics, next._formatStatistics);
        TransferMetrics(_visualLimits, next._visualLimits);
        foreach (var (key, entry) in _formatCache)
        {
            if (!retainedSheets.Contains(key.Sheet) || changed.Contains(key) ||
                dateChanged && entry.DateSensitive || !CanReuse(entry.Trace) ||
                !entry.Metrics.All(rule => next._formatStatistics.ContainsKey((key.Sheet, rule)) || next._visualLimits.ContainsKey((key.Sheet, rule))))
                continue;
            next._formatCache.Add(key, entry);
            next._conditionalDependencyCount += TraceSize(entry.Trace!) + entry.Metrics.Length;
        }
        next._reusedConditionalAppearances = next._formatCache.Count;
        next._invalidatedConditionalAppearances = _formatCache.Count - next._formatCache.Count;
        next._reusedConditionalMetrics = next._formatStatistics.Count + next._visualLimits.Count;

        bool CanReuse(FormulaTrace? trace) => trace is not null &&
            !(timeChanged && (trace.Clock || trace.Filter) || cellsEdited && trace.Filter) &&
            trace.Cells?.Any(changed.Contains) != true && trace.Ranges?.Any(RangeChanged) != true;

        void TransferMetrics<T>(Dictionary<RuleKey, ConditionalMetric<T>> before, Dictionary<RuleKey, ConditionalMetric<T>> after)
        {
            foreach (var (key, metric) in before)
            {
                if (!retainedSheets.Contains(key.Sheet) || !CanReuse(metric.Trace)) continue;
                after.Add(key, metric);
                next._conditionalDependencyCount += TraceSize(metric.Trace!);
            }
        }

        bool RangeChanged(RangeKey key)
        {
            if (rangeChanges.TryGetValue(key, out bool known)) return known;
            changedBySheet ??= changed.GroupBy(cell => cell.Sheet)
                .ToDictionary(group => group.Key, group => group.Select(cell => cell.Address).Order().ToArray());
            if (!changedBySheet.TryGetValue(key.Sheet, out var addresses)) return rangeChanges[key] = false;
            int index = Array.BinarySearch(addresses, new CellAddress(key.Range.Top, key.Range.Left));
            if (index < 0) index = ~index;
            for (; index < addresses.Length && addresses[index].Row <= key.Range.Bottom; index++)
                if (key.Range.Contains(addresses[index])) return rangeChanges[key] = true;
            return rangeChanges[key] = false;
        }
    }

    private static int TraceSize(FormulaTrace trace) => (trace.Cells?.Count ?? 0) + (trace.Ranges?.Count ?? 0);
    private sealed record ConditionalMetric<T>(T Value, FormulaTrace? Trace);
    private sealed record ConditionalAppearanceEntry(WorksheetCellAppearance Appearance, FormulaTrace? Trace, Guid[] Metrics, bool DateSensitive);
}
