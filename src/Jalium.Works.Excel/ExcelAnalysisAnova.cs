using System.Collections.Immutable;
using static Jalium.Works.Engine.StatisticalInference;

namespace Jalium.Works.Excel;

public static partial class ExcelAnalysisTools
{
    private static readonly string[] AnovaColumns = ["平方和", "自由度", "均方", "F 统计量", "右尾 p", "F 临界值"];

    private static ExcelAnalysisRow Factor(string label, double ss, int df, double mse, int errorDf, double alpha)
    {
        double ms = ss / df;
        double? ratio = mse > 0 ? ms / mse : null;
        return new(label, [ss, df, ms, ratio, ratio is double f ? FProbability(f, df, errorDf, true) : null, FCritical(alpha, df, errorDf)]);
    }

    private static ExcelAnalysisRow ErrorRow(double ss, int df) => new("残差", [ss, df, ss / df, null, null, null]);
    private static ExcelAnalysisRow TotalRow(double ss, int df) => new("总计", [ss, df, null, null, null, null]);

    private static ExcelAnalysisOutput OneWay(ExcelAnalysisData data, CancellationToken token)
    {
        double alpha = Significance(data);
        int k = data.Series.Length;
        if (k < 2) throw new ArgumentException("单因素方差分析至少需要两组数据。");
        var groups = data.Series.Select(Numbers).ToArray();
        var samples = groups.Select(v => Sample.From(v)).ToArray();
        var all = Sample.From([.. groups.SelectMany(v => v)]);
        int errorDf = all.Count - k;
        if (errorDf <= 0) throw new ArgumentException("组内自由度不足，请补充观测。");
        var within = new Total();
        var between = new Total();
        foreach (var s in samples)
        {
            token.ThrowIfCancellationRequested();
            double delta = s.Difference(all);
            between.Add(s.Count * delta * delta);
            within.Add(s.SumSquares);
        }
        if (!(within.Value > 0)) throw new ArgumentException("组内方差为零，无法进行 F 检验。");
        var row = Factor("组间", between.Value, k - 1, within.Value / errorDf, errorDf, alpha);
        double p = row.Values[4]!.Value;
        return new($"F = {row.Values[3]:G6}，p = {p:G6}，{Decision(p, alpha)}。",
            $"α = {alpha:G} · {k} 个独立样本 · 各组独立忽略空白",
            [new("anova", "方差分析", [.. AnovaColumns],
                [row, ErrorRow(within.Value, errorDf) with { Label = "组内" }, TotalRow(all.SumSquares, all.Count - 1)]),
             Groups(data, samples)]);
    }

    private static ExcelAnalysisOutput TwoWay(ExcelAnalysisData data, CancellationToken token)
    {
        double alpha = Significance(data);
        int a = data.Series.Length, n = data.Observations.Length, r = data.Options.RowsPerSample;
        if (a < 2 || r <= 0 || n % r != 0 || n / r < 2)
            throw new ArgumentException("需要至少两组数据，每组可等分为至少两个样本块。请检查每块观测数。");
        int b = n / r;
        var columns = Dense(data);
        var all = Sample.From([.. columns.SelectMany(c => c)]);
        var samples = columns.Select(c => Sample.From(c)).ToArray();
        var first = new Total();
        var second = new Total();
        var interaction = new Total();
        var error = new Total();
        var means = ImmutableArray.CreateBuilder<ExcelAnalysisRow>();
        foreach (var s in samples)
        {
            double delta = s.Difference(all);
            first.Add(n * delta * delta);
        }
        var block = new double[a * r];
        for (int j = 0; j < b; j++)
        {
            token.ThrowIfCancellationRequested();
            for (int i = 0; i < a; i++) Array.Copy(columns[i], j * r, block, i * r, r);
            var row = Sample.From(block);
            double change = row.Difference(all);
            second.Add(a * r * change * change);
            var values = ImmutableArray.CreateBuilder<double?>(a);
            for (int i = 0; i < a; i++)
            {
                var cell = Sample.From(block.AsSpan(i * r, r));
                double effect = cell.Difference(samples[i]) - change;
                interaction.Add(r * effect * effect);
                error.Add(cell.SumSquares);
                values.Add(cell.Mean);
            }
            means.Add(new($"样本块 {j + 1}", values.MoveToImmutable()));
        }
        int crossDf = (a - 1) * (b - 1);
        int errorDf = r == 1 ? crossDf : a * b * (r - 1);
        double errorSs = r == 1 ? interaction.Value : error.Value;
        double mse = errorSs / errorDf;
        if (!(mse > 0)) throw new ArgumentException("误差均方为零，无法进行 F 检验。");
        var factors = ImmutableArray.CreateBuilder<ExcelAnalysisRow>();
        factors.Add(Factor("组别", first.Value, a - 1, mse, errorDf, alpha));
        factors.Add(Factor("样本块", second.Value, b - 1, mse, errorDf, alpha));
        if (r > 1) factors.Add(Factor("交互作用", interaction.Value, crossDf, mse, errorDf, alpha));
        string summary = string.Join(" · ", factors.Select(f => $"{f.Label} p = {f.Values[4]:G5}"));
        factors.Add(ErrorRow(errorSs, errorDf));
        factors.Add(TotalRow(all.SumSquares, all.Count - 1));
        return new(summary, $"α = {alpha:G} · {a} 组 × {b} 块 · 每块 {r} 条 · {(r == 1 ? "无重复，不单独估计交互作用" : "等重复")}",
            [new("anova", "双因素方差分析", [.. AnovaColumns], factors.ToImmutable()),
             new("means", "分块均值", [.. data.Series.Select(s => s.Label)], means.ToImmutable()),
             Groups(data, samples)]);
    }
}
