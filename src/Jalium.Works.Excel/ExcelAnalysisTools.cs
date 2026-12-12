using System.Collections.Immutable;
using static Jalium.Works.Engine.StatisticalInference;
using Params = Jalium.Works.Excel.ExcelAnalysisParameters;

namespace Jalium.Works.Excel;

public static partial class ExcelAnalysisTools
{
    public static ExcelAnalysisTool DescriptiveStatistics { get; } = new("descriptive", "描述统计",
        "比较各组的中心、离散程度、分布形态与均值置信区间。", Describe, Params.Alpha);
    public static ExcelAnalysisTool Regression { get; } = new("regression", "线性回归",
        "首组为因变量 Y，其余各组为自变量 X。按观测对齐，含截距。", Fit, Params.Alpha | Params.Residuals);
    public static ExcelAnalysisTool OneWayAnova { get; } = new("anova-one", "单因素方差分析",
        "比较两个或更多独立样本的均值，允许每组的样本量不同。", OneWay, Params.Alpha);
    public static ExcelAnalysisTool TwoWayAnova { get; } = new("anova-two", "双因素方差分析",
        "每组是一个因素水平。另一因素按连续观测分块，每块一条表示无重复。", TwoWay, Params.Alpha | Params.RowsPerSample);
    public static ExcelAnalysisTool PairedTTest { get; } = new("t-paired", "t 检验 · 配对样本",
        "比较两组一一对应的观测。任一侧为空时，整对排除。", (d, _) => TestMeans(d, 1), Params.Alpha | Params.Difference);
    public static ExcelAnalysisTool PooledTTest { get; } = new("t-pooled", "t 检验 · 等方差双样本",
        "比较两个独立样本的均值，假定总体方差相等。", (d, _) => TestMeans(d, 2), Params.Alpha | Params.Difference);
    public static ExcelAnalysisTool WelchTTest { get; } = new("t-welch", "t 检验 · 异方差双样本",
        "比较两个独立样本的均值，保留 Welch 检验的小数自由度。", (d, _) => TestMeans(d, 3), Params.Alpha | Params.Difference);
    public static ExcelAnalysisTool VarianceFTest { get; } = new("f-test", "F 检验 · 双样本方差",
        "比较两个独立样本的方差，报告双尾概率和临界值。", TestVariances, Params.Alpha);
    public static ExcelAnalysisTool Correlation { get; } = new("correlation", "相关系数",
        "对齐完整观测，计算 Pearson 线性相关矩阵。", (d, t) => Matrix(d, t, true));
    public static ExcelAnalysisTool Covariance { get; } = new("covariance", "协方差",
        "对齐完整观测，计算总体协方差矩阵。", (d, t) => Matrix(d, t, false));
    public static ExcelAnalysisTool Histogram { get; } = new("histogram", "直方图频数表",
        "将每组数值按等宽区间分箱，列出频数与累计比例。", Bin, Params.Bins);
    public static ExcelAnalysisTool MovingAverage { get; } = new("moving-average", "移动平均",
        "按原始顺序计算尾随平均值。窗口内包含本期，不允许缺失。", (d, t) => Smooth(d, t, false), Params.Interval);
    public static ExcelAnalysisTool ExponentialSmoothing { get; } = new("exponential", "指数平滑",
        "用首项初始化。平滑系数越大，近期观测的权重越高。", (d, t) => Smooth(d, t, true), Params.Smoothing);
    public static ExcelAnalysisTool Fourier { get; } = new("fft", "傅里叶分析",
        "首组为实部，第二组可选作虚部。观测数需是 2 的幂，最多 16,384 项。", (d, t) => Transform(d, t, false));
    public static ExcelAnalysisTool InverseFourier { get; } = new("ifft", "逆傅里叶分析",
        "选取频谱的实部与可选虚部。逆变换结果已除以观测数。", (d, t) => Transform(d, t, true));

    public static ImmutableArray<ExcelAnalysisTool> Default { get; } =
    [
        DescriptiveStatistics, Regression, OneWayAnova, TwoWayAnova, PairedTTest, PooledTTest, WelchTTest, VarianceFTest,
        Correlation, Covariance, Histogram, MovingAverage, ExponentialSmoothing, Fourier, InverseFourier
    ];

    private static double Significance(ExcelAnalysisData data) => data.Options.Alpha is > 0 and < 1
        ? data.Options.Alpha : throw new ArgumentException("显著性水平 α 必须介于 0 和 1 之间。");

    private static double[] Numbers(ExcelAnalysisSeries series) => [.. series.Values.OfType<double>()];
    private static int[] Complete(ExcelAnalysisData data) =>
        [.. Enumerable.Range(0, data.Observations.Length).Where(i => data.Series.All(s => s.Values[i].HasValue))];

    private static double[][] Aligned(ExcelAnalysisData data, int[] indices) =>
        [.. data.Series.Select(s => indices.Select(i => s.Values[i]!.Value).ToArray())];

    private static string Decision(double p, double alpha) => p <= alpha ? "拒绝原假设" : "未拒绝原假设";

    private static ExcelAnalysisSection Groups(ExcelAnalysisData data, Sample[] samples) =>
        new("groups", "样本概览", ["观测数", "合计", "均值", "样本方差"],
            [.. samples.Select((s, i) => new ExcelAnalysisRow(data.Series[i].Label,
                [s.Count, s.Count * s.Mean, s.Mean, s.Count > 1 ? s.Variance : null]))]);

    private static ExcelAnalysisOutput Describe(ExcelAnalysisData data, CancellationToken token)
    {
        double alpha = Significance(data);
        var rows = ImmutableArray.CreateBuilder<ExcelAnalysisRow>();
        var shape = ImmutableArray.CreateBuilder<ExcelAnalysisRow>();
        var intervals = ImmutableArray.CreateBuilder<ExcelAnalysisRow>();
        int count = 0;
        foreach (var series in data.Series)
        {
            token.ThrowIfCancellationRequested();
            var values = Numbers(series);
            var sample = Sample.From(values);
            int n = sample.Count;
            count += n;
            Array.Sort(values);
            double median = n % 2 == 1 ? values[n / 2] : values[n / 2 - 1] * .5 + values[n / 2] * .5;
            double? sd = n > 1 ? Math.Sqrt(sample.Variance) : null;
            rows.Add(new(series.Label, [n, sample.Mean, median, sd, values[0], values[^1], sample.Mean * n]));
            double? error = sd / Math.Sqrt(n);
            double? radius = n > 1 ? StudentCritical(alpha, n - 1) * error : null;
            intervals.Add(new(series.Label, [sample.Mean, error, radius, sample.Mean - radius, sample.Mean + radius]));
            var third = new Total();
            var fourth = new Total();
            if (sd is > 0)
                foreach (double x in values)
                {
                    double z = sample.Center(x) / sd.Value;
                    third.Add(z * z * z);
                    fourth.Add(z * z * z * z);
                }
            double? skew = n > 2 && sd is > 0 ? third.Value * n / (n - 1) / (n - 2) : null;
            double? kurtosis = n > 3 && sd is > 0 ?
                (fourth.Value * n / (n - 1) * (n + 1) - 3d * (n - 1) * (n - 1)) / (n - 2) / (n - 3) : null;
            var mode = values.GroupBy(x => x).OrderByDescending(g => g.Count()).First();
            shape.Add(new(series.Label, [n > 1 ? sample.Variance : null, values[^1] - values[0],
                mode.Count() > 1 ? mode.Key : null, skew, kurtosis, series.Values.Length - n]));
        }
        return new($"{data.Series.Length} 组数据，共 {count} 个有效数值。空白结果表示指标无定义。",
            $"各组独立忽略空白 · 双侧均值区间 α = {alpha:G} · 多众数取最小值",
            [new("summary", "描述统计", ["观测数", "均值", "中位数", "标准差", "最小值", "最大值", "合计"], rows.ToImmutable()),
             new("shape", "分布形态", ["样本方差", "极差", "众数", "偏度", "超额峰度", "缺失数"], shape.ToImmutable()),
             new("confidence", "均值置信区间", ["均值", "标准误", "半宽", "下限", "上限"], intervals.ToImmutable())]);
    }

    private static ExcelAnalysisOutput Matrix(ExcelAnalysisData data, CancellationToken token, bool correlation)
    {
        var indices = Complete(data);
        if (indices.Length < 2 || data.Series.Length < 2)
            throw new ArgumentException("至少选择两组数据，且需保留两条完整观测。");
        var columns = Aligned(data, indices);
        var samples = columns.Select(c => Sample.From(c)).ToArray();
        var rows = ImmutableArray.CreateBuilder<ExcelAnalysisRow>();
        for (int j = 0; j < columns.Length; j++)
        {
            var values = ImmutableArray.CreateBuilder<double?>();
            for (int k = 0; k < columns.Length; k++)
            {
                token.ThrowIfCancellationRequested();
                var x = samples[j];
                var y = samples[k];
                if (correlation && (x.SumSquares == 0 || y.SumSquares == 0))
                {
                    values.Add(null);
                    continue;
                }
                var sum = new Total();
                for (int i = 0; i < indices.Length; i++) sum.Add(x.Center(columns[j][i]) * y.Center(columns[k][i]));
                values.Add(correlation ? Math.Clamp(sum.Value / Math.Sqrt(x.SumSquares) / Math.Sqrt(y.SumSquares), -1, 1)
                    : sum.Value / indices.Length);
            }
            rows.Add(new(data.Series[j].Label, values.ToImmutable()));
        }
        return new($"使用 {indices.Length} 条完整观测，排除 {data.Observations.Length - indices.Length} 条缺失观测。",
            correlation ? "Pearson 相关 · 常数组的相关系数留空" : "总体协方差 · 除以完整观测数 N",
            [new("matrix", correlation ? "相关系数矩阵" : "协方差矩阵", [.. data.Series.Select(s => s.Label)], rows.ToImmutable())]);
    }

    private static ExcelAnalysisOutput TestMeans(ExcelAnalysisData data, int type)
    {
        double alpha = Significance(data);
        double nullValue = data.Options.Difference;
        if (data.Series.Length != 2 || !double.IsFinite(nullValue))
            throw new ArgumentException("请选择两组数据并输入有效的假设均值差。");
        var columns = type == 1 ? Aligned(data, Complete(data)) : data.Series.Select(Numbers).ToArray();
        var test = CompareMeans(columns[0], columns[1], type, nullValue);
        double critical = StudentCritical(alpha, test.Degrees);
        double radius = test.StandardError * critical;
        return new($"t = {test.Statistic:G6}，双尾 p = {test.TwoTail:G6}，{Decision(test.TwoTail, alpha)}。",
            $"第一组减第二组 · 假设差 = {nullValue:G} · α = {alpha:G} · {(type == 1 ? "成对排除缺失" : "各组独立忽略空白")}",
            [new("test", "双侧均值检验", ["t 统计量", "自由度", "双尾 p", "临界值 ±", "单尾 p（绝对值）"],
                [new("均值差", [test.Statistic, test.Degrees, test.TwoTail, critical, test.TwoTail * .5])]),
             new("confidence", "均值差置信区间", ["实测差", "标准误", "下限", "上限"],
                [new("第一组 − 第二组", [test.Difference, test.StandardError, test.Difference - radius, test.Difference + radius])]),
             Groups(data, [Sample.From(columns[0]), Sample.From(columns[1])])]);
    }

    private static ExcelAnalysisOutput TestVariances(ExcelAnalysisData data, CancellationToken token)
    {
        double alpha = Significance(data);
        if (data.Series.Length != 2) throw new ArgumentException("方差比检验需要两组数据。");
        var x = Sample.From(Numbers(data.Series[0]));
        var y = Sample.From(Numbers(data.Series[1]));
        double p = CompareVariances(x, y);
        double f = x.Variance / y.Variance;
        int a = x.Count - 1, b = y.Count - 1;
        return new($"F = {f:G6}，双尾 p = {p:G6}，{Decision(p, alpha)}。",
            $"第一组方差除以第二组方差 · α = {alpha:G} · 各组独立忽略空白",
            [new("test", "双侧方差检验", ["F 统计量", "分子自由度", "分母自由度", "双尾 p", "临界下限", "临界上限"],
                [new("方差比", [f, a, b, p, FCritical(alpha * .5, a, b, false), FCritical(alpha * .5, a, b)])]),
             Groups(data, [x, y])]);
    }
}
