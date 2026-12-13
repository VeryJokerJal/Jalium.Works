using Jalium.Works.Engine;
using Jalium.Works.Excel;

namespace Jalium.Works.Desktop;

internal sealed partial class DocumentTab
{
    internal static ExcelFunctionSet WorkbookTextFunctions { get; } = new(
    [
        new("WORKS.NARROW", [ExcelFunctionParameter.Text],
            static (args, _) => new(ConvertWidth(args[0].Values[0].Text!, wide: false)), IsPure: true)
            { Description = "全角英文字母和数字转半角，保留标点和空格" },
        new("WORKS.WIDE", [ExcelFunctionParameter.Text],
            static (args, _) => new(ConvertWidth(args[0].Values[0].Text!, wide: true)), IsPure: true)
            { Description = "半角英文字母和数字转全角，保留标点和空格" }
    ], ["WORKS.NARROW", "WORKS.WIDE"]);

    private static FormulaValue ConvertWidth(string text, bool wide) =>
        FormulaValue.String(string.Create(text.Length, (text, wide), static (output, state) =>
        {
            for (int i = 0; i < output.Length; i++)
            {
                char current = state.text[i];
                output[i] = state.wide
                    ? char.IsAsciiLetterOrDigit(current) ? (char)(current + 0xFEE0) : current
                    : current is >= '０' and <= '９' or >= 'Ａ' and <= 'Ｚ' or >= 'ａ' and <= 'ｚ'
                        ? (char)(current - 0xFEE0) : current;
            }
        }));
}
