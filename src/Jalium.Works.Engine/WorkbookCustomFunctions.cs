using System.Collections.Immutable;

namespace Jalium.Works.Engine;

// A host calculation can ask for a value at a call site. Ordinary evaluation, import and
// serialization never get a resolver. No host delegate is run under the evaluator lock.
internal readonly record struct WorkbookFunctionSite(string Name, Guid Worksheet, CellAddress Address, int Offset);

internal interface IWorkbookFunctionSource
{
    bool TryBind(WorkbookFunctionSite site, int arity, out FormulaValue error);
    FormulaValue Resolve(WorkbookFunctionSite site, ImmutableArray<WorkbookArrayResult> arguments);
    bool HasInvalidArguments(Guid worksheet, CellAddress address);
}

public sealed partial class WorkbookCalculation
{
    private readonly IWorkbookFunctionSource? _functions;

    internal WorkbookCalculation(WorkbookDocument workbook, IWorkbookFunctionSource functions,
        TimeProvider clock, CancellationToken token)
        : this(workbook, clock, token, clock.GetLocalNow().DateTime) => _functions = functions;

    // Only a visible, direct call can use the editor's "ready to run" hint. An unknown
    // name elsewhere in the formula, or an existing workbook binding, keeps its diagnostic.
    internal bool IsPendingCustomFunction(Worksheet sheet, CellAddress address, IReadOnlySet<string> allowed) =>
        _functions is null && WorksheetProtectionPolicy.CanShowFormula(sheet, address) &&
        sheet.Cells.GetValueOrDefault(address) is { IsFormula: true } cell &&
        ReadAuditExpression(cell.Input) is Function { IsNamedCall: true } call && allowed.Contains(call.Name) &&
        FindDefinedName(sheet, call.Name, qualified: false, workbookNamesOnly: false) is null &&
        !_tables.ContainsKey(call.Name);

    private sealed partial class Evaluation
    {
        internal bool TryCustomFunction(Function function, out ArrayResult result)
        {
            result = default;
            if (book._functions is not { } source || address is not { } location ||
                book.FindDefinedName(sheet, function.Name, false, workbookNamesOnly) is not null ||
                book._tables.ContainsKey(function.Name)) return false;

            var site = new WorkbookFunctionSite(function.Name, sheet.Id, location, function.NameStart);
            if (!source.TryBind(site, function.Arguments.Count, out var error)) return false;
            if (error.Kind == FormulaValueKind.Error)
            {
                result = ArrayResult.One(error);
                return true;
            }

            var arguments = ImmutableArray.CreateBuilder<WorkbookArrayResult>(function.Arguments.Count);
            foreach (var expression in function.Arguments)
            {
                var value = expression.EvaluateArray(this);
                if (value.Callable is not null)
                {
                    result = ArrayResult.Failure("#VALUE!");
                    return true;
                }
                var values = value.Values is { } array ? ImmutableArray.CreateRange(array) : [value.First];
                foreach (var item in values)
                    if (item.Kind == FormulaValueKind.Error)
                    {
                        result = ArrayResult.One(item);
                        return true;
                    }
                arguments.Add(new(value.Rows, value.Columns, values));
            }
            result = ArrayResult.One(source.Resolve(site, arguments.MoveToImmutable()));
            return true;
        }
    }
}
