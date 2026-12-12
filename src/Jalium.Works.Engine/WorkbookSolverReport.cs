using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public static partial class WorkbookSolver
{
    private sealed partial class Search
    {
        internal WorkbookSolverResult WithReport(WorkbookSolverResult solution)
        {
            CheckTime();
            var report = BuildReport(solution);
            var add = new AddWorksheet(report);
            DocumentEdit edit = _edit is null ? add : new EditBatch([_edit, add]);
            WorkbookDocument next;
            try { next = (WorkbookDocument)edit.ApplyChecked(_book); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException)
            {
                return Finish(WorkbookSolverStatus.InputRejected, "无法生成工作表报告。" + error.Message, discard: true);
            }

            // Adding a sheet can affect formulas (for example a previously missing sheet reference).
            // Never write a static report that disagrees with the resulting workbook.
            var check = Evaluate(_verified!.Inputs, next);
            if (check is not { Violation: 0 } || check.Objective != solution.Objective || !check.Checks.SequenceEqual(solution.Checks))
                return Finish(WorkbookSolverStatus.InputRejected, "添加报告表会改变求解结果。请取消生成报告后重试。", discard: true);
            CheckTime();
            return solution with
            {
                Report = report, Change = edit, Evaluations = _evaluations, Elapsed = _time.Elapsed,
                Message = solution.Message + $" 确认后将添加「{report.Name}」。"
            };
        }

        private Worksheet BuildReport(WorkbookSolverResult solution)
        {
            var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
            var title = new CellStyle(Bold: true, Color: "#FFFFFF", Fill: "#165F49") { PointSize = 15 };
            var heading = new CellStyle(Bold: true, Color: "#165A43", Fill: "#DEEFE6");
            var accent = new CellStyle(Bold: true, Color: "#155B45", Fill: "#ECF7F1");
            var muted = new CellStyle(Color: "#536875", Fill: "#F3F6F8");
            var status = solution.Status switch
            {
                WorkbookSolverStatus.Optimal => "最优解",
                WorkbookSolverStatus.TargetReached => "已达到目标",
                WorkbookSolverStatus.LimitReached => "可行解（已达上限）",
                _ => "可行解（未经最优性证明）"
            };
            string method = solution.Strategy == WorkbookSolverStrategy.LocalSearch ? "局部搜索" :
                _request.Variables.Any(v => v.Domain != WorkbookSolverDomain.Continuous) ? "整数分支定界" : "线性规划";
            int row = 0;
            Line(title, "规划求解报告", "", "", "", "", "");
            Line(muted, "结果", status, "方法", method, "容差", Tolerance);
            Line(muted, "时间上限（秒）", (_options.TimeLimit ?? TimeSpan.FromSeconds(10)).TotalSeconds,
                "分支节点", solution.Nodes, "迭代次数", solution.Pivots);
            row++;
            Line(heading, "目标单元格", "方向", "原值", "方案", "指定值", Minimize ? "下界" : "上界");
            Line(null, Address(_request.Objective), IsTarget ? "指定值" : Minimize ? "最小值" : "最大值",
                Original(solution.InitialObjective), solution.Objective, _request.Target, solution.BestBound);
            row++;
            Line(heading, "可变单元格", "类型", "原值", "方案", "下限", "上限");
            for (int i = 0; i < Count; i++)
            {
                var item = solution.Assignments[i];
                string type = _request.Variables[i].Domain switch
                {
                    WorkbookSolverDomain.Binary => "0 / 1", WorkbookSolverDomain.Integer => "整数", _ => "连续数值"
                };
                Line(null, Address(item.Cell), type, Original(item.Original), item.Value,
                    double.IsFinite(_lower[i]) ? _lower[i] : null, double.IsFinite(_upper[i]) ? _upper[i] : null);
            }
            if (!solution.Checks.IsEmpty)
            {
                row++;
                Line(heading, "约束单元格", "实际值", "关系", "限制值", "限制来源", "超限量");
                foreach (var item in solution.Checks)
                {
                    string relation = item.Constraint.Relation switch
                    {
                        WorkbookSolverRelation.LessOrEqual => "≤", WorkbookSolverRelation.GreaterOrEqual => "≥", _ => "="
                    };
                    Line(null, Address(item.Constraint.Left), item.Left, relation, item.Right,
                        item.Constraint.Right is { } source ? Address(source) : "固定值", item.Violation);
                }
            }
            return Worksheet.Create(WorksheetManagement.UnusedSheetName(_book.Sheets, "求解报告")) with
            {
                TabColor = "#196B50", FrozenPane = new(1, 0), Cells = cells.ToImmutable(),
                RowHeights = ImmutableDictionary<int, double>.Empty.Add(0, 30),
                ColumnWidths = new[] { 31d, 28, 18, 22, 31, 20 }.Select((width, column) => (width, column))
                    .ToImmutableDictionary(item => item.column, item => item.width)
            };

            string Address(WorksheetFormulaCell key) => $"'{Sheet(key).Name.Replace("'", "''")}'!{key.Address}";

            static object? Original(FormulaValue value) => value.Kind switch
            {
                FormulaValueKind.Blank => null, FormulaValueKind.Number => value.Number, _ => value.Display()
            };

            void Line(CellStyle? format, params object?[] values)
            {
                for (int col = 0; col < values.Length; col++)
                {
                    var style = format ?? (col == 3 && values[col] is double ? accent : null);
                    // Captions, addresses and source strings are always literal text, even for a sheet named "=...".
                    cells[new(row, col)] = values[col] switch
                    {
                        double number => WorkbookGoalSeek.CreateInput(number, style),
                        int count => WorkbookGoalSeek.CreateInput(count, style),
                        null => new("", Style: style),
                        _ => new((string)values[col]!, CellValueKind.Text, style)
                    };
                }
                row++;
            }
        }
    }
}
