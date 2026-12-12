using System.Globalization;
using System.Numerics;
using Scalar = Jalium.Works.Engine.WorkbookSolver.Fraction;

namespace Jalium.Works.Engine;

public static partial class WorkbookSolver
{
    // Use each input's round-trip decimal representation. Exact pivots avoid rounding a fractional
    // variable to an integer, rejecting a tiny nonzero pivot or mistaking a small gain for zero.
    internal readonly struct Fraction : IComparable<Fraction>
    {
        private readonly BigInteger _numerator, _denominator;
        private BigInteger Denominator => _denominator.IsZero ? BigInteger.One : _denominator;
        internal static readonly Fraction One = new(BigInteger.One, BigInteger.One);
        internal int Sign => _numerator.Sign;
        internal bool IsInteger => Denominator.IsOne;

        private Fraction(BigInteger numerator, BigInteger denominator)
        {
            if (denominator.IsZero) throw new DivideByZeroException();
            if (numerator.IsZero) { this = default; return; }
            if (denominator.Sign < 0) { numerator = -numerator; denominator = -denominator; }
            var gcd = denominator.IsOne ? BigInteger.One : BigInteger.GreatestCommonDivisor(numerator, denominator);
            _numerator = numerator / gcd;
            _denominator = denominator / gcd;
            if (_numerator.GetBitLength() > 2048 || _denominator.GetBitLength() > 2048)
                throw new StopSearch(WorkbookSolverStatus.LimitReached, "线性系数超出精确计算预算。");
        }

        internal static Fraction From(double value)
        {
            if (!double.IsFinite(value)) throw new StopSearch(WorkbookSolverStatus.CalculationError, "模型包含非有限数值。");
            if (value == 0) return default;
            if (value == 1) return One;
            if (Math.Truncate(value) == value && Math.Abs(value) <= 9_007_199_254_740_991)
                return new(new BigInteger(value), BigInteger.One);
            var digits = value.ToString("R", CultureInfo.InvariantCulture);
            int exponent = 0, index = digits.IndexOf('E');
            if (index >= 0)
            {
                exponent = int.Parse(digits.AsSpan(index + 1), CultureInfo.InvariantCulture);
                digits = digits[..index];
            }
            if ((index = digits.IndexOf('.')) >= 0)
            {
                exponent -= digits.Length - index - 1;
                digits = digits.Remove(index, 1);
            }
            var numerator = BigInteger.Parse(digits, CultureInfo.InvariantCulture);
            return exponent >= 0 ? new(numerator * BigInteger.Pow(10, exponent), BigInteger.One)
                : new(numerator, BigInteger.Pow(10, -exponent));
        }

        internal double Number()
        {
            if (Sign == 0) return 0;
            var n = BigInteger.Abs(_numerator);
            var d = Denominator;
            int power = (int)(n.GetBitLength() - d.GetBitLength());
            if ((n << Math.Max(0, -power)) < (d << Math.Max(0, power))) power--;
            int shift = 52 - Math.Max(-1022, power);
            n <<= Math.Max(0, shift);
            d <<= Math.Max(0, -shift);
            var bits = BigInteger.DivRem(n, d, out var remainder);
            if (2 * remainder > d || 2 * remainder == d && !bits.IsEven) bits++;
            double value = Sign * Math.ScaleB((double)bits, -shift);
            if (!double.IsFinite(value) || value == 0)
                throw new StopSearch(WorkbookSolverStatus.CalculationError, "求解结果超出工作表的数字范围。");
            return value;
        }

        internal double Floor()
        {
            var integer = BigInteger.DivRem(_numerator, Denominator, out var remainder);
            if (remainder.Sign < 0) integer--;
            if (BigInteger.Abs(integer) >= 9_007_199_254_740_991)
                throw new StopSearch(WorkbookSolverStatus.CalculationError, "分支的整数超出工作表精度。");
            return (double)integer;
        }

        public int CompareTo(Fraction other) => (_numerator * other.Denominator).CompareTo(other._numerator * Denominator);
        public static Fraction operator -(Fraction value) => new(-value._numerator, value.Denominator);
        public static Fraction operator +(Fraction a, Fraction b) => a.Sign == 0 ? b : b.Sign == 0 ? a :
            new(a._numerator * b.Denominator + b._numerator * a.Denominator, a.Denominator * b.Denominator);
        public static Fraction operator -(Fraction a, Fraction b) => a + -b;
        public static Fraction operator *(Fraction a, Fraction b) => a.Sign == 0 || b.Sign == 0 ? default :
            new(a._numerator * b._numerator, a.Denominator * b.Denominator);
        public static Fraction operator /(Fraction a, Fraction b) => new(a._numerator * b.Denominator, a.Denominator * b._numerator);
    }

    // Coefficients followed by a constant. Each row is constrained to be <= 0.
    internal sealed record LinearModel(Fraction[] Objective, Fraction[][] Rows);
}

public sealed partial class WorkbookCalculation
{
    internal WorkbookSolver.LinearModel? ReadLinearModel(WorkbookSolverRequest request,
        Dictionary<WorksheetFormulaCell, int> variables, CancellationToken token)
    {
        try { return new LinearReader(this, variables, token).Read(request); }
        catch (Exception ex) when (ex is NotLinear or FormulaSyntaxException) { return null; }
    }

    private sealed class NotLinear : Exception { }

    // Classify expressions by construction. Sampling a curve or one branch of IF cannot establish linearity.
    private sealed class LinearReader(WorkbookCalculation book, Dictionary<WorksheetFormulaCell, int> variables, CancellationToken token)
    {
        private readonly Dictionary<WorksheetFormulaCell, Scalar[]> _cache = [];
        private readonly HashSet<WorksheetFormulaCell> _visiting = [];
        private int _work;

        internal WorkbookSolver.LinearModel Read(WorkbookSolverRequest request)
        {
            var objective = Cell(request.Objective, 0);
            var rows = new List<Scalar[]>();
            foreach (var constraint in request.Constraints)
            {
                var right = constraint.Right is { } reference ? Cell(reference, 0) : Constant(constraint.Constant!.Value);
                var difference = Add(Cell(constraint.Left, 0), right, subtract: true);
                if (constraint.Relation != WorkbookSolverRelation.GreaterOrEqual) rows.Add(difference);
                if (constraint.Relation != WorkbookSolverRelation.LessOrEqual) rows.Add(Scale(difference, -Scalar.One));
            }
            if (request.Target is { } target)
            {
                var equality = Add(objective, Constant(target), subtract: true);
                rows.Add(equality);
                rows.Add(Scale(equality, -Scalar.One));
                objective = Constant(0);
            }
            return new(objective, [.. rows]);
        }

        private void Charge(int depth)
        {
            token.ThrowIfCancellationRequested();
            if (++_work > 40_000 || depth > 128) throw new NotLinear();
        }

        private Scalar[] Constant(double value)
        {
            var form = new Scalar[variables.Count + 1];
            form[^1] = Scalar.From(value);
            return form;
        }

        private Scalar[] Cell(WorksheetFormulaCell key, int depth)
        {
            Charge(depth);
            if (_cache.TryGetValue(key, out var cached)) return cached;
            if (!_visiting.Add(key)) throw new NotLinear();
            var sheet = book._sheets[key.SheetId];
            Scalar[] result;
            if (variables.TryGetValue(key, out int position))
            {
                result = Constant(0);
                result[position] = Scalar.One;
            }
            else if (sheet.ArrayFormulaAt(key.Address) is not null || sheet.DataTableAt(key.Address) is not null ||
                book.SpillAt(key.SheetId, key.Address) is not null) throw new NotLinear();
            else if (!sheet.Cells.TryGetValue(key.Address, out var cell) || cell.Input.Length == 0)
            {
                // An initially empty cell could become a spill destination when an input changes.
                if (Candidates(book.SourceWorkbook).Length != 0) throw new NotLinear();
                result = Constant(0);
            }
            else if (cell.IsFormula)
                result = Visit(new FormulaParser(cell.Input[1..]).Parse(), sheet, depth + 1);
            else if (FormulaValue.FromCell(cell) is { Kind: FormulaValueKind.Number } number)
                result = Constant(number.Number);
            else throw new NotLinear();
            _visiting.Remove(key);
            _cache.Add(key, result);
            return result;
        }

        private Guid Sheet(Worksheet scope, string? name) => name is null ? scope.Id :
            book._names.TryGetValue(name, out var found) && !found.IsChartSheet ? found.Id : throw new NotLinear();

        private Scalar[] Visit(Expression expression, Worksheet scope, int depth)
        {
            Charge(depth);
            switch (expression)
            {
                case Literal { Value.Kind: FormulaValueKind.Number } literal:
                    return Constant(literal.Value.Number);
                case Reference reference:
                    return Cell(new(Sheet(scope, reference.Sheet), reference.Address), depth + 1);
                case Unary unary:
                    var argument = Visit(unary.Operand, scope, depth + 1);
                    return unary.Operator switch
                    {
                        "+" => argument, "-" => Scale(argument, -Scalar.One), "%" => Scale(argument, Scalar.From(.01)),
                        _ => throw new NotLinear()
                    };
                case Binary binary:
                    var left = Visit(binary.Left, scope, depth + 1);
                    var right = Visit(binary.Right, scope, depth + 1);
                    return binary.Operator switch
                    {
                        "+" => Add(left, right), "-" => Add(left, right, subtract: true),
                        "*" => Product(left, right),
                        "/" when IsConstant(right) && right[^1].Sign != 0 => Scale(left, Scalar.One / right[^1]),
                        _ => throw new NotLinear()
                    };
                case Function { Name: "SUM" or "SUMPRODUCT", Arguments.Count: > 0 } function:
                    return Aggregate(function, scope, depth + 1);
                default: throw new NotLinear();
            }
        }

        private Scalar[] Aggregate(Function function, Worksheet scope, int depth)
        {
            var total = Constant(0);
            Scalar[][]? products = null;
            int width = 0;
            foreach (var item in function.Arguments)
            {
                Scalar[][] cells;
                int columns = 1;
                if (item is RangeExpression range)
                {
                    var area = range.Range;
                    var id = Sheet(scope, range.Sheet);
                    if (area.Count > 16_384) throw new NotLinear();
                    cells = new Scalar[(int)area.Count][];
                    columns = area.Right - area.Left + 1;
                    int i = 0;
                    for (int row = area.Top; row <= area.Bottom; row++)
                    for (int col = area.Left; col <= area.Right; col++)
                        cells[i++] = Cell(new(id, new(row, col)), depth + 1);
                }
                else cells = [Visit(item, scope, depth + 1)];

                if (function.Name == "SUM")
                {
                    foreach (var value in cells) total = Add(total, value);
                }
                else if (products is null) { products = cells; width = columns; }
                else
                {
                    if (products.Length != cells.Length || columns != width) throw new NotLinear();
                    for (int i = 0; i < cells.Length; i++) products[i] = Product(products[i], cells[i]);
                }
            }
            if (products is not null) foreach (var value in products) total = Add(total, value);
            return total;
        }

        private static bool IsConstant(Scalar[] form)
        {
            for (int i = 0; i < form.Length - 1; i++) if (form[i].Sign != 0) return false;
            return true;
        }

        private static Scalar[] Product(Scalar[] a, Scalar[] b) => IsConstant(a) ? Scale(b, a[^1]) :
            IsConstant(b) ? Scale(a, b[^1]) : throw new NotLinear();

        private static Scalar[] Scale(Scalar[] input, Scalar factor)
        {
            var result = new Scalar[input.Length];
            for (int i = 0; i < result.Length; i++) result[i] = input[i] * factor;
            return result;
        }

        private static Scalar[] Add(Scalar[] a, Scalar[] b, bool subtract = false)
        {
            var result = new Scalar[a.Length];
            for (int i = 0; i < result.Length; i++) result[i] = subtract ? a[i] - b[i] : a[i] + b[i];
            return result;
        }
    }
}
