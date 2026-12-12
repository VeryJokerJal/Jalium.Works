using System.Collections.Immutable;
using static Jalium.Works.Engine.StatisticalInference;

namespace Jalium.Works.Excel;

public static partial class ExcelAnalysisTools
{
    private static ExcelAnalysisOutput Fit(ExcelAnalysisData data, CancellationToken token)
    {
        double alpha = Significance(data);
        int p = data.Series.Length - 1;
        int[] complete = Complete(data);
        int n = complete.Length, df = n - p - 1;
        if (p < 1 || df <= 0)
            throw new ArgumentException("首组为因变量，后续至少一组自变量。完整观测数必须大于变量总数。");
        var values = Aligned(data, complete);
        var samples = values.Select(c => Sample.From(c)).ToArray();
        var y = samples[0];
        if (y.SumSquares == 0) throw new ArgumentException("因变量没有变化，无法估计回归模型。");

        // Center before scaling to remove the intercept from the solve. Householder QR avoids
        // squaring the condition number as happens when forming the normal equations.
        var x = new double[p][];
        var scale = new double[p];
        for (int j = 0; j < p; j++)
        {
            var sample = samples[j + 1];
            if (sample.SumSquares == 0) throw new ArgumentException($"「{data.Series[j + 1].Label}」为常数，请移除这一组。");
            scale[j] = Math.Sqrt(sample.SumSquares);
            x[j] = new double[n];
            for (int i = 0; i < n; i++) x[j][i] = sample.Center(values[j + 1][i]) / scale[j];
        }
        var rhs = Array.ConvertAll(values[0], y.Center);
        for (int j = 0; j < p; j++)
        {
            token.ThrowIfCancellationRequested();
            var vector = x[j];
            var sum = new Total();
            for (int i = j; i < n; i++) sum.Add(vector[i] * vector[i]);
            double diagonal = -Math.CopySign(Math.Sqrt(sum.Value), vector[j]);
            if (Math.Abs(diagonal) <= 2.22e-16 * n)
                throw new ArgumentException($"「{data.Series[j + 1].Label}」与前面的自变量线性相关，无法唯一估计系数。");
            vector[j] -= diagonal;
            double divisor = -diagonal * vector[j];
            for (int k = j + 1; k <= p; k++)
            {
                var target = k == p ? rhs : x[k];
                var dot = new Total();
                for (int i = j; i < n; i++) dot.Add(vector[i] * target[i]);
                double factor = dot.Value / divisor;
                for (int i = j; i < n; i++) target[i] -= factor * vector[i];
            }
            vector[j] = diagonal;
        }

        // Back substitute R, and reuse the same triangular factor for coefficient uncertainties.
        var beta = new double[p];
        var inv = new double[p, p];
        for (int j = p - 1; j >= 0; j--)
        {
            double value = rhs[j];
            for (int k = j + 1; k < p; k++) value -= x[k][j] * beta[k];
            beta[j] = value / x[j][j];
            for (int c = j; c < p; c++)
            {
                double item = j == c ? 1 : 0;
                for (int k = j + 1; k <= c; k++) item -= x[k][j] * inv[k, c];
                inv[j, c] = item / x[j][j];
            }
        }
        var intercept = new Total();
        intercept.Add(y.Mean);
        var interceptVariance = new Total();
        interceptVariance.Add(1d / n);
        for (int j = 0; j < p; j++)
        {
            intercept.Add(-samples[j + 1].Mean * (beta[j] / scale[j]));
            var dot = new Total();
            for (int k = 0; k <= j; k++) dot.Add(samples[k + 1].Mean / scale[k] * inv[k, j]);
            interceptVariance.Add(dot.Value * dot.Value);
        }

        var residuals = ImmutableArray.CreateBuilder<ExcelAnalysisRow>();
        var errors = new Total();
        for (int i = 0; i < n; i++)
        {
            token.ThrowIfCancellationRequested();
            var centered = new Total();
            for (int j = 0; j < p; j++) centered.Add(samples[j + 1].Center(values[j + 1][i]) / scale[j] * beta[j]);
            double residual = y.Center(values[0][i]) - centered.Value;
            errors.Add(residual * residual);
            if (data.Options.IncludeResiduals)
                residuals.Add(new(data.ObservationLabel(complete[i]), [values[0][i], y.Mean + centered.Value, residual]));
        }
        double sse = errors.Value <= 1e-28 * y.SumSquares ? 0 : errors.Value;
        double mse = sse / df, sd = Math.Sqrt(mse);
        double r2 = Math.Clamp(1 - sse / y.SumSquares, 0, 1);
        double adjusted = 1 - (1 - r2) * (n - 1) / df;
        double critical = StudentCritical(alpha, df);
        var coefficients = ImmutableArray.CreateBuilder<ExcelAnalysisRow>();
        Term("截距", intercept.Value, sd * Math.Sqrt(interceptVariance.Value));
        for (int j = 0; j < p; j++)
        {
            var norm = new Total();
            for (int c = j; c < p; c++) norm.Add(inv[j, c] * inv[j, c]);
            Term(data.Series[j + 1].Label, beta[j] / scale[j], sd * Math.Sqrt(norm.Value) / scale[j]);
        }

        var sections = ImmutableArray.CreateBuilder<ExcelAnalysisSection>();
        sections.Add(new("fit", "拟合优度", ["观测数", "复相关 R", "R²", "调整 R²", "标准误", "排除数"],
            [new(data.Series[0].Label, [n, Math.Sqrt(r2), r2, adjusted, sd, data.Observations.Length - n])]));
        sections.Add(new("coefficients", "回归系数与双侧置信区间", ["系数", "标准误", "t 统计量", "双尾 p", "下限", "上限"], coefficients.ToImmutable()));
        sections.Add(new("anova", "回归方差分析", [.. AnovaColumns],
            [Factor("回归", Math.Max(0, y.SumSquares - sse), p, mse, df, alpha), ErrorRow(sse, df), TotalRow(y.SumSquares, n - 1)]));
        if (data.Options.IncludeResiduals)
            sections.Add(new("residuals", "逐项残差", ["观测值", "预测值", "残差"], residuals.ToImmutable()));
        return new($"R² = {r2:G6}，调整 R² = {adjusted:G6}，{n} 条完整观测。" + (sd == 0 ? "零残差，检验统计量留空。" : ""),
            $"最小二乘 · Y = {data.Series[0].Label} · 含截距 · α = {alpha:G} · {(data.Options.IncludeResiduals ? "列出残差" : "省略残差")}",
            sections.ToImmutable());

        void Term(string label, double coefficient, double se)
        {
            double? t = se > 0 ? coefficient / se : null;
            coefficients.Add(new(label, [coefficient, se, t, t.HasValue ? StudentTwoTail(t.Value, df) : null,
                coefficient - critical * se, coefficient + critical * se]));
        }
    }
}
