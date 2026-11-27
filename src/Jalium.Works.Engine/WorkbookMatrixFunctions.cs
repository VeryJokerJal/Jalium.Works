namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private sealed partial record Function
    {
        private ArrayResult ConditionalArray(Evaluation context, ArrayResult test)
        {
            var values = test.Values!;
            var yes = values.Any(value => value.TryNumber(out double condition) && condition != 0)
                ? Arguments[1].EvaluateArray(context) : ArrayResult.One(FormulaValue.Blank);
            var no = Arguments.Count == 3 && values.Any(value => value.TryNumber(out double condition) && condition == 0)
                ? Arguments[2].EvaluateArray(context) : ArrayResult.One(FormulaValue.Boolean(false));
            int rows = Math.Max(test.Rows, Math.Max(yes.Rows, no.Rows)), columns = Math.Max(test.Columns, Math.Max(yes.Columns, no.Columns));
            return NewArray(context, rows, columns, (row, column) =>
            {
                var condition = ArrayAt(test, row, column);
                if (condition.Kind == FormulaValueKind.Error) return condition;
                return condition.TryNumber(out double flag) ? ArrayAt(flag != 0 ? yes : no, row, column) : FormulaValue.Error("#VALUE!");
            });
        }

        private ArrayResult TransposeArray(Evaluation context)
        {
            if (Arguments.Count != 1) return ArrayResult.Failure("#VALUE!");
            var matrix = Arguments[0].EvaluateArray(context);
            if (ScalarError(matrix)) return matrix;
            return NewArray(context, matrix.Columns, matrix.Rows, (row, column) => matrix.At(column, row));
        }

        private ArrayResult MultiplyMatrix(Evaluation context)
        {
            if (Arguments.Count != 2) return ArrayResult.Failure("#VALUE!");
            var left = Arguments[0].EvaluateArray(context);
            var right = Arguments[1].EvaluateArray(context);
            if (ScalarError(left)) return left;
            if (ScalarError(right)) return right;
            if (left.Columns != right.Rows || !NumericMatrix(left) || !NumericMatrix(right)) return ArrayResult.Failure("#VALUE!");
            return NewArray(context, left.Rows, right.Columns, (row, column) =>
            {
                if (!context.ChargeArray(left.Columns)) return FormulaValue.Error("#LIMIT!");
                double sum = 0;
                for (int index = 0; index < left.Columns; index++) sum += left.At(row, index).Number * right.At(index, column).Number;
                return FormulaValue.Numeric(sum);
            });

            static bool NumericMatrix(ArrayResult matrix) => matrix.Values is { } values
                ? values.All(value => value.Kind == FormulaValueKind.Number) : matrix.First.Kind == FormulaValueKind.Number;
        }

        private FormulaValue SumProduct(Evaluation context)
        {
            if (Arguments.Count == 0) return FormulaValue.Error("#VALUE!");
            var arrays = Arguments.Select(argument => argument.EvaluateArray(context)).ToArray();
            var first = arrays[0];
            var scalarError = arrays.FirstOrDefault(ScalarError);
            if (scalarError.First.Kind == FormulaValueKind.Error) return scalarError.First;
            if (arrays.Any(array => array.Rows != first.Rows || array.Columns != first.Columns)) return FormulaValue.Error("#VALUE!");
            if (!context.ChargeArray(first.Rows * first.Columns)) return FormulaValue.Error("#LIMIT!");
            double sum = 0;
            for (int row = 0; row < first.Rows; row++)
                for (int column = 0; column < first.Columns; column++)
                {
                    double value = 1;
                    foreach (var array in arrays)
                    {
                        var cell = array.At(row, column);
                        if (cell.Kind == FormulaValueKind.Error) return cell;
                        value *= cell.Kind == FormulaValueKind.Number ? cell.Number : 0;
                    }
                    sum += value;
                }
            return FormulaValue.Numeric(sum);
        }
    }
}
