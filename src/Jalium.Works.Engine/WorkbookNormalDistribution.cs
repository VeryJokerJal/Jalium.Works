namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private sealed partial record Function
    {
        private const double LogSqrtTwoPi = 0.91893853320467274178;
        private const double LogSqrtPi = 0.57236494292470008707;
        private const double LogTwo = 0.69314718055994530942;
        private const int MaximumGammaSteps = 128;

        private bool IsNormalDistributionFunction => Name is "NORM.DIST" or "NORM.S.DIST" or "NORM.INV" or "NORM.S.INV" or
            "NORMDIST" or "NORMSDIST" or "NORMINV" or "NORMSINV";

        private FormulaValue NormalDistribution(Evaluation context)
        {
            bool standard = Name is "NORM.S.DIST" or "NORM.S.INV" or "NORMSDIST" or "NORMSINV";
            bool inverse = Name is "NORM.INV" or "NORM.S.INV" or "NORMINV" or "NORMSINV";
            int count = Name switch
            {
                "NORM.S.INV" or "NORMSINV" or "NORMSDIST" => 1,
                "NORM.S.DIST" => 2,
                "NORM.INV" or "NORMINV" => 3,
                _ => 4
            };
            if (Arguments.Count != count) return FormulaValue.Error("#VALUE!");
            Span<double> input = stackalloc double[4];
            for (int index = 0; index < count; index++)
            {
                var error = ArrayNumber(context, index, 0, out input[index]);
                if (error.Kind == FormulaValueKind.Error) return error;
            }
            double mean = standard ? 0 : input[1];
            double deviation = standard ? 1 : input[2];
            double value = input[0];
            if (deviation <= 0) return FormulaValue.Error("#NUM!");
            if (inverse) return NormalQuantile(context, value, mean, deviation);

            double difference = value - mean;
            double z = double.IsFinite(difference) ? difference / deviation : value / deviation - mean / deviation;
            bool cumulative = Name == "NORMSDIST" || input[count - 1] != 0;
            if (!cumulative) return FormulaValue.Numeric(Math.Exp(-.5 * z * z - LogSqrtTwoPi - Math.Log(deviation)));
            if (!context.ChargeArray(MaximumGammaSteps)) return FormulaValue.Error("#LIMIT!");
            double tail = NormalTail(Math.Abs(z));
            return FormulaValue.Numeric(z < 0 ? tail : 1 - tail);
        }

        private static FormulaValue NormalQuantile(Evaluation context, double probability, double mean, double deviation)
        {
            if (probability is <= 0 or >= 1) return FormulaValue.Error("#NUM!");
            if (probability == .5) return FormulaValue.Numeric(mean);
            bool lowerTail = probability < .5;
            double target = lowerTail ? probability : 1 - probability;
            double logTarget = Math.Log(target);
            double low = 0, high = 40, estimate = Math.Sqrt(-2 * logTarget);
            for (int step = 0; step < 64; step++)
            {
                if (!context.ChargeArray(MaximumGammaSteps)) return FormulaValue.Error("#LIMIT!");
                double tail = NormalTail(estimate);
                if (!double.IsFinite(tail)) return FormulaValue.Error("#NUM!");
                double logDifference = Math.Log(tail) - logTarget;
                if (Math.Abs(logDifference) <= 2e-13 || high - low < 2e-14 * Math.Max(1, estimate))
                    return FormulaValue.Numeric(Math.FusedMultiplyAdd(lowerTail ? -estimate : estimate, deviation, mean));
                if (tail > target) low = estimate;
                else high = estimate;
                double density = Math.Exp(-.5 * estimate * estimate - LogSqrtTwoPi);
                double next = estimate + logDifference * (tail / density);
                estimate = next > low && next < high ? next : low + (high - low) * .5;
            }
            return FormulaValue.Error("#NUM!");
        }

        // The normal survival probability equals half the regularized upper incomplete gamma at shape ½.
        // Use the lower-gamma series near the center and the upper-gamma continued fraction in the tails.
        private static double NormalTail(double z)
        {
            if (z == 0) return .5;
            if (z >= 40) return 0;
            double x = .5 * z * z;
            if (x == 0) return .5;
            double logScale = -x + .5 * Math.Log(x) - LogSqrtPi;
            if (x < 1.5)
            {
                double term = 2, sum = term;
                for (int index = 1; index <= MaximumGammaSteps; index++)
                {
                    term *= x / (index + .5);
                    sum += term;
                    if (term <= sum * 2e-16) return .5 * (1 - Math.Exp(logScale) * sum);
                }
                return double.NaN;
            }

            const double tiny = 1e-300;
            double offset = x + .5, c = 1 / tiny, d = 1 / offset, fraction = d;
            for (int index = 1; index <= MaximumGammaSteps; index++)
            {
                double coefficient = -index * (index - .5);
                offset += 2;
                d = coefficient * d + offset;
                if (Math.Abs(d) < tiny) d = Math.CopySign(tiny, d);
                c = offset + coefficient / c;
                if (Math.Abs(c) < tiny) c = Math.CopySign(tiny, c);
                d = 1 / d;
                double multiplier = c * d;
                fraction *= multiplier;
                if (Math.Abs(multiplier - 1) <= 5e-16) return Math.Exp(logScale + Math.Log(fraction) - LogTwo);
            }
            return double.NaN;
        }
    }
}
