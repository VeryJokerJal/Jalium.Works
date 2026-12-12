namespace Jalium.Works.Engine;

/// <summary>Numerical kernels shared by worksheet functions and the Excel analysis tools.</summary>
internal static class StatisticalInference
{
    // Center near a sample value before summing. In particular, a long series with a large
    // constant component should retain the variance of its much smaller fluctuations.
    internal readonly record struct Sample(int Count, double Origin, double Offset, double SumSquares)
    {
        internal double Mean => Origin + Offset;
        internal double Variance => SumSquares / (Count - 1);
        internal double Center(double x) => (x - Origin) - Offset;
        internal double Difference(Sample other) => (Origin - other.Origin) + (Offset - other.Offset);

        internal static Sample From(ReadOnlySpan<double> data)
        {
            if (data.IsEmpty) throw new ArgumentException("样本没有可计算的数字。");
            double origin = data[0];
            var sum = new Total();
            foreach (double value in data) sum.Add(value - origin);
            double offset = sum.Value / data.Length;
            var squares = new Total();
            foreach (double value in data)
            {
                double delta = (value - origin) - offset;
                squares.Add(delta * delta);
            }
            if (!double.IsFinite(squares.Value) || !double.IsFinite(origin + offset))
                throw new ArithmeticException("数值跨度超过统计计算精度，请调整数据单位。");
            return new(data.Length, origin, offset, squares.Value);
        }
    }

    internal struct Total
    {
        private double _sum, _error;
        internal readonly double Value => _sum + _error;
        internal void Add(double x)
        {
            double next = _sum + x;
            _error += Math.Abs(_sum) >= Math.Abs(x) ? _sum - next + x : x - next + _sum;
            _sum = next;
        }
    }

    internal readonly record struct MeanTest(double Difference, double StandardError, double Degrees, double Statistic, double TwoTail);

    internal static MeanTest CompareMeans(double[] a, double[] b, int type, double hypothesized)
    {
        if (a.Length < 2 || b.Length < 2 || type == 1 && a.Length != b.Length)
            throw new ArgumentException("每组至少需要两个有效观测，配对检验的两组数据必须对齐。");
        double difference, variance, degrees;
        if (type == 1)
        {
            var deltas = new double[a.Length];
            for (int i = 0; i < a.Length; i++) deltas[i] = a[i] - b[i];
            var sample = Sample.From(deltas);
            difference = sample.Mean;
            variance = sample.Variance / a.Length;
            degrees = a.Length - 1;
        }
        else
        {
            var x = Sample.From(a);
            var y = Sample.From(b);
            difference = x.Difference(y);
            if (type == 2)
            {
                degrees = x.Count + y.Count - 2;
                variance = (x.SumSquares + y.SumSquares) / degrees * (1d / x.Count + 1d / y.Count);
            }
            else
            {
                double first = x.Variance / a.Length, second = y.Variance / b.Length;
                variance = first + second;
                double u = first / variance, v = second / variance;
                degrees = 1 / (u * u / (a.Length - 1) + v * v / (b.Length - 1));
            }
        }
        if (variance == 0) throw new DivideByZeroException("标准误为零，无法进行 t 检验。");
        double error = Math.Sqrt(variance);
        double t = (difference - hypothesized) / error;
        if (!double.IsFinite(t) || !double.IsFinite(error) || !double.IsFinite(degrees))
            throw new ArithmeticException("t 检验结果超过计算范围。");
        return new(difference, error, degrees, t, StudentTwoTail(t, degrees));
    }

    internal static double CompareVariances(Sample a, Sample b)
    {
        if (a.Count < 2 || b.Count < 2 || a.Variance == 0 || b.Variance == 0)
            throw new DivideByZeroException("F 检验要求两组各有至少两个观测，且样本方差均大于零。");
        double ratio = a.Variance / b.Variance;
        return Math.Min(1, 2 * Math.Min(FProbability(ratio, a.Count - 1, b.Count - 1, true),
            FProbability(ratio, a.Count - 1, b.Count - 1, false)));
    }

    // The log of the odds retains very small tails even if x or 1-x would round to 1.
    internal static double StudentTwoTail(double t, double degrees) => t == 0 ? 1 :
        BetaCdf(degrees * .5, .5, Math.Log(degrees) - 2 * Math.Log(Math.Abs(t)));

    internal static double StudentDensity(double t, double degrees) => Math.Exp(
        -.5 * Math.Log(degrees) - LogBeta(.5, degrees * .5) -
        .5 * (degrees + 1) * Softplus(2 * Math.Log(Math.Abs(t)) - Math.Log(degrees)));

    internal static double FProbability(double value, double numerator, double denominator, bool upper)
    {
        if (value == 0) return upper ? 1 : 0;
        double odds = Math.Log(value) + Math.Log(numerator / denominator);
        return upper ? BetaCdf(denominator * .5, numerator * .5, -odds) :
            BetaCdf(numerator * .5, denominator * .5, odds);
    }

    internal static double FDensity(double value, double numerator, double denominator)
    {
        if (value == 0) return numerator > 2 ? 0 : numerator == 2 ? 1 : double.PositiveInfinity;
        double odds = Math.Log(value) + Math.Log(numerator / denominator);
        return Math.Exp(-numerator * .5 * Softplus(-odds) - denominator * .5 * Softplus(odds)
            - Math.Log(value) - LogBeta(numerator * .5, denominator * .5));
    }

    internal static double StudentCritical(double twoTail, double degrees) => twoTail == 1 ? 0 :
        InvertTail(twoTail, x => StudentTwoTail(x, degrees));

    internal static double FCritical(double probability, double numerator, double denominator, bool upper = true)
    {
        // F(a,b) and 1/F(b,a) are identically distributed. Invert the smaller tail directly.
        if (probability == (upper ? 1 : 0)) return 0;
        if (probability > .5) { probability = 1 - probability; upper = !upper; }
        return upper ? InvertTail(probability, x => FProbability(x, numerator, denominator, true)) :
            1 / InvertTail(probability, x => FProbability(x, denominator, numerator, true));
    }

    private static double InvertTail(double p, Func<double, double> survival)
    {
        if (!(p > 0 && p < 1)) throw new ArithmeticException("尾概率超出有效范围。");
        double low = -745, high = Math.Log(double.MaxValue);
        for (int i = 0; i < 72; i++)
        {
            double mid = (low + high) * .5;
            if (mid == low || mid == high) break;
            double value = survival(Math.Exp(mid));
            if (value > p) low = mid;
            else high = mid;
        }
        double result = Math.Exp((low + high) * .5);
        if (!double.IsFinite(result) || Math.Abs(survival(result) - p) > Math.Max(1e-10 * p, 4 * double.Epsilon))
            throw new ArithmeticException("分布逆函数未在精度范围内收敛。");
        return result;
    }

    private static double LogOnePlus(double x) => x < 1e-4 ?
        x * (1 - x * (.5 - x * (1d / 3 - x * .25))) : Math.Log(1 + x);

    private static double Softplus(double x) => Math.Max(0, x) + LogOnePlus(Math.Exp(-Math.Abs(x)));

    private static double LogBeta(double a, double b)
    {
        // Shift both parameters into the Stirling range and combine the log-gamma terms
        // analytically before subtracting, so a large degree count does not erase a small one.
        double shift = 0;
        while (a < 12) { shift += LogOnePlus(b / a); a++; }
        while (b < 12) { shift += LogOnePlus(a / b); b++; }
        return shift + .91893853320467274 - .5 * Math.Log(a + b)
            - (a - .5) * LogOnePlus(b / a) - (b - .5) * LogOnePlus(a / b)
            + Correction(a) + Correction(b) - Correction(a + b);

        static double Correction(double z)
        {
            double t = 1 / (z * z);
            return (1d / 12 - t * (1d / 360 - t * (1d / 1260 - t * (1d / 1680 - t / 1188)))) / z;
        }
    }

    // Regularized incomplete beta using the continued fraction in DLMF §8.17.
    private static double BetaCdf(double a, double b, double logOdds)
    {
        bool complement = logOdds > Math.Log((a + 1) / (b + 1));
        if (complement) { (a, b) = (b, a); logOdds = -logOdds; }
        double logX = -Softplus(-logOdds), logY = -Softplus(logOdds);
        double x = Math.Exp(logX), sum = a + b;
        double front = Math.Exp(a * logX + b * logY - LogBeta(a, b) - Math.Log(a));
        if (front == 0) return complement ? 1 : 0;
        double c = 1, d = 1 / Safe(1 - sum * x / (a + 1)), value = d;
        for (int m = 1; m <= 1024; m++)
        {
            double middle = a + 2 * m;
            Update(m * (b - m) * x / ((middle - 1) * middle));
            double change = Update(-(a + m) * (sum + m) * x / (middle * (middle + 1)));
            if (Math.Abs(change - 1) <= 1e-15)
            {
                double p = front * value;
                if (!(p >= 0 && p <= 1 + 1e-9)) break;
                return Math.Clamp(complement ? 1 - p : p, 0, 1);
            }
        }
        throw new ArithmeticException("分布概率未在迭代上限内收敛。");

        double Update(double coefficient)
        {
            d = 1 / Safe(1 + coefficient * d);
            c = Safe(1 + coefficient / c);
            double change = c * d;
            value *= change;
            return change;
        }
        static double Safe(double number) => Math.Abs(number) < 1e-300 ? Math.CopySign(1e-300, number) : number;
    }
}
