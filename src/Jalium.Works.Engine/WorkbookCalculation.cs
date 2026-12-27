using System.Collections.Immutable;
using System.Globalization;

namespace Jalium.Works.Engine;

public enum FormulaValueKind { Blank, Number, Text, Boolean, Error }

public readonly record struct FormulaValue(FormulaValueKind Kind, double Number, string? Text)
{
    public static FormulaValue Blank => default;
    public static FormulaValue Numeric(double value) => double.IsFinite(value)
        ? new(FormulaValueKind.Number, value == 0 ? 0 : value, null) : Error("#NUM!");
    public static FormulaValue String(string value) => new(FormulaValueKind.Text, 0, value);
    public static FormulaValue Boolean(bool value) => new(FormulaValueKind.Boolean, value ? 1 : 0, null);
    public static FormulaValue Error(string value) => new(FormulaValueKind.Error, 0, value);

    internal Cell? ToCell(CellStyle? style) => Kind switch
    {
        FormulaValueKind.Number => new(Number.ToString("R", CultureInfo.InvariantCulture), CellValueKind.Number, style),
        FormulaValueKind.Boolean => new(Number == 0 ? "FALSE" : "TRUE", CellValueKind.Boolean, style),
        FormulaValueKind.Text => new(Text ?? "", CellValueKind.Text, style),
        FormulaValueKind.Error => new(Text ?? "#VALUE!", CellValueKind.Error, style),
        _ => style is null ? null : new("", Style: style)
    };

    public string Display(CellStyle? style = null, CultureInfo? culture = null)
        => Display(style, culture, WorkbookDateSystem.Excel1900);

    public string Display(CellStyle? style, CultureInfo? culture, WorkbookDateSystem dateSystem)
        => Present(style, culture, dateSystem).Text;

    public WorksheetNumberPresentation Present(CellStyle? style, CultureInfo? culture, WorkbookDateSystem dateSystem)
    {
        culture ??= CultureInfo.CurrentCulture;
        if (WorksheetNumberFormatting.TryPresent(this, style, culture, dateSystem, out var custom))
            return custom;
        return new(Kind switch
        {
            FormulaValueKind.Number when style?.NumberFormat is CellNumberFormat.Date or CellNumberFormat.Time or CellNumberFormat.DateTime
                => WorkbookCalendar.Format(Number, style.NumberFormat, dateSystem),
            FormulaValueKind.Number => Number.ToString(style?.NumberFormat switch
            {
                CellNumberFormat.Decimal => "N2",
                CellNumberFormat.Percent => "P2",
                CellNumberFormat.Currency => "C2",
                _ => "G15"
            }, culture),
            FormulaValueKind.Text or FormulaValueKind.Error => Text ?? "",
            FormulaValueKind.Boolean => Number == 0 ? "FALSE" : "TRUE",
            _ => ""
        });
    }

    internal static FormulaValue FromCell(Cell cell) => cell.ValueKind switch
    {
        CellValueKind.Text => String(cell.Input),
        CellValueKind.Error => Error(cell.Input),
        CellValueKind.Boolean => bool.TryParse(cell.Input, out var flag) ? Boolean(flag) : Error("#VALUE!"),
        CellValueKind.Number => double.TryParse(cell.Input, NumberStyles.Float, CultureInfo.InvariantCulture, out var exact)
            ? Numeric(exact) : Error("#VALUE!"),
        _ when cell.Input.Length == 0 => Blank,
        _ when cell.Input[0] == '\'' => String(cell.Input[1..]),
        _ when bool.TryParse(cell.Input, out var flag) => Boolean(flag),
        _ when double.TryParse(cell.Input, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) => Numeric(number),
        _ => String(cell.Input)
    };

    internal bool TryNumber(out double number)
    {
        number = Number;
        return Kind is FormulaValueKind.Blank or FormulaValueKind.Number or FormulaValueKind.Boolean
            || Kind == FormulaValueKind.Text && double.TryParse(Text, NumberStyles.Float, CultureInfo.InvariantCulture, out number);
    }
}

public readonly record struct FormulaInspection(FormulaValue Value, FormulaValue? ImportedStaleValue)
{
    public FormulaValue DisplayValue => ImportedStaleValue ?? Value;
    public bool NeedsRecalculation { get; init; }
    public WorkbookFormulaResultOrigin ResultOrigin { get; init; }
    public System.Collections.Immutable.ImmutableArray<WorkbookExternalLinkEvidence> ExternalSources { get; init; } = [];
}

public sealed partial class WorkbookCalculation(WorkbookDocument document)
{
    private const int RangeBudget = 100_000;
    private const int EvaluationBudget = 250_000;
    private const int NestingBudget = 128;
    private readonly Dictionary<Guid, Worksheet> _sheets = document.Sheets.ToDictionary(sheet => sheet.Id);
    private readonly Dictionary<string, WorksheetNamedStyle> _namedCellStyles =
        document.NamedCellStyles.ToDictionary(style => style.Name, WorksheetNamedStyles.NameComparer);
    private readonly Dictionary<string, Worksheet> _names = document.Sheets.ToDictionary(sheet => sheet.Name, StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (Worksheet Sheet, WorkbookTable Table)> _tables = document.Sheets
        .SelectMany(sheet => sheet.Tables.Select(table => (Sheet: sheet, Table: table)))
        .ToDictionary(item => item.Table.Name, StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(Guid? Scope, string Name), WorkbookDefinedName> _definedNames =
        document.DefinedNames.ToDictionary(definition => WorkbookNames.Key(definition.WorksheetId, definition.Name));
    private readonly Dictionary<Guid, Expression?> _nameExpressions = [];
    private readonly HashSet<Guid> _evaluatingNames = [];
    private readonly HashSet<(Guid Sheet, CellAddress Address)> _evaluating = [];
    private readonly object _gate = new();
    private readonly TimeProvider _timeProvider = TimeProvider.System;
    private readonly DateTime _evaluationTime = TimeProvider.System.GetLocalNow().DateTime;
    private readonly CultureInfo _dateCulture = CultureInfo.CurrentCulture;
    private readonly bool _forceRecalculation;
    private readonly CancellationToken _calculationCancellation;
    private int _remaining;

    public WorkbookCalculation(WorkbookDocument document, TimeProvider timeProvider) : this(document)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
        _evaluationTime = timeProvider.GetLocalNow().DateTime;
    }

    internal WorkbookCalculation(WorkbookDocument document, TimeProvider timeProvider, CultureInfo dateCulture,
        CancellationToken cancellationToken) : this(document, timeProvider)
    {
        _dateCulture = dateCulture;
        _calculationCancellation = cancellationToken;
    }

    internal WorkbookCalculation(WorkbookDocument document, CancellationToken cancellationToken) : this(document)
        => _calculationCancellation = cancellationToken;

    internal WorkbookCalculation(WorkbookDocument document, TimeProvider timeProvider, CancellationToken cancellationToken, DateTime sampledTime)
        : this(document)
    {
        _timeProvider = timeProvider;
        _evaluationTime = sampledTime;
        _forceRecalculation = true;
        _calculationCancellation = cancellationToken;
    }

    private bool UseManualResults => !_forceRecalculation && document.CalculationMode == WorkbookCalculationMode.Manual;

    public WorkbookDateSystem DateSystem => document.DateSystem;
    internal WorkbookReferenceStyle ReferenceStyle => document.ReferenceStyle;
    internal WorkbookDocument SourceWorkbook => document;
    public Guid WorkbookId => document.Id;
    internal WorkbookFontTheme FontTheme => document.FontTheme ?? WorkbookFontTheme.Default;
    internal WorkbookGridFont? GridFont => document.GridFont is { } font && FontTheme.Resolve(font.Theme, font.ThemeScript) is { } family &&
        family != font.Family ? font with { Family = family } : document.GridFont;

    public FormulaValue Value(Guid sheetId, CellAddress address) => Read(sheetId, address, includeCache: false).Value;

    public FormulaInspection Inspect(Guid sheetId, CellAddress address) => Read(sheetId, address, includeCache: true);

    private FormulaInspection Read(Guid sheetId, CellAddress address, bool includeCache)
    {
        lock (_gate)
        {
            if (!_sheets.TryGetValue(sheetId, out var sheet) || !address.IsValid)
                return new(FormulaValue.Error("#REF!"), null);
            EnsureSpillPlan();
            if (sheet.DataTableAt(address) is { } table) return InspectDataTableCell(sheet, table, address);
            if (UseManualResults) return ReadManualResult(sheet, address);
            _remaining = EvaluationBudget;
            _externalLinksSeen = 0;
            var current = EvaluateCell(sheet, address);
            FormulaValue? imported = null;
            if (includeCache && current.Kind == FormulaValueKind.Error && current.Text is "#NAME?" or "#PARSE!" &&
                sheet.ArrayFormulaAt(address) is { } legacy && legacy.ImportedResults.TryGetValue(address, out var original))
                imported = original;
            if (includeCache && current.Kind == FormulaValueKind.Error &&
                (current.Text is "#NAME?" or "#PARSE!" || current.Text == "#REF!" && _externalLinksSeen != 0) &&
                sheet.Cells.GetValueOrDefault(address) is { IsFormula: true, ImportedCache: { } cache } stored)
                imported = FormulaValue.FromCell(new Cell(cache, stored.ImportedCacheKind ?? CellValueKind.Auto));
            var sourceAddress = _spillPlan is { } spills && spills.Projections.TryGetValue((sheetId, address), out var projection)
                ? projection.Anchor.Address : sheet.ArrayFormulaAt(address)?.Anchor ?? address;
            bool pending = _functions is not null && current.Kind == FormulaValueKind.Error &&
                (current.Text is "#BUSY!" or "#BLOCKED!" or "#LIMIT!" or "#CONNECT!" ||
                current.Text == "#VALUE!" && _functions.HasInvalidArguments(sheetId, sourceAddress));
            return new(current, imported)
            {
                NeedsRecalculation = imported.HasValue || pending,
                ResultOrigin = pending ? WorkbookFormulaResultOrigin.None : imported.HasValue ? WorkbookFormulaResultOrigin.Imported :
                    sheet.Cells.GetValueOrDefault(sourceAddress)?.IsFormula == true
                        ? WorkbookFormulaResultOrigin.Calculated : WorkbookFormulaResultOrigin.None,
                ExternalSources = includeCache && _externalLinksSeen != 0 && WorksheetProtectionPolicy.CanShowFormula(sheet, sourceAddress)
                    ? ExternalEvidence(_externalLinksSeen) : []
            };
        }
    }

    internal FormulaValue[] EvaluateBatch(Worksheet sheet, IEnumerable<CellAddress> addresses)
    {
        lock (_gate)
        {
            EnsureSpillPlan();
            _remaining = EvaluationBudget;
            return addresses.Select(address =>
            {
                var value = EvaluateCell(sheet, address);
                if (value.Kind == FormulaValueKind.Error && value.Text == "#LIMIT!")
                    throw new InvalidDataException("选区中的公式超出排序计算预算。");
                return value;
            }).ToArray();
        }
    }

    private FormulaValue EvaluateCell(Worksheet sheet, CellAddress address, bool track = true)
    {
        _calculationCancellation.ThrowIfCancellationRequested();
        if (sheet.IsChartSheet) return FormulaValue.Error("#REF!");
        var key = (sheet.Id, address);
        if (_goalSeekObservation is { } observed)
        {
            observed.CheckCancellation();
            if (!_planningSpills) observed.Read(sheet.Id, address);
        }
        var caller = _trace;
        var audit = _auditRecorder;
        audit?.BeforeRead(sheet.Id, address, track);
        if (track) caller?.AddCell(key);
        if (--_remaining < 0 || _evaluating.Count + _evaluatingNames.Count >= NestingBudget)
        {
            if (caller is not null) caller.Reusable = false;
            return FormulaValue.Error("#LIMIT!");
        }
        if (sheet.DataTableAt(address) is { } table)
        {
            var value = InspectDataTableCell(sheet, table, address).Value;
            audit?.RecordError(sheet.Id, address, value);
            return value;
        }
        if (UseManualResults)
        {
            var displayed = ReadManualResult(sheet, address).DisplayValue;
            audit?.RecordError(sheet.Id, address, displayed);
            return displayed;
        }
        if (!sheet.ArrayFormulas.IsEmpty && LegacySlots(sheet).TryGetValue(address, out var array))
            return EvaluateLegacyArray(sheet, array, address);
        if (_spillPlan is { } spills)
        {
            if (spills.Projections.TryGetValue(key, out var projection))
            {
                if (_evaluating.Contains(projection.Anchor)) return FormulaValue.Error("#CYCLE!");
                if (!_planningSpills && _goalSeekObservation is { } probe && probe.VisitedSpills.Add(projection.Anchor))
                    _ = EvaluateCell(sheet, projection.Anchor.Address, track: false);
                RememberExternal(spills.Anchors.GetValueOrDefault(projection.Anchor)?.ExternalLinks ?? 0);
                caller?.AddCell(projection.Anchor);
                audit?.RecordError(sheet.Id, address, projection.Value);
                return projection.Value;
            }
            if (spills.Anchors.TryGetValue(key, out var outcome) && audit is null && (_planningSpills || _goalSeekObservation is null))
            {
                RememberExternal(outcome.ExternalLinks);
                return _evaluating.Contains(key) ? FormulaValue.Error("#CYCLE!") : outcome.Array.First;
            }
        }
        if (!sheet.Cells.TryGetValue(address, out var cell))
            return FormulaValue.Blank;
        if (!cell.IsFormula)
        {
            var value = FormulaValue.FromCell(cell);
            audit?.RecordError(sheet.Id, address, value);
            return value;
        }

        if (!_planningSpills && _cache.TryGetValue(key, out var existing))
        {
            RememberExternal(existing.ExternalLinks);
            audit?.ReadCachedError(sheet.Id, address, existing.Value);
            return existing.Value;
        }
        if (!_evaluating.Add(key))
        {
            if (caller is not null) caller.Reusable = false;
            audit?.RecordCycle(sheet.Id, address);
            return FormulaValue.Error("#CYCLE!");
        }
        var trace = new FormulaTrace();
        _trace = trace;
        _evaluatedFormulas++;
        audit?.Enter(sheet.Id, address, WorksheetProtectionPolicy.CanShowFormula(sheet, address));
        try
        {
            FormulaValue result;
            try
            {
                var expression = new FormulaParser(cell.Input[1..]).Parse();
                result = expression.Evaluate(new Evaluation(this, sheet, address, cell.Input));
                if (!_planningSpills && _spillPlan?.Anchors.GetValueOrDefault(key) is { } planned)
                {
                    RememberExternal(planned.ExternalLinks);
                    result = planned.Array.First;
                }
            }
            catch (FormulaSyntaxException) { result = FormulaValue.Error("#PARSE!"); }
            result = AtDisplayPrecision(sheet, address, result);
            audit?.RecordError(sheet.Id, address, result);
            if (result.Kind == FormulaValueKind.Error && result.Text is "#LIMIT!" or "#CYCLE!") trace.Reusable = false;
            if (trace.Reusable && !_planningSpills) trace.Reusable = CacheFormula(key, result, trace);
            return result;
        }
        finally
        {
            audit?.Leave();
            if (caller is not null) caller.ExternalLinks |= trace.ExternalLinks;
            if (!trace.Reusable && caller is not null) caller.Reusable = false;
            _trace = caller;
            _evaluating.Remove(key);
        }
    }

    private FormulaValue AtDisplayPrecision(Worksheet sheet, CellAddress address, FormulaValue value) =>
        document.PrecisionAsDisplayed
            ? WorksheetNumberFormatting.ApplyDisplayedPrecision(value, sheet.Cells.GetValueOrDefault(address)?.Style) : value;

    private WorkbookDefinedName? FindDefinedName(Worksheet lookup, string name, bool qualified, bool workbookNamesOnly)
    {
        var local = qualified || !workbookNamesOnly ? _definedNames.GetValueOrDefault(WorkbookNames.Key(lookup.Id, name)) : null;
        return local ?? (qualified ? null : _definedNames.GetValueOrDefault(WorkbookNames.Key(null, name)));
    }

    private sealed partial class Evaluation(WorkbookCalculation book, Worksheet sheet, CellAddress? address = null,
        string? formula = null, Binding? bindings = null, bool fixedArray = false, bool workbookNamesOnly = false,
        Func<int, FormulaValue>? pivotValue = null)
    {
        internal FormulaValue PivotValue(int index) => pivotValue!(index);
        internal int EnterExpression() => book._auditRecorder?.EnterExpression() ?? -1;
        internal void FinishExpression(Expression expression, int level, FormulaValue value)
        {
            if (level >= 0 && formula is not null)
                book._auditRecorder?.FinishExpression(formula, expression, level, value);
        }
        internal void ClearHandledAuditErrors() => book._auditRecorder?.ClearHandledErrors();

        internal void TraceArea(Expression expression, CellArea area)
        {
            int level = EnterExpression();
            if (level < 0) return;
            string location = area.Sheet is { } name ? $"{name}!{area.Range}" : area.Range.ToString();
            FinishExpression(expression, level, FormulaValue.String(location));
        }

        internal FormulaValue Cell(CellAddress address, string? sheetName, bool track = true)
            => Sheet(sheetName) is { } target ? book.EvaluateCell(target, address, track) :
                book.ExternalCell(sheetName, address);

        internal void TrackArea(CellArea area)
        {
            if (Sheet(area.Sheet) is { } target) book.TrackRange(target.Id, area.Range);
            else _ = book.ExternalSheet(area.Sheet, track: true);
        }

        internal bool HasSheet(string? name) => Sheet(name) is { IsChartSheet: false } || book.ExternalSheet(name, track: true) is not null;
        internal IEnumerable<FormulaValue> SubtotalValues(CellArea area, bool excludeManual) =>
            Sheet(area.Sheet) is { } target ? book.SubtotalValues(target, area.Range, excludeManual) :
                book.ExternalRange(area.Sheet, area.Range);
        internal bool Charge() => --book._remaining >= 0;
        internal WorkbookDateSystem DateSystem => book.DateSystem;
        internal CultureInfo DateCulture => book._dateCulture;
        internal DateTime Time
        {
            get
            {
                if (book._trace is { } trace) trace.Clock = true;
                if (!book._planningSpills && book._goalSeekObservation is { } observed) observed.UsesClock = true;
                return book._evaluationTime;
            }
        }

        internal Random CreateRandom(int functionOffset)
        {
            var location = address.GetValueOrDefault();
            int seed = unchecked(((Time.Ticks.GetHashCode() * 397 ^ sheet.Id.GetHashCode()) * 397 ^ location.Row) *
                397 ^ location.Column);
            return new Random(unchecked(seed * 397 ^ functionOffset));
        }

        internal AreaResult ResolveTable(string? name, StructuredTableSelection selection)
        {
            var source = sheet;
            WorkbookTable? table;
            if (name is not null)
            {
                if (!book._tables.TryGetValue(name, out var found)) return AreaResult.Failure("#NAME?");
                (source, table) = found;
            }
            else
                table = address is { } cell ? sheet.Tables.FirstOrDefault(candidate => candidate.Range.Contains(cell)) : null;
            return table is not null && selection.Resolve(table, address) is { } range
                ? AreaResult.Reference(new CellArea(range, source.Name)) : AreaResult.Failure("#REF!");
        }

        internal NameResolution ResolveName(string name, string? qualifier)
        {
            if (qualifier is null && TryBinding(name, out var local)) return new(null, local.First, local);
            bool explicitWorkbook = qualifier == WorkbookNames.WorkbookQualifier;
            if (Sheet(explicitWorkbook ? null : qualifier) is not { } lookupSheet)
                return NameResolution.Error("#REF!");
            var definition = book.FindDefinedName(lookupSheet, name, qualifier is not null && !explicitWorkbook,
                workbookNamesOnly || explicitWorkbook);
            if (definition is null)
            {
                if (qualifier is not null) return NameResolution.Error("#NAME?");
                var reference = ResolveTable(name, new StructuredTableSelection(TableSection.Data));
                return new NameResolution(reference.Area, reference.Error);
            }
            return ResolveDefinition(definition, lookupSheet);
        }

        internal NameResolution ResolveDefinition(WorkbookDefinedName definition, Worksheet lookupSheet)
        {
            if (!Charge() || book._evaluating.Count + book._evaluatingNames.Count >= NestingBudget)
                return NameResolution.Error("#LIMIT!");
            if (!book._evaluatingNames.Add(definition.Id))
                return NameResolution.Error("#CYCLE!");
            try
            {
                if (!book._nameExpressions.TryGetValue(definition.Id, out var expression))
                {
                    expression = new FormulaParser(definition.Formula[1..], definedName: true).Parse();
                    book._nameExpressions.Add(definition.Id, expression);
                }
                return expression is null ? NameResolution.Error("#NAME?")
                    : new Evaluation(book, lookupSheet, address, definition.Formula, fixedArray: fixedArray,
                        workbookNamesOnly: definition.WorksheetId is null).ResolveDefinition(expression);
            }
            catch (FormulaSyntaxException)
            {
                book._nameExpressions[definition.Id] = null;
                return NameResolution.Error("#NAME?");
            }
            finally { book._evaluatingNames.Remove(definition.Id); }
        }

        internal NameResolution ResolveDefinition(Expression expression)
        {
            switch (expression)
            {
                case Reference reference:
                    return Resolve(reference.AreaAt(address));
                case RangeExpression range:
                    return Resolve(range.AreaAt(address));
                case ComputedRange range:
                    var computed = range.Resolve(this);
                    return new(computed.Area, computed.Error);
                case ReferenceUnion union:
                    return union.Resolve(this);
                case ReferenceIntersection intersection:
                    return intersection.Resolve(this, trace: false);
                case SheetSpanReference span:
                    return span.Resolve(this);
                case StructuredTableReference table:
                    var selected = table.Resolve(this);
                    return new NameResolution(selected.Area, selected.Error);
                case SpillReference spill:
                    var spilled = spill.ArrayArea(this);
                    return new NameResolution(spilled.Area, spilled.Error);
                case Function { ReturnsReference: true } function:
                    var result = function.ResolveLookupOrReference(this);
                    return result.Area is { } area ? Resolve(area) : result;
                case NameReference named:
                    return ResolveName(named.Name, named.Sheet);
                default:
                    if (expression is Function { Name: "LAMBDA" } || expression.MayReturnArray)
                    {
                        var value = expression.EvaluateArray(this);
                        return new NameResolution(null, value.First, value);
                    }
                    return new NameResolution(null, expression.Evaluate(this));
            }
        }

        internal NameResolution Resolve(CellArea area) => Sheet(area.Sheet) is { IsChartSheet: false } target
            ? new NameResolution(area with { Sheet = target.Name }, default)
            : book.ExternalSheet(area.Sheet, track: true) is not null ? new NameResolution(area, default) : NameResolution.Error("#REF!");

        internal NameResolution ResolveSheetSpan(string first, string last, CellRange range)
        {
            if (Sheet(first) is not { IsChartSheet: false } firstSheet ||
                Sheet(last) is not { IsChartSheet: false } lastSheet)
                return NameResolution.Error("#REF!");

            var ordered = book.SourceWorkbook.Sheets;
            int start = ordered.IndexOf(firstSheet), end = ordered.IndexOf(lastSheet);
            if (start > end) (start, end) = (end, start);
            var areas = ImmutableArray.CreateBuilder<CellArea>(end - start + 1);
            for (int index = start; index <= end; index++)
            {
                if (!Charge()) return NameResolution.Error("#LIMIT!");
                var target = ordered[index];
                if (!target.IsChartSheet) areas.Add(new CellArea(range, target.Name));
            }
            return new NameResolution(null, FormulaValue.Error("#VALUE!"), Union: areas.ToImmutable());
        }

        internal IEnumerable<FormulaValue> Range(CellRange range, string? sheetName, bool retainBlanks = false)
        {
            if (retainBlanks && range.Count > RangeBudget)
            {
                yield return FormulaValue.Error("#LIMIT!");
                yield break;
            }
            if (Sheet(sheetName) is not { } target)
            {
                foreach (var value in book.ExternalRange(sheetName, range)) yield return value;
                yield break;
            }
            book.TrackRange(target.Id, range);
            foreach (var value in book.RangeValues(target, range)) yield return value;
        }

        private Worksheet? Sheet(string? sheetName) => sheetName is null ? sheet : book._names.GetValueOrDefault(sheetName);
    }

    private abstract partial record Expression
    {
        internal int Start { get; set; }
        internal int End { get; set; }

        internal FormulaValue Evaluate(Evaluation context)
        {
            int level = context.EnterExpression();
            var result = EvaluateCore(context);
            if (level >= 0) context.FinishExpression(this, level, result);
            return result;
        }

        protected abstract FormulaValue EvaluateCore(Evaluation context);
    }

    private sealed record Literal(FormulaValue Value, bool IsOmitted = false) : Expression
    {
        internal int TokenStart { get; init; }
        protected override FormulaValue EvaluateCore(Evaluation context) => Value;
    }

    private sealed record Reference(CellAddress Address, string? Sheet) : Expression
    {
        internal RelativeNameAxes RelativeAxes { get; init; }
        internal CellAddress AddressAt(CellAddress? anchor) => OffsetNameAddress(Address, RelativeAxes, anchor);
        internal CellArea AreaAt(CellAddress? anchor)
        {
            var target = AddressAt(anchor);
            return new(new(target, target), Sheet);
        }
        protected override FormulaValue EvaluateCore(Evaluation context) => context.Cell(AddressAt(context.Address), Sheet);
        internal override ArrayResult EvaluateArray(Evaluation context) => ArrayResult.One(Evaluate(context));
    }

    private readonly record struct NameResolution(CellArea? Area, FormulaValue Value, ArrayResult? Result = null,
        ImmutableArray<CellArea> Union = default)
    {
        internal static NameResolution Error(string code) => new(null, FormulaValue.Error(code));
        internal int AreaCount => !Union.IsDefaultOrEmpty ? Union.Length : Area.HasValue ? 1 : 0;
        internal IEnumerable<CellArea> Areas()
        {
            if (Area is { } single) yield return single;
            if (!Union.IsDefaultOrEmpty)
                foreach (var area in Union) yield return area;
        }
    }

    private sealed record NameReference(string Name, string? Sheet) : Expression
    {
        internal int NameStart { get; init; }
        internal override ArrayResult EvaluateArray(Evaluation context)
        {
            var resolved = context.ResolveName(Name, Sheet);
            return resolved.Area is { } area ? ReadArrayArea(context, area)
                : resolved.Result ?? ArrayResult.One(resolved.Value);
        }

        protected override FormulaValue EvaluateCore(Evaluation context)
        {
            var resolved = context.ResolveName(Name, Sheet);
            if (resolved.Area is not { } area) return resolved.Value;
            var value = context.ScalarReference(area);
            return value.Kind == FormulaValueKind.Blank ? FormulaValue.Numeric(0) : value;
        }
    }

    private sealed record RangeExpression(CellRange Range, string? Sheet) : Expression
    {
        internal RelativeNameBounds? RelativeBounds { get; init; }
        internal WorksheetAxis? WholeAxis { get; init; }
        internal CellArea AreaAt(CellAddress? anchor) => new(RelativeBounds?.At(anchor) ?? Range, Sheet);
        protected override FormulaValue EvaluateCore(Evaluation context) => context.ScalarReference(AreaAt(context.Address));
    }

    private sealed record SheetSpanReference(string First, string Last, Expression Target) : Expression
    {
        internal NameResolution Resolve(Evaluation context)
        {
            var range = Target is Reference cell ? cell.AreaAt(context.Address).Range
                : ((RangeExpression)Target).AreaAt(context.Address).Range;
            return context.ResolveSheetSpan(First, Last, range);
        }

        protected override FormulaValue EvaluateCore(Evaluation context) => Resolve(context).Value;
    }

    private sealed record StructuredTableReference(string? Name, StructuredTableSelection Selection) : Expression
    {
        internal AreaResult Resolve(Evaluation context) => context.ResolveTable(Name, Selection);

        protected override FormulaValue EvaluateCore(Evaluation context)
        {
            var result = Resolve(context);
            return result.Area is not { } area ? result.Error
                : context.ScalarReference(area);
        }
    }

    private sealed partial record Unary(string Operator, Expression Operand) : Expression
    {
        protected override FormulaValue EvaluateCore(Evaluation context) => Apply(Operand.Evaluate(context));

        private FormulaValue Apply(FormulaValue value)
        {
            if (value.Kind == FormulaValueKind.Error)
                return value;
            if (!value.TryNumber(out double number))
                return FormulaValue.Error("#VALUE!");
            return FormulaValue.Numeric(Operator switch { "-" => -number, "%" => number / 100, _ => number });
        }
    }

    private sealed partial record Binary(string Operator, Expression Left, Expression Right) : Expression
    {
        protected override FormulaValue EvaluateCore(Evaluation context)
        {
            var left = Left.Evaluate(context);
            if (left.Kind == FormulaValueKind.Error)
                return left;
            return Apply(left, Right.Evaluate(context));
        }

        private FormulaValue Apply(FormulaValue left, FormulaValue right)
        {
            if (left.Kind == FormulaValueKind.Error)
                return left;
            if (right.Kind == FormulaValueKind.Error)
                return right;
            if (Operator == "&")
            {
                string joined = left.Display(culture: CultureInfo.InvariantCulture) + right.Display(culture: CultureInfo.InvariantCulture);
                return joined.Length > 32_767 ? FormulaValue.Error("#VALUE!") : FormulaValue.String(joined);
            }
            if (Operator is "=" or "<>" or "<" or ">" or "<=" or ">=")
                return Compare(left, right);
            if (!left.TryNumber(out double x) || !right.TryNumber(out double y))
                return FormulaValue.Error("#VALUE!");
            if (Operator == "/" && y == 0)
                return FormulaValue.Error("#DIV/0!");
            return FormulaValue.Numeric(Operator switch
            {
                "+" => x + y, "-" => x - y, "*" => x * y, "/" => x / y, "^" => Math.Pow(x, y), _ => double.NaN
            });
        }

        private FormulaValue Compare(FormulaValue left, FormulaValue right)
        {
            if (left.Kind == FormulaValueKind.Blank && right.Kind == FormulaValueKind.Text)
                left = FormulaValue.String("");
            if (right.Kind == FormulaValueKind.Blank && left.Kind == FormulaValueKind.Text)
                right = FormulaValue.String("");
            int compare;
            if (left.Kind == FormulaValueKind.Text && right.Kind == FormulaValueKind.Text)
                compare = string.Compare(left.Text, right.Text, StringComparison.OrdinalIgnoreCase);
            else if (left.Kind == FormulaValueKind.Text || right.Kind == FormulaValueKind.Text
                || (left.Kind == FormulaValueKind.Boolean) != (right.Kind == FormulaValueKind.Boolean))
                compare = Rank(left.Kind).CompareTo(Rank(right.Kind));
            else
                compare = left.Number.CompareTo(right.Number);
            return FormulaValue.Boolean(Operator switch
            {
                "=" => compare == 0, "<>" => compare != 0, "<" => compare < 0, ">" => compare > 0, "<=" => compare <= 0, _ => compare >= 0
            });

            static int Rank(FormulaValueKind kind) => kind switch { FormulaValueKind.Boolean => 2, FormulaValueKind.Text => 1, _ => 0 };
        }
    }

    private sealed partial record Function(string Name, IReadOnlyList<Expression> Arguments) : Expression
    {
        internal int NameStart { get; init; }
        internal string NameText { get; init; } = Name;

        protected override FormulaValue EvaluateCore(Evaluation context)
        {
            if (context.TryBinding(Name, out var binding)) return InvokeLambda(context, binding, Arguments).First;
            if (IsArrayFunction) return DynamicFunction(context).First;
            if (IsFinancialFunction) return Financial(context);
            if (IsExtendedDateFunction) return ExtendedDates(context, arrays: false).First;
            if (IsTextExtractionFunction) return ExtractText(context, arrays: false).First;
            if (IsCharacterFunction) return Characters(context, arrays: false).First;
            if (IsStatisticsFunction) return Statistics(context);
            if (IsNormalDistributionFunction) return NormalDistribution(context);
            if (IsInformationFunction) return Information(context);
            return Name switch
            {
                "LAMBDA" => CreateLambda(context).First,
                "LET" => EvaluateLet(context).First,
                "ISOMITTED" => CheckOmitted(context),
                "REDUCE" => FoldArray(context, scan: false).First,
                "SUMPRODUCT" => SumProduct(context),
                "IF" when Arguments.Count is 2 or 3 => Conditional(context),
                "IFERROR" or "IFNA" when Arguments.Count == 2 => OnError(context),
                "IF" or "IFERROR" or "IFNA" => FormulaValue.Error("#VALUE!"),
                "MATCH" or "XMATCH" or "XLOOKUP" or "VLOOKUP" or "HLOOKUP" or "LOOKUP" => Lookup(context),
                "INDEX" or "OFFSET" or "INDIRECT" => ReferenceValue(context),
                "ISREF" => IsReference(context),
                "FIELDVALUE" => FieldValue(context),
                "AREAS" => AreaCount(context),
                "ROW" or "COLUMN" or "ROWS" or "COLUMNS" => AddressDimension(context),
                "SUM" or "AVERAGE" or "MIN" or "MAX" or "COUNT" or "COUNTA" or "PRODUCT" => Aggregate(context),
                "SUBTOTAL" => Subtotal(context),
                "SUMIF" or "SUMIFS" or "COUNTIF" or "COUNTIFS" or "AVERAGEIF" or "AVERAGEIFS" => ConditionalAggregate(context),
                "AND" or "OR" => Logical(context),
                "CONCAT" or "CONCATENATE" => Concatenate(context),
                "TEXTJOIN" => JoinText(context),
                "DATE" or "TIME" or "TODAY" or "NOW" or "YEAR" or "MONTH" or "DAY" or "HOUR" or "MINUTE" or "SECOND"
                    => DateCalculation(context),
                "NOT" or "ABS" or "INT" or "SQRT" or "VALUE"
                    when Arguments.Count == 1 => Single(context),
                "ROUND" or "MOD" or "POWER" when Arguments.Count == 2 => NumericPair(context),
                "TRUE" when Arguments.Count == 0 => FormulaValue.Boolean(true),
                "FALSE" when Arguments.Count == 0 => FormulaValue.Boolean(false),
                "NA" when Arguments.Count == 0 => FormulaValue.Error("#N/A"),
                "RAND" when Arguments.Count == 0 => FormulaValue.Numeric(context.CreateRandom(NameStart).NextDouble()),
                "NOT" or "ABS" or "INT" or "SQRT" or "VALUE"
                    or "ROUND" or "MOD" or "POWER" or "TRUE" or "FALSE" or "NA" or "RAND" => FormulaValue.Error("#VALUE!"),
                _ => InvokeNamed(context).First
            };
        }

        private FormulaValue Conditional(Evaluation context)
        {
            var test = Arguments[0].Evaluate(context);
            if (test.Kind == FormulaValueKind.Error)
                return test;
            if (!test.TryNumber(out var value))
                return FormulaValue.Error("#VALUE!");
            return value != 0 ? Arguments[1].Evaluate(context)
                : Arguments.Count == 3 ? Arguments[2].Evaluate(context) : FormulaValue.Boolean(false);
        }

        private bool HandlesError(FormulaValue value) => value.Kind == FormulaValueKind.Error &&
            (Name == "IFNA" ? value.Text == "#N/A" : value.Text is not ("#LIMIT!" or "#CYCLE!"));

        private FormulaValue ErrorBranchValue(FormulaValue value) =>
            Name == "IFNA" && value.Kind == FormulaValueKind.Blank ? FormulaValue.String("") : value;

        private FormulaValue OnError(Evaluation context)
        {
            var value = Arguments[0].Evaluate(context);
            if (!HandlesError(value)) return ErrorBranchValue(value);
            context.ClearHandledAuditErrors();
            return ErrorBranchValue(Arguments[1].Evaluate(context));
        }

        private bool IsInformationFunction => Name is "ISBLANK" or "ISERR" or "ISERROR" or "ISLOGICAL" or "ISNA" or
            "ISNONTEXT" or "ISNUMBER" or "ISTEXT";

        private FormulaValue Information(Evaluation context)
        {
            if (Arguments.Count != 1) return FormulaValue.Error("#VALUE!");
            var value = Arguments[0].Evaluate(context);
            var result = InformationValue(value);
            if (value.Kind == FormulaValueKind.Error && result.Kind != FormulaValueKind.Error) context.ClearHandledAuditErrors();
            return result;
        }

        private FormulaValue IsReference(Evaluation context)
        {
            if (Arguments.Count != 1) return FormulaValue.Error("#VALUE!");
            var reference = ResolveReferences(Arguments[0], context);
            if (reference.Value is { Kind: FormulaValueKind.Error, Text: "#LIMIT!" or "#CYCLE!" }) return reference.Value;
            if (reference.Value.Kind == FormulaValueKind.Error) context.ClearHandledAuditErrors();
            return FormulaValue.Boolean(reference.AreaCount != 0);
        }

        private FormulaValue InformationValue(FormulaValue value) =>
            value is { Kind: FormulaValueKind.Error, Text: "#LIMIT!" or "#CYCLE!" } ? value : FormulaValue.Boolean(Name switch
            {
                "ISBLANK" => value.Kind == FormulaValueKind.Blank,
                "ISERR" => value.Kind == FormulaValueKind.Error && value.Text != "#N/A",
                "ISERROR" => value.Kind == FormulaValueKind.Error,
                "ISLOGICAL" => value.Kind == FormulaValueKind.Boolean,
                "ISNA" => value.Kind == FormulaValueKind.Error && value.Text == "#N/A",
                "ISNONTEXT" => value.Kind != FormulaValueKind.Text,
                "ISNUMBER" => value.Kind == FormulaValueKind.Number,
                _ => value.Kind == FormulaValueKind.Text
            });

        private IEnumerable<(FormulaValue Value, bool IsReference)> Values(Evaluation context, int start = 0, bool retainBlanks = false)
        {
            for (int index = start; index < Arguments.Count; index++)
            {
                var argument = Arguments[index];
                if (argument is ComputedRange or ReferenceIntersection or ReferenceUnion or SheetSpanReference or NameReference ||
                    argument is Function { ReturnsReference: true } function && !context.TryBinding(function.Name, out _))
                {
                    var selected = ResolveReferences(argument, context);
                    if (selected.AreaCount != 0)
                    {
                        foreach (var area in selected.Areas())
                        {
                            context.TraceArea(argument, area);
                            foreach (var value in context.Range(area.Range, area.Sheet, retainBlanks))
                                yield return (value, true);
                        }
                    }
                    else if (selected.Result?.Values is { } values)
                    {
                        foreach (var value in values) yield return (value, true);
                    }
                    else yield return (selected.Value, false);
                }
                else if (argument.MayReturnArray || context.FixedArray && argument is Unary or Binary ||
                    argument is Function candidate && context.TryBinding(candidate.Name, out _))
                {
                    var array = argument.EvaluateArray(context);
                    if (array.Values is { } values)
                    {
                        foreach (var value in values) yield return (value, true);
                    }
                    else yield return (array.First, false);
                }
                else if (argument is RangeExpression range)
                {
                    var area = range.AreaAt(context.Address);
                    context.TraceArea(argument, area);
                    foreach (var value in context.Range(area.Range, area.Sheet, retainBlanks))
                        yield return (value, true);
                }
                else if (argument is StructuredTableReference table)
                {
                    var reference = table.Resolve(context);
                    if (reference.Area is { } area)
                    {
                        context.TraceArea(argument, area);
                        foreach (var value in context.Range(area.Range, area.Sheet, retainBlanks))
                            yield return (value, true);
                    }
                    else yield return (reference.Error, true);
                }
                else
                    yield return (argument.Evaluate(context), argument is Reference);
            }
        }

        private FormulaValue Aggregate(Evaluation context)
        {
            double sum = 0, min = double.PositiveInfinity, max = double.NegativeInfinity, product = 1;
            int count = 0, present = 0;
            foreach (var (value, reference) in Values(context))
            {
                if (value.Kind != FormulaValueKind.Blank)
                    present++;
                if (value.Kind == FormulaValueKind.Error && (value.Text is "#LIMIT!" or "#CYCLE!" || Name is not ("COUNT" or "COUNTA")))
                    return value;
                if (value.Kind == FormulaValueKind.Blank || Name == "COUNTA")
                    continue;
                if (reference && value.Kind != FormulaValueKind.Number)
                    continue;
                if (!value.TryNumber(out var numeric))
                {
                    if (Name == "COUNT")
                        continue;
                    return FormulaValue.Error("#VALUE!");
                }
                count++;
                sum += numeric;
                min = Math.Min(min, numeric);
                max = Math.Max(max, numeric);
                product *= numeric;
            }
            return Name == "AVERAGE" && count == 0 ? FormulaValue.Error("#DIV/0!") : FormulaValue.Numeric(Name switch
            {
                "COUNT" => count, "COUNTA" => present, "AVERAGE" => sum / count, "MIN" => count == 0 ? 0 : min,
                "MAX" => count == 0 ? 0 : max, "PRODUCT" => count == 0 ? 0 : product, _ => sum
            });
        }

        private FormulaValue Logical(Evaluation context)
        {
            bool any = false, result = Name == "AND";
            foreach (var (value, reference) in Values(context))
            {
                if (value.Kind == FormulaValueKind.Error)
                    return value;
                if (reference && value.Kind is FormulaValueKind.Text or FormulaValueKind.Blank)
                    continue;
                if (!value.TryNumber(out var number))
                    return FormulaValue.Error("#VALUE!");
                any = true;
                result = Name == "AND" ? result && number != 0 : result || number != 0;
            }
            return any ? FormulaValue.Boolean(result) : FormulaValue.Error("#VALUE!");
        }

        private FormulaValue Concatenate(Evaluation context)
        {
            var text = new System.Text.StringBuilder();
            foreach (var (value, _) in Values(context))
            {
                if (value.Kind == FormulaValueKind.Error)
                    return value;
                text.Append(value.Display(culture: CultureInfo.InvariantCulture));
                if (text.Length > 32_767)
                    return FormulaValue.Error("#VALUE!");
            }
            return FormulaValue.String(text.ToString());
        }

        private FormulaValue Single(Evaluation context)
        {
            var value = Arguments[0].Evaluate(context);
            if (value.Kind == FormulaValueKind.Error)
                return value;
            if (!value.TryNumber(out double number))
                return FormulaValue.Error("#VALUE!");
            return Name switch
            {
                "NOT" => FormulaValue.Boolean(number == 0), "ABS" => FormulaValue.Numeric(Math.Abs(number)),
                "INT" => FormulaValue.Numeric(Math.Floor(number)), "SQRT" => FormulaValue.Numeric(Math.Sqrt(number)), _ => FormulaValue.Numeric(number)
            };
        }

        private FormulaValue NumericPair(Evaluation context)
        {
            var left = Arguments[0].Evaluate(context);
            var right = Arguments[1].Evaluate(context);
            if (left.Kind == FormulaValueKind.Error)
                return left;
            if (right.Kind == FormulaValueKind.Error)
                return right;
            if (!left.TryNumber(out var x) || !right.TryNumber(out var y))
                return FormulaValue.Error("#VALUE!");
            if (Name == "MOD" && y == 0)
                return FormulaValue.Error("#DIV/0!");
            return FormulaValue.Numeric(Name switch
            {
                "MOD" => x - y * Math.Floor(x / y),
                "POWER" => Math.Pow(x, y),
                _ => Round(x, Math.Truncate(y))
            });
        }

        private static double Round(double value, double digits)
        {
            if (digits > 15)
                return value;
            if (digits < -308)
                return 0;
            if (digits >= 0 && Math.Abs(value) is >= 1e-28 and < 1e28)
                return (double)Math.Round((decimal)value, (int)digits, MidpointRounding.AwayFromZero);
            double factor = Math.Pow(10, -digits);
            double units = value / factor;
            return double.IsFinite(units) ? Math.Round(units, MidpointRounding.AwayFromZero) * factor : value;
        }
    }

    private enum TokenKind { End, Word, SheetName, String, Number, Symbol, Error, TableSpecifier }
    private readonly record struct Token(TokenKind Kind, string Text);

    private sealed class FormulaParser
    {
        private const int IntersectionRank = 9;
        private const int UnionRank = 8;
        private readonly FormulaLexer _lexer;
        private readonly bool _german;
        private readonly HashSet<int>? _referenceOperators;
        private readonly List<ReferenceUnion>? _openUnions;
        private readonly bool _definedName;
        private readonly Func<PivotFormulaOperand, int>? _pivotOperand;
        private readonly bool _pivotItems;
        private int _consumedEnd;
        private Token _current;

        internal FormulaParser(string source, bool german = false, bool definedName = false,
            Func<PivotFormulaOperand, int>? pivotOperand = null, bool pivotItems = false,
            HashSet<int>? referenceOperators = null, List<ReferenceUnion>? openUnions = null)
        {
            _lexer = new FormulaLexer(source, german, pivotItems);
            _german = german;
            _referenceOperators = referenceOperators;
            _openUnions = openUnions;
            _definedName = definedName;
            _pivotOperand = pivotOperand;
            _pivotItems = pivotItems;
            _current = _lexer.Next();
        }

        internal Expression Parse()
        {
            var expression = _definedName ? ParseUnion(0) : ParseExpression(0, 0);
            return _current.Kind == TokenKind.End ? expression : throw _lexer.Error(WorksheetFormulaIssue.UnexpectedToken);
        }

        private Expression ParseExpression(int precedence, int depth)
        {
            if (depth >= NestingBudget)
                throw _lexer.Error(WorksheetFormulaIssue.ComplexityLimit);
            int start = _lexer.TokenStart;
            Expression value;
            if (Take("@"))
                value = new ImplicitIntersection(ParseExpression(7, depth + 1));
            else if (Is("+") || Is("-"))
                value = new Unary(Consume().Text, ParseExpression(7, depth + 1));
            else
                value = Primary(depth);
            SetSpan(value, start);

            while (true)
            {
                if (_openUnions is not null && Is("~") && precedence < UnionRank)
                {
                    var union = ReadUnion(value, "~", UnionRank, depth);
                    _openUnions.Add(union);
                    value = union;
                    continue;
                }
                // A space is an operator only between reference operands. A colon binds more tightly.
                if (_pivotOperand is null && _lexer.HasSpaceAfter(_consumedEnd) && CanBeReference(value) &&
                    (_current.Kind is TokenKind.Word or TokenKind.SheetName or TokenKind.TableSpecifier ||
                     _current.Kind == TokenKind.Number && _lexer.FollowedByColon || Is("(") || IsReferenceError(_current)))
                {
                    if (precedence >= IntersectionRank) break;
                    int rightStart = _lexer.TokenStart;
                    var right = ParseExpression(IntersectionRank, depth + 1);
                    if (!CanBeReference(right))
                        throw new FormulaSyntaxException(WorksheetFormulaIssue.UnexpectedToken, rightStart, _consumedEnd);
                    _referenceOperators?.Add(rightStart + 1);
                    value = new ReferenceIntersection(value, right);
                    SetSpan(value, start);
                    continue;
                }
                if (precedence < 12 && Take("("))
                {
                    value = new LambdaCall(value, ReadArguments(depth));
                    SetSpan(value, start);
                    continue;
                }
                int rank = Rank(_current);
                if (rank <= precedence)
                    break;
                int operatorStart = _lexer.TokenStart;
                var op = Consume().Text;
                value = op switch
                {
                    "%" => new Unary(op, value),
                    "#" when value is Reference reference => new SpillReference(reference),
                    "#" when value is Literal { Value.Kind: FormulaValueKind.Error } => value,
                    "#" => throw new FormulaSyntaxException(WorksheetFormulaIssue.InvalidSpill, operatorStart, _consumedEnd),
                    ":" => new ComputedRange(value, ParseExpression(rank, depth + 1)),
                    _ => new Binary(op, value, ParseExpression(rank, depth + 1))
                };
                SetSpan(value, start);
            }
            return value;
        }

        private static bool IsReferenceError(Token token) => token is { Kind: TokenKind.Error, Text: "#REF!" };

        private bool CanBeReference(Expression expression) => expression switch
        {
            Reference or RangeExpression or NameReference or ComputedRange or ReferenceIntersection or ReferenceUnion or
                StructuredTableReference or SpillReference or SheetSpanReference => true,
            Function function => function.ReturnsReference || _german && CanonicalFunctions.TryGetValue(function.Name, out string? name)
                && Function.IsReferenceFunction(name),
            Literal { Value: { Kind: FormulaValueKind.Error, Text: "#REF!" } } => true,
            _ => false
        };

        private void SetSpan(Expression expression, int start)
        {
            expression.Start = start;
            expression.End = _consumedEnd;
        }

        private Expression Primary(int depth)
        {
            int nameStart = _lexer.TokenStart;
            if (_current.Kind == TokenKind.End || _current.Kind == TokenKind.Symbol && !Is("(") && !Is("{"))
                throw _lexer.Error(WorksheetFormulaIssue.ExpectedOperand);
            var token = Consume();
            if (token.Kind == TokenKind.String)
                return new Literal(FormulaValue.String(token.Text));
            if (token.Kind == TokenKind.Number && !Is(":"))
                return double.TryParse(token.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                    ? new Literal(FormulaValue.Numeric(number))
                    : throw new FormulaSyntaxException(WorksheetFormulaIssue.InvalidNumber, nameStart, _consumedEnd);
            if (token.Kind == TokenKind.Error)
                return new Literal(FormulaValue.Error(token.Text));
            if (token.Kind == TokenKind.TableSpecifier)
            {
                if (token.Text == WorkbookNames.WorkbookQualifier && Take("!"))
                {
                    int start = _lexer.TokenStart;
                    var name = QualifiedReference(Consume(), WorkbookNames.WorkbookQualifier, start);
                    return name is NameReference ? name
                        : throw new FormulaSyntaxException(WorksheetFormulaIssue.ExpectedReference, start, _consumedEnd);
                }
                // An external workbook qualifier is a bracketed workbook followed by a sheet name.
                if (_current.Kind == TokenKind.Word)
                {
                    string externalSheet = token.Text + Consume().Text;
                    Expect("!");
                    int referenceStart = _lexer.TokenStart;
                    return QualifiedReference(Consume(), externalSheet, referenceStart);
                }
                return TableReference(null, token, nameStart);
            }
            if (token.Kind == TokenKind.Symbol && token.Text == "(")
            {
                var group = ParseUnion(depth + 1);
                Expect(")");
                return group;
            }
            if (token.Kind == TokenKind.Symbol && token.Text == "{")
                return ReadArrayLiteral(depth);
            if (token.Kind == TokenKind.Word && Is("(") &&
                (!_lexer.HasSpaceAfter(_consumedEnd) || !CellAddress.TryParse(token.Text, out _) || WorkbookFunctionCatalog.Find(token.Text) is not null))
            {
                Consume();
                return ReadFunction(token.Text, nameStart, depth);
            }
            if (_pivotOperand is not null)
            {
                if (token.Kind is not (TokenKind.Word or TokenKind.SheetName) || Is("!") || Is(":"))
                    throw new FormulaSyntaxException(WorksheetFormulaIssue.ExpectedReference, nameStart, _consumedEnd);
                string? member = null;
                if (_current.Kind == TokenKind.TableSpecifier)
                {
                    if (!_pivotItems) throw _lexer.Error(WorksheetFormulaIssue.InvalidTableReference);
                    member = Consume().Text[1..^1];
                }
                if (member is null && token.Kind == TokenKind.Word && bool.TryParse(token.Text, out var boolean))
                    return new Literal(FormulaValue.Boolean(boolean)) { TokenStart = nameStart };
                return new PivotOperand(_pivotOperand(new(token.Text, member, nameStart + 1, _consumedEnd - nameStart)));
            }
            if (token.Kind == TokenKind.Word && _current.Kind == TokenKind.TableSpecifier && !_lexer.HasSpaceAfter(_consumedEnd))
            {
                int bracket = _lexer.TokenStart;
                return TableReference(token.Text, Consume(), bracket);
            }

            if (Is(":") && _lexer.HasSheetEndpoint())
            {
                Consume();
                string last = Consume().Text;
                Expect("!");
                return ReadSheetSpan(token.Text, last);
            }

            string? sheet = null;
            if (token.Kind == TokenKind.SheetName && !Is("!"))
                throw _lexer.Error(WorksheetFormulaIssue.ExpectedSheetSeparator);
            if (Take("!"))
            {
                sheet = token.Text;
                if (token.Kind == TokenKind.SheetName && !sheet.Contains('[') &&
                    sheet.IndexOf(':') is int separator && separator >= 0)
                    return ReadSheetSpan(sheet[..separator], sheet[(separator + 1)..]);
                nameStart = _lexer.TokenStart;
                token = Consume();
                if (token.Kind == TokenKind.Error)
                    return new Literal(FormulaValue.Error(token.Text));
            }
            return QualifiedReference(token, sheet, nameStart);
        }

        private Expression ReadSheetSpan(string first, string last)
        {
            int start = _lexer.TokenStart;
            var target = QualifiedReference(Consume(), first, start);
            return target is Reference or RangeExpression
                ? new SheetSpanReference(first, last, target)
                : new Literal(FormulaValue.Error("#REF!"));
        }

        private Expression QualifiedReference(Token token, string? sheet, int nameStart)
        {
            if (token.Kind == TokenKind.Error)
                return new Literal(FormulaValue.Error(token.Text));
            if (sheet is null && bool.TryParse(token.Text, out var boolean))
                return new Literal(FormulaValue.Boolean(boolean)) { TokenStart = nameStart };
            if (token.Kind is not (TokenKind.Word or TokenKind.Number))
                throw new FormulaSyntaxException(WorksheetFormulaIssue.ExpectedReference, nameStart, _consumedEnd);
            if (!CellAddress.TryParse(token.Text, out var first))
            {
                if (Is(":") && WorkbookReferences.TryRangeAxis(token.Text, out var axis, out _) &&
                    _lexer.HasDirectEndpoint(endpoint => endpoint.Kind is TokenKind.Word or TokenKind.Number &&
                        WorkbookReferences.TryRangeAxis(endpoint.Text, out var other, out _) && axis == other))
                {
                    Consume();
                    return WholeAxisRange(token, Consume(), sheet);
                }
                if (token.Kind == TokenKind.Number)
                    throw new FormulaSyntaxException(WorksheetFormulaIssue.ExpectedReference, nameStart, _consumedEnd);
                return new NameReference(token.Text, sheet) { NameStart = nameStart };
            }
            if (!Is(":") || !_lexer.HasDirectEndpoint(endpoint => endpoint.Kind == TokenKind.Word && CellAddress.TryParse(endpoint.Text, out _)))
                return new Reference(first, sheet) { RelativeAxes = NameAxes(token.Text) };
            Consume();
            int lastStart = _lexer.TokenStart;
            var last = Consume();
            if (last.Kind != TokenKind.Word || !CellAddress.TryParse(last.Text, out var end))
                throw new FormulaSyntaxException(WorksheetFormulaIssue.ExpectedReference, lastStart, _consumedEnd);
            return new RangeExpression(new CellRange(first, end), sheet)
            {
                RelativeBounds = _definedName ? new(first, end, NameAxes(token.Text), NameAxes(last.Text)) : null
            };
        }

        private RangeExpression WholeAxisRange(Token first, Token last, string? sheet)
        {
            if (first.Kind is not (TokenKind.Number or TokenKind.Word) || last.Kind is not (TokenKind.Number or TokenKind.Word) ||
                !WorkbookReferences.TryRangeAxis(first.Text, out var axis, out int start) ||
                !WorkbookReferences.TryRangeAxis(last.Text, out var endAxis, out int end) || axis != endAxis)
                throw new FormulaSyntaxException(WorksheetFormulaIssue.ExpectedReference, _consumedEnd - last.Text.Length, _consumedEnd);
            var a = axis == WorksheetAxis.Row ? new CellAddress(start, 0) : new CellAddress(0, start);
            var b = axis == WorksheetAxis.Row ? new CellAddress(end, CellAddress.ColumnCount - 1) : new CellAddress(CellAddress.RowCount - 1, end);
            var shift = axis == WorksheetAxis.Row ? RelativeNameAxes.Row : RelativeNameAxes.Column;
            return new(new(a, b), sheet)
            {
                WholeAxis = axis,
                RelativeBounds = _definedName
                    ? new(a, b, first.Text.StartsWith('$') ? RelativeNameAxes.None : shift,
                        last.Text.StartsWith('$') ? RelativeNameAxes.None : shift)
                    : null
            };
        }

        private RelativeNameAxes NameAxes(string token)
        {
            if (!_definedName) return RelativeNameAxes.None;
            var axes = token.StartsWith('$') ? RelativeNameAxes.None : RelativeNameAxes.Column;
            return token.IndexOf('$', 1) < 0 ? axes | RelativeNameAxes.Row : axes;
        }

        private Expression ParseUnion(int depth)
        {
            var first = ParseExpression(0, depth);
            return Is(",") ? ReadUnion(first, ",", 0, depth) : first;
        }

        private ReferenceUnion ReadUnion(Expression first, string separator, int precedence, int depth)
        {
            var parts = ImmutableArray.CreateBuilder<Expression>();
            parts.Add(first);
            do
            {
                if (parts.Count >= MaximumReferenceAreas) throw _lexer.Error(WorksheetFormulaIssue.ComplexityLimit);
                _referenceOperators?.Add(_lexer.TokenStart + 1);
                Consume();
                parts.Add(ParseExpression(precedence, depth));
            } while (Is(separator));
            var union = new ReferenceUnion(parts.ToImmutable());
            SetSpan(union, first.Start);
            return union;
        }

        private Expression TableReference(string? name, Token token, int start) =>
            StructuredTableSelection.TryParse(token.Text, out var selection)
                ? new StructuredTableReference(name, selection)
                : throw new FormulaSyntaxException(WorksheetFormulaIssue.InvalidTableReference, start, _consumedEnd);

        private Expression ReadFunction(string name, int start, int depth)
        {
            var arguments = ReadArguments(depth);
            var normalized = name.ToUpperInvariant()
                .Replace("_XLFN.", "", StringComparison.Ordinal).Replace("_XLWS.", "", StringComparison.Ordinal);
            return normalized switch
            {
                "ANCHORARRAY" when arguments is [Reference reference] => new SpillReference(reference),
                "SINGLE" when arguments is [var argument] => new ImplicitIntersection(argument),
                _ => new Function(normalized, arguments) { NameStart = start, NameText = name }
            };
        }

        private List<Expression> ReadArguments(int depth)
        {
            var arguments = new List<Expression>();
            if (!Take(")"))
            {
                do
                {
                    if (arguments.Count >= 255)
                        throw _lexer.Error(WorksheetFormulaIssue.TooManyArguments);
                    arguments.Add(Is(",") || Is(")") ? new Literal(FormulaValue.Blank, IsOmitted: true) : ParseExpression(0, depth + 1));
                } while (Take(","));
                Expect(")");
            }
            return arguments;
        }

        private Expression ReadArrayLiteral(int depth)
        {
            var values = new List<Expression>();
            int rows = 0, columns = 0;
            do
            {
                int rowStart = _lexer.TokenStart;
                int width = 0;
                do
                {
                    var value = ParseExpression(0, depth + 1);
                    if (value is not (Literal or Unary { Operator: "+" or "-", Operand: Literal { Value.Kind: FormulaValueKind.Number } }))
                        throw new FormulaSyntaxException(WorksheetFormulaIssue.InvalidArrayValue, value.Start, value.End);
                    values.Add(value);
                    width++;
                } while (Take(","));
                if (rows == 0) columns = width;
                else if (width != columns)
                    throw new FormulaSyntaxException(WorksheetFormulaIssue.UnevenArray, rowStart, _consumedEnd);
                rows++;
            } while (Take(";"));
            Expect("}");
            return new ArrayLiteral(rows, columns, values);
        }

        private Token Consume()
        {
            var token = _current;
            _consumedEnd = _lexer.Cursor;
            _current = _lexer.Next();
            return token;
        }

        private bool Is(string symbol) => _current.Kind == TokenKind.Symbol && _current.Text == symbol;
        private bool Take(string symbol)
        {
            if (!Is(symbol))
                return false;
            Consume();
            return true;
        }
        private void Expect(string symbol)
        {
            if (!Take(symbol))
                throw _lexer.Error(symbol switch
                {
                    ")" when Is(";") => WorksheetFormulaIssue.InvalidSeparator,
                    ")" => WorksheetFormulaIssue.ExpectedParenthesis,
                    "}" => WorksheetFormulaIssue.ExpectedBrace,
                    "!" => WorksheetFormulaIssue.ExpectedSheetSeparator,
                    _ => WorksheetFormulaIssue.UnexpectedToken
                });
        }

        private static int Rank(Token token) => token.Kind != TokenKind.Symbol ? 0 : token.Text switch
        {
            "=" or "<>" or "<" or ">" or "<=" or ">=" => 1,
            "&" => 2, "+" or "-" => 3, "*" or "/" => 4, "^" => 5, "%" => 6, ":" => 10, "#" => 11, _ => 0
        };
    }
}
