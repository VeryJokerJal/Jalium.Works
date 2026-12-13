using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public readonly record struct WorksheetFormulaCell(Guid SheetId, CellAddress Address);

/// <summary>An input cell or range and its distance from the audited cell. Direct references have depth one.</summary>
public readonly record struct WorksheetFormulaDependency(Guid SheetId, CellRange Range, int Depth);

/// <summary>An evaluated expression or a resolved range address. Unselected conditional branches have no steps.</summary>
public readonly record struct WorksheetFormulaStep(WorksheetFormulaCell Cell, int Level, string Expression, FormulaValue Value);

/// <summary>A cell that produced the visible error during evaluation.</summary>
public readonly record struct WorksheetFormulaError(WorksheetFormulaCell Cell, string Code);

public sealed record WorksheetFormulaAudit(WorksheetFormulaCell Target, string? Formula, FormulaValue Value,
    bool FormulaHidden, ImmutableArray<WorksheetFormulaDependency> Precedents,
    ImmutableArray<WorksheetFormulaDependency> Dependents, ImmutableArray<WorksheetFormulaStep> Steps,
    ImmutableArray<WorksheetFormulaError> ErrorSources, ImmutableArray<WorksheetFormulaCell> Cycle,
    bool ReferenceSearchLimited, bool EvaluationStepsLimited)
{
    public ImmutableArray<WorkbookExternalLinkEvidence> ExternalSources { get; init; } = [];
    /// <summary>Syntax issue in the target's visible canonical formula. Errors inherited from other cells have no local range.</summary>
    public WorksheetFormulaDiagnostic? SyntaxDiagnostic { get; init; }
    /// <summary>Distinct visible worksheet areas selected by intersection operators in the evaluated target.</summary>
    public ImmutableArray<WorksheetRangeAddress> Intersections { get; init; } = [];
    public bool HasEmptyIntersection { get; init; }
}

public sealed partial class WorkbookCalculation
{
    private const int MaximumAuditLinks = 256;
    private const int MaximumAuditWork = 250_000;
    private readonly object _formulaAuditGate = new();
    private FormulaAuditIndex? _formulaAuditIndex;
    private FormulaAuditRecorder? _auditRecorder;

    /// <summary>Inspects a workbook snapshot without changing its data, calculation cache, or sampled time.</summary>
    public WorksheetFormulaAudit Audit(WorksheetFormulaCell target, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!target.Address.IsValid || !_sheets.TryGetValue(target.SheetId, out var sheet))
            throw new ArgumentException("找不到公式审计单元格。", nameof(target));

        var cell = sheet.Cells.GetValueOrDefault(target.Address);
        bool hidden = cell?.IsFormula == true && !WorksheetProtectionPolicy.CanShowFormula(sheet, target.Address);
        var recorder = new FormulaAuditRecorder(cancellationToken, collectSteps: !hidden);
        var reader = CreateAuditReader(recorder);
        var inspection = reader.Inspect(target.SheetId, target.Address);
        var value = inspection.Value;
        FormulaAuditIndex index;
        lock (_formulaAuditGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            index = _formulaAuditIndex ??= BuildFormulaAuditIndex(cancellationToken);
        }

        var search = new FormulaAuditSearch(index, cancellationToken);
        var precedents = hidden ? [] : search.Precedents(target, recorder.References);
        var dependents = search.Dependents(target);
        string? formula = cell?.IsFormula == true && !hidden ? cell.Input : null;
        return new(target, formula, value, hidden,
            precedents, dependents, hidden ? [] : [.. recorder.Steps],
            hidden ? [] : recorder.Sources(target, value),
            hidden ? [] : recorder.Cycle, index.IsLimited || search.IsLimited, recorder.StepsLimited)
        {
            ExternalSources = inspection.ExternalSources,
            Intersections = hidden ? [] : [.. recorder.Intersections],
            HasEmptyIntersection = !hidden && recorder.HasEmptyIntersection,
            SyntaxDiagnostic = formula is not null && value is { Kind: FormulaValueKind.Error, Text: "#PARSE!" }
                ? DiagnoseFormula(formula) : null
        };
    }

    private WorkbookCalculation(WorkbookDocument workbook, TimeProvider clock, DateTime sampledTime,
        IWorkbookFunctionSource? functions = null) : this(workbook)
    {
        _timeProvider = clock;
        _evaluationTime = sampledTime;
        _forceRecalculation = true;
        _functions = functions;
    }

    private WorkbookCalculation CreateAuditReader(FormulaAuditRecorder recorder)
        => new(SourceWorkbook, _timeProvider, _evaluationTime, _functions) { _auditRecorder = recorder };

    private FormulaAuditIndex BuildFormulaAuditIndex(CancellationToken cancellationToken)
    {
        var index = new FormulaAuditIndex();
        var dynamicCells = new List<WorksheetFormulaCell>();
        var names = new Dictionary<Guid, Expression?>();
        foreach (var sheet in SourceWorkbook.Sheets)
        {
            var addresses = new List<CellAddress>();
            foreach (var (address, cell) in sheet.Cells)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!cell.IsFormula || !WorksheetProtectionPolicy.CanShowFormula(sheet, address)) continue;
                addresses.Add(address);
                var location = new WorksheetFormulaCell(sheet.Id, address);
                if (ReadAuditExpression(cell.Input) is { } expression &&
                    AddAuditedReferences(index, location, expression, sheet, names, cancellationToken))
                    dynamicCells.Add(location);
            }
            addresses.Sort();
            index.Formulas.Add(sheet.Id, [.. addresses]);
        }

        // Resolve computed reference targets with the same evaluator and sampled time as a normal calculation.
        // Keep this pass bounded for large workbooks and retain authored links even when the limit is reached.
        if (dynamicCells.Count > 0)
        {
            var recorder = new FormulaAuditRecorder(cancellationToken, collectSteps: false);
            var reader = CreateAuditReader(recorder);
            reader.EnsureSpillPlan();
            int remaining = MaximumAuditWork;
            foreach (var location in dynamicCells)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (remaining <= 0) { index.IsLimited = true; break; }
                reader._remaining = Math.Min(remaining, EvaluationBudget);
                int start = reader._remaining;
                var result = reader.EvaluateCell(reader._sheets[location.SheetId], location.Address);
                remaining -= start - reader._remaining;
                if (result is { Kind: FormulaValueKind.Error, Text: "#LIMIT!" }) index.IsLimited = true;
            }
            foreach (var location in dynamicCells)
                if (recorder.References.TryGetValue(location, out var references))
                    foreach (var area in references) index.Add(location, area);
        }

        return index;
    }

    private bool AddAuditedReferences(FormulaAuditIndex index, WorksheetFormulaCell location, Expression root,
        Worksheet sheet, Dictionary<Guid, Expression?> names, CancellationToken cancellationToken)
    {
        var pending = new Stack<(Worksheet Sheet, Expression Expression, bool WorkbookNamesOnly)>();
        var visitedNames = new HashSet<(Guid Sheet, Guid Definition)>();
        pending.Push((sheet, root, false));
        bool dynamic = false;
        while (pending.TryPop(out var item))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (scope, expression, workbookNamesOnly) = item;
            void Push(Expression child) => pending.Push((scope, child, workbookNamesOnly));
            switch (expression)
            {
                case Reference reference:
                    Add(scope, reference.AreaAt(location.Address));
                    break;
                case SpillReference spill:
                    dynamic = true;
                    Push(spill.Reference);
                    break;
                case ImplicitIntersection intersection:
                    Push(intersection.Operand);
                    break;
                case RangeExpression range:
                    Add(scope, range.AreaAt(location.Address));
                    break;
                case ComputedRange range:
                    dynamic = true;
                    Push(range.Last);
                    Push(range.First);
                    break;
                case ReferenceIntersection overlap:
                    // Whole operand ranges would incorrectly make unrelated rows and columns precedents.
                    if (overlap.Left is Reference or RangeExpression && overlap.Right is Reference or RangeExpression)
                    {
                        if (overlap.Resolve(new Evaluation(this, scope, location.Address)).Area is { } common)
                            Add(scope, common);
                    }
                    else dynamic = true;
                    break;
                case ReferenceUnion union:
                    foreach (var part in union.Parts) Push(part);
                    break;
                case StructuredTableReference table:
                    if (table.Resolve(new Evaluation(this, scope, location.Address)).Area is { } tableArea)
                        Add(scope, tableArea);
                    break;
                case NameReference name:
                    bool explicitWorkbook = name.Sheet == WorkbookNames.WorkbookQualifier;
                    var lookup = name.Sheet is null || explicitWorkbook ? scope : _names.GetValueOrDefault(name.Sheet);
                    if (lookup is null) break;
                    var definition = FindDefinedName(lookup, name.Name, name.Sheet is not null && !explicitWorkbook,
                        workbookNamesOnly || explicitWorkbook);
                    if (definition is null)
                    {
                        if (name.Sheet is null && _tables.TryGetValue(name.Name, out var named) &&
                            new StructuredTableSelection(TableSection.Data).Resolve(named.Table, location.Address) is { } tableRange)
                            Add(scope, new(tableRange, named.Sheet.Name));
                    }
                    else if (visitedNames.Add((lookup.Id, definition.Id)))
                    {
                        if (!names.TryGetValue(definition.Id, out var namedExpression))
                            names[definition.Id] = namedExpression = ReadAuditExpression(definition.Formula, definedName: true);
                        if (namedExpression is not null) pending.Push((lookup, namedExpression, definition.WorksheetId is null));
                    }
                    break;
                case Function function:
                    if (function.Name is "LET" or "LAMBDA")
                    {
                        dynamic = true;
                        break;
                    }
                    dynamic |= function.ReturnsReference || function.IsNamedCall &&
                        FindDefinedName(scope, function.Name, qualified: false, workbookNamesOnly) is not null;
                    foreach (var argument in function.Arguments) Push(argument);
                    break;
                case LambdaCall call:
                    dynamic = true;
                    Push(call.Target);
                    foreach (var argument in call.Arguments) Push(argument);
                    break;
                case Unary unary:
                    Push(unary.Operand);
                    break;
                case Binary binary:
                    Push(binary.Right);
                    Push(binary.Left);
                    break;
            }
        }
        return dynamic;

        void Add(Worksheet context, CellArea area)
        {
            var referencedSheet = area.Sheet is null ? context : _names.GetValueOrDefault(area.Sheet);
            if (referencedSheet is not null) index.Add(location, new(referencedSheet.Id, Normalize(area.Range)));
        }
    }

    private static Expression? ReadAuditExpression(string source, bool definedName = false)
    {
        if (source.Length <= 1 || source[0] != '=') return null;
        try { return new FormulaParser(source[1..], definedName: definedName).Parse(); }
        catch (FormulaSyntaxException) { return null; }
    }

    private static CellRange Normalize(CellRange range)
        => new(new(range.Top, range.Left), new(range.Bottom, range.Right));

    private readonly record struct AuditArea(Guid SheetId, CellRange Range);

    private sealed class FormulaAuditIndex
    {
        internal Dictionary<Guid, CellAddress[]> Formulas { get; } = [];
        internal Dictionary<WorksheetFormulaCell, HashSet<AuditArea>> Inputs { get; } = [];
        internal Dictionary<WorksheetFormulaCell, HashSet<WorksheetFormulaCell>> PointIndex { get; } = [];
        internal Dictionary<Guid, List<(CellRange Range, WorksheetFormulaCell Source)>> RangeIndex { get; } = [];
        internal bool IsLimited { get; set; }
        private int _links;

        internal void Add(WorksheetFormulaCell source, AuditArea area)
        {
            if (_links >= MaximumDependencyCount) { IsLimited = true; return; }
            if (!Inputs.TryGetValue(source, out var inputs)) Inputs[source] = inputs = [];
            if (!inputs.Add(area)) return;
            _links++;
            if (area.Range.Count == 1)
            {
                var cell = new WorksheetFormulaCell(area.SheetId, area.Range.Start);
                if (!PointIndex.TryGetValue(cell, out var dependents)) PointIndex[cell] = dependents = [];
                dependents.Add(source);
            }
            else
            {
                if (!RangeIndex.TryGetValue(area.SheetId, out var dependents)) RangeIndex[area.SheetId] = dependents = [];
                dependents.Add((area.Range, source));
            }
        }
    }

    private sealed class FormulaAuditSearch(FormulaAuditIndex index, CancellationToken cancellationToken)
    {
        private int _remaining;
        internal bool IsLimited { get; private set; }

        internal ImmutableArray<WorksheetFormulaDependency> Precedents(WorksheetFormulaCell target,
            Dictionary<WorksheetFormulaCell, HashSet<AuditArea>> observed)
        {
            _remaining = MaximumAuditWork;
            var visited = new HashSet<WorksheetFormulaCell> { target };
            var pending = new Queue<(WorksheetFormulaCell Cell, int Depth)>();
            var output = new List<WorksheetFormulaDependency>();
            var emitted = new HashSet<AuditArea>();
            pending.Enqueue((target, 1));
            while (pending.TryDequeue(out var step) && Charge())
            {
                var known = index.Inputs.GetValueOrDefault(step.Cell) ?? [];
                var actual = observed.GetValueOrDefault(step.Cell) ?? [];
                foreach (var area in known.Concat(actual).Distinct().OrderBy(area => area.SheetId)
                    .ThenBy(area => area.Range.Start).ThenBy(area => area.Range.End))
                {
                    if (emitted.Add(area))
                    {
                        if (output.Count == MaximumAuditLinks) { IsLimited = true; return [.. output]; }
                        output.Add(new(area.SheetId, area.Range, step.Depth));
                    }
                    foreach (var address in FormulasIn(area))
                    {
                        var cell = new WorksheetFormulaCell(area.SheetId, address);
                        if (visited.Add(cell)) pending.Enqueue((cell, step.Depth + 1));
                    }
                }
            }
            return [.. output];
        }

        internal ImmutableArray<WorksheetFormulaDependency> Dependents(WorksheetFormulaCell target)
        {
            _remaining = MaximumAuditWork;
            var visited = new HashSet<WorksheetFormulaCell> { target };
            var pending = new Queue<(WorksheetFormulaCell Cell, int Depth)>();
            var output = new List<WorksheetFormulaDependency>();
            pending.Enqueue((target, 1));
            while (pending.TryDequeue(out var step) && Charge())
            {
                foreach (var cell in AdjacentDependents(step.Cell).Distinct().OrderBy(cell => cell.SheetId).ThenBy(cell => cell.Address))
                {
                    if (!visited.Add(cell)) continue;
                    if (output.Count == MaximumAuditLinks) { IsLimited = true; return [.. output]; }
                    output.Add(new(cell.SheetId, new(cell.Address, cell.Address), step.Depth));
                    pending.Enqueue((cell, step.Depth + 1));
                }
            }
            return [.. output];
        }

        private IEnumerable<CellAddress> FormulasIn(AuditArea area)
        {
            var addresses = index.Formulas[area.SheetId];
            int start = Array.BinarySearch(addresses, new CellAddress(area.Range.Top, area.Range.Left));
            for (int index = start >= 0 ? start : ~start; index < addresses.Length; index++)
            {
                var address = addresses[index];
                if (address.Row > area.Range.Bottom || !Charge()) yield break;
                if (area.Range.Contains(address)) yield return address;
            }
        }

        private IEnumerable<WorksheetFormulaCell> AdjacentDependents(WorksheetFormulaCell cell)
        {
            if (index.PointIndex.TryGetValue(cell, out var points))
                foreach (var dependent in points)
                {
                    if (!Charge()) yield break;
                    yield return dependent;
                }
            if (index.RangeIndex.TryGetValue(cell.SheetId, out var ranges))
                foreach (var (range, dependent) in ranges)
                {
                    if (!Charge()) yield break;
                    if (range.Contains(cell.Address)) yield return dependent;
                }
        }

        private bool Charge()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (--_remaining >= 0) return true;
            IsLimited = true;
            return false;
        }
    }

    private sealed partial class Evaluation
    {
        internal void TraceIntersection(NameResolution resolution) =>
            book._auditRecorder?.RecordIntersection(book, resolution);
    }

    private sealed class FormulaAuditRecorder(CancellationToken cancellationToken, bool collectSteps)
    {
        private const int MaximumSteps = 256;
        private readonly List<(WorksheetFormulaCell Cell, bool Visible, int ErrorStart)> _stack = [];
        private readonly List<WorksheetFormulaError> _errors = [];
        private readonly Dictionary<WorksheetFormulaCell, WorksheetFormulaError> _knownErrors = [];
        private readonly List<int> _expressionErrors = [];
        internal Dictionary<WorksheetFormulaCell, HashSet<AuditArea>> References { get; } = [];
        internal List<WorksheetFormulaStep> Steps { get; } = [];
        internal List<WorksheetRangeAddress> Intersections { get; } = [];
        internal bool HasEmptyIntersection { get; private set; }
        internal ImmutableArray<WorksheetFormulaCell> Cycle { get; private set; } = [];
        internal bool StepsLimited { get; private set; }

        internal void RecordIntersection(WorkbookCalculation book, NameResolution resolution)
        {
            if (!collectSteps || _stack is not [{ Visible: true }]) return;
            if (resolution.AreaCount == 0)
            {
                if (resolution.Value.Text == "#NULL!") HasEmptyIntersection = true;
                return;
            }
            foreach (var area in resolution.Areas())
            {
                if (area.Sheet is null || !book._names.TryGetValue(area.Sheet, out var target) || !target.IsVisible) continue;
                var address = new WorksheetRangeAddress(target.Id, Normalize(area.Range));
                if (Intersections.Contains(address)) continue;
                if (Intersections.Count >= MaximumAuditLinks) { StepsLimited = true; break; }
                Intersections.Add(address);
            }
        }

        internal void BeforeRead(Guid sheetId, CellAddress address, bool track)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (track) TrackArea(sheetId, new(address, address));
        }

        internal void TrackArea(Guid sheetId, CellRange range)
        {
            if (_stack.Count == 0 || !_stack[^1].Visible) return;
            var source = _stack[^1].Cell;
            if (!References.TryGetValue(source, out var references)) References[source] = references = [];
            if (references.Count < MaximumFormulaCellDependencies)
                references.Add(new(sheetId, Normalize(range)));
        }

        internal void Enter(Guid sheetId, CellAddress address, bool visible)
            => _stack.Add((new(sheetId, address), visible && (_stack.Count == 0 || _stack[^1].Visible), _errors.Count));

        internal void Leave() => _stack.RemoveAt(_stack.Count - 1);

        internal int EnterExpression()
        {
            if (!collectSteps || _stack is not [.., { Visible: true }]) return -1;
            int level = _expressionErrors.Count;
            _expressionErrors.Add(_errors.Count);
            return level;
        }

        internal void FinishExpression(string formula, Expression expression, int level, FormulaValue value)
        {
            int firstError = _expressionErrors[^1];
            _expressionErrors.RemoveAt(_expressionErrors.Count - 1);
            if (value.Kind != FormulaValueKind.Error)
                _errors.RemoveRange(firstError, _errors.Count - firstError);
            if (Steps.Count >= MaximumSteps) { StepsLimited = true; return; }
            int length = expression.End - expression.Start;
            if (length <= 0) return;
            string text = formula.Substring(expression.Start + 1, Math.Min(length, 240));
            if (length > 240) text += "…";
            Steps.Add(new(_stack[^1].Cell, level, text, value));
        }

        internal void ClearHandledErrors()
        {
            if (!collectSteps || _stack is not [.., { Visible: true }] || _expressionErrors.Count == 0) return;
            int firstError = _expressionErrors[^1];
            _errors.RemoveRange(firstError, _errors.Count - firstError);
        }

        internal void RecordError(Guid sheetId, CellAddress address, FormulaValue value)
        {
            if (!collectSteps || value is not { Kind: FormulaValueKind.Error, Text: { } code } ||
                _errors.Count >= MaximumSteps) return;
            var cell = new WorksheetFormulaCell(sheetId, address);
            if (_stack.Count > 0)
            {
                var frame = _stack[^1];
                if (frame.Cell == cell)
                {
                    if (_stack.Count > 1 && !_stack[^2].Visible) return;
                    for (int index = frame.ErrorStart; index < _errors.Count; index++)
                        if (_errors[index].Code == code)
                        {
                            _knownErrors[cell] = _errors[index];
                            return;
                        }
                }
                else if (!frame.Visible) return;
            }
            var origin = new WorksheetFormulaError(cell, code);
            if (_stack.Count > 0 && _stack[^1].Cell == cell)
                _knownErrors[cell] = origin;
            _errors.Add(origin);
        }

        internal void ReadCachedError(Guid sheetId, CellAddress address, FormulaValue value)
        {
            if (!collectSteps || value is not { Kind: FormulaValueKind.Error, Text: { } code } ||
                _errors.Count >= MaximumSteps || _stack is [.., { Visible: false }]) return;
            var cell = new WorksheetFormulaCell(sheetId, address);
            _errors.Add(_knownErrors.GetValueOrDefault(cell, new(cell, code)));
        }

        internal ImmutableArray<WorksheetFormulaError> Sources(WorksheetFormulaCell target, FormulaValue value)
        {
            if (value.Kind != FormulaValueKind.Error) return [];
            var sources = _errors.Where(error => error.Code == value.Text && error.Cell != target).Distinct().ToImmutableArray();
            return sources.IsEmpty && value.Text is { } code ? [new(target, code)] : sources;
        }

        internal void RecordCycle(Guid sheetId, CellAddress address)
        {
            if (!collectSteps || !Cycle.IsEmpty) return;
            var cell = new WorksheetFormulaCell(sheetId, address);
            int first = _stack.FindIndex(frame => frame.Cell == cell);
            if (first < 0 || _stack.Skip(first).Any(frame => !frame.Visible)) return;
            Cycle = [.. _stack.Skip(first).Select(frame => frame.Cell), cell];
        }
    }
}
