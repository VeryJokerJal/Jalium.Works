namespace Jalium.Works.Engine;

public static partial class WorkbookSolver
{
    private sealed record Branch(double[] Lower, double[] Upper, Fraction? Bound = null);

    private sealed partial class Search
    {
        private WorkbookSolverResult SolveLinear(LinearModel model)
        {
            var pending = new Stack<Branch>();
            pending.Push(new(_lower, _upper));
            Fraction? incumbent = null;
            while (pending.TryPop(out var node))
            {
                CheckTime();
                if (node.Bound is { } previous && incumbent is { } current && previous.CompareTo(current) <= 0) continue;
                if (_nodes >= _options.MaximumNodes) return Stop("已达到分支节点上限。");
                _nodes++;
                var lp = new Tableau(model, node, Minimize, CheckPivot);
                var state = lp.Solve();
                if (state == Relaxation.Empty) continue;
                if (state == Relaxation.Unbounded)
                {
                    if (_request.Variables.Any(item => item.Domain != WorkbookSolverDomain.Continuous))
                        return Finish(WorkbookSolverStatus.NoSolution, "连续松弛无界，无法判定整数模型的最优解。请添加变量边界。");
                    return Finish(WorkbookSolverStatus.Unbounded, "在当前约束下，线性目标可以无限改善。请检查变量边界。");
                }

                // Internally compare maximization scores even when minimizing. The original relaxation
                // remains a valid public bound if we stop before exploring every integer branch.
                var score = lp.Score;
                if (!IsTarget && _nodes == 1) _bound = (Minimize ? -score : score).Number();
                if (incumbent is { } saved && score.CompareTo(saved) <= 0) continue;
                var solution = lp.Point();
                int split = -1;
                for (int i = 0; i < Count; i++)
                    if (IsInteger(i) && !solution[i].IsInteger) { split = i; break; }

                if (split < 0)
                {
                    double expected = IsTarget ? _request.Target!.Value : (Minimize ? -score : score).Number();
                    Verify([.. solution.Select(value => value.Number())], expected);
                    incumbent = score;
                    if (IsTarget) return Finish(WorkbookSolverStatus.TargetReached, "目标值和全部约束已通过重算。");
                    continue;
                }

                // Split on the exact fractional value. The two children together cover all feasible integers.
                double floor = solution[split].Floor();
                var upper = (double[])node.Upper.Clone();
                var lower = (double[])node.Lower.Clone();
                upper[split] = floor;
                lower[split] = floor + 1;
                pending.Push(new(lower, node.Upper, score));
                pending.Push(new(node.Lower, upper, score));
            }
            if (incumbent is not { } best)
                return Finish(WorkbookSolverStatus.Infeasible, "线性模型没有同时满足全部条件的解。请检查约束和变量范围。");
            _bound = (Minimize ? -best : best).Number();
            return Finish(WorkbookSolverStatus.Optimal, "已求得线性模型最优解，工作簿重算通过。");
        }

        private void CheckPivot()
        {
            CheckTime();
            if (_pivots >= 40_000) throw new StopSearch(WorkbookSolverStatus.LimitReached, "已达到线性迭代上限。");
            _pivots++;
        }
    }

    private enum Relaxation { Solved, Empty, Unbounded }

    /// <summary>
    /// Each row represents a basic variable b - A*x. The last two rows hold the actual and auxiliary
    /// objectives. One temporary variable relaxes every inequality during phase one. The smallest
    /// eligible variable index breaks ties in both pivot choices, including degenerate bases.
    /// </summary>
    private sealed class Tableau
    {
        private readonly Action _pivot;
        private readonly Fraction[,] _data;
        private readonly int[] _basic, _free, _negative;
        private readonly int _rows, _columns, _artificial;
        internal Fraction Score => _data[_rows, _columns];

        internal Tableau(LinearModel model, Branch node, bool minimize, Action pivot)
        {
            _pivot = pivot;
            int count = node.Lower.Length;
            _negative = new int[count];
            int columns = count;
            _rows = model.Rows.Length;
            for (int i = 0; i < count; i++)
            {
                // x = x+ - x- permits an unrestricted variable without a large artificial lower bound.
                _negative[i] = node.Lower[i] < 0 ? columns++ : -1;
                if (double.IsFinite(node.Lower[i]) && node.Lower[i] != 0) _rows++;
                if (double.IsFinite(node.Upper[i])) _rows++;
            }
            _artificial = columns + _rows;
            _columns = columns + 1;
            _data = new Fraction[_rows + 2, _columns + 1];
            _free = new int[_columns];
            _basic = new int[_rows];
            for (int i = 0; i < columns; i++) _free[i] = i;
            _free[columns] = _artificial;
            for (int r = 0; r < _rows; r++)
            {
                _basic[r] = columns + r;
                _data[r, columns] = -Fraction.One;
            }
            _data[_rows + 1, columns] = Fraction.One;

            int row = 0;
            foreach (var rule in model.Rows)
            {
                for (int i = 0; i < count; i++) Set(row, i, rule[i]);
                _data[row++, _columns] = -rule[^1];
            }
            for (int i = 0; i < count; i++)
            {
                if (double.IsFinite(node.Lower[i]) && node.Lower[i] != 0)
                {
                    Set(row, i, -Fraction.One);
                    _data[row++, _columns] = -Fraction.From(node.Lower[i]);
                }
                if (double.IsFinite(node.Upper[i]))
                {
                    Set(row, i, Fraction.One);
                    _data[row++, _columns] = Fraction.From(node.Upper[i]);
                }
                Set(_rows, i, minimize ? model.Objective[i] : -model.Objective[i]);
            }
            _data[_rows, _columns] = minimize ? -model.Objective[^1] : model.Objective[^1];
        }

        private void Set(int row, int index, Fraction value)
        {
            _data[row, index] = value;
            if (_negative[index] >= 0) _data[row, _negative[index]] = -value;
        }

        internal Relaxation Solve()
        {
            int lowest = -1;
            for (int r = 0; r < _rows; r++)
                if (_data[r, _columns].Sign < 0 &&
                    (lowest < 0 || _data[r, _columns].CompareTo(_data[lowest, _columns]) < 0)) lowest = r;
            if (lowest >= 0)
            {
                Pivot(lowest, _columns - 1);
                if (!Optimize(_rows + 1) || _data[_rows + 1, _columns].Sign != 0) return Relaxation.Empty;
                int row = Array.IndexOf(_basic, _artificial);
                if (row >= 0)
                {
                    // A remaining zero artificial basic variable can be exchanged with any nonzero
                    // column. A row with all zero coefficients is redundant and stays zero.
                    for (int c = 0; c < _columns; c++)
                        if (_data[row, c].Sign != 0) { Pivot(row, c); break; }
                }
            }
            return Optimize(_rows) ? Relaxation.Solved : Relaxation.Unbounded;
        }

        private bool Optimize(int objective)
        {
            while (true)
            {
                int entering = -1;
                for (int c = 0; c < _columns; c++)
                    if (_free[c] != _artificial && _data[objective, c].Sign < 0 &&
                        (entering < 0 || _free[c] < _free[entering])) entering = c;
                if (entering < 0) return true;
                int leaving = -1;
                Fraction step = default;
                for (int r = 0; r < _rows; r++)
                {
                    if (_data[r, entering].Sign <= 0) continue;
                    var candidate = _data[r, _columns] / _data[r, entering];
                    int comparison = candidate.CompareTo(step);
                    if (leaving >= 0 && (comparison > 0 || comparison == 0 && _basic[r] >= _basic[leaving])) continue;
                    step = candidate;
                    leaving = r;
                }
                if (leaving < 0) return false;
                Pivot(leaving, entering);
            }
        }

        private void Pivot(int row, int column)
        {
            _pivot();
            var inverse = Fraction.One / _data[row, column];
            _data[row, column] = Fraction.One;
            for (int c = 0; c <= _columns; c++) _data[row, c] *= inverse;
            for (int r = 0; r < _rows + 2; r++)
            {
                if (r == row || _data[r, column].Sign == 0) continue;
                var multiplier = _data[r, column];
                _data[r, column] = default;
                for (int c = 0; c <= _columns; c++) _data[r, c] -= multiplier * _data[row, c];
            }
            (_basic[row], _free[column]) = (_free[column], _basic[row]);
        }

        internal Fraction[] Point()
        {
            var values = new Fraction[_columns - 1];
            for (int r = 0; r < _rows; r++)
                if (_basic[r] < values.Length) values[_basic[r]] = _data[r, _columns];
            var point = new Fraction[_negative.Length];
            for (int i = 0; i < point.Length; i++)
                point[i] = _negative[i] < 0 ? values[i] : values[i] - values[_negative[i]];
            return point;
        }
    }
}
