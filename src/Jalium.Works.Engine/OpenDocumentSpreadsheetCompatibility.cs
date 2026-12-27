using System.Collections.Immutable;
using System.Xml;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentSpreadsheet
{
    internal static void Preview(WorkbookDocument workbook, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var reported = new HashSet<(string, string)>();
        if (workbook.Sheets.All(sheet => sheet.IsChartSheet))
            throw new NotSupportedException("ODS 至少需要一张普通工作表。");
        if (workbook.Protection is not null || !workbook.ExternalLinks.IsEmpty || !workbook.DataConnections.IsEmpty)
            Loss("EXPORT-ODS-WORKBOOK", "工作簿", "工作簿保护、外部链接和数据连接需要原件保留。");
        if (!workbook.AdditionalWindows.IsEmpty || workbook.PrimaryWindowBounds is not null ||
            workbook.TabSelection is { SelectedSheetIds.Length: > 1 })
            Loss("EXPORT-ODS-WINDOWS", "工作簿", "多工作簿窗口布局和成组标签需要原件保留。");
        if (!workbook.NamedCellStyles.IsEmpty)
            Loss("EXPORT-ODS-NAMED-STYLE", "工作簿", "命名单元格样式会转换为当前显示格式，样式定义和继承关系需要原件保留。");
        if (workbook.LegacyImplicitIntersection)
            Loss("EXPORT-ODS-CALCULATION", "计算设置", "旧式隐式交集的规则可能影响公式重算结果。");

        foreach (var item in workbook.DefinedNames)
            if (item.Hidden || item.Comment is not null || item.WorksheetId is { } scope && workbook.Sheets.Any(sheet => sheet.Id == scope && sheet.IsChartSheet) ||
                WorkbookReferences.WriteOpenRange(item.Formula) is null && WorkbookReferences.ToOpenFormula(item.Formula) is null)
                Loss("EXPORT-ODS-NAME", item.Name, "此名称的表达式、注释、隐藏属性或作用域需要源文件保留。");

        foreach (var sheet in workbook.Sheets)
        {
            string location = sheet.Name;
            if (sheet.IsChartSheet || sheet.Visibility == WorksheetVisibility.VeryHidden || sheet.TabColor is not null)
                Loss("EXPORT-ODS-SHEET", location, "独立图表工作表、标签颜色及非常隐藏状态需要源文件保留。");
            if (sheet.FrozenPane.IsActive || sheet.SplitView is not null)
                Loss("EXPORT-ODS-VIEW", location, "冻结区域与拆分窗格的位置需要原件保留。");
            if (!sheet.Validations.IsEmpty || !sheet.ConditionalFormats.IsEmpty || sheet.Protection is not null ||
                !sheet.EditableRanges.IsEmpty || sheet.Outline is not null)
                Loss("EXPORT-ODS-RULES", location, "验证、条件格式、保护和行列分组规则需要原件保留。");
            if (!sheet.Tables.IsEmpty || !sheet.PivotTables.IsEmpty || !sheet.ArrayFormulas.IsEmpty ||
                sheet.AutoFilter is not null || sheet.AdvancedFilter is not null || sheet.SortState is not null)
                Loss("EXPORT-ODS-DATA", location, "结构化表格、透视缓存、数组约束、筛选与排序设置需要原件保留。");
            if (!sheet.Drawings.IsEmpty || !sheet.DrawingPassthrough.IsEmpty || !sheet.SparklineGroups.IsEmpty ||
                !sheet.CommentThreads.IsEmpty)
                Loss("EXPORT-ODS-OBJECTS", location, "绘图、迷你图和线程批注需要源文件保留。传统单元格备注可写入 ODS。");
            if (sheet.PrintSettings is { } print && (print.FitToPages || print.RepeatRows is not null || print.RepeatColumns is not null ||
                print.PageBands is not null || print.Monochrome || print.Draft || print.FirstPageNumber is not null))
                Loss("EXPORT-ODS-PRINT", location, "按页缩放、重复打印标题、页码起始值及页眉页脚需要源文件保留。");
            foreach (var advanced in WorksheetAdvancedCharts.Get(sheet))
                Loss("EXPORT-ODS-ADVANCED-CHART", $"{location} / {advanced.Title}", "高级图表及预览保留在源工作簿中，当前 ODS 副本无法保留此对象。");
            foreach (var chart in sheet.Charts)
            {
                if (MixedGrouping(chart))
                    Loss("EXPORT-ODS-CHART-GROUPING", $"{location} / {chart.Title}", "组合图使用不同的堆积方式。Works 可保留各组设置，其他 ODS 阅读器可能按普通图表显示。");
                if (!TryChartAddresses(chart, sheet.Name, out _, out var addresses))
                    Loss("EXPORT-ODS-CHART-SOURCE", $"{location} / {chart.Title}", "只转换绑定到连续工作表区域的图表系列。");
                else if (chart.Bubble is { } bubble && bubble != new WorksheetBubbleOptions() ||
                    chart.IncludeHiddenRows || chart.Blanks != WorksheetChartBlankMode.Gap || !chart.PrintWithSheet ||
                    chart.Anchor.To is not null || chart.Formatting?.DataLabels is not null || chart.Formatting?.DataTable is not null ||
                    ChartAxisComplex(chart.Formatting?.CategoryAxis) || ChartAxisComplex(chart.Formatting?.ValueAxis) ||
                    ChartAxisComplex(chart.Formatting?.SecondaryValueAxis) ||
                    chart.Series.Any(series => series.Formatting is { LinearTrend: not null } or { ErrorBars: not null }) ||
                    addresses.Any(address => address.Label is null) && chart.Series.Any(series => series.NameSource is null))
                    Loss("EXPORT-ODS-CHART-STYLE", $"{location} / {chart.Title}", "图表的部分锚点、名称、数据标签、图表数据表、气泡选项和高级坐标轴属性会简化。");
            }
            var testedCodes = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var (address, cell) in sheet.Cells)
            {
                if (cell.IsFormula && WorkbookReferences.ToOpenFormula(cell.Input) is null)
                    Loss("EXPORT-ODS-FORMULA", $"{location}!{address}", "此公式的引用或函数无法映射到 OpenFormula，写入时保留当前值。");
                if (cell.Style is { } style)
                {
                    string code = WorksheetNumberFormatting.GetCode(style);
                    if (!testedCodes.TryGetValue(code, out bool supported))
                        testedCodes[code] = supported = WorksheetNumberFormatting.ToOpenDocumentStyle(code, "Preview") is not null;
                    if (!supported)
                        Loss("EXPORT-ODS-NUMBER-STYLE", location, "部分自定义数字格式、颜色与条件会简化。");
                    if (style.PatternFill is { Pattern: not WorksheetFillPattern.Solid } ||
                        style.HorizontalAlignment is CellHorizontalAlignment.CenterAcross or CellHorizontalAlignment.Distributed ||
                        style.VerticalAlignment is CellVerticalAlignment.Justify or CellVerticalAlignment.Distributed ||
                        style.FontDetails?.Underline is WorksheetUnderline.SingleAccounting or WorksheetUnderline.DoubleAccounting ||
                        style.Locked is not null || style.HiddenFormula)
                        Loss("EXPORT-ODS-STYLE", location, "图案填充、跨列居中、分布对齐或部分保护样式需要源文件保留。");
                    if (!cell.IsFormula && style.NumberFormat is CellNumberFormat.Date or CellNumberFormat.DateTime &&
                        FormulaValue.FromCell(cell) is { Kind: FormulaValueKind.Number, Number: var value } &&
                        DateValue(value, workbook.DateSystem) is null)
                        Loss("EXPORT-ODS-DATE", $"{location}!{address}", "超出 ODF 日期范围或 Excel 特有日期会保留为原始序列值。");
                }
                if (cell.RichText?.Runs.Any(run => run.Style is { } character &&
                    (character.Theme is WorksheetThemeFontRole.Major or WorksheetThemeFontRole.Minor ||
                        character.Color is { Source: not WorksheetColorSource.Rgb } or { Tint: not 0 } ||
                        character.Underline is WorksheetUnderline.SingleAccounting or WorksheetUnderline.DoubleAccounting)) == true)
                    Loss("EXPORT-ODS-RICH-TEXT", location, "字符的主题绑定和会计下划线将按当前显示转换为普通格式。");
                try { XmlConvert.VerifyXmlChars(cell.Input); }
                catch (XmlException)
                {
                    Loss("EXPORT-ODS-TEXT", $"{location}!{address}", "XML 无法表示的字符在输出中会替换为占位字符。");
                }
            }
        }

        static bool ChartAxisComplex(WorksheetChartAxis? axis) => axis is { MinorUnit: not null } or
            { LogarithmicBase: not (null or 10) } or { NumberFormat: not null } or { LinkNumberFormat: false };

        void Loss(string code, string location, string text)
        {
            if (reported.Count < 128 && reported.Add((code, location)))
                notices.Add(new(code, location, CompatibilityImpact.PotentialLoss, text));
        }
    }
}
