using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using CellKey = (System.Guid Sheet, Jalium.Works.Engine.CellAddress Address);

namespace Jalium.Works.Engine;

public enum WorksheetSpillBlockage { None, OccupiedCell, MergedCell, Table, OtherSpill, WorksheetBoundary, PivotTable, LegacyArray, DataTable }

public sealed record WorksheetSpill(CellAddress Anchor, CellRange? Range, int Rows, int Columns,
    WorksheetSpillBlockage Blockage = WorksheetSpillBlockage.None, CellAddress? Obstruction = null)
{
    public bool IsBlocked => Blockage != WorksheetSpillBlockage.None;
}

public sealed class WorksheetSpillEditException(CellAddress address, WorksheetSpill spill) :
    InvalidOperationException($"无法修改溢出范围 {spill.Range} 的单元格 {address}，请先编辑锚点 {spill.Anchor}。")
{
    public CellAddress Address { get; } = address;
    public WorksheetSpill Spill { get; } = spill;
}

public sealed partial class WorkbookCalculation
{
    private static readonly Regex ArraySyntax = new(@"[#\{]|\b(?:FILTER|SORT|SORTBY|UNIQUE|SEQUENCE|RANDARRAY|TAKE|DROP|HSTACK|VSTACK|TOROW|TOCOL|ANCHORARRAY|LET|LAMBDA|MAP|REDUCE|SCAN|TRANSPOSE|MMULT|XLOOKUP|XMATCH|VLOOKUP|HLOOKUP|LOOKUP|MATCH|TEXTBEFORE|TEXTAFTER|TEXTSPLIT|REGEXTEST|REGEXEXTRACT|REGEXREPLACE|" +
        @"IFNA|IFERROR|LENB?|TRIM|CLEAN|LOWER|UPPER|PROPER|T|UNICHAR|UNICODE|CHAR|CODE|LEFTB?|RIGHTB?|NUMBERVALUE|REPT|EXACT|TEXT|FINDB?|SEARCHB?|MIDB?|SUBSTITUTE|REPLACEB?)\s*\(",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly ConditionalWeakTable<WorkbookDocument, SpillCandidate[]> SpillCandidateIndex = new();
    private SpillPlan? _spillPlan;
    private SpillCandidate[]? _scenarioSpillCandidates;
    private bool _planningSpills;

    public WorksheetSpill? SpillAt(Guid sheetId, CellAddress address)
    {
        lock (_gate)
        {
            var plan = EnsureSpillPlan();
            var key = (sheetId, address);
            if (plan.Projections.TryGetValue(key, out var projection)) key = projection.Anchor;
            return plan.Anchors.GetValueOrDefault(key)?.Spill;
        }
    }

    public ImmutableArray<WorksheetSpill> Spills(Guid sheetId)
    {
        lock (_gate)
            return [.. EnsureSpillPlan().Anchors
                .Where(pair => pair.Key.Sheet == sheetId && pair.Value.Spill is not null)
                .OrderBy(pair => pair.Key.Address).Select(pair => pair.Value.Spill!)];
    }

    public bool IsSpillDestination(Guid sheetId, CellAddress address)
    {
        lock (_gate) return EnsureSpillPlan().Projections.ContainsKey((sheetId, address));
    }

    public ImmutableArray<CellAddress> SpillDestinations(Guid sheetId)
    {
        lock (_gate)
            return [.. EnsureSpillPlan().Projections.Keys.Where(key => key.Sheet == sheetId).Select(key => key.Address).Order()];
    }

    internal static bool IsSupportedSpillFormula(string formula, IReadOnlySet<string> names) =>
        ReadSpillExpression(formula, names) is not null;

    internal static bool CanEvaluateWorksheetsInParallel(WorkbookDocument workbook) =>
        workbook.DefinedNames.IsEmpty && workbook.ExternalLinks.IsEmpty &&
        workbook.Sheets.All(sheet => sheet.ArrayFormulas.IsEmpty && sheet.Tables.IsEmpty && sheet.DataTables.IsEmpty &&
            sheet.Cells.Values.All(cell => !cell.IsFormula ||
                !cell.Input.Contains('!') && !cell.Input.Contains("INDIRECT", StringComparison.OrdinalIgnoreCase))) &&
        Candidates(workbook).Length == 0;

    internal static HashSet<string> PotentialCallableNames(IEnumerable<(string Name, string Formula)> definitions)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasLambda = false;
        foreach (var (name, formula) in definitions)
        {
            names.Add(name);
            hasLambda |= formula.Contains("LAMBDA", StringComparison.OrdinalIgnoreCase);
        }
        if (!hasLambda) names.Clear();
        return names;
    }

    private static Expression? ReadSpillExpression(string formula, IReadOnlySet<string> names, bool legacyIntersection = false)
    {
        bool arraySyntax = ArraySyntax.IsMatch(formula);
        if (!arraySyntax && (legacyIntersection || !formula.Contains(' ')) && (names.Count == 0 || !formula.Contains('('))) return null;
        if (ReadAuditExpression(formula) is not { MayReturnArray: true } expression) return null;
        if (legacyIntersection && expression is ReferenceIntersection) return null;
        return arraySyntax || HasSpillSource(expression) ? expression : null;

        bool HasSpillSource(Expression item) => item switch
        {
            ReferenceIntersection => !legacyIntersection,
            Function function => function.IsNamedCall && names.Contains(function.Name) ||
                function.Arguments.Any(HasSpillSource),
            LambdaCall call => call.Target is NameReference name && names.Contains(name.Name) ||
                HasSpillSource(call.Target) || call.Arguments.Any(HasSpillSource),
            Binary binary => HasSpillSource(binary.Left) || HasSpillSource(binary.Right),
            ComputedRange range => HasSpillSource(range.First) || HasSpillSource(range.Last),
            Unary unary => HasSpillSource(unary.Operand),
            _ => false
        };
    }

    internal static bool IsSpillCandidate(string formula, IReadOnlySet<string> names) => ReadSpillExpression(formula, names) is not null;

    internal static void CheckSpillEdits(WorkbookDocument workbook, Guid sheetId,
        ImmutableDictionary<CellAddress, Cell?> changes)
    {
        if (Candidates(workbook).Length == 0) return;
        var calculation = new WorkbookCalculation(workbook);
        var sheet = calculation._sheets[sheetId];
        foreach (var (address, replacement) in changes.OrderBy(pair => pair.Key))
        {
            if (replacement is { Style: not null } && !Cell.ContentChanged(sheet.Cells.GetValueOrDefault(address), replacement) ||
                calculation.SpillAt(sheetId, address) is not { IsBlocked: false } spill || spill.Anchor == address)
                continue;
            if (changes.TryGetValue(spill.Anchor, out var anchorReplacement) && anchorReplacement is not { IsFormula: true })
                continue;
            throw new WorksheetSpillEditException(address, spill);
        }
    }

    private static SpillCandidate[] Candidates(WorkbookDocument workbook) => SpillCandidateIndex.GetValue(workbook, static source =>
    {
        var names = PotentialCallableNames(source.DefinedNames.Select(item => (item.Name, item.Formula)));
        return [.. source.Sheets.SelectMany(sheet =>
        {
            var anchors = sheet.ArrayFormulas.Select(array => array.Anchor).ToHashSet();
            return sheet.Cells.Where(pair => pair.Value.IsFormula && !anchors.Contains(pair.Key))
                .Select(pair => ReadSpillExpression(pair.Value.Input, names, source.LegacyImplicitIntersection) is { } expression
                    ? new SpillCandidate(sheet.Id, pair.Key, pair.Value.Input, expression) : null)
                .OfType<SpillCandidate>().OrderBy(candidate => candidate.Address);
        })];
    });

    private SpillPlan EnsureSpillPlan()
    {
        if (_spillPlan is { } existing) return existing;
        if (UseManualResults) return _spillPlan = ReadManualSpills();
        var candidates = _scenarioSpillCandidates ?? Candidates(SourceWorkbook);
        if (candidates.Length == 0) return _spillPlan = SpillPlan.Empty;

        _planningSpills = true;
        _spillPlan = SpillPlan.Empty;
        uint externalBefore = _externalLinksSeen;
        try
        {
            int passLimit = Math.Min(NestingBudget, candidates.Length + 3);
            int remainingWork = EvaluationBudget * 4;
            for (int pass = 0; pass < passLimit; pass++)
            {
                _legacyArrayResults.Clear();
                _calculatedDataTables?.Clear();
                var previous = _spillPlan;
                var next = new SpillPlan();
                var changed = new HashSet<CellKey>();
                foreach (var item in candidates)
                {
                    _calculationCancellation.ThrowIfCancellationRequested();
                    _goalSeekObservation?.CheckCancellation();
                    var sheet = _sheets[item.WorksheetId];
                    var key = (item.WorksheetId, item.Address);
                    if (remainingWork <= 0)
                    {
                        next.Anchors[key] = new(ArrayResult.Failure("#LIMIT!"));
                        continue;
                    }

                    _remaining = Math.Min(EvaluationBudget, remainingWork);
                    _externalLinksSeen = 0;
                    int budget = _remaining;
                    _evaluating.Add(key);
                    ArrayResult array;
                    try { array = item.Expression.EvaluateArray(new Evaluation(this, sheet, item.Address, item.Formula)); }
                    finally { _evaluating.Remove(key); }
                    remainingWork -= Math.Max(1, budget - _remaining) + (array.Values?.Length ?? 0);

                    var result = ApplySpill(next, sheet, item.Address, array) with { ExternalLinks = _externalLinksSeen };
                    next.Anchors[key] = result;
                    if (!next.Equivalent(result, previous.Anchors.GetValueOrDefault(key))) changed.Add(key);
                }

                _spillPlan = next;
                if (changed.Count == 0) return next;
                if (pass + 1 != passLimit && remainingWork > 0) continue;

                // Unstable arrays can arise when their size or values depend on their own output.
                // Drop their projections before a final pass so downstream formulas cannot reuse stale values.
                foreach (var key in changed)
                {
                    if (next.Anchors[key].Spill is { IsBlocked: false, Range: { } range })
                        foreach (var address in SpillAddresses(range))
                            if (address != key.Address) next.Projections.Remove((key.Sheet, address));
                    next.Anchors[key] = new(ArrayResult.Failure(remainingWork > 0 ? "#CYCLE!" : "#LIMIT!"),
                        ExternalLinks: next.Anchors[key].ExternalLinks);
                }
                return next;
            }
            return _spillPlan;
        }
        catch
        {
            // A deferred host function can suspend a pass. Never expose its partial projections.
            _spillPlan = null;
            throw;
        }
        finally
        {
            _planningSpills = false;
            _legacyArrayResults.Clear();
            _calculatedDataTables?.Clear();
            _externalLinksSeen = externalBefore;
        }
    }

    private SpillOutcome ApplySpill(SpillPlan plan, Worksheet sheet, CellAddress anchor, ArrayResult array)
    {
        if (array.Values is not { } values || !array.IsArray)
            return new(array with { Scalar = AtDisplayPrecision(sheet, anchor, array.Scalar) });

        int bottom = anchor.Row + array.Rows - 1, right = anchor.Column + array.Columns - 1;
        if (bottom >= CellAddress.RowCount || right >= CellAddress.ColumnCount)
            return new(ArrayResult.Failure("#SPILL!"), new(anchor, null, array.Rows, array.Columns, WorksheetSpillBlockage.WorksheetBoundary));

        var range = new CellRange(anchor, new(bottom, right));
        var merges = sheet.Merges.Where(item => item.Range.Intersects(range)).ToArray();
        var tables = sheet.Tables.Where(item => item.Range.Intersects(range)).ToArray();
        var pivots = sheet.PivotTables.Where(item => item.Output.Intersects(range)).ToArray();
        var fixedArrays = sheet.ArrayFormulas.Where(item => item.Range.Intersects(range)).ToArray();
        var dataTables = sheet.DataTables.Where(item => item.Output.Intersects(range)).ToArray();
        foreach (var address in SpillAddresses(range))
        {
            var blockage = merges.Any(merge => merge.Range.Contains(address)) ? WorksheetSpillBlockage.MergedCell
                : tables.Any(table => table.Range.Contains(address)) ? WorksheetSpillBlockage.Table
                : pivots.Any(pivot => pivot.Output.Contains(address)) ? WorksheetSpillBlockage.PivotTable
                : fixedArrays.Any(legacy => legacy.Range.Contains(address)) ? WorksheetSpillBlockage.LegacyArray
                : dataTables.Any(table => table.Output.Contains(address)) ? WorksheetSpillBlockage.DataTable
                : address == anchor ? WorksheetSpillBlockage.None
                : sheet.Cells.GetValueOrDefault(address) is { Input.Length: > 0 } ? WorksheetSpillBlockage.OccupiedCell
                : plan.Projections.ContainsKey((sheet.Id, address)) ? WorksheetSpillBlockage.OtherSpill
                : WorksheetSpillBlockage.None;
            if (blockage != WorksheetSpillBlockage.None)
                return new(ArrayResult.Failure("#SPILL!"), new(anchor, range, array.Rows, array.Columns, blockage, address));
        }

        if (plan.Projections.Count + values.Length - 1 > DocumentValidation.MaximumCells)
            return new(ArrayResult.Failure("#LIMIT!"));
        int index = 0;
        FormulaValue[]? rounded = null;
        foreach (var address in SpillAddresses(range))
        {
            var value = AtDisplayPrecision(sheet, address, values[index]);
            if (value != values[index])
            {
                rounded ??= (FormulaValue[])values.Clone();
                rounded[index] = value;
            }
            if (address != anchor) plan.Projections[(sheet.Id, address)] = new((sheet.Id, anchor), value);
            index++;
        }
        return new(rounded is null ? array : array with { Values = rounded }, new(anchor, range, array.Rows, array.Columns));
    }

    private static IEnumerable<CellAddress> SpillAddresses(CellRange range)
    {
        for (int row = range.Top; row <= range.Bottom; row++)
        for (int column = range.Left; column <= range.Right; column++)
            yield return new(row, column);
    }

    private sealed record SpillCandidate(Guid WorksheetId, CellAddress Address, string Formula, Expression Expression);
    private sealed record SpillOutcome(ArrayResult Array, WorksheetSpill? Spill = null, uint ExternalLinks = 0);
    private readonly record struct SpillProjection(CellKey Anchor, FormulaValue Value);

    private sealed class SpillPlan
    {
        internal static readonly SpillPlan Empty = new();
        internal Dictionary<CellKey, SpillOutcome> Anchors { get; } = [];
        internal Dictionary<CellKey, SpillProjection> Projections { get; } = [];

        internal bool Equivalent(SpillOutcome current, SpillOutcome? previous) =>
            previous is not null && current.Spill == previous.Spill && current.ExternalLinks == previous.ExternalLinks &&
            current.Array.Scalar == previous.Array.Scalar &&
            current.Array.Rows == previous.Array.Rows && current.Array.Columns == previous.Array.Columns &&
            current.Array.IsArray == previous.Array.IsArray &&
            (current.Array.Values is { } values ? previous.Array.Values is { } prior && values.AsSpan().SequenceEqual(prior)
                : previous.Array.Values is null);
    }

    private readonly record struct ArrayResult(int Rows, int Columns, FormulaValue[]? Values, FormulaValue Scalar, bool IsArray,
        LambdaClosure? Callable = null, bool IsOmitted = false)
    {
        internal FormulaValue First => Values is { } values ? values[0] : Scalar;
        internal static ArrayResult One(FormulaValue value) => new(1, 1, null, value, false);
        internal static ArrayResult Failure(string error) => One(FormulaValue.Error(error));
        internal static ArrayResult Grid(int rows, int columns, FormulaValue[] values) => new(rows, columns, values, default, true);
        internal FormulaValue At(int row, int column) => Values is { } values ? values[row * Columns + column] : Scalar;
    }
}
