using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    internal override IReadOnlyList<EditorCommand> CreateEditorCommands()
    {
        bool Cells() => CanEdit && _grid is not null && ActiveSheet is { IsChartSheet: false };
        bool Format() => Cells() && ActiveSheet?.Protection is null or { AllowFormatting: true };
        EditorCommand Style(string id, string label, string keywords, string mode) =>
            new(this, "excel." + id, label, keywords, _tools.FormatCommand, mode, Format);
        EditorCommand Freeze(string id, string label, string keywords, string mode) =>
            new(this, "excel." + id, label, keywords, _tools.FreezeCommand, mode, Cells);

        return
        [
            Style("bold", "加粗", "单元格 粗体 bold", "Bold"),
            new(this, "excel.new-sheet", "新建工作表", "添加 插入 new sheet", _tools.AddSheetCommand),
            Freeze("freeze-row", "冻结首行", "锁定 顶行 freeze row", "Row"),
            Freeze("freeze-column", "冻结首列", "锁定 首列 freeze column", "Column"),
            Freeze("freeze-selection", "冻结窗格", "所选单元格 freeze panes", "Selection"),
            Freeze("unfreeze", "取消冻结窗格", "解冻 unfreeze", "Clear"),
            new(this, "excel.merge-center", "合并并居中", "单元格 merge center", _tools.EditMergeCommand, "Center", Format),
            new(this, "excel.unmerge", "取消合并", "单元格 unmerge", _tools.EditMergeCommand, "Unmerge", Format),
            Style("percent", "百分比格式", "数字 百分号 percent", "Percent"),
            Style("currency", "货币格式", "数字 金额 currency", "Currency"),
            Style("date", "日期格式", "数字 date", "Date"),
            Style("general", "常规格式", "数字 general", "General"),
            Style("fill", "淡绿填充", "底色 背景 fill", "Fill"),
            new(this, "excel.function-compatibility", "函数兼容性", "公式 检查 版本 服务 function compatibility", _tools.Audit.Functions.Toggle),
            new(this, "excel.formula-audit", "公式审计", "引用 交集 区域 来源 追踪 从属 求值 formula audit intersection", _tools.Audit.Toggle),
            new(this, "excel.solver", "规划求解", "数据分析 优化 约束 整数 线性 最大化 最小化 solver optimize", _tools.Solver.Toggle),
            new(this, "excel.data-analysis", "数据分析", "分析工具库 描述统计 回归 方差分析 假设检验 移动平均 指数平滑 傅里叶 analysis tools anova regression", _tools.Analysis.Toggle),
            new(this, "excel.calculate-sheet", "重算当前工作表", "公式 calculate sheet", _tools.Calculation.RecalculateSheet),
            new(this, "excel.calculate-book", "重算当前工作簿", "公式 calculate workbook", _tools.Calculation.RecalculateWorkbook)
        ];
    }
}
