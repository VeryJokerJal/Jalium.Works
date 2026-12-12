namespace Jalium.Works.Engine;

public static partial class WorkbookSolver
{
    private sealed partial class Search
    {
        // A deterministic mesh search. Feasibility takes priority over the objective. A feasible
        // point is useful even when the objective is nonsmooth, but it never supplies a global bound.
        private WorkbookSolverResult SolveLocal()
        {
            double[] seed = [.. _start.Select(x => x.Number)];
            Project(seed);
            Candidate? best = null;
            double step = 1;
            bool discrete = _request.Variables.All(v => v.Domain != WorkbookSolverDomain.Continuous);
            bool budget = false;
            Poll(seed);
            for (int pass = 0; pass < 256 && !budget; pass++)
            {
                _token.ThrowIfCancellationRequested();
                if (IsTarget && best is { Violation: 0 }) break;
                var before = best;
                var center = before?.Inputs ?? seed;
                var positive = new Candidate?[Count];
                var negative = new Candidate?[Count];
                for (int i = 0; i < Count && !budget; i++)
                {
                    double stride = Stride(i);
                    if (stride == 0) continue;
                    positive[i] = Move(i, stride);
                    negative[i] = Move(i, -stride);
                    if (IsTarget && best is { Violation: 0 }) break;
                }

                // Pair moves allow exchanges along an active constraint, including integer swaps.
                // When the one-coordinate probes straddle a boundary, also try the interpolated point.
                for (int i = 0; i < Count && !budget; i++)
                for (int j = i + 1; j < Count && !budget; j++)
                {
                    if (IsTarget && best is { Violation: 0 }) break;
                    if (Count > 8 && j != i + 1) continue;
                    double a = Stride(i), b = Stride(j);
                    if (a == 0 || b == 0) continue;
                    Corner(a, b, positive[i], positive[j]);
                    Corner(-a, -b, negative[i], negative[j]);
                    Corner(a, -b, positive[i], negative[j]);
                    Corner(-a, b, negative[i], positive[j]);

                    // Along a curved boundary an equal exchange can preserve the objective, while
                    // adding just one variable is infeasible. Interpolate along the two outside edges
                    // as well as the diagonal to find the improving, unequal exchange.
                    void Corner(double dx, double dy, Candidate? x, Candidate? y)
                    {
                        if (budget) return;
                        if (x is not null && y is not null) Cross(x, y);
                        if (Move(i, dx, j, dy) is not { } corner) return;
                        if (x is not null) Cross(x, corner);
                        if (y is not null) Cross(y, corner);
                    }
                }
                if (best is null)
                {
                    if (step >= 1_048_576) break;
                    step *= 2;
                }
                else if (ReferenceEquals(before, best))
                {
                    step *= .5;
                    if (discrete ? step < 1 : step < Tolerance * .125) break;
                }
                else if (before is not null)
                {
                    // Interpolation can improve the result with a very short move. Increasing the
                    // mesh in that case sends subsequent probes farther away from the boundary.
                    double moved = 0;
                    for (int i = 0; i < Count; i++)
                        moved = Math.Max(moved, Math.Abs(best.Inputs[i] - center[i]));
                    step = moved >= .75 * step ? Math.Min(1e100, step * 2) : Math.Max(Tolerance * .125, step * .5);
                }

                double Stride(int index) => IsInteger(index) ? Math.Max(1, Math.Round(step)) : step;

                Candidate? Move(int axis, double amount, int other = -1, double delta = 0)
                {
                    if (budget) return null;
                    var moved = (double[])center.Clone();
                    moved[axis] += amount;
                    if (other >= 0) moved[other] += delta;
                    Project(moved);
                    if (other >= 0 && (moved[axis] == center[axis] || moved[other] == center[other])) return null;
                    if (moved.AsSpan().SequenceEqual(center)) return null;
                    var point = Poll(moved);
                    if (before is not null && point is not null) Cross(before, point);
                    return point;
                }
            }

            if (best is not { Violation: 0 })
            {
                if (budget) return Stop("已达到公式计算上限。");
                return best is null
                    ? Finish(WorkbookSolverStatus.CalculationError, "目标或约束无法得到有效数值。请检查公式和起始值。")
                    : Finish(WorkbookSolverStatus.NoSolution, "局部搜索没有找到满足容差的可行解。可尝试其他起始值。");
            }
            Verify(best.Inputs, best.Objective);
            if (IsTarget) return Finish(WorkbookSolverStatus.TargetReached, "已找到满足目标和约束的输入，工作簿重算通过。");
            if (budget) return Stop("已达到公式计算上限。");
            return Finish(WorkbookSolverStatus.Feasible, "局部搜索找到可行解，未证明全局最优。");

            Candidate? Poll(double[] inputs)
            {
                if (budget || IsTarget && best is { Violation: 0 } || inputs.Any(value => !double.IsFinite(value))) return null;
                if (_evaluations >= _options.MaximumEvaluations - VerificationBudget) { budget = true; return null; }
                var candidate = Evaluate(inputs);
                if (candidate is not null && (best is null || candidate.Violation < best.Violation ||
                    candidate.Violation == best.Violation && candidate.Loss < best.Loss))
                    best = candidate;
                return candidate;
            }

            void Cross(Candidate a, Candidate b)
            {
                if (IsTarget) Interpolate(a.Objective - _request.Target!.Value, b.Objective - _request.Target.Value);
                for (int k = 0; k < a.Checks.Length && !budget; k++)
                {
                    var left = a.Checks[k];
                    var right = b.Checks[k];
                    Interpolate(left.Left - left.Right, right.Left - right.Right);
                }

                void Interpolate(double first, double last)
                {
                    if (first == 0 || last == 0 || Math.Sign(first) == Math.Sign(last)) return;
                    double t = first / (first - last);
                    if (!(t > 0 && t < 1)) return;
                    var between = new double[Count];
                    for (int i = 0; i < Count; i++) between[i] = a.Inputs[i] * (1 - t) + b.Inputs[i] * t;
                    Project(between);
                    if (!between.AsSpan().SequenceEqual(a.Inputs) && !between.AsSpan().SequenceEqual(b.Inputs)) Poll(between);
                }
            }
        }

        private void Project(double[] values)
        {
            for (int i = 0; i < Count; i++)
                values[i] = Math.Clamp(IsInteger(i) ? Math.Round(values[i]) : values[i], _lower[i], _upper[i]);
        }
    }
}
