using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public sealed record WorkbookDefinedNameInspection(WorkbookDefinedName Definition, ImmutableArray<WorksheetRangeAddress> Areas,
    FormulaValue Value, bool IsCallable);

public sealed partial class WorkbookCalculation
{
    private const int MaximumReferenceAreas = 1_024;

    /// <summary>Resolves the selected definition by identity, even when a different name shadows it at the anchor.</summary>
    public WorkbookDefinedNameInspection InspectDefinedName(Guid definitionId, Guid contextSheetId, CellAddress anchor)
    {
        if (!anchor.IsValid) throw new ArgumentOutOfRangeException(nameof(anchor));
        var definition = document.DefinedNames.FirstOrDefault(value => value.Id == definitionId)
            ?? throw new ArgumentException("找不到指定的名称。", nameof(definitionId));
        var caller = NavigationSheet(contextSheetId);
        var scope = definition.WorksheetId is { } sheetId ? _sheets[sheetId] : caller;
        lock (_gate)
        {
            _remaining = EvaluationBudget;
            var result = new Evaluation(this, scope, anchor).ResolveDefinition(definition, scope);
            ImmutableArray<WorksheetRangeAddress> areas = [.. result.Areas()
                .Where(area => area.Sheet is not null && _names.ContainsKey(area.Sheet))
                .Select(area => new WorksheetRangeAddress(_names[area.Sheet!].Id, area.Range))];
            return new(definition, areas, result.AreaCount == 0 ? result.Value : FormulaValue.Blank, result.Result?.Callable is not null);
        }
    }

    [Flags]
    private enum RelativeNameAxes { None = 0, Row = 1, Column = 2 }

    private readonly record struct RelativeNameBounds(CellAddress Start, CellAddress End, RelativeNameAxes FirstAxes, RelativeNameAxes LastAxes)
    {
        internal CellRange At(CellAddress? anchor) => new(OffsetNameAddress(Start, FirstAxes, anchor), OffsetNameAddress(End, LastAxes, anchor));
    }

    private static CellAddress OffsetNameAddress(CellAddress address, RelativeNameAxes axes, CellAddress? anchor)
    {
        if (axes == RelativeNameAxes.None || anchor is not { } origin) return address;
        // Excel stores name formulas relative to A1. A coordinate at the far edge can represent a negative offset.
        return new((axes & RelativeNameAxes.Row) == 0 ? address.Row : (address.Row + origin.Row) % CellAddress.RowCount,
            (axes & RelativeNameAxes.Column) == 0 ? address.Column : (address.Column + origin.Column) % CellAddress.ColumnCount);
    }

    private sealed record ReferenceUnion(ImmutableArray<Expression> Parts) : Expression
    {
        internal NameResolution Resolve(Evaluation context)
        {
            var areas = ImmutableArray.CreateBuilder<CellArea>();
            foreach (var part in Parts)
            {
                if (!context.Charge()) return NameResolution.Error("#LIMIT!");
                var resolved = context.ResolveDefinition(part);
                if (resolved.AreaCount == 0)
                    return resolved.Value.Kind == FormulaValueKind.Error ? resolved : NameResolution.Error("#VALUE!");
                foreach (var area in resolved.Areas())
                {
                    if (areas.Count == MaximumReferenceAreas) return NameResolution.Error("#LIMIT!");
                    if (areas.Count != 0 && !StringComparer.OrdinalIgnoreCase.Equals(areas[0].Sheet, area.Sheet))
                        return NameResolution.Error("#VALUE!");
                    areas.Add(area);
                }
            }
            return new(null, FormulaValue.Error("#VALUE!"), Union: areas.ToImmutable());
        }

        protected override FormulaValue EvaluateCore(Evaluation context) => Resolve(context).Value;
    }

    private sealed partial record Function
    {
        internal static NameResolution ResolveReferences(Expression expression, Evaluation context)
        {
            if (expression is NameReference named) return context.ResolveName(named.Name, named.Sheet);
            if (expression is ReferenceUnion union) return union.Resolve(context);
            if (expression is SheetSpanReference span) return span.Resolve(context);
            if (expression is Function { ReturnsReference: true } function && !context.TryBinding(function.Name, out _))
                return function.ResolveLookupOrReference(context);
            var resolved = ResolveArea(expression, context);
            return new(resolved.Area, resolved.Error);
        }

        private FormulaValue AreaCount(Evaluation context)
        {
            if (Arguments.Count != 1) return FormulaValue.Error("#VALUE!");
            var result = ResolveReferences(Arguments[0], context);
            return result.AreaCount != 0 ? FormulaValue.Numeric(result.AreaCount) :
                result.Value.Kind == FormulaValueKind.Error ? result.Value : FormulaValue.Error("#VALUE!");
        }

        private FormulaValue AddressDimension(Evaluation context)
        {
            bool rows = Name is "ROW" or "ROWS";
            bool size = Name is "ROWS" or "COLUMNS";
            if (Arguments.Count == 0 && !size && context.Address is { } address)
                return FormulaValue.Numeric((rows ? address.Row : address.Column) + 1);
            if (Arguments.Count != 1) return FormulaValue.Error("#VALUE!");
            var result = ResolveReferences(Arguments[0], context);
            if (result.Area is { } area)
            {
                if (!context.HasSheet(area.Sheet)) return FormulaValue.Error("#REF!");
                return FormulaValue.Numeric(size ? rows ? area.Rows : area.Columns :
                    (rows ? area.Range.Top : area.Range.Left) + 1);
            }
            if (!size || result.AreaCount != 0) return result.Value.Kind == FormulaValueKind.Error
                ? result.Value : FormulaValue.Error("#VALUE!");
            var array = result.Result ?? Arguments[0].EvaluateArray(context);
            return array.First.Kind == FormulaValueKind.Error && array.Values is null
                ? array.First : FormulaValue.Numeric(rows ? array.Rows : array.Columns);
        }
    }
}
