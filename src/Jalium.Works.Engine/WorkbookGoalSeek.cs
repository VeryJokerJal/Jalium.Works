using System.Collections.Immutable;
using System.Globalization;

namespace Jalium.Works.Engine;

public sealed record WorkbookGoalSeekOptions(double? MinimumInput = null, double? MaximumInput = null,
    double AbsoluteTolerance = 1e-9, double RelativeTolerance = 1e-12, int MaximumEvaluations = 120);

public sealed record WorkbookGoalSeekRequest(WorksheetFormulaCell Target, double ExpectedResult, WorksheetFormulaCell Input,
    WorkbookGoalSeekOptions? Options = null);

public enum WorkbookGoalSeekStatus
{
    Converged,
    AlreadyAtTarget,
    InvalidTarget,
    InvalidInput,
    InvalidOptions,
    MissingDependency,
    VolatileFormula,
    NonNumericResult,
    FormulaError,
    InputRejected,
    NoConvergence,
    EvaluationLimit
}

public sealed record WorkbookGoalSeekPoint(double Input, double Result, double AbsoluteError);

public sealed record WorkbookGoalSeekResult(WorkbookGoalSeekStatus Status, FormulaValue OriginalInput, FormulaValue InitialResult,
    WorkbookGoalSeekPoint? BestPoint, int Evaluations, string Message)
{
    public bool CanApply => Status == WorkbookGoalSeekStatus.Converged;
}

public static class WorkbookGoalSeek
{
    public static WorkbookGoalSeekResult Solve(WorkbookDocument workbook, WorkbookGoalSeekRequest request, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(workbook);
        ArgumentNullException.ThrowIfNull(request);
        token.ThrowIfCancellationRequested();
        var options = request.Options ?? new WorkbookGoalSeekOptions();
        if (!double.IsFinite(request.ExpectedResult) ||
            options.MinimumInput is { } minimum && !double.IsFinite(minimum) ||
            options.MaximumInput is { } maximum && !double.IsFinite(maximum) ||
            options.MinimumInput is { } lower && options.MaximumInput is { } upper && lower >= upper ||
            !double.IsFinite(options.AbsoluteTolerance) || options.AbsoluteTolerance < 0 ||
            !double.IsFinite(options.RelativeTolerance) || options.RelativeTolerance is < 0 or > .01 ||
            options.MaximumEvaluations is < 12 or > 256)
            return Invalid(WorkbookGoalSeekStatus.InvalidOptions, "目标值、求解区间、容差或试算次数无效。");

        var target = workbook.Sheets.FirstOrDefault(item => item.Id == request.Target.SheetId);
        if (!request.Target.Address.IsValid || target?.Cells.GetValueOrDefault(request.Target.Address) is not { IsFormula: true })
            return Invalid(WorkbookGoalSeekStatus.InvalidTarget, "目标单元格必须包含可计算的公式。");

        var input = workbook.Sheets.FirstOrDefault(item => item.Id == request.Input.SheetId);
        var address = request.Input.Address;
        if (request.Target == request.Input || input is null || !address.IsValid ||
            !WorksheetProtectionPolicy.CanWriteCell(input, address) || input.MergeAt(address) is not null || input.PivotAt(address) is not null ||
            input.ArrayFormulaAt(address) is not null || input.DataTableAt(address) is not null ||
            input.Tables.Any(table => table.Range.Contains(address) &&
                (address.Row == table.Range.Top || table.HasTotalsRow && address.Row == table.Range.Bottom)))
            return Invalid(WorkbookGoalSeekStatus.InvalidInput, "可变单元格必须可编辑，并且不能是目标、合并区域、固定数组、透视表结果或表头与总计。");
        var stored = input.Cells.GetValueOrDefault(address);
        var original = stored is null || stored.Input.Length == 0 ? FormulaValue.Blank : FormulaValue.FromCell(stored);
        if (stored?.IsFormula == true || original.Kind is not (FormulaValueKind.Blank or FormulaValueKind.Number))
            return Invalid(WorkbookGoalSeekStatus.InvalidInput, "可变单元格必须为空白或已输入的数字。");
        var calculations = new WorkbookCalculation(workbook);
        if (calculations.IsSpillDestination(input.Id, address))
            return Invalid(WorkbookGoalSeekStatus.InvalidInput, "可变单元格是只读溢出结果。请选择普通数字输入。");
        return new Search(workbook, request, options, input, stored, original, calculations, token).Run();

        static WorkbookGoalSeekResult Invalid(WorkbookGoalSeekStatus status, string message) => new(status, default, default, null, 0, message);
    }

    public static Cell CreateInput(double number, CellStyle? style)
    {
        if (!double.IsFinite(number)) throw new ArgumentOutOfRangeException(nameof(number));
        return new(number.ToString("G17", CultureInfo.InvariantCulture), CellValueKind.Number, style);
    }

    private sealed class Search(WorkbookDocument workbook, WorkbookGoalSeekRequest request, WorkbookGoalSeekOptions options, Worksheet input,
        Cell? stored, FormulaValue original, WorkbookCalculation calculations, CancellationToken token)
    {
        private readonly SortedList<double, WorkbookGoalSeekPoint?> _trials = [];
        private readonly double _minimum = options.MinimumInput ?? -double.MaxValue;
        private readonly double _maximum = options.MaximumInput ?? double.MaxValue;
        private readonly double _tolerance = Math.Max(options.AbsoluteTolerance, Math.Abs(request.ExpectedResult) * options.RelativeTolerance);
        private readonly int _inputIndex = workbook.Sheets.IndexOf(input);
        private FormulaValue _initialResult, _lastNonNumeric;
        private WorkbookGoalSeekPoint? _best;
        private int _evaluations;
        private bool _dependent, _volatile, _observedDifferent, _calculationLimit;

        internal WorkbookGoalSeekResult Run()
        {
            _initialResult = Observe(workbook);
            if (_volatile) return Finish(WorkbookGoalSeekStatus.VolatileFormula, "目标依赖易变公式，试算结果无法稳定复现。");
            if (_initialResult is { Kind: FormulaValueKind.Error, Text: "#PARSE!" })
                return Finish(WorkbookGoalSeekStatus.FormulaError, $"目标公式返回 {_initialResult.Text}。请先修正公式。");

            double start = Math.Clamp(original.Number, _minimum, _maximum);
            WorkbookGoalSeekPoint? initial = original.Kind == FormulaValueKind.Number && start == original.Number
                ? Record(start, _initialResult) : Trial(start);
            if (Accepted(initial, bracketed: false))
                return Complete(initial!);

            double radius = Math.Max(1e-4, Math.Abs(start) * .01);
            int passes = Math.Min(28, options.MaximumEvaluations / 3);
            for (int pass = 0; pass < passes && Available; pass++)
            {
                token.ThrowIfCancellationRequested();
                var left = Trial(ClampInput(start - radius));
                if (Accepted(left, bracketed: false)) return Complete(left!);
                var right = Trial(ClampInput(start + radius));
                if (Accepted(right, bracketed: false)) return Complete(right!);
                if (Bracket(start) is { } bracket && Refine(bracket, out var solution)) return Complete(solution!);
                if (_best is { } best && TrySecant(best, out var next))
                {
                    var probe = Trial(next);
                    if (Accepted(probe, bracketed: false)) return Complete(probe!);
                }
                if (_best is { } current && current.AbsoluteError <= _tolerance && HasLocalMinimum(current))
                    return Complete(current);
                if (radius >= double.MaxValue / 4) break;
                radius *= 4;
            }

            // A tangent root can improve without crossing the target. Keep the secant search near the best sample.
            while (Available && _best is { } best && TrySecant(best, out var next))
            {
                var probe = Trial(next);
                if (Accepted(probe, bracketed: false)) return Complete(probe!);
                if (_best is { } current && current.AbsoluteError <= _tolerance && HasLocalMinimum(current))
                    return Complete(current);
                if (Bracket(start) is { } bracket && Refine(bracket, out var solution)) return Complete(solution!);
            }

            if (_volatile) return Finish(WorkbookGoalSeekStatus.VolatileFormula, "目标依赖易变公式，试算结果无法稳定复现。");
            if (_calculationLimit || _evaluations >= options.MaximumEvaluations - 1)
                return Finish(WorkbookGoalSeekStatus.EvaluationLimit, "已达到试算预算，尚未找到通过误差校验的输入。");
            if (_best is null) return _lastNonNumeric.Kind == FormulaValueKind.Error
                ? Finish(WorkbookGoalSeekStatus.FormulaError, $"试算没有得到数值，目标公式返回 {_lastNonNumeric.Text}。")
                : Finish(WorkbookGoalSeekStatus.NonNumericResult, "目标公式在试算范围内没有返回数字。");
            if (!DependsOnInput)
                return Finish(WorkbookGoalSeekStatus.MissingDependency, "试算未发现目标公式依赖此可变单元格。");
            return Finish(WorkbookGoalSeekStatus.NoConvergence, "没有找到满足目标误差的输入。目标可能不可达，或公式在搜索区间内不连续。");
        }

        private bool Available => !_volatile && _evaluations < options.MaximumEvaluations - 1;
        private bool DependsOnInput => _dependent || _observedDifferent;

        private WorkbookGoalSeekPoint? Trial(double value)
        {
            if (_trials.TryGetValue(value, out var known)) return known;
            if (!Available || !double.IsFinite(value) || value < _minimum || value > _maximum) return null;
            var cell = CreateInput(value, stored?.Style);
            if (workbook.PrecisionAsDisplayed)
                cell = WorkbookDisplayPrecision.RoundConstant(input, request.Input.Address, cell)!;
            var next = input with { Cells = input.Cells.SetItem(request.Input.Address, cell) };
            var scenario = workbook with { Sheets = workbook.Sheets.SetItem(_inputIndex, next) };
            return Record(value, Observe(scenario));
        }

        private FormulaValue Observe(WorkbookDocument scenario)
        {
            token.ThrowIfCancellationRequested();
            _evaluations++;
            var read = calculations.ObserveGoalSeek(scenario, request.Target, request.Input, token);
            _dependent |= read.DependsOnInput;
            _volatile |= read.UsesClock;
            _calculationLimit |= read.Value is { Kind: FormulaValueKind.Error, Text: "#LIMIT!" };
            if (read.Value.Kind != FormulaValueKind.Number)
                _lastNonNumeric = read.Value;
            return read.Value;
        }

        private WorkbookGoalSeekPoint? Record(double inputValue, FormulaValue result)
        {
            WorkbookGoalSeekPoint? point = result.Kind == FormulaValueKind.Number
                ? new(inputValue, result.Number, Math.Abs(result.Number - request.ExpectedResult)) : null;
            _trials.Add(inputValue, point);
            if (point is null) return null;
            _observedDifferent |= _best is not null && point.Result != _best.Result ||
                _initialResult.Kind == FormulaValueKind.Number && point.Result != _initialResult.Number;
            if (_best is null || point.AbsoluteError < _best.AbsoluteError) _best = point;
            return point;
        }

        private double ClampInput(double candidate) => Math.Clamp(candidate, _minimum, _maximum);
        private bool Accepted(WorkbookGoalSeekPoint? point, bool bracketed) => !_volatile && DependsOnInput &&
            point is { } numeric && (numeric.AbsoluteError == 0 || bracketed && numeric.AbsoluteError <= _tolerance);

        private (WorkbookGoalSeekPoint Left, WorkbookGoalSeekPoint Right)? Bracket(double start)
        {
            (WorkbookGoalSeekPoint, WorkbookGoalSeekPoint)? selected = null;
            double distance = double.PositiveInfinity;
            WorkbookGoalSeekPoint? previous = null;
            foreach (var point in _trials.Values)
            {
                if (point is { } right && previous is { } left && Sign(left) != Sign(right))
                {
                    double size = Math.Max(Math.Abs(start - left.Input), Math.Abs(start - right.Input));
                    if (selected is null || size < distance) { selected = (left, right); distance = size; }
                }
                previous = point;
            }
            return selected;
        }

        private bool Refine((WorkbookGoalSeekPoint Left, WorkbookGoalSeekPoint Right) bounds, out WorkbookGoalSeekPoint? solution)
        {
            var (left, right) = bounds;
            solution = null;
            int limit = Math.Min(42, options.MaximumEvaluations - _evaluations - 1);
            for (int iteration = 0; iteration < limit && Available; iteration++)
            {
                double midpoint = left.Input * .5 + right.Input * .5;
                if (midpoint <= left.Input || midpoint >= right.Input) break;
                double candidate = Interpolate(left, right);
                if (!double.IsFinite(candidate) || candidate <= left.Input * .9 + right.Input * .1 ||
                    candidate >= left.Input * .1 + right.Input * .9 || _trials.ContainsKey(candidate))
                    candidate = midpoint;
                var step = Trial(candidate);
                if (Accepted(step, bracketed: true)) { solution = step; return true; }
                if (step is null) break;
                if (Sign(step) == Sign(left)) left = step;
                else right = step;
            }
            return false;
        }

        private bool TrySecant(WorkbookGoalSeekPoint best, out double next)
        {
            foreach (var other in _trials.Values.OfType<WorkbookGoalSeekPoint>()
                .Where(point => point.Result != best.Result)
                .OrderBy(point => Math.Abs(point.Input - best.Input)))
            {
                double candidate = Interpolate(best, other);
                if (!double.IsFinite(candidate) || candidate < _minimum || candidate > _maximum || _trials.ContainsKey(candidate)) continue;
                next = candidate;
                return true;
            }
            next = default;
            return false;
        }

        private double Interpolate(WorkbookGoalSeekPoint first, WorkbookGoalSeekPoint last)
        {
            double outputDelta = last.Result - first.Result, desiredDelta = request.ExpectedResult - first.Result;
            if (!double.IsFinite(outputDelta) || !double.IsFinite(desiredDelta))
            {
                double scale = Math.Max(Math.Abs(request.ExpectedResult), Math.Max(Math.Abs(first.Result), Math.Abs(last.Result)));
                outputDelta = last.Result / scale - first.Result / scale;
                desiredDelta = request.ExpectedResult / scale - first.Result / scale;
            }
            if (outputDelta == 0) return double.NaN;
            double fraction = desiredDelta / outputDelta;
            double span = last.Input - first.Input;
            if (!double.IsFinite(span) && fraction is >= 0 and <= 1)
                return Math.FusedMultiplyAdd(first.Input, 1 - fraction, last.Input * fraction);
            return Math.FusedMultiplyAdd(span, fraction, first.Input);
        }

        private bool HasLocalMinimum(WorkbookGoalSeekPoint point)
        {
            if (!Available || !DependsOnInput) return false;
            double step = Math.Max(Math.Abs(point.Input) * 1e-6, 1e-10);
            var left = Trial(ClampInput(point.Input - step));
            var right = Trial(ClampInput(point.Input + step));
            return !_volatile && left is not null && right is not null &&
                left.AbsoluteError > point.AbsoluteError && right.AbsoluteError > point.AbsoluteError;
        }

        private int Sign(WorkbookGoalSeekPoint point) => point.Result.CompareTo(request.ExpectedResult);

        private WorkbookGoalSeekResult Complete(WorkbookGoalSeekPoint point)
        {
            if (_initialResult.Kind == FormulaValueKind.Number && point.Input == original.Number &&
                Math.Abs(_initialResult.Number - request.ExpectedResult) <= _tolerance)
                return Finish(WorkbookGoalSeekStatus.AlreadyAtTarget, "当前输入已达到目标。", point);

            try
            {
                // Prefer an exactly representable nearby integer only after verifying its worksheet result.
                double rounded = Math.Round(point.Input);
                if (Available && point.AbsoluteError != 0 && rounded != point.Input && rounded >= _minimum && rounded <= _maximum &&
                    Math.Abs(rounded - point.Input) <= Math.Max(1, Math.Abs(point.Input)) * 1e-8 &&
                    Trial(rounded) is { } simpler && simpler.AbsoluteError <= _tolerance)
                    point = simpler;
                var change = new SetCells(input.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(request.Input.Address, CreateInput(point.Input, stored?.Style)));
                var verified = (WorkbookDocument)change.ApplyChecked(workbook);
                var output = Observe(verified);
                if (_volatile) return Finish(WorkbookGoalSeekStatus.VolatileFormula, "目标依赖易变公式，试算结果无法稳定复现。");
                if (output.Kind != FormulaValueKind.Number || Math.Abs(output.Number - request.ExpectedResult) > _tolerance)
                    return Finish(WorkbookGoalSeekStatus.NoConvergence, "候选值通过编辑规则后未能复现目标结果。");
                return Finish(WorkbookGoalSeekStatus.Converged, "已找到满足误差容限的输入。确认后才会写入工作表。",
                    new(point.Input, output.Number, Math.Abs(output.Number - request.ExpectedResult)));
            }
            catch (Exception error) when (error is InvalidDataException or InvalidOperationException or ArgumentException)
            {
                return Finish(WorkbookGoalSeekStatus.InputRejected, error.Message);
            }
        }

        private WorkbookGoalSeekResult Finish(WorkbookGoalSeekStatus status, string message, WorkbookGoalSeekPoint? point = null) =>
            new(status, original, _initialResult, point ?? _best, _evaluations, message);
    }
}
