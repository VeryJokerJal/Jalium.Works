namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private readonly record struct LookupOperand(CellArea? Area, ArrayResult Data)
    {
        internal int Rows => Area?.Rows ?? Data.Rows;
        internal int Columns => Area?.Columns ?? Data.Columns;
        internal int Length => Math.Max(Rows, Columns);
        internal bool IsVector => Rows == 1 || Columns == 1;
        internal bool Lifted => Rows > 1 || Columns > 1 || Data.IsArray;
        internal FormulaValue Error => Area is null && Data.Values is null && Data.First.Kind == FormulaValueKind.Error ? Data.First : default;

        internal static LookupOperand Reference(CellArea area) => new(area, default);
        internal static LookupOperand Scalar(FormulaValue value) => new(null, ArrayResult.One(value));
        internal static LookupOperand Failure(string code) => Scalar(FormulaValue.Error(code));
        internal FormulaValue At(Evaluation context, int row, int column, bool track = true) =>
            Area is { } area ? area.At(context, row, column, track) : Data.At(row, column);
        internal FormulaValue VectorAt(Evaluation context, int index) => Rows == 1 ? At(context, 0, index) : At(context, index, 0);

        internal FormulaValue Broadcast(Evaluation context, int row, int column)
        {
            if (Rows == 1) row = 0;
            if (Columns == 1) column = 0;
            return row < Rows && column < Columns ? At(context, row, column) : FormulaValue.Error("#N/A");
        }

        internal NameResolution Resolved() => Area is { } area ? new(area, default) : new(null, Data.First, Data);

        internal ArrayResult Materialize(Evaluation context)
        {
            if (Area is not { } area) return Data;
            if (area.Rows == 1 && area.Columns == 1) return ArrayResult.One(Function.ResolvedValue(At(context, 0, 0)));
            context.TrackArea(area);
            return NewArray(context, area.Rows, area.Columns, (row, column) =>
                Function.ResolvedValue(area.At(context, row, column, track: false)));
        }
    }

    private sealed partial record Function
    {
        private bool IsLookupFunction => Name is "XLOOKUP" or "XMATCH" or "MATCH" or "VLOOKUP" or "HLOOKUP" or "LOOKUP";

        private bool LookupMayReturnArray
        {
            get
            {
                if (!IsLookupFunction || Arguments.Count == 0) return false;
                var (first, second) = LookupScalarArguments();
                if (CanLift(Arguments[0]) || first < Arguments.Count && CanLift(Arguments[first]) ||
                    second < Arguments.Count && CanLift(Arguments[second]))
                    return true;
                if (Name != "XLOOKUP" || Arguments.Count < 3) return false;
                if (Arguments.Count > 3 && CanLift(Arguments[3])) return true;
                return Arguments[2] switch
                {
                    RangeExpression target when Arguments[1] is RangeExpression keys =>
                        keys.Range.Top == keys.Range.Bottom && keys.Range.Left == keys.Range.Right
                            ? target.Range.Left != target.Range.Right || target.Range.Top != target.Range.Bottom
                            : keys.Range.Left == keys.Range.Right ? target.Range.Left != target.Range.Right :
                        target.Range.Top != target.Range.Bottom,
                    _ => CanLift(Arguments[2])
                };
            }
        }

        private static bool CanLift(Expression input) => input.MayReturnArray ||
            input is RangeExpression or StructuredTableReference or NameReference or Function { ReturnsReference: true };

        private (int First, int Second) LookupScalarArguments() => Name switch
        {
            "XLOOKUP" => (4, 5), "XMATCH" or "VLOOKUP" or "HLOOKUP" => (2, 3), "MATCH" => (2, int.MaxValue),
            _ => (int.MaxValue, int.MaxValue)
        };

        private FormulaValue Lookup(Evaluation context) => ResolvedValue(EvaluateLookup(context, arrays: false).At(context, 0, 0));

        private LookupOperand EvaluateLookup(Evaluation context, bool arrays)
        {
            var (minimum, maximum) = Name switch
            {
                "XLOOKUP" => (3, 6), "XMATCH" => (2, 4), "MATCH" or "LOOKUP" => (2, 3), _ => (3, 4)
            };
            if (Arguments.Count < minimum || Arguments.Count > maximum) return LookupOperand.Failure("#VALUE!");

            var key = Parameter(0, FormulaValue.Blank);
            if (key.Error.Kind == FormulaValueKind.Error) return key;
            var source = ReadLookupOperand(Arguments[1], context);
            if (source.Error.Kind == FormulaValueKind.Error) return source;
            bool table = Name is "VLOOKUP" or "HLOOKUP";
            bool hasResult = Name == "XLOOKUP" || Name == "LOOKUP" && IsPresent(2);
            var output = hasResult ? ReadLookupOperand(Arguments[2], context) : default;
            if (hasResult && output.Error.Kind == FormulaValueKind.Error) return output;
            var (firstArgument, secondArgument) = LookupScalarArguments();
            var first = Parameter(firstArgument, FormulaValue.Numeric(Name == "MATCH" ? 1 : 0));
            var second = Parameter(secondArgument, table ? FormulaValue.Boolean(true) : FormulaValue.Numeric(1));

            // The lifted lookup value determines the legacy table lookup shape and keeps the selected column scalar.
            bool liftParameters = !table || !key.Lifted;
            if (!key.Lifted && (!liftParameters || !first.Lifted && !second.Lifted))
                return At(0, 0, liftParameters: true, firstOnly: !arrays);
            int rows = liftParameters ? Math.Max(key.Rows, Math.Max(first.Rows, second.Rows)) : key.Rows;
            int columns = liftParameters ? Math.Max(key.Columns, Math.Max(first.Columns, second.Columns)) : key.Columns;
            var grid = NewArray(context, rows, columns, (row, column) =>
                ResolvedValue(At(row, column, liftParameters, firstOnly: true).At(context, 0, 0)));
            return new(null, grid);

            LookupOperand Parameter(int index, FormulaValue fallback)
            {
                if (!IsPresent(index)) return LookupOperand.Scalar(fallback);
                return arrays ? ReadLookupOperand(Arguments[index], context)
                    : LookupOperand.Scalar(Arguments[index].Evaluate(context));
            }

            LookupOperand At(int row, int column, bool liftParameters, bool firstOnly)
            {
                var value = key.Broadcast(context, row, column);
                if (value.Kind == FormulaValueKind.Error) return LookupOperand.Scalar(value);
                var arg1 = first.Broadcast(context, liftParameters ? row : 0, liftParameters ? column : 0);
                var arg2 = second.Broadcast(context, liftParameters ? row : 0, liftParameters ? column : 0);
                return Name switch
                {
                    "VLOOKUP" or "HLOOKUP" => LookupOperand.Scalar(TableLookup(context, value, source, arg1, arg2)),
                    "LOOKUP" => LookupOperand.Scalar(ApproximateLookup(context, value, source, output, hasResult)),
                    _ => VectorLookup(context, value, source, output, arg1, arg2, firstOnly)
                };
            }
        }

        private static LookupOperand ReadLookupOperand(Expression expression, Evaluation context)
        {
            if (expression is Function { Name: "XLOOKUP" or "INDEX" } lookup && !context.TryBinding(lookup.Name, out _))
                return lookup.Name == "INDEX" ? lookup.EvaluateIndex(context, allowSpill: true) : lookup.EvaluateLookup(context, arrays: true);
            if (expression is NameReference named)
            {
                var resolved = context.ResolveName(named.Name, named.Sheet);
                if (resolved.Area is { } area) return LookupOperand.Reference(area);
                if (resolved.Result is { Callable: null } data) return new(null, data);
                return resolved.AreaCount > 1 || resolved.Result?.Callable is not null
                    ? LookupOperand.Failure("#VALUE!") : LookupOperand.Scalar(resolved.Value);
            }

            var reference = expression.ArrayArea(context);
            if (reference.Area is { } referenced)
                return context.HasSheet(referenced.Sheet) ? LookupOperand.Reference(referenced) : LookupOperand.Failure("#REF!");
            if (reference.Error.Kind == FormulaValueKind.Error) return LookupOperand.Scalar(reference.Error);

            var value = expression.EvaluateArray(context);
            return value.Callable is null ? new(null, value) : LookupOperand.Failure("#VALUE!");
        }

        private LookupOperand VectorLookup(Evaluation context, FormulaValue key, LookupOperand source, LookupOperand result,
            FormulaValue match, FormulaValue direction, bool firstOnly)
        {
            if (!source.IsVector) return LookupOperand.Failure("#VALUE!");
            bool legacy = Name == "MATCH", returnsValue = Name == "XLOOKUP";
            var error = LookupInteger(match, out int matchMode, exact: true);
            if (error.Kind == FormulaValueKind.Error) return LookupOperand.Scalar(error);
            if (matchMode < -1 || matchMode > (legacy ? 1 : 2)) return LookupOperand.Failure("#VALUE!");
            int searchMode = 1;
            if (legacy)
            {
                if (matchMode == 0)
                    matchMode = key.Kind == FormulaValueKind.Text ? 2 : 0;
                else
                {
                    searchMode = matchMode > 0 ? 2 : -2;
                    matchMode = -matchMode;
                }
            }
            else
            {
                error = LookupInteger(direction, out searchMode, exact: true);
                if (error.Kind == FormulaValueKind.Error) return LookupOperand.Scalar(error);
            }

            bool vertical = source.Columns == 1;
            if (returnsValue)
            {
                if (source.Length == 1) vertical = result.Rows == 1;
                if (source.Length != (vertical ? result.Rows : result.Columns)) return LookupOperand.Failure("#VALUE!");
            }

            var hit = Search(context, key, source, vertical, matchMode, searchMode, legacy);
            if (hit.Error.Kind == FormulaValueKind.Error) return LookupOperand.Scalar(hit.Error);
            if (hit.Index < 0)
                return returnsValue && IsPresent(3) ? ReadLookupOperand(Arguments[3], context) : LookupOperand.Failure("#N/A");
            if (!returnsValue) return LookupOperand.Scalar(FormulaValue.Numeric(hit.Index + 1));
            if (result.Area is { } area)
            {
                var selected = Subarea(area, vertical ? hit.Index : 0, vertical ? 0 : hit.Index,
                    vertical ? 1 : area.Rows, vertical ? area.Columns : 1);
                return selected.Area is { } reference ? LookupOperand.Reference(reference) : LookupOperand.Scalar(selected.Error);
            }
            if (!result.Lifted) return result;
            if (firstOnly) return LookupOperand.Scalar(ResolvedValue(result.At(context, vertical ? hit.Index : 0, vertical ? 0 : hit.Index)));
            var values = NewArray(context, vertical ? 1 : result.Rows, vertical ? result.Columns : 1, (row, column) =>
                ResolvedValue(result.At(context, vertical ? hit.Index : row, vertical ? column : hit.Index)));
            return new(null, values);
        }

        private FormulaValue TableLookup(Evaluation context, FormulaValue key, LookupOperand source, FormulaValue offset, FormulaValue approximate)
        {
            var error = LookupInteger(offset, out int index);
            if (error.Kind == FormulaValueKind.Error) return error;
            bool vertical = Name == "VLOOKUP";
            if (index < 1) return FormulaValue.Error("#VALUE!");
            if (index > (vertical ? source.Columns : source.Rows)) return FormulaValue.Error("#REF!");
            if (approximate.Kind == FormulaValueKind.Error) return approximate;
            if (!approximate.TryNumber(out var mode)) return FormulaValue.Error("#VALUE!");

            int matchMode = mode != 0 ? -1 : key.Kind == FormulaValueKind.Text ? 2 : 0;
            var hit = Search(context, key, source, vertical, matchMode, mode != 0 ? 2 : 1, lastExact: true);
            if (hit.Error.Kind == FormulaValueKind.Error) return hit.Error;
            return hit.Index < 0 ? FormulaValue.Error("#N/A") : ResolvedValue(vertical
                ? source.At(context, hit.Index, index - 1) : source.At(context, index - 1, hit.Index));
        }

        private static FormulaValue ApproximateLookup(Evaluation context, FormulaValue key, LookupOperand source,
            LookupOperand result, bool hasResult)
        {
            if (hasResult && (!source.IsVector || !result.IsVector || source.Length != result.Length))
                return FormulaValue.Error("#VALUE!");
            bool vertical = source.Rows >= source.Columns;
            var hit = Search(context, key, source, vertical, -1, 2, lastExact: true);
            if (hit.Error.Kind == FormulaValueKind.Error) return hit.Error;
            if (hit.Index < 0) return FormulaValue.Error("#N/A");
            if (hasResult || source.IsVector)
                return ResolvedValue((hasResult ? result : source).VectorAt(context, hit.Index));
            return ResolvedValue(vertical ? source.At(context, hit.Index, source.Columns - 1)
                : source.At(context, source.Rows - 1, hit.Index));
        }

        private static FormulaValue LookupInteger(FormulaValue input, out int value, bool exact = false)
        {
            value = 0;
            if (input.Kind == FormulaValueKind.Error) return input;
            if (!input.TryNumber(out double number) || !double.IsFinite(number) || number < int.MinValue || number > int.MaxValue ||
                exact && Math.Truncate(number) != number)
                return FormulaValue.Error("#VALUE!");
            value = (int)number;
            return default;
        }

        internal NameResolution ResolveLookupOrReference(Evaluation context)
        {
            if (Name == "XLOOKUP") return EvaluateLookup(context, arrays: true).Resolved();
            if (Name == "INDEX") return EvaluateIndex(context, allowSpill: true).Resolved();
            var result = IndirectOrOffsetArea(context);
            return new(result.Area, result.Error);
        }
    }
}
