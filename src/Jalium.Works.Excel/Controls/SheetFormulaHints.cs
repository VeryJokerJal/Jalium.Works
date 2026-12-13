using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed partial class SheetTools
    {
        public FormulaHintView FormulaHint { get; } = new();
    }

    private sealed class FormulaHintView : Bindable
    {
        private WorksheetFormulaHint? _hint;
        private ExcelCustomFunctionHint? _custom;
        public Visibility Visibility => UiState.Visible(_hint is not null || _custom is not null);
        public string Signature => _hint?.Signature ?? _custom?.Signature ?? "";
        public string Argument => _custom is { } host
            ? host.IsExtraArgument ? "参数过多" : host.Parameter is { } type
                ? $"参数 {host.ArgumentIndex + 1} · {ParameterLabel(type.ToString().ToLowerInvariant())}" : "无需参数"
            : _hint switch
        {
            null => "",
            { IsExtraArgument: true } => "参数过多",
            { Parameter: null } when _hint.Function.Signature.EndsWith("()", StringComparison.Ordinal) => "无需参数",
            { Parameter: null } => $"参数 {_hint.ArgumentIndex + 1}",
            _ => $"参数 {_hint.ArgumentIndex + 1} · {ParameterLabel(_hint.Parameter)}" + (_hint.IsOptional ? "（可选）" : "")
        };

        public string Detail => _custom is { } host
            ? host.IsGranted ? host.Description ?? "在公式计算面板中选择「运行函数」" : "宿主未授权此函数"
            : _hint switch
        {
            null => "",
            { IsExtraArgument: true } => "检查右括号和参数分隔符",
            { Function.Support: WorkbookFunctionSupport.ServiceUnavailable } => "外部服务未连接，保留原式",
            { Function.Support: WorkbookFunctionSupport.PreserveOnly } => "保留原式，暂不计算",
            { Parameter: "start_num" } => "从 1 开始计数",
            { Parameter: "num_bytes" } => "按简体中文双字节编码计算",
            { Parameter: "value_if_na" } => "仅替换 #N/A，其他错误照常显示",
            { Parameter: "format_text" } => "用双引号包围格式代码",
            { Parameter: "instance_num" } when _hint.Function.Name == "SUBSTITUTE" => "省略时替换全部匹配项",
            { Parameter: "find_text" } when _hint.Function.Name is "SEARCH" or "SEARCHB" => "支持 ? 和 * 通配符，用 ~ 转义",
            { Parameter: "return_mode" } when _hint.Function.Name == "REGEXEXTRACT" => "0 首个匹配 · 1 全部匹配 · 2 捕获组",
            { Parameter: "case_sensitivity" } => "0 区分大小写 · 1 忽略大小写",
            { Function.Support: WorkbookFunctionSupport.Subset } => "本机支持部分用法",
            _ => ""
        };

        public string Description => $"{Signature} · {Argument}" + (Detail.Length == 0 ? "" : " · " + Detail);

        internal void Update(WorksheetFormulaHint? hint, ExcelCustomFunctionHint? custom = null)
        {
            if (_hint == hint && _custom == custom) return;
            _hint = hint;
            _custom = custom;
            Notify(nameof(Signature));
            Notify(nameof(Argument));
            Notify(nameof(Detail));
            Notify(nameof(Description));
            Notify(nameof(Visibility));
        }

        private static string ParameterLabel(string name) => name switch
        {
            "text" => "文本", "text1" => "文本 1", "text2" => "文本 2", "scalar" => "单个值", "boolean" => "逻辑值",
            "old_text" => "原文本", "new_text" => "新文本", "find_text" => "查找内容", "within_text" => "查找范围",
            "num_chars" => "字符数", "num_bytes" => "字节数", "start_num" => "起始位置", "instance_num" => "第几次出现",
            "number_times" => "重复次数", "value" => "值", "number" => "数值", "format_text" => "格式代码",
            "decimal_separator" => "小数分隔符", "group_separator" => "分组分隔符",
            "pattern" => "正则表达式", "replacement" => "替换内容", "occurrence" => "替换次序",
            "case_sensitivity" => "大小写", "return_mode" => "返回模式", "delimiter" => "分隔符",
            "col_delimiter" => "列分隔符", "row_delimiter" => "行分隔符", "ignore_empty" => "忽略空项",
            "logical_test" => "判断条件", "value_if_true" => "成立时的值", "value_if_false" => "不成立时的值",
            "value_if_na" => "未找到时的值", "value_if_error" => "出错时的值",
            "array" => "数组", "range" => "区域", "criteria" => "条件", "lookup_value" => "查找值",
            "lookup_array" => "查找数组", "return_array" => "返回数组", "if_not_found" => "未找到时的值",
            _ => name
        };
    }

    private void UpdateFormulaHint()
    {
        if (_formulaReadOnly || HasComposition || _cellDraft is not { Buffer: var buffer } draft ||
            !buffer.Text.StartsWith('=') || buffer.CaretIndex < 0 || buffer.CaretIndex > buffer.Text.Length)
        {
            _tools.FormulaHint.Update(null);
            return;
        }
        var hint = WorkbookCalculation.GetFormulaHint(buffer.Text, buffer.CaretIndex, FormulaLocale, _workbook, draft.Target.Sheet);
        _tools.FormulaHint.Update(hint, hint is null ? _customFunctions?.GetFormulaHint(
            buffer.Text, buffer.CaretIndex, FormulaLocale, _workbook, draft.Target.Sheet) : null);
    }
}
