using System.Collections.Immutable;
using System.Numerics;
using static Jalium.Works.Engine.StatisticalInference;

namespace Jalium.Works.Excel;

public static partial class ExcelAnalysisTools
{
    private static double[][] Dense(ExcelAnalysisData data)
    {
        var columns = new double[data.Series.Length][];
        for (int j = 0; j < columns.Length; j++)
        {
            var series = data.Series[j];
            columns[j] = new double[series.Values.Length];
            for (int i = 0; i < series.Values.Length; i++)
                columns[j][i] = series.Values[i] ??
                    throw new ArgumentException($"「{series.Label}」的{data.ObservationLabel(i)}为空，请补全数据。");
        }
        return columns;
    }

    private static ExcelAnalysisOutput Smooth(ExcelAnalysisData data, CancellationToken token, bool exponential)
    {
        var columns = Dense(data);
        int n = data.Observations.Length, window = data.Options.Interval;
        double alpha = data.Options.SmoothingFactor;
        if (exponential && !(alpha > 0 && alpha <= 1))
            throw new ArgumentException("平滑系数需大于 0 且不超过 1。");
        if (!exponential && (window < 1 || window > n))
            throw new ArgumentException("移动窗口应为正整数，且不能超过观测数。");
        var rows = ImmutableArray.CreateBuilder<ExcelAnalysisRow>(n);
        var sums = new Total[columns.Length];
        var last = new double[columns.Length];
        for (int i = 0; i < n; i++)
        {
            token.ThrowIfCancellationRequested();
            var values = ImmutableArray.CreateBuilder<double?>(columns.Length);
            for (int j = 0; j < columns.Length; j++)
            {
                double x = columns[j][i];
                if (exponential)
                {
                    last[j] = i == 0 ? x : alpha * x + (1 - alpha) * last[j];
                    values.Add(last[j]);
                }
                else
                {
                    if (i >= window) sums[j].Add(-columns[j][i - window]);
                    sums[j].Add(x);
                    values.Add(i + 1 < window ? null : sums[j].Value / window);
                }
            }
            rows.Add(new(data.ObservationLabel(i), values.MoveToImmutable()));
        }
        return new($"{data.Series.Length} 组序列，每组 {n} 条观测。", exponential
                ? $"本期权重 = {alpha:G} · 初值为首项" : $"尾随窗口 = {window} · 窗口不足时留空",
            [new("series", exponential ? "指数平滑值" : "尾随平均值", [.. data.Series.Select(s => s.Label)], rows.MoveToImmutable())]);
    }

    private static ExcelAnalysisOutput Bin(ExcelAnalysisData data, CancellationToken token)
    {
        int count = data.Options.Bins;
        if (count is < 1 or > 256) throw new ArgumentException("分箱数应为 1 至 256 的整数。");
        var sections = ImmutableArray.CreateBuilder<ExcelAnalysisSection>();
        foreach (var series in data.Series)
        {
            token.ThrowIfCancellationRequested();
            var values = Numbers(series);
            if (values.Length == 0) throw new ArgumentException($"「{series.Label}」中没有数字。");
            Array.Sort(values);
            double min = values[0], max = values[^1];
            int bins = min == max ? 1 : count;
            int cursor = 0;
            var rows = ImmutableArray.CreateBuilder<ExcelAnalysisRow>();
            double low = min;
            for (int i = 1; i <= bins; i++)
            {
                double upper = i == bins ? max : min + (max - min) * ((double)i / bins);
                int start = cursor;
                while (cursor < values.Length && values[cursor] <= upper) cursor++;
                rows.Add(new($"区间 {i}", [low, upper, cursor - start, (double)(cursor - start) / values.Length, (double)cursor / values.Length]));
                low = upper;
            }
            sections.Add(new($"bins-{sections.Count + 1}", series.Label, ["下界", "上界", "频数", "比例", "累计比例"], rows.ToImmutable()));
        }
        return new($"{sections.Count} 组频数分布，常数组合并为一个区间。",
            $"等宽分箱 = {count} · 第一箱含下界，其余左开右闭 · 忽略空白", sections.ToImmutable());
    }

    private static ExcelAnalysisOutput Transform(ExcelAnalysisData data, CancellationToken token, bool inverse)
    {
        int n = data.Observations.Length;
        if (data.Series.Length > 2 || n is < 2 or > 16384 || !BitOperations.IsPow2(n))
            throw new ArgumentException("请选择实部和可选的虚部。序列长度须为 2 至 16,384 之间的 2 的幂。");
        var columns = Dense(data);
        var samples = new Complex[n];
        for (int i = 0, j = 0; i < n; i++)
        {
            samples[j] = new(columns[0][i], columns.Length > 1 ? columns[1][i] : 0);
            int mask = n >> 1;
            while ((j & mask) != 0) { j ^= mask; mask >>= 1; }
            j ^= mask;
        }
        for (int width = 2; width <= n; width <<= 1)
        {
            token.ThrowIfCancellationRequested();
            int half = width / 2;
            for (int j = 0; j < half; j++)
            {
                var twiddle = Complex.FromPolarCoordinates(1, (inverse ? 2 : -2) * Math.PI * j / width);
                for (int i = j; i < n; i += width)
                {
                    var odd = samples[i + half] * twiddle;
                    var even = samples[i];
                    samples[i] = even + odd;
                    samples[i + half] = even - odd;
                }
            }
        }
        var rows = ImmutableArray.CreateBuilder<ExcelAnalysisRow>(n);
        for (int i = 0; i < n; i++)
        {
            var value = inverse ? samples[i] / n : samples[i];
            rows.Add(new(inverse ? $"序号 {i}" : $"频点 {i}",
                [value.Real, value.Imaginary, value.Magnitude, value == Complex.Zero ? null : value.Phase]));
        }
        return new($"已转换 {n} 个采样点，保留复数实部和虚部。", $"基 2 快速傅里叶变换 · N = {n} · " +
            (inverse ? "逆变换，除以 N" : "正变换，未归一化"),
            [new("transform", inverse ? "还原序列" : "双边频谱", ["实部", "虚部", "模", "相位（弧度）"], rows.MoveToImmutable())]);
    }
}
