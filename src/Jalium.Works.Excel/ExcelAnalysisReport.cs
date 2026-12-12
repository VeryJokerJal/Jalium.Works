using System.Collections.Immutable;
using System.Xml;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

internal static class ExcelAnalysisSheet
{
    internal static Worksheet Create(WorkbookDocument book, long revision, ExcelAnalysisTool tool, string source,
        ExcelAnalysisData data, ExcelAnalysisOutput output, CancellationToken token)
    {
        int width = Validate(output, token);
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        var heights = ImmutableDictionary.CreateBuilder<int, double>();
        var merges = ImmutableArray.CreateBuilder<WorksheetMerge>();
        var title = new CellStyle(Bold: true, Color: "#FFFFFF", Fill: "#115943") { PointSize = 15, VerticalAlignment = CellVerticalAlignment.Center };
        var subtitle = new CellStyle(Bold: true, Color: "#155840", Fill: "#D9EFE5") { VerticalAlignment = CellVerticalAlignment.Center };
        var summary = new CellStyle(Bold: true, Color: "#125C45", Fill: "#EBF7F1") { VerticalAlignment = CellVerticalAlignment.Center };
        var muted = new CellStyle(Color: "#425864", Fill: "#F3F6F8") { VerticalAlignment = CellVerticalAlignment.Center };
        var header = new CellStyle(Bold: true, Color: "#304B51", Fill: "#EEF4F5") { VerticalAlignment = CellVerticalAlignment.Center };
        var alternate = new CellStyle(Fill: "#F7FAF9");
        var decimals = new CellStyle { NumberFormatCode = "0.0#######" };
        var scientific = new CellStyle { NumberFormatCode = "0.00000E+00" };
        var stripedDecimals = decimals with { Fill = alternate.Fill };
        var stripedScientific = scientific with { Fill = alternate.Fill };
        var options = data.Options;
        int row = 0;
        Band($"数据分析   /   {tool.Title}", title, 34);
        Band($"输入范围    {source}     ·     版本 {revision}     ·     静态报告", muted, 23);
        Band($"数据布局    {(options.GroupByRows ? "按行" : "按列")}     ·     {(options.Labels ? "首项为标签" : "无标签")}" +
            $"     ·     {(options.VisibleOnly ? "仅可见单元格" : "所有单元格")}     ·     {data.Series.Length} 组 × {data.Observations.Length} 条观测", muted, 23);
        Band($"分析参数    {output.Parameters}", muted, 23);
        Band(output.Summary, summary, 28);

        int number = 0;
        foreach (var section in output.Sections)
        {
            heights[row++] = 9;
            Band($"{++number:00}    {section.Title}", subtitle, 26);
            heights[row] = 23;
            Text(0, "项目", header);
            for (int i = 0; i < section.Columns.Length; i++) Text(i + 1, section.Columns[i], header);
            row++;
            int line = 0;
            foreach (var item in section.Rows)
            {
                token.ThrowIfCancellationRequested();
                var style = line++ % 2 == 1 ? alternate : null;
                Text(0, item.Label, style);
                for (int i = 0; i < item.Values.Length; i++)
                {
                    if (item.Values[i] is not double value) continue;
                    var numeric = style;
                    // Never introduce rounding by a display format when the workbook calculates as displayed.
                    if (!book.PrecisionAsDisplayed && value != 0)
                    {
                        double magnitude = Math.Abs(value);
                        if (magnitude is < .0001 or >= 1e11 || magnitude >= 10000 && value != Math.Truncate(value))
                            numeric = style is null ? scientific : stripedScientific;
                        else if (value != Math.Truncate(value))
                            numeric = style is null ? decimals : stripedDecimals;
                    }
                    cells[new(row, i + 1)] = WorkbookGoalSeek.CreateInput(value, numeric);
                }
                row++;
            }
        }

        return Worksheet.Create(WorksheetManagement.UnusedSheetName(book.Sheets, "分析报告")) with
        {
            TabColor = "#176948", FrozenPane = new(1, 0), Cells = cells.ToImmutable(), Merges = merges.ToImmutable(),
            ColumnWidths = Enumerable.Range(0, width).ToImmutableDictionary(i => i, i => i == 0 ? 27d : book.PrecisionAsDisplayed ? 36d : 22d),
            RowHeights = heights.ToImmutable()
        };

        void Text(int column, string value, CellStyle? style) => cells[new(row, column)] = new(value, CellValueKind.Text, style);

        void Band(string label, CellStyle format, int height)
        {
            int lines = 1 + (label.Length - 1) / (width * 9);
            Text(0, label, lines > 1 ? format with { WrapText = true } : format);
            heights[row] = height + (lines - 1) * 18;
            merges.Add(new(Guid.NewGuid(), new(new(row, 0), new(row, width - 1))));
            row++;
        }
    }

    private static int Validate(ExcelAnalysisOutput output, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(output);
        CheckText(output.Summary);
        CheckText(output.Parameters);
        if (output.Sections.IsDefaultOrEmpty || output.Sections.Length > 64)
            throw new ArgumentException("分析结果需包含 1 至 64 张表。");
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int width = 6;
        long cells = 0;
        foreach (var section in output.Sections)
        {
            ArgumentNullException.ThrowIfNull(section);
            CheckText(section.Title);
            CheckText(section.Key);
            if (!keys.Add(section.Key) || section.Columns.IsDefaultOrEmpty || section.Columns.Length > 64 || section.Rows.IsDefaultOrEmpty)
                throw new ArgumentException("结果表的标识不能重复，需包含 1 至 64 个数值列和至少一行数据。");
            width = Math.Max(width, section.Columns.Length + 1);
            cells += (long)(section.Rows.Length + 1) * (section.Columns.Length + 1);
            if (cells > 250_000) throw new ArgumentException("结果表超过 250,000 个单元格，请缩小输入范围。");
            foreach (string column in section.Columns) CheckText(column);
            foreach (var item in section.Rows)
            {
                token.ThrowIfCancellationRequested();
                ArgumentNullException.ThrowIfNull(item);
                CheckText(item.Label);
                if (item.Values.IsDefault || item.Values.Length != section.Columns.Length)
                    throw new ArgumentException("分析结果与标题列数不符。");
                foreach (double? value in item.Values)
                    if (value.HasValue && !double.IsFinite(value.Value))
                        throw new ArithmeticException("分析结果超过数值范围，请调整数据单位。");
            }
        }
        return width;

        static void CheckText(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > 512)
                throw new ArgumentException("分析结果的文字不能为空或超过 512 个字符。");
            XmlConvert.VerifyXmlChars(text);
        }
    }
}
