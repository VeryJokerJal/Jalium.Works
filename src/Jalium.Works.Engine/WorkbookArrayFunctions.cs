namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private sealed partial record Function
    {
        private bool IsArrayFunction => IsRegexFunction || Name is "SEQUENCE" or "FILTER" or "SORT" or "SORTBY" or "UNIQUE" or "RANDARRAY" or
            "TAKE" or "DROP" or "HSTACK" or "VSTACK" or "TOROW" or "TOCOL" or "MAP" or "SCAN" or "TRANSPOSE" or "MMULT" or "TEXTSPLIT";

        internal override bool MayReturnArray => IsRegexFunction ? RegexMaySpill :
            IsArrayFunction || IsNamedCall || HasCalendarArrayArguments || IndexMayReturnArray ||
            LookupMayReturnArray || HasTextExtractionArrayArguments || HasCharacterArrays ||
            Name is "LET" or "REDUCE" ||
            IsInformationFunction && Arguments.Count == 1 && (Arguments[0].MayReturnArray || Arguments[0] is RangeExpression or StructuredTableReference) ||
            Name == "IF" && Arguments.Any(argument => argument.MayReturnArray) ||
            Name is "IFERROR" or "IFNA" && Arguments.Any(argument =>
                argument.MayReturnArray || argument is RangeExpression or StructuredTableReference or ComputedRange);

        internal override ArrayResult EvaluateArray(Evaluation context)
        {
            if (context.TryBinding(Name, out var binding)) return InvokeLambda(context, binding, Arguments);
            if (Name == "LAMBDA") return CreateLambda(context);
            if (Name == "LET") return EvaluateLet(context);
            if (Name == "REDUCE") return FoldArray(context, scan: false);
            if (IsNamedCall) return InvokeNamed(context);
            if (IsArrayFunction) return DynamicFunction(context);
            if (IsExtendedDateFunction) return ExtendedDates(context, arrays: true);
            if (IsTextExtractionFunction) return ExtractText(context, arrays: true);
            if (IsCharacterFunction) return Characters(context, arrays: true);
            if (IsLookupFunction) return EvaluateLookup(context, arrays: true).Materialize(context);
            if (Name == "INDEX") return EvaluateIndex(context, allowSpill: true).Materialize(context);
            if (!MayReturnArray && !context.FixedArray) return base.EvaluateArray(context);
            if (IsInformationFunction && Arguments.Count == 1)
            {
                var input = Arguments[0].EvaluateArray(context);
                return input.Values is null ? ArrayResult.One(InformationValue(input.First)) :
                    NewArray(context, input.Rows, input.Columns, (row, column) => InformationValue(input.At(row, column)));
            }
            if (Name == "IF" && Arguments.Count is 2 or 3)
            {
                var test = context.FixedArray || Arguments[0].MayReturnArray ? Arguments[0].EvaluateArray(context) :
                    ArrayResult.One(Arguments[0].Evaluate(context));
                if (test.Values is not null) return ConditionalArray(context, test);
                var condition = test.First;
                if (condition.Kind == FormulaValueKind.Error) return ArrayResult.One(condition);
                if (!condition.TryNumber(out double number)) return ArrayResult.Failure("#VALUE!");
                return number != 0 ? Arguments[1].EvaluateArray(context)
                    : Arguments.Count == 3 ? Arguments[2].EvaluateArray(context) : ArrayResult.One(FormulaValue.Boolean(false));
            }
            if (Name is "IFERROR" or "IFNA" && Arguments.Count == 2)
            {
                var value = Arguments[0].EvaluateArray(context);
                if (value.Values is { } values)
                {
                    if (!values.Any(HandlesError)) return ErrorBranchArray(context, value);
                    var fallback = Arguments[1].EvaluateArray(context);
                    return NewArray(context, Math.Max(value.Rows, fallback.Rows), Math.Max(value.Columns, fallback.Columns), (row, column) =>
                    {
                        var original = ArrayAt(value, row, column);
                        return ErrorBranchValue(HandlesError(original) ? ArrayAt(fallback, row, column) : original);
                    });
                }
                if (!HandlesError(value.First)) return ErrorBranchArray(context, value);
                context.ClearHandledAuditErrors();
                return ErrorBranchArray(context, Arguments[1].EvaluateArray(context));
            }
            return base.EvaluateArray(context);
        }

        private ArrayResult ErrorBranchArray(Evaluation context, ArrayResult result)
        {
            if (Name != "IFNA" || result.Callable is not null) return result;
            if (result.Values is null) return ArrayResult.One(ErrorBranchValue(result.First));
            return result.Values.Any(cell => cell.Kind == FormulaValueKind.Blank)
                ? NewArray(context, result.Rows, result.Columns, (row, column) => ErrorBranchValue(result.At(row, column)))
                : result;
        }

        private ArrayResult DynamicFunction(Evaluation context) => Name switch
        {
            "SEQUENCE" or "RANDARRAY" => GenerateArray(context),
            "FILTER" => FilterArray(context),
            "SORT" or "SORTBY" => SortArray(context),
            "UNIQUE" => UniqueArray(context),
            "TAKE" or "DROP" => SliceArray(context),
            "HSTACK" or "VSTACK" => StackArrays(context),
            "TOROW" or "TOCOL" => FlattenArray(context),
            "MAP" => MapArray(context),
            "SCAN" => FoldArray(context, scan: true),
            "TRANSPOSE" => TransposeArray(context),
            "MMULT" => MultiplyMatrix(context),
            "TEXTSPLIT" => SplitText(context),
            _ when IsRegexFunction => RegexText(context),
            _ => ArrayResult.Failure("#NAME?")
        };

        private ArrayResult GenerateArray(Evaluation context)
        {
            bool random = Name == "RANDARRAY";
            if (Arguments.Count < (random ? 0 : 1) || Arguments.Count > (random ? 5 : 4))
                return ArrayResult.Failure("#VALUE!");
            var error = ArrayInteger(context, 0, 1, out int rows);
            if (error.Kind == FormulaValueKind.Error) return ArrayResult.One(error);
            error = ArrayInteger(context, 1, 1, out int columns);
            if (error.Kind == FormulaValueKind.Error) return ArrayResult.One(error);
            if (rows <= 0 || columns <= 0) return ArrayResult.Failure("#VALUE!");
            error = ArrayNumber(context, 2, random ? 0 : 1, out double first);
            if (error.Kind == FormulaValueKind.Error) return ArrayResult.One(error);
            error = ArrayNumber(context, 3, 1, out double lastOrStep);
            if (error.Kind == FormulaValueKind.Error) return ArrayResult.One(error);
            if (!random)
                return NewArray(context, rows, columns, (row, column) => FormulaValue.Numeric(first + ((long)row * columns + column) * lastOrStep));

            error = ArrayNumber(context, 4, 0, out double whole);
            if (error.Kind == FormulaValueKind.Error) return ArrayResult.One(error);
            if (whole != 0)
            {
                first = Math.Ceiling(first);
                lastOrStep = Math.Floor(lastOrStep);
            }
            double span = lastOrStep - first + (whole != 0 ? 1 : 0);
            if (first > lastOrStep || !double.IsFinite(span))
                return ArrayResult.Failure("#VALUE!");
            var generator = context.CreateRandom(NameStart);
            return NewArray(context, rows, columns, (_, _) =>
            {
                double offset = generator.NextDouble() * span;
                return FormulaValue.Numeric(Math.Min(lastOrStep, first + (whole != 0 ? Math.Floor(offset) : offset)));
            });
        }

        private ArrayResult FilterArray(Evaluation context)
        {
            if (Arguments.Count is < 2 or > 3) return ArrayResult.Failure("#VALUE!");
            var data = Arguments[0].EvaluateArray(context);
            if (ScalarError(data)) return data;
            var mask = Arguments[1].EvaluateArray(context);
            if (ScalarError(mask)) return mask;

            bool rows = mask.Columns == 1 && mask.Rows == data.Rows;
            if (!rows && (mask.Rows != 1 || mask.Columns != data.Columns)) return ArrayResult.Failure("#VALUE!");
            var indices = new List<int>();
            for (int index = 0; index < (rows ? data.Rows : data.Columns); index++)
            {
                var include = rows ? mask.At(index, 0) : mask.At(0, index);
                if (include.Kind == FormulaValueKind.Error) return ArrayResult.One(include);
                if (!include.TryNumber(out double value)) return ArrayResult.Failure("#VALUE!");
                if (value != 0) indices.Add(index);
            }
            if (indices.Count == 0)
            {
                if (Arguments.Count == 2) return ArrayResult.Failure("#CALC!");
                var fallback = Arguments[2].EvaluateArray(context);
                return fallback.Values is null && fallback.First.Kind != FormulaValueKind.Error
                    ? NewArray(context, 1, 1, (_, _) => fallback.First) : fallback;
            }
            return Pick(context, data, rows, indices);
        }

        private ArrayResult SortArray(Evaluation context)
        {
            bool sortBy = Name == "SORTBY";
            if (Arguments.Count < (sortBy ? 2 : 1) || !sortBy && Arguments.Count > 4)
                return ArrayResult.Failure("#VALUE!");
            var data = Arguments[0].EvaluateArray(context);
            if (ScalarError(data)) return data;
            if (!sortBy)
            {
                var error = ArrayInteger(context, 1, 1, out int index);
                if (error.Kind == FormulaValueKind.Error) return ArrayResult.One(error);
                error = ArrayInteger(context, 2, 1, out int order);
                if (error.Kind == FormulaValueKind.Error) return ArrayResult.One(error);
                error = ArrayNumber(context, 3, 0, out double byColumn);
                if (error.Kind == FormulaValueKind.Error) return ArrayResult.One(error);
                bool rows = byColumn == 0;
                if (order is not (1 or -1) || index < 1 || index > (rows ? data.Columns : data.Rows))
                    return ArrayResult.Failure("#VALUE!");
                return Ordered(context, data, rows, (left, right) => CompareSortValues(
                    rows ? data.At(left, index - 1) : data.At(index - 1, left),
                    rows ? data.At(right, index - 1) : data.At(index - 1, right), order));
            }

            var keys = new List<(ArrayResult Values, int Order)>();
            bool? sortRows = null;
            for (int index = 1; index < Arguments.Count; index += 2)
            {
                var key = Arguments[index].EvaluateArray(context);
                if (ScalarError(key)) return key;
                bool keyRows = key.Columns == 1 && key.Rows == data.Rows;
                bool keyColumns = key.Rows == 1 && key.Columns == data.Columns;
                if (!keyRows && !keyColumns || sortRows is true && !keyRows || sortRows is false && !keyColumns)
                    return ArrayResult.Failure("#VALUE!");
                sortRows ??= keyRows;
                var error = ArrayInteger(context, index + 1, 1, out int order);
                if (error.Kind == FormulaValueKind.Error) return ArrayResult.One(error);
                if (order is not (1 or -1)) return ArrayResult.Failure("#VALUE!");
                keys.Add((key, order));
            }
            bool byRows = sortRows == true;
            return Ordered(context, data, byRows, (left, right) =>
            {
                foreach (var (key, order) in keys)
                {
                    int compare = CompareSortValues(byRows ? key.At(left, 0) : key.At(0, left),
                        byRows ? key.At(right, 0) : key.At(0, right), order);
                    if (compare != 0) return compare;
                }
                return 0;
            });
        }

        private static ArrayResult Ordered(Evaluation context, ArrayResult data, bool rows, Comparison<int> compare)
        {
            int[] indices = Enumerable.Range(0, rows ? data.Rows : data.Columns).ToArray();
            Array.Sort(indices, (left, right) => compare(left, right) is var order && order != 0 ? order : left.CompareTo(right));
            return Pick(context, data, rows, indices);
        }

        private static int CompareSortValues(FormulaValue left, FormulaValue right, int order)
        {
            if (left.Kind == FormulaValueKind.Blank || right.Kind == FormulaValueKind.Blank)
                return left.Kind == right.Kind ? 0 : left.Kind == FormulaValueKind.Blank ? 1 : -1;
            int compare = left.Kind.CompareTo(right.Kind);
            if (compare == 0) compare = left.Kind is FormulaValueKind.Text or FormulaValueKind.Error
                ? StringComparer.OrdinalIgnoreCase.Compare(left.Text, right.Text) : left.Number.CompareTo(right.Number);
            return Math.Sign(compare) * order;
        }

        private ArrayResult UniqueArray(Evaluation context)
        {
            if (Arguments.Count is < 1 or > 3) return ArrayResult.Failure("#VALUE!");
            var data = Arguments[0].EvaluateArray(context);
            if (ScalarError(data)) return data;
            var error = ArrayNumber(context, 1, 0, out double byColumn);
            if (error.Kind == FormulaValueKind.Error) return ArrayResult.One(error);
            error = ArrayNumber(context, 2, 0, out double exactlyOnce);
            if (error.Kind == FormulaValueKind.Error) return ArrayResult.One(error);
            bool rows = byColumn == 0;
            var groups = new Dictionary<int, (int First, int Count)>(new ArrayVectorComparer(data, rows));
            for (int index = 0; index < (rows ? data.Rows : data.Columns); index++)
                groups[index] = groups.TryGetValue(index, out var group) ? (group.First, group.Count + 1) : (index, 1);
            return Pick(context, data, rows, groups.Values.Where(group => exactlyOnce == 0 || group.Count == 1)
                .Select(group => group.First).Order().ToArray());
        }

        private sealed class ArrayVectorComparer(ArrayResult data, bool rows) : IEqualityComparer<int>
        {
            private int Length => rows ? data.Columns : data.Rows;
            private FormulaValue At(int vector, int index) => rows ? data.At(vector, index) : data.At(index, vector);

            public bool Equals(int left, int right)
            {
                for (int index = 0; index < Length; index++)
                    if (CompareSortValues(At(left, index), At(right, index), 1) != 0) return false;
                return true;
            }

            public int GetHashCode(int vector)
            {
                var hash = new HashCode();
                for (int index = 0; index < Length; index++)
                {
                    var value = At(vector, index);
                    hash.Add(value.Kind);
                    hash.Add(value.Text, StringComparer.OrdinalIgnoreCase);
                    hash.Add(value.Number);
                }
                return hash.ToHashCode();
            }
        }

        private ArrayResult SliceArray(Evaluation context)
        {
            if (Arguments.Count is < 2 or > 3) return ArrayResult.Failure("#VALUE!");
            var data = Arguments[0].EvaluateArray(context);
            if (ScalarError(data)) return data;
            bool take = Name == "TAKE";
            var error = ArrayInteger(context, 1, take ? data.Rows : 0, out int rows);
            if (error.Kind == FormulaValueKind.Error) return ArrayResult.One(error);
            error = ArrayInteger(context, 2, take ? data.Columns : 0, out int columns);
            if (error.Kind == FormulaValueKind.Error) return ArrayResult.One(error);
            var (firstRow, rowCount) = SliceBounds(data.Rows, rows, take);
            var (firstColumn, columnCount) = SliceBounds(data.Columns, columns, take);
            return NewArray(context, rowCount, columnCount, (row, column) => data.At(firstRow + row, firstColumn + column));
        }

        private static (int Offset, int Count) SliceBounds(int length, int count, bool take)
        {
            int specified = (int)Math.Min(length, Math.Abs((long)count));
            return take ? (count < 0 ? length - specified : 0, specified)
                : (count < 0 ? 0 : specified, length - specified);
        }

        private ArrayResult StackArrays(Evaluation context)
        {
            if (Arguments.Count == 0) return ArrayResult.Failure("#VALUE!");
            bool vertical = Name == "VSTACK";
            var arrays = Arguments.Select(argument => argument.EvaluateArray(context)).ToArray();
            int rows = vertical ? arrays.Sum(value => value.Rows) : arrays.Max(value => value.Rows);
            int columns = vertical ? arrays.Max(value => value.Columns) : arrays.Sum(value => value.Columns);
            var padding = FormulaValue.Error("#N/A");
            return NewArray(context, rows, columns, (row, column) =>
            {
                foreach (var data in arrays)
                {
                    if (row < data.Rows && column < data.Columns) return data.At(row, column);
                    if (vertical)
                    {
                        if (row < data.Rows) return padding;
                        row -= data.Rows;
                    }
                    else
                    {
                        if (column < data.Columns) return padding;
                        column -= data.Columns;
                    }
                }
                return padding;
            });
        }

        private ArrayResult FlattenArray(Evaluation context)
        {
            if (Arguments.Count is < 1 or > 3) return ArrayResult.Failure("#VALUE!");
            var data = Arguments[0].EvaluateArray(context);
            var error = ArrayInteger(context, 1, 0, out int ignore);
            if (error.Kind == FormulaValueKind.Error) return ArrayResult.One(error);
            error = ArrayNumber(context, 2, 0, out double byColumn);
            if (error.Kind == FormulaValueKind.Error) return ArrayResult.One(error);
            if (ignore is < 0 or > 3) return ArrayResult.Failure("#VALUE!");

            var values = new List<FormulaValue>();
            for (int index = 0; index < data.Rows * data.Columns; index++)
            {
                var value = byColumn == 0 ? data.At(index / data.Columns, index % data.Columns)
                    : data.At(index % data.Rows, index / data.Rows);
                if ((ignore & 1) != 0 && value.Kind == FormulaValueKind.Blank ||
                    (ignore & 2) != 0 && value.Kind == FormulaValueKind.Error)
                    continue;
                values.Add(value.Kind == FormulaValueKind.Blank ? FormulaValue.Numeric(0) : value);
            }
            bool column = Name == "TOCOL";
            return NewArray(context, column ? values.Count : 1, column ? 1 : values.Count, (row, col) => values[column ? row : col]);
        }

        private static ArrayResult Pick(Evaluation context, ArrayResult data, bool rows, IReadOnlyList<int> indices) =>
            NewArray(context, rows ? indices.Count : data.Rows, rows ? data.Columns : indices.Count,
                (row, column) => rows ? data.At(indices[row], column) : data.At(row, indices[column]));

        private FormulaValue ArrayInteger(Evaluation context, int argument, int fallback, out int value)
        {
            var error = ArrayNumber(context, argument, fallback, out double number);
            value = 0;
            if (error.Kind == FormulaValueKind.Error) return error;
            if (number < int.MinValue || number > int.MaxValue) return FormulaValue.Error("#VALUE!");
            value = (int)number;
            return default;
        }

        private FormulaValue ArrayNumber(Evaluation context, int argument, double fallback, out double value)
        {
            value = fallback;
            if (argument >= Arguments.Count || Arguments[argument] is Literal { Value.Kind: FormulaValueKind.Blank }) return default;
            var input = Arguments[argument].Evaluate(context);
            if (input.Kind == FormulaValueKind.Error) return input;
            return input.TryNumber(out value) && double.IsFinite(value) ? default : FormulaValue.Error("#VALUE!");
        }

        private static bool ScalarError(ArrayResult array) => array.Values is null && array.First.Kind == FormulaValueKind.Error;
    }
}
