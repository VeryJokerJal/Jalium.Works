namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private sealed partial record Function
    {
        private bool IsStatisticsFunction => IsInferenceFunction || Name is "CORREL" or "PEARSON" or "RSQ" or "SLOPE" or "INTERCEPT"
            or "FORECAST" or "FORECAST.LINEAR" or "COVAR" or "COVARIANCE.P" or "COVARIANCE.S"
            or "VAR" or "VARP" or "VAR.S" or "VAR.P" or "STDEV" or "STDEVP" or "STDEV.S" or "STDEV.P";

        private FormulaValue Statistics(Evaluation context) => Name switch
        {
            _ when IsInferenceFunction => Inference(context),
            "VAR" or "VAR.S" => Dispersion(context, sample: true, standardDeviation: false),
            "VARP" or "VAR.P" => Dispersion(context, sample: false, standardDeviation: false),
            "STDEV" or "STDEV.S" => Dispersion(context, sample: true, standardDeviation: true),
            "STDEVP" or "STDEV.P" => Dispersion(context, sample: false, standardDeviation: true),
            _ => PairedStatistics(context)
        };

        private FormulaValue Dispersion(Evaluation context, bool sample, bool standardDeviation)
        {
            if (Arguments.Count is < 1 or > 255) return FormulaValue.Error("#VALUE!");
            var values = new List<double>();
            foreach (var (value, reference) in Values(context))
            {
                if (value.Kind == FormulaValueKind.Error) return value;
                if (value.Kind == FormulaValueKind.Blank || reference && value.Kind != FormulaValueKind.Number) continue;
                if (!value.TryNumber(out var number) || !double.IsFinite(number)) return FormulaValue.Error("#VALUE!");
                values.Add(number);
            }

            int denominator = values.Count - (sample ? 1 : 0);
            if (denominator <= 0) return FormulaValue.Error("#DIV/0!");
            var scale = StatisticsScale.From(values);
            var squares = new CompensatedSum();
            foreach (var value in values)
            {
                double deviation = scale.Centered(value);
                squares.Add(deviation * deviation);
            }
            double variance = squares.Value / denominator;
            return FormulaValue.Numeric(standardDeviation
                ? Math.ScaleB(Math.Sqrt(variance), scale.Exponent)
                : Math.ScaleB(variance, 2 * scale.Exponent));
        }

        private FormulaValue PairedStatistics(Evaluation context)
        {
            bool forecast = Name is "FORECAST" or "FORECAST.LINEAR";
            int first = forecast ? 1 : 0;
            if (Arguments.Count != first + 2) return FormulaValue.Error("#VALUE!");
            double target = 0;
            if (forecast && ArrayNumber(context, 0, 0, out target) is { Kind: FormulaValueKind.Error } targetError)
                return targetError;
            var yInput = StatisticsInput.From(context, Arguments[first]);
            var xInput = StatisticsInput.From(context, Arguments[first + 1]);
            if (yInput.Error.Kind == FormulaValueKind.Error) return yInput.Error;
            if (xInput.Error.Kind == FormulaValueKind.Error) return xInput.Error;
            if (yInput.Count != xInput.Count) return FormulaValue.Error("#N/A");

            var yPoints = new List<double>();
            var xPoints = new List<double>();
            using var xValues = xInput.Values!.GetEnumerator();
            using var yValues = yInput.Values!.GetEnumerator();
            while (yValues.MoveNext() && xValues.MoveNext())
            {
                var y = yValues.Current;
                var x = xValues.Current;
                if (y.Kind == FormulaValueKind.Error) return y;
                if (x.Kind == FormulaValueKind.Error) return x;
                if (y.Kind != FormulaValueKind.Number || x.Kind != FormulaValueKind.Number) continue;
                yPoints.Add(y.Number);
                xPoints.Add(x.Number);
            }

            bool regression = forecast || Name is "SLOPE" or "INTERCEPT";
            if (xPoints.Count == 0) return FormulaValue.Error(regression ? "#N/A" : "#DIV/0!");
            var moments = PairedMoments.From(xPoints, yPoints);
            if (Name is "COVAR" or "COVARIANCE.P" or "COVARIANCE.S")
            {
                int denominator = xPoints.Count - (Name == "COVARIANCE.S" ? 1 : 0);
                return denominator == 0 ? FormulaValue.Error("#DIV/0!")
                    : FormulaValue.Numeric(Math.ScaleB(moments.Covariation / denominator, moments.X.Exponent + moments.Y.Exponent));
            }
            if (moments.XSquares == 0) return FormulaValue.Error("#DIV/0!");
            if (regression)
            {
                double slope = moments.Covariation / moments.XSquares;
                if (Name == "SLOPE") return FormulaValue.Numeric(Math.ScaleB(slope, moments.Y.Exponent - moments.X.Exponent));
                return FormulaValue.Numeric(moments.Predict(target, slope));
            }

            if (moments.YSquares == 0) return FormulaValue.Error("#DIV/0!");
            double correlation = Math.Clamp(moments.Covariation / Math.Sqrt(moments.XSquares) / Math.Sqrt(moments.YSquares), -1, 1);
            return FormulaValue.Numeric(Name == "RSQ" ? correlation * correlation : correlation);
        }

        private readonly record struct StatisticsInput(int Count, IEnumerable<FormulaValue>? Values, FormulaValue Error)
        {
            internal static StatisticsInput From(Evaluation context, Expression argument)
            {
                var source = argument.ArrayArea(context);
                if (source.Error.Kind == FormulaValueKind.Error) return new(0, null, source.Error);
                if (source.Area is { } area)
                {
                    if (!context.HasSheet(area.Sheet)) return new(0, null, FormulaValue.Error("#REF!"));
                    // Preserve exact positions. Aggregate-style sparse iteration would misalign two inputs at blanks.
                    if (area.Range.Count > RangeBudget) return new(0, null, FormulaValue.Error("#LIMIT!"));
                    context.TraceArea(argument, area);
                    return new((int)area.Range.Count, context.Range(area.Range, area.Sheet), default);
                }
                var array = argument.EvaluateArray(context);
                if (ScalarError(array)) return new(0, null, array.First);
                return array.Values is { } points ? new(points.Length, points, default) : new(1, [array.First], default);
            }
        }

        private readonly record struct StatisticsScale(int Exponent, double Origin, double MeanOffset)
        {
            internal double Centered(double value) => (Math.ScaleB(value, -Exponent) - Origin) - MeanOffset;

            internal static StatisticsScale From(List<double> values)
            {
                double maximum = 0;
                foreach (var value in values) maximum = Math.Max(maximum, Math.Abs(value));
                int exponent = maximum == 0 ? 0 : Math.ILogB(maximum);
                double origin = Math.ScaleB(values[0], -exponent);
                // A binary scale prevents overflow in subtraction and squaring without rounding away nearby differences.
                var offsets = new CompensatedSum();
                foreach (var value in values) offsets.Add(Math.ScaleB(value, -exponent) - origin);
                return new(exponent, origin, offsets.Value / values.Count);
            }
        }

        private readonly record struct PairedMoments(StatisticsScale X, StatisticsScale Y, double XSquares, double YSquares, double Covariation)
        {
            internal double Predict(double target, double slope)
            {
                double mean = Y.Origin + Y.MeanOffset;
                if (slope == 0) return Math.ScaleB(mean, Y.Exponent);
                double centered = X.Centered(target);
                if (double.IsFinite(centered)) return Math.ScaleB(Math.FusedMultiplyAdd(slope, centered, mean), Y.Exponent);

                // A finite forecast can lie far outside the scale of the observed x data.
                int targetExponent = Math.ILogB(Math.Abs(target));
                double trend = Math.ScaleB(slope * Math.ScaleB(target, -targetExponent), Y.Exponent - X.Exponent + targetExponent);
                double intercept = Math.ScaleB(Math.FusedMultiplyAdd(slope, X.Centered(0), mean), Y.Exponent);
                return trend + intercept;
            }

            internal static PairedMoments From(List<double> x, List<double> y)
            {
                var xScale = StatisticsScale.From(x);
                var yScale = StatisticsScale.From(y);
                var xSquares = new CompensatedSum();
                var ySquares = new CompensatedSum();
                var covariation = new CompensatedSum();
                for (int index = 0; index < x.Count; index++)
                {
                    double dx = xScale.Centered(x[index]);
                    double dy = yScale.Centered(y[index]);
                    xSquares.Add(dx * dx);
                    ySquares.Add(dy * dy);
                    covariation.Add(dx * dy);
                }
                return new(xScale, yScale, xSquares.Value, ySquares.Value, covariation.Value);
            }
        }
    }
}
