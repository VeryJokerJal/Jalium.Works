#if WORKS_VERIFY_EDITOR_LIFETIME
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.PowerPoint;
using Jalium.Works.Project;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

namespace Jalium.Works.Desktop;

public partial class WorksWindow
{
    private async Task VerifyCommandsAsync()
    {
        int exitCode = 1;
        string step = "start";
        var palette = _model.CommandSearch;
        bool restart = Environment.GetEnvironmentVariable("JALIUM_WORKS_VERIFY_COMMANDS") == "restart";
        try
        {
            await LifetimeIdleAsync();
            string id = (await X("search", "--onlyvisible", "--name", "Jalium Works")).Trim().Split('\n').Single();
            await X("windowfocus", "--sync", id);
            await Task.Delay(180);
            await Show();
            await Search("new word", "新建文字文档");
            await Press("Return");
            await Until(() => _model.ActiveTab?.Editor is WordEditor && !palette.IsOpen, "create document");
            await LifetimeIdleAsync();
            var tab = _model.ActiveTab!;
            var word = (WordEditor)tab.Editor;
            var body = LifetimePart<RichTextBox>(word, "PART_Text") ?? throw new InvalidOperationException("Missing Word editor");
            await Until(() => body.IsKeyboardFocusWithin, "initial editor focus");
            const string line = "Report total";
            await X("type", "--delay", "35", line);
            await Until(() => body.Document.GetText().Trim() == line, "typing");
            await Press("ctrl+a");
            await Until(() => body.Selection.Text.Trim() == line, "select all");
            if (!word.TryCommitPendingInput()) throw new InvalidOperationException("Text was not committed");
            bool Formatted() => tab.Session.Snapshot.Document is TextDocument { Paragraphs: [var paragraph] } &&
                paragraph.Text == line && paragraph.Runs.Any(run => run.Format.Bold);
            if (!restart)
            {
                await Show();
                var backdrop = LifetimePart<WorkButton>(WorkspaceView.Palette!, "PART_CommandBackdrop");
                if (backdrop is null || backdrop.ActualHeight < WorkspaceView.ActualHeight - 2 ||
                    backdrop.ActualWidth < WorkspaceView.ActualWidth - 2)
                    throw new InvalidOperationException($"Command backdrop did not cover the workspace. {backdrop?.ActualWidth} x {backdrop?.ActualHeight}");
                await X("mousemove", "--window", id, "50", "165", "click", "1");
                await Until(() => !palette.IsOpen && body.IsKeyboardFocusWithin && body.Selection.Text.Trim() == line, "close outside");
                await Show();
                await Press("Down");
                if (palette.Rows.Single(row => row.Selected) != palette.Rows[1]) throw new InvalidOperationException("Wrong command selection");
                await Press("Page_Down");
                if (palette.Previous.CanExecute(null) == false) throw new InvalidOperationException("Command page did not change");
                await Press("Page_Up");
                await Search("word", "加粗");
                Console.WriteLine($"COMMAND_SEARCH_READY {id}");
                await Task.Delay(650);
                await Press("F2");
                await Until(() => palette.Recording, "record");
                await Until(() => LifetimePart<FrameworkElement>(WorkspaceView.Palette!, "PART_ShortcutField")?.IsKeyboardFocused == true,
                    "shortcut field focus");
                await Press("ctrl+shift+s");
                if (palette.Save.CanExecute(null) || !palette.Recording) throw new InvalidOperationException("Overrode Save As");
                await Press("ctrl+shift+b");
                await Until(() => palette.Save.CanExecute(null), "record chord");
                Console.WriteLine($"COMMAND_SEARCH_RECORDING {id}");
                await Task.Delay(600);
                await Press("Return");
                await Until(() => !palette.Recording && palette.Rows.Any(r => r.Title == "加粗" && r.Shortcut == "Ctrl+Shift+B"), "persist chord");
                await Press("Down");
                await Press("F2");
                await Press("ctrl+shift+b");
                if (!palette.Recording || palette.Save.CanExecute(null) || !palette.Feedback.Contains("加粗", StringComparison.Ordinal))
                    throw new InvalidOperationException("Did not detect conflicting shortcut");
                await Press("Escape");
                await Press("Escape");
                await Until(() => !palette.IsOpen && body.IsKeyboardFocusWithin && body.Selection.Text.Trim() == line, "cancel and restore selection");
                await Show();
                await Search("bold", "加粗");
                await Press("Return");
                await Until(Formatted, "invoke result");
                var expected = ((TextDocument)tab.Session.Snapshot.Document).Paragraphs[0].Runs;
                await Undo();
                await Press("ctrl+b");
                await Until(Formatted, "default shortcut");
                CheckSame();
                await Undo();
                var command = word.GetEditorCommands().Single(item => item.Id == "word.bold");
                if (!command.TryExecute()) throw new InvalidOperationException("SDK command was unavailable.");
                await Until(Formatted, "SDK command");
                CheckSame();
                await Undo();
                await Click(word, button => button.CommandParameter is "Bold", "toolbar");
                await Until(Formatted, "toolbar button");
                CheckSame();
                await Undo();
                await Show();
                await Search("bold", "加粗");
                var action = palette.Rows.First().Run;
                await Click(WorkspaceView.Palette!, button => ReferenceEquals(button.Command, action), "search result");
                await Until(Formatted, "mouse command");
                CheckSame();
                await Undo();
                await Press("ctrl+shift+b");
                await Until(Formatted, "custom shortcut");
                CheckSame();
                await Undo();
                Console.WriteLine("COMMAND_SEARCH_CONFIGURE_OK");

                void CheckSame()
                {
                    if (!expected.SequenceEqual(((TextDocument)tab.Session.Snapshot.Document).Paragraphs[0].Runs))
                        throw new InvalidOperationException("The format command produced different text runs.");
                }
            }
            else
            {
                await Press("ctrl+shift+b");
                await Until(Formatted, "shortcut after restart");
                await Undo();
                await Show();
                await Search("bold", "加粗");
                await Press("F2");
                await Press("Delete");
                await Press("Return");
                await Until(() => !palette.Recording && WorkspaceShortcuts.For(_model.Shortcuts, "word.bold") == "", "clear chord");
                await Press("Escape");
                await Until(() => !palette.IsOpen, "return to editor");
                await Show();
                await Search("new excel", "新建电子表格");
                await Press("Return");
                await Until(() => _model.ActiveTab?.Kind == DocumentKind.Workbook, "create workbook");
                await Show();
                await Search("freeze row", "冻结首行");
                await Press("Return");
                var workbook = _model.ActiveTab!.Session;
                int FrozenRows() => ((WorkbookDocument)workbook.Snapshot.Document).Sheets[0].FrozenPane.Rows;
                await Until(() => FrozenRows() == 1 && workbook.CanUndo, "freeze top row");
                await Press("ctrl+z");
                await Until(() => FrozenRows() == 0 && workbook.CanRedo, "undo freeze");
                var excel = (ExcelEditor)_model.ActiveTab!.Editor;
                var sheet = ((WorkbookDocument)workbook.Snapshot.Document).Sheets[0];
                workbook.Execute(new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty
                    .Add(new(0, 0), new("订单007"))
                    .Add(new(2, 1), new("=TRANSLATE(\"annual report\",\"en\",\"zh\")"))
                    .Add(new(3, 1), new("=REGEXEXTRACT(\"Q4-035\",\"[0-9]+\",1)"))
                    .Add(new(4, 1), new("=GROUPBY(A1:A3,C1:C3,SUM)"))
                    .Add(new(5, 1), new("=SUM(1,2)"))));
                var revision = workbook.Snapshot.Revision;
                await Show();
                await Search("function compatibility", "函数兼容性");
                await Press("Return");
                string? Summary() => LifetimePart<TextBlock>(excel, "PART_FunctionSummary")?.Text;
                await Until(() => Summary() == "3 种函数需要更高版本", "Excel version report");
                await Click(excel, button => button.Content is "全部函数", "show all functions");
                await Until(() => FindButton(excel, button => button.Content is "全部函数" && button.IsCurrent) is not null,
                    "include supported functions");
                await Click(excel, button => button.Content is "需关注", "filter functions");
                await Until(() => FindButton(excel, button => button.Content is "需关注" && button.IsCurrent) is not null,
                    "filter supported functions");
                var version = LifetimePart<ComboBox>(excel, "PART_FunctionVersion") ?? throw new InvalidOperationException("Missing target selector");
                version.SelectedIndex = 0;
                await Until(() => Summary() == "未发现已知的版本冲突", "change target to Microsoft 365");
                await Click(excel, button => button.AccessibleName?.StartsWith("TRANSLATE ·", StringComparison.Ordinal) == true, "first incompatible cell");
                await Until(() => LifetimePart<TextBox>(excel, "PART_Address")?.Text == "B3", "navigate to B3");
                await Click(excel, button => button.AccessibleName == "关闭函数兼容性", "close compatibility report");
                await Until(() => LifetimePart<Border>(excel, "PART_FunctionCompatibility")?.IsVisible == false, "close version report");
                if (workbook.Snapshot.Revision != revision) throw new InvalidOperationException("Inspecting functions changed workbook content.");
                Console.WriteLine("EXCEL_FUNCTION_COMPATIBILITY_OK");
                var field = LifetimePart<TextBox>(excel, "PART_Formula") ?? throw new InvalidOperationException("Missing formula bar");
                string? Argument() => LifetimePart<TextBlock>(excel, "PART_FormulaHintArgument")?.Text;
                string? Formula() => ((WorkbookDocument)workbook.Snapshot.Document).Sheets[0].Cells.GetValueOrDefault(new(2, 1))?.Input;
                string? original = Formula();
                field.Focus();
                await Until(() => field.IsKeyboardFocused, "focus formula bar");
                await Press("ctrl+a");
                await X("type", "--delay", "45", "=MID(A1,");
                await Until(() => Argument() == "参数 2 · 起始位置" &&
                    LifetimePart<Border>(excel, "PART_FormulaHint")?.IsVisible == true, "formula parameter at caret");
                await Press("Left");
                await Until(() => Argument() == "参数 1 · 文本", "formula bar caret update");
                await Press("Right");
                await Until(() => Argument() == "参数 2 · 起始位置", "formula bar restore caret");
                await Press("F2");
                await Until(() => !field.IsKeyboardFocused, "move draft to cell");
                await X("type", "--delay", "45", "3,");
                await Until(() => Argument() == "参数 3 · 字符数", "inline parameter");
                await Press("Left");
                await Until(() => Argument() == "参数 2 · 起始位置", "inline caret update");
                if (workbook.Snapshot.Revision != revision || Formula() != original)
                    throw new InvalidOperationException("Parameter help committed the draft.");
                await Press("End");
                await Until(() => Argument() == "参数 3 · 字符数", "inline restore caret");
                await X("type", "--delay", "45", "3)");
                await Press("Return");
                await Until(() => Formula() == "=MID(A1,3,3)" &&
                    LifetimePart<Border>(excel, "PART_FormulaHint")?.IsVisible == false, "commit formula");
                var current = (WorkbookDocument)workbook.Snapshot.Document;
                if (new WorkbookCalculation(current).Value(sheet.Id, new(2, 1)) != FormulaValue.String("007"))
                    throw new InvalidOperationException("Text calculation lost leading zeroes.");
                await Press("ctrl+z");
                await Until(() => Formula() == original, "undo one shared draft");
                Console.WriteLine("EXCEL_FORMULA_PARAMETER_HINT_OK");
                var address = LifetimePart<TextBox>(excel, "PART_Address") ?? throw new InvalidOperationException("Missing address field");
                bool DiagnosticVisible() => LifetimePart<Border>(excel, "PART_FormulaDiagnostic")?.IsVisible == true;
                string? Position() => LifetimePart<TextBlock>(excel, "PART_FormulaErrorPosition")?.Text;
                address.Focus();
                await Press("ctrl+a");
                await X("type", "--delay", "35", "B3");
                await Press("Return");
                await Until(() => field.Text == original && address.Text == "B3", "return to formula cell");
                long beforeRepair = workbook.Snapshot.Revision;
                field.Focus();
                await Press("ctrl+a");
                await X("type", "--delay", "35", "=SUM(1+*2)");
                await Press("F2");
                await Until(() => !field.IsKeyboardFocused, "review from inline editor");
                await Press("Return");
                await Until(() => DiagnosticVisible() && Position() == "第 8 个字符", "locate invalid operator");
                await Click(excel, button => button.AccessibleName == "定位公式错误", "select bad operator");
                await Until(() => field.IsKeyboardFocused && field.SelectedText == "*" && field.SelectionStart == 7, "select exact token");
                if (workbook.Snapshot.Revision != beforeRepair || Formula() != original)
                    throw new InvalidOperationException("Reviewing an invalid draft committed it.");
                await X("type", "--delay", "35", "4+");
                await Until(() => !DiagnosticVisible() && field.Text == "=SUM(1+4+2)", "repair invalid operator");
                await Press("Return");
                await Until(() => Formula() == "=SUM(1+4+2)", "commit repaired expression");
                await Press("ctrl+z");
                await Until(() => Formula() == original, "undo one repair");
                field.Focus();
                await Press("ctrl+a");
                await X("type", "--delay", "35", "=SUM(1,2");
                await Press("Return");
                await Until(() => DiagnosticVisible() && Position() == "公式末尾", "missing parenthesis");
                await Press("Home");
                await Press("ctrl+F2");
                await Until(() => field.CaretIndex == field.Text.Length && field.SelectionLength == 0, "focus insertion point");
                await Press("Escape");
                await Until(() => !DiagnosticVisible() && !excel.HasPendingInput, "cancel invalid draft");
                if (!CellAddress.TryParse(address.Text, out var selected)) throw new InvalidOperationException("Missing active cell.");
                string? SelectedInput() => ((WorkbookDocument)workbook.Snapshot.Document).Sheets[0].Cells.GetValueOrDefault(selected)?.Input;
                var previous = SelectedInput();
                excel.FormulaLocale = WorksheetFormulaLocale.DeDe;
                field.Focus();
                await Press("ctrl+a");
                await X("type", "--delay", "35", "=SUMME(1;2");
                await Press("Return");
                await Until(DiagnosticVisible, "German syntax review");
                if (SelectedInput() != previous || FindButton(excel, button => button.AccessibleName == "保留有语法错误的公式") is not null)
                    throw new InvalidOperationException("An unconverted formula could bypass localization.");
                await Press("Escape");
                excel.FormulaLocale = WorksheetFormulaLocale.EnUs;
                field.Focus();
                await Press("ctrl+a");
                await X("type", "--delay", "35", "=1+");
                await Press("Return");
                await Until(DiagnosticVisible, "review before keeping formula");
                await Click(excel, button => button.AccessibleName == "保留有语法错误的公式", "store unparsed input");
                await Until(() => SelectedInput() == "=1+" && DiagnosticVisible() && !excel.HasPendingInput, "diagnose stored syntax");
                await Press("ctrl+z");
                await Until(() => SelectedInput() == previous && !DiagnosticVisible(), "undo unparsed input");
                Console.WriteLine("EXCEL_FORMULA_DIAGNOSTIC_OK");
                const string intersect = "=SUM((D1:D3,F1:F3) 2:3)";
                workbook.Execute(new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty
                    .Add(new(0, 3), new("100")).Add(new(1, 3), new("12")).Add(new(2, 3), new("18"))
                    .Add(new(0, 5), new("200")).Add(new(1, 5), new("40")).Add(new(2, 5), new("35"))
                    .Add(new(1, 7), new(intersect))));
                var beforeAudit = workbook.Snapshot.Revision;
                await LifetimeIdleAsync();
                address.Focus();
                await Press("ctrl+a");
                await X("type", "--delay", "35", "H2");
                await Press("Return");
                await Until(() => field.Text == intersect && !DiagnosticVisible(), "open reference intersection");
                await Show();
                await Search("formula audit", "公式审计");
                await Press("Return");
                await Until(() => LifetimePart<Border>(excel, "PART_FormulaIntersection")?.IsVisible == true &&
                    LifetimePart<TextBlock>(excel, "PART_IntersectionSummary")?.Text == "区域交集 · 4 个单元格" &&
                    LifetimePart<TextBlock>(excel, "PART_IntersectionDetail")?.Text == "D2:D3、F2:F3", "inspect exact overlapping ranges");
                await Click(excel, button => button.AccessibleName == "选中公式交集", "select both common areas");
                await Until(() => address.Text == "D2:D3,F2:F3", "select intersection without source headers");
                await Click(excel, button => button.AccessibleName == "关闭公式审计", "close reference audit");
                await Until(() => LifetimePart<Border>(excel, "PART_FormulaAudit")?.IsVisible == false, "close formula audit");
                if (workbook.Snapshot.Revision != beforeAudit) throw new InvalidOperationException("Inspecting the intersection edited the sheet.");
                Console.WriteLine("EXCEL_REFERENCE_INTERSECTION_OK");
                workbook.Execute(new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty
                    .Add(new(6, 3), new("产品甲")).Add(new(6, 4), new("产品乙")).Add(new(6, 5), new("总收益"))
                    .Add(new(7, 3), new("0")).Add(new(7, 4), new("0")).Add(new(7, 5), new("=40*D8+30*E8"))
                    .Add(new(8, 5), new("=2*D8+E8")).Add(new(9, 5), new("=D8+2*E8"))
                    .Add(new(8, 6), new("100")).Add(new(9, 6), new("80"))));
                var solverRevision = workbook.Snapshot.Revision;
                await LifetimeIdleAsync();
                address.Focus();
                await Press("ctrl+a");
                await X("type", "--delay", "25", "F8");
                await Press("Return");
                await Until(() => field.Text == "=40*D8+30*E8", "select solver objective");
                await Show();
                await Search("solver", "规划求解");
                await Press("Return");
                var solver = LifetimePart<WorkbookSolverPane>(excel, "PART_SolverPane") ?? throw new InvalidOperationException("Missing solver pane.");
                await Until(() => solver.IsVisible && LifetimePart<TextBox>(solver, "PART_SolverObjective")?.Text == "F8", "open solver");
                await EnterSolverField("PART_SolverInputs", "D8:E8");
                await EnterSolverField("PART_SolverLeft", "F9:F10");
                await EnterSolverField("PART_SolverRight", "G9:G10");
                await Click(solver, button => button.AccessibleName == "开始规划求解", "run solver");
                await Until(() => LifetimePart<TextBlock>(solver, "PART_SolverResultLabel") is { IsVisible: true, Text: "最优解" } &&
                    LifetimePart<TextBlock>(solver, "PART_SolverResult")?.Text == "2200", "preview optimal allocation");
                if (workbook.Snapshot.Revision != solverRevision) throw new InvalidOperationException("Preview changed worksheet cells.");
                await Click(solver, button => button.AccessibleName == "返回求解条件", "discard solver preview");
                await Until(() => LifetimePart<TextBox>(solver, "PART_SolverInputs") is { IsVisible: true, Text: "D8:E8" }, "preserve model");
                if (workbook.Snapshot.Revision != solverRevision) throw new InvalidOperationException("Cancelling a solver preview edited cells.");
                var reportCheck = LifetimePart<CheckBox>(solver, "PART_SolverReport") ?? throw new InvalidOperationException("Missing solver report.");
                var reportPoint = reportCheck.TranslatePoint(new(10, reportCheck.ActualHeight / 2), this);
                await X("mousemove", "--window", id, Px(reportPoint.X), Px(reportPoint.Y), "click", "1");
                await Until(() => reportCheck.IsChecked == true, "request report");
                int beforeReport = ((WorkbookDocument)workbook.Snapshot.Document).Sheets.Length;
                await Click(solver, button => button.AccessibleName == "开始规划求解", "solve again");
                await Until(() => FindButton(solver, button => button.AccessibleName == "写入求解方案" && button.IsEnabled) is not null, "solver confirmation");
                await Click(solver, button => button.AccessibleName == "写入求解方案", "apply solver");
                string? SolverInput(int column) => ((WorkbookDocument)workbook.Snapshot.Document).Sheets[0].Cells[new(7, column)].Input;
                await Until(() => workbook.Snapshot.Revision == solverRevision + 1 && SolverInput(3) == "40" && SolverInput(4) == "20", "atomic solver write");
                var reportBook = (WorkbookDocument)workbook.Snapshot.Document;
                if (reportBook.Sheets.Length != beforeReport + 1 || reportBook.Sheets[^1].Cells[new(5, 3)].Input != "2200")
                    throw new InvalidOperationException("Missing static solver report.");
                await Click(solver, button => button.AccessibleName == "关闭规划求解", "close solver");
                await Until(() => !solver.IsVisible, "return to sheet");
                await Press("ctrl+z");
                await Until(() => SolverInput(3) == "0" && SolverInput(4) == "0" &&
                    ((WorkbookDocument)workbook.Snapshot.Document).Sheets.Length == beforeReport, "undo solver inputs and report");
                Console.WriteLine("EXCEL_SOLVER_OK");

                async Task EnterSolverField(string name, string value)
                {
                    await LifetimeIdleAsync();
                    var box = FindField(solver) ?? throw new InvalidOperationException("Missing solver field " + name);
                    box.Focus();
                    await Press("ctrl+a");
                    await X("type", "--delay", "25", value);
                    await Until(() => box.Text == value, "edit " + name);

                    TextBox? FindField(DependencyObject node)
                    {
                        if (node is TextBox { IsVisible: true } fieldBox && fieldBox.Name == name) return fieldBox;
                        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                            if (FindField(VisualTreeHelper.GetChild(node, i)!) is { } found) return found;
                        return null;
                    }
                }


                double[,] yieldData = { { 6.9, 8.3, 8 }, { 5.4, 6.8, 10.5 }, { 5.8, 7.8, 8.1 }, { 4.6, 9.2, 6.9 }, { 4, 6.5, 9.3 } };
                var samples = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
                for (int column = 0; column < 3; column++)
                {
                    samples[new(12, 3 + column)] = new($"批次 {column + 1}", CellValueKind.Text);
                    for (int row = 0; row < 5; row++)
                        samples[new(13 + row, 3 + column)] = WorkbookGoalSeek.CreateInput(yieldData[row, column], null);
                }
                workbook.Execute(new SetCells(sheet.Id, samples.ToImmutable()));
                long analysisRevision = workbook.Snapshot.Revision;
                await LifetimeIdleAsync();
                address.Focus();
                await Press("ctrl+a");
                await X("type", "--delay", "25", "D13:F18");
                await Press("Return");
                await Until(() => address.Text == "D13:F18", "select analysis data");
                await Show();
                await Search("analysis tools", "数据分析");
                await Press("Return");
                var analysis = LifetimePart<WorkbookAnalysisPane>(excel, "PART_AnalysisPane") ?? throw new InvalidOperationException("Missing analysis pane.");
                await Until(() => analysis.IsVisible && LifetimePart<TextBox>(analysis, "PART_AnalysisInput")?.Text == "D13:F18" &&
                    LifetimePart<CheckBox>(analysis, "PART_AnalysisLabels")?.IsChecked == true, "infer analysis range and headers");
                var method = LifetimePart<ComboBox>(analysis, "PART_AnalysisMethod") ?? throw new InvalidOperationException("Missing analysis method.");
                method.SelectedIndex = 2;
                await Until(() => LifetimePart<TextBlock>(analysis, "PART_AnalysisHint")?.Text == ExcelAnalysisTools.OneWayAnova.Hint, "select ANOVA");
                await Click(analysis, button => button.AccessibleName == "预览分析结果", "preview one-way ANOVA");
                await Until(() => LifetimePart<TextBlock>(analysis, "PART_AnalysisRow") is { IsVisible: true, Text: "组间" }, "read between-group results");
                await Click(analysis, button => button.AccessibleName == "下一行分析结果", "inspect another ANOVA row");
                await Until(() => LifetimePart<TextBlock>(analysis, "PART_AnalysisRow")?.Text == "组内", "read within-group results");
                if (workbook.Snapshot.Revision != analysisRevision) throw new InvalidOperationException("Analysis preview edited the workbook.");
                await Click(analysis, button => button.AccessibleName == "插入分析报告", "commit ANOVA report");
                await Until(() => !analysis.IsVisible && ((WorkbookDocument)workbook.Snapshot.Document).Sheets.Length == beforeReport + 1, "select analysis report");
                var statistics = ((WorkbookDocument)workbook.Snapshot.Document).Sheets[^1];
                if (!statistics.Cells[new(1, 0)].Input.Contains("D13:F18", StringComparison.Ordinal) ||
                    !double.TryParse(statistics.Cells[new(8, 5)].Input, NumberStyles.Float, CultureInfo.InvariantCulture, out var probability) ||
                    Math.Abs(probability - .00324822260085931) > 1e-12)
                    throw new InvalidOperationException("Unexpected NIST ANOVA result.");
                await Press("ctrl+z");
                await Until(() => ((WorkbookDocument)workbook.Snapshot.Document).Sheets.Length == beforeReport, "undo analysis report");
                Console.WriteLine("EXCEL_ANALYSIS_OK");

                workbook.Execute(new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty
                    .Add(new(0, 9), new("预算 Ａ１２", CellValueKind.Text)).Add(new(1, 9), new("批次 Ｂ３", CellValueKind.Text))
                    .Add(new(2, 9), new("=\"Ｃ４\""))));
                var extensionTab = _model.ActiveTab!;
                long beforeExtension = workbook.Snapshot.Revision;
                string Entry(int row) => ((WorkbookDocument)workbook.Snapshot.Document).Sheets.Single(s => s.Id == sheet.Id).Cells[new(row, 9)].Input;
                await Show();
                await Search("text width", "全角英数转半角");
                await Press("Return");
                await Until(() => extensionTab.ExtensionPane is { IsVisible: true } pane &&
                    LifetimePart<TextBlock>(pane, "PART_ReviewBefore")?.Text == "预算 Ａ１２" &&
                    LifetimePart<TextBlock>(pane, "PART_ReviewAfter")?.Text == "预算 A12", "preview object extension");
                var reviewPane = extensionTab.ExtensionPane!;
                await Click(reviewPane, button => button.AccessibleName == "下一项扩展修改", "browse extension changes");
                await Until(() => LifetimePart<TextBlock>(reviewPane, "PART_ReviewAfter")?.Text == "批次 B3", "review second proposal");
                await Click(reviewPane, button => button.AccessibleName == "上一项扩展修改", "return to first proposed change");
                await Until(() => LifetimePart<TextBlock>(reviewPane, "PART_ReviewAfter")?.Text == "预算 A12", "review first proposal again");
                if (workbook.Snapshot.Revision != beforeExtension) throw new InvalidOperationException("Preview mutated the workbook.");
                await Click(reviewPane, button => button.AccessibleName == "取消扩展修改", "cancel extension proposal");
                await Until(() => extensionTab.ExtensionPane is null, "close extension preview");
                if (workbook.Snapshot.Revision != beforeExtension) throw new InvalidOperationException("Cancel mutated the workbook.");
                await Show();
                await Search("text width", "全角英数转半角");
                await Press("Return");
                await Until(() => extensionTab.ExtensionPane is { IsVisible: true }, "reopen extension");
                await Click(extensionTab.ExtensionPane!, button => button.AccessibleName == "应用扩展修改", "apply object edits");
                await Until(() => extensionTab.ExtensionPane is null && Entry(0) == "预算 A12" && Entry(1) == "批次 B3", "apply two literal changes");
                if (workbook.Snapshot.Revision != beforeExtension + 1 || Entry(2) != "=\"Ｃ４\"")
                    throw new InvalidOperationException("The extension touched a formula or committed more than one revision.");
                await Press("ctrl+z");
                await Until(() => Entry(0) == "预算 Ａ１２" && Entry(1) == "批次 Ｂ３", "undo extension edits");
                await Show();
                await Search("text width", "全角英数转半角");
                await Press("Return");
                await Until(() => extensionTab.ExtensionPane is { IsVisible: true }, "open proposal before concurrent edit");
                var stale = extensionTab.ExtensionPane!;
                workbook.Execute(new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty
                    .Add(new(0, 9), new("已更新", CellValueKind.Text))));
                await Until(() => LifetimePart<TextBlock>(stale, "PART_ReviewStatus")?.Text.Contains("文档已更新") == true &&
                    FindButton(stale, button => button.AccessibleName == "应用扩展修改" && !button.IsEnabled) is not null, "disable stale approval");
                await Click(stale, button => button.AccessibleName == "取消扩展修改", "close stale proposal");
                await Until(() => extensionTab.ExtensionPane is null && Entry(0) == "已更新", "keep concurrent edit");
                Console.WriteLine("WORKS_OBJECT_REVIEW_OK");

                await Show();
                await Search("new powerpoint", "新建演示文稿");
                await Press("Return");
                await Until(() => _model.ActiveTab?.Kind == DocumentKind.Presentation, "create presentation");
                var deck = _model.ActiveTab!.Session;
                int SlideCount() => ((PresentationDocument)deck.Snapshot.Document).Slides.Length;
                int before = SlideCount();
                await Show();
                await Search("duplicate slide", "复制当前幻灯片");
                await Press("Return");
                await Until(() => SlideCount() == before + 1, "duplicate slide");
                await Press("ctrl+z");
                await Until(() => SlideCount() == before, "undo duplicate");
                await CheckProtection(deck);
                await Show();
                await Search("switch tab", tab.ViewTitle);
                await Press("Return");
                await Until(() => _model.ActiveTab == tab && body.Document.GetText().Trim() == line, "switch to original Word tab");
                var saved = tab.Session.Snapshot;
                int priorIndex = _model.Tabs.IndexOf(tab);
                await Show();
                await Search("move tab right", "向右移动标签");
                await Press("Return");
                await Until(() => _model.Tabs.IndexOf(tab) == priorIndex + 1, "reorder tab");
                if (_model.ActiveTab != tab || tab.Session.Snapshot.Revision != saved.Revision || !tab.Session.IsDirty ||
                    !ReferenceEquals(tab.Session.Snapshot.Document, saved.Document))
                    throw new InvalidOperationException("Reordering changed the active document, revision or unsaved state.");
                await CheckAdministration();
                await CheckProject();
                Console.WriteLine("COMMAND_SEARCH_RESTART_OK");
            }
            exitCode = 0;

            string Px(double x) => Math.Round(x * DpiScale).ToString(CultureInfo.InvariantCulture);

            async Task CheckProject()
            {
                _model.ProjectCommand.Execute(null);
                await Until(() => _model.CurrentContent is ProjectWorkspace { Session: not null }, "open project");
                var project = (ProjectWorkspace)_model.CurrentContent;
                async Task Hit(string name) => await Click(project, button => button.AccessibleName == name, name);

                async Task FocusField(TextBox field, string label)
                {
                    // A newly visible inspector can have its bound text before the first arrange.
                    // Let layout finish, then require the real X11 pointer to reach the field before clicking.
                    await LifetimeIdleAsync();
                    await Until(() => field is { IsVisible: true, IsEnabled: true, ActualWidth: > 0, ActualHeight: > 0 },
                        label + " layout");
                    var center = field.TranslatePoint(new(field.ActualWidth / 2, field.ActualHeight / 2), this);
                    await X("mousemove", "--window", id, Px(center.X), Px(center.Y));
                    await Until(() => field.IsMouseOver, $"{label} pointer at {Px(center.X)}, {Px(center.Y)}");
                    await X("click", "1");
                    await Until(() => field.IsKeyboardFocusWithin, label + " focus");
                }

                await Hit("载入示例计划");
                await Until(() => project.Session!.Current.Rows.Length == 7 && !project.IsSaving, "project schedule");
                var session = project.Session!;
                await Hit("保存基线");
                await Until(() => session.Current.Plan.Baselines.Length == 1 && !project.IsSaving, "project baseline");
                var title = LifetimePart<TextBox>(project, "PART_ProjectTaskName") ?? throw new InvalidOperationException("Missing task field");
                await FocusField(title, "project task name");
                await Press("ctrl+a");
                await X("type", "--delay", "30", "Design");
                await Until(() => title.Text == "Design" && project.HasUnappliedChanges, "edit project task");
                await Hit("应用计划修改");
                await Until(() => session.Current.Rows[2].Task.Name == "Design" && !project.IsSaving, "project task saved");
                await Hit("撤销计划修改");
                await Until(() => session.Current.Rows[2].Task.Name == "交互与视觉" && !project.IsSaving, "project undo");
                await Hit("项目依赖关系");
                await Until(() => FindButton(project, b => b.AccessibleName == "项目依赖关系" && b.IsCurrent) is not null, "project links");
                await Hit("项目资源负荷");
                await Until(() => FindButton(project, b => b.AccessibleName == "项目资源负荷" && b.IsCurrent) is not null, "project resources");
                await Click(project, b => b.AccessibleName.StartsWith("编辑资源 设计组 ", StringComparison.Ordinal), "inspect resource");
                var capacity = LifetimePart<TextBox>(project, "PART_ProjectCapacity") ?? throw new InvalidOperationException("Missing resource capacity");
                await Until(() => capacity.IsVisible && capacity.Text == "1", "resource editor");
                await FocusField(capacity, "resource capacity");
                await Press("ctrl+a");
                await X("type", "--delay", "30", "2");
                await Until(() => capacity.Text == "2" && project.HasUnappliedChanges, "edit project capacity");
                await Hit("应用计划修改");
                await Until(() => !session.Current.Conflicts.Any() && !project.IsSaving, "capacity resolves allocation");
                await Hit("撤销计划修改");
                await Until(() => session.Current.Conflicts.Any() && !project.IsSaving, "undo capacity change");
                await Hit("资源调平");
                await Until(() => !session.Current.Conflicts.Any() && !project.IsSaving, "project leveling");
                await Hit("项目甘特图");
                var reopened = await ProjectSdk.OpenAsync(session.StoragePath!);
                if (reopened.Current.Plan.Revision != 7 || reopened.Current.Conflicts.Any() ||
                    !reopened.Current.Rows.Any(row => row.FinishVariance > 0))
                    throw new InvalidDataException("Project changes did not survive reopening.");
                Console.WriteLine("WORKS_PROJECT_SCHEDULE_DESKTOP_OK");

                await Hit("项目任务看板");
                WorkButton? Card(string name) => FindButton(project, b => b.AccessibleName == "任务卡片 " + name);
                await Until(() => Card("交互与视觉") is not null && Card("发布指南") is not null, "board cards");
                async Task DragCard(bool cancel)
                {
                    await LifetimeIdleAsync();
                    var source = Card("交互与视觉")!;
                    var target = Card("发布指南")!;
                    var grab = source.TranslatePoint(new(source.ActualWidth / 2, source.ActualHeight / 2), this);
                    var drop = target.TranslatePoint(new(target.ActualWidth / 2, target.ActualHeight / 4), this);
                    await X("mousemove", "--window", id, Px(grab.X), Px(grab.Y), "mousedown", "1");
                    try
                    {
                        await X("mousemove", "--window", id, Px(grab.X - 20), Px(grab.Y));
                        await Until(() => project.IsMouseCaptured, "board drag capture");
                        await X("mousemove", "--window", id, Px(drop.X), Px(drop.Y));
                        await Until(() => LifetimePart<FrameworkElement>(project, "PART_BoardMarker")?.IsVisible == true, "board insertion marker");
                        if (cancel)
                        {
                            // Press() clears modifiers, which releases the held X11 mouse button before sending Escape.
                            await X("key", "Escape");
                            await Until(() => !project.IsMouseCaptured, "escape releases the board drag before mouse up");
                        }
                    }
                    finally { await X("mouseup", "1"); }
                    await Until(() => !project.IsMouseCaptured && !project.IsSaving, "board drag ended");
                }
                await DragCard(true);
                if (session.Current.Plan.Revision != 7) throw new InvalidDataException("Canceled drag changed the plan.");
                await DragCard(false);
                await Until(() => session.Current.Plan.Revision == 8 && !project.IsSaving, "board card moved");
                var moved = ProjectSdk.Board(session.Current)[0].Items.First();
                if (moved.Task.Name != "交互与视觉" || moved.Assignees.Single().Name != "设计组" ||
                    moved.Schedule.Outline != "1.2" || session.Current.Plan.BoardHistory[^1].Change != BoardChange.Moved)
                    throw new InvalidDataException("Dragging changed assignment, WBS or activity history.");
                await Hit("切换检查项 检查视觉细节");
                await Until(() => project.HasUnappliedChanges, "checklist draft");
                await Hit("应用计划修改");
                await Until(() => session.Current.Plan.Revision == 9 && !project.IsSaving, "checklist saved");
                await Hit("筛选冲刺");
                await Until(() => Card("正式发布") is null && Card("交互与视觉") is not null, "sprint filter");
                await Hit("筛选冲刺");
                await Until(() => Card("正式发布") is not null, "all sprints");
                var xmlPath = Path.Combine(Path.GetDirectoryName(session.StoragePath!)!, "source.xml");
                try
                {
                    await File.WriteAllTextAsync(xmlPath, """
                        <Project xmlns="http://schemas.microsoft.com/project">
                          <Title>春季发布计划</Title><StartDate>2026-11-02</StartDate>
                          <Tasks>
                            <Task><UID>1</UID><Name>交互设计</Name><Duration>PT16H0M0S</Duration><PercentComplete>65</PercentComplete>
                              <Baseline><Number>1</Number><Start>2026-11-02</Start><Finish>2026-11-04</Finish><Cost>6000</Cost></Baseline>
                            </Task>
                            <Task><UID>2</UID><Name>验收</Name><Duration>PT8H0M0S</Duration><ConstraintType>7</ConstraintType>
                              <ConstraintDate>2026-11-12</ConstraintDate><PredecessorLink><PredecessorUID>1</PredecessorUID></PredecessorLink>
                            </Task>
                          </Tasks>
                          <Resources><Resource><UID>1</UID><Name>设计组</Name><CalendarUID>9</CalendarUID></Resource></Resources>
                        </Project>
                        """);
                    await project.PreviewMigrationAsync(xmlPath);
                    await Until(() => FindButton(project, b => b.AccessibleName == "另存为新计划") is not null, "migration preview");
                    if (project.PendingMigration?.Schedule?.Rows.Length != 2 ||
                        project.PendingMigration.Issues.Count(i => i.Severity == MigrationSeverity.Loss) != 2)
                        throw new InvalidDataException("Project migration report is incomplete.");
                    await Hit("迁移任务预览");
                    await Until(() => FindButton(project, b => b.AccessibleName == "迁移任务预览" && b.IsCurrent) is not null, "migration rows");
                    await Hit("迁移明细");
                    await Hit("返回原计划");
                    await Until(() => Card("交互与视觉") is not null, "original board");
                    await File.WriteAllTextAsync(xmlPath, "<wrong/>");
                    await project.PreviewMigrationAsync(xmlPath);
                    await Until(() => FindButton(project, b => b.AccessibleName == "导出迁移报告") is not null, "blocked migration");
                    if (project.PendingMigration?.CanSave != false ||
                        FindButton(project, b => b.AccessibleName == "另存为新计划") is not null)
                        throw new InvalidDataException("A blocked migration offered to save a new plan.");
                    await Hit("返回原计划");
                    await Until(() => project.PendingMigration is null && Card("交互与视觉") is not null, "return to board");
                    if (project.Session != session || session.Current.Plan.Revision != 9)
                        throw new InvalidDataException("Migration modified the active plan.");
                    Console.WriteLine("WORKS_PROJECT_MIGRATION_DESKTOP_OK");
                }
                finally { File.Delete(xmlPath); }
                await Hit("看板动态");
                await Hit("项目甘特图");
                var board = await ProjectSdk.OpenAsync(session.StoragePath!);
                if (!ProjectSdk.Board(board.Current)[0].Items[0].Task.Card.Checklist.All(c => c.Completed) ||
                    board.Current.Plan.BoardHistory[^1].Change != BoardChange.Checklist ||
                    !board.Current.Rows.Select(r => (r.Start, r.Finish, r.Budget)).SequenceEqual(
                        reopened.Current.Rows.Select(r => (r.Start, r.Finish, r.Budget))))
                    throw new InvalidDataException("Board edits lost data or affected the schedule.");
                Console.WriteLine("WORKS_PROJECT_BOARD_DESKTOP_OK");

                await Hit("项目组合");
                await Until(() => project.CurrentPortfolio?.Projects.Length == 1 && !project.IsSaving, "current portfolio");
                var source = session.Current.Plan;
                var owner = source.Resources.First(r => r.Name == "设计组");
                var extra = ProjectSdk.Create("第二计划", source.Start) with
                {
                    Tasks = [new ProjectTask(Guid.NewGuid(), "推广准备") { Assignments = [new(owner.Id)] }],
                    Resources = [owner]
                };
                string extraPath = Path.Combine(Path.GetDirectoryName(session.StoragePath!)!, "second.jplan");
                try
                {
                    await ProjectSdk.SaveCopyAsync(extra, extraPath);
                    await project.IncludeInPortfolioAsync(extraPath, 400);
                    await Until(() => project.CurrentPortfolio!.Workload.Any(d => d.Shortfall > 0), "shared portfolio resource");
                    await Hit("提高优先级 第二计划");
                    await Until(() => project.CurrentPortfolio!.Projects.Single(p => p.ProjectId == extra.Id).Priority == 500 &&
                        !project.IsSaving, "portfolio priority");
                    async Task Address(string name, string text)
                    {
                        var field = LifetimePart<TextBox>(project, name) ?? throw new InvalidOperationException(name);
                        await FocusField(field, "handoff " + name);
                        await X("type", "--delay", "30", text);
                        await Until(() => field.Text == text, "handoff address " + name);
                    }
                    await Address("PART_PortfolioFrom", "1/1.1");
                    await Address("PART_PortfolioTo", "2/1");
                    await Hit("添加组合依赖");
                    await Until(() => project.CurrentPortfolio!.Projects.Single(p => p.ProjectId == extra.Id).Start >
                        session.Current.Rows[1].Finish && !project.IsSaving, "portfolio handoff");
                    var external = await ProjectSdk.OpenAsync(extraPath);
                    if (external.Current.Plan.Revision != 0 || external.Current.Rows[0].Start != session.Current.Rows[1].Start ||
                        session.Current.Plan.Revision != source.Revision)
                        throw new InvalidDataException("Portfolio simulation changed a source plan.");
                    Console.WriteLine("WORKS_PROJECT_PORTFOLIO_DESKTOP_OK");
                }
                finally { File.Delete(extraPath); }
            }

            async Task CheckProtection(DocumentSession deck)
            {
                var editor = (PowerPointEditor)_model.ActiveTab!.Editor;
                var snapshot = deck.Snapshot;
                await Click(editor, b => b.AccessibleName == "查看放映保护", "open protection");
                await Until(() => FindButton(editor, b => b.AccessibleName == "发布只读放映副本" && b.IsEnabled) is not null &&
                    LifetimePart<TextBlock>(editor, "PART_ProtectionHeading")?.Text == "可编辑原稿", "author protection panel");
                string path = Path.Combine(Path.GetTempPath(), $"works-show-{Guid.NewGuid():N}.ppsx");
                var originalPicker = editor.SelectFinalCopyAsync;
                int selections = 0;
                try
                {
                    editor.SelectFinalCopyAsync = request =>
                    {
                        if (request.DocumentId != snapshot.Document.Id || request.Revision != snapshot.Revision ||
                            request.SuggestedFormat != DocumentFormat.Ppsx)
                            throw new InvalidOperationException("The publishing request described the wrong draft.");
                        return Task.FromResult<PresentationPublishDestination?>(++selections == 1 ? null : new(path));
                    };
                    bool Ready() => FindButton(editor, b => b.AccessibleName == "发布只读放映副本" && b.IsEnabled) is not null;
                    await Click(editor, b => b.AccessibleName == "发布只读放映副本", "cancel publication");
                    await Until(() => selections == 1 && Ready(), "publication cancelled");
                    if (File.Exists(path)) throw new InvalidOperationException("Cancelling the picker wrote a file.");
                    await Click(editor, b => b.AccessibleName == "发布只读放映副本", "publish final copy");
                    await Until(() => selections == 2 && File.Exists(path) && Ready(), "publication finished");
                    await Click(editor, b => b.AccessibleName == "关闭放映保护", "close protection");
                    await Until(() => FindButton(editor, b => b.AccessibleName == "发布只读放映副本") is null, "collapse protection");
                    await _model.OpenPathAsync(path, remember: false);
                    await Until(() => _model.ActiveTab?.Session is { IsReadOnly: true, SourceFormat: DocumentFormat.Ppsx },
                        "open final slideshow");
                    var viewing = _model.ActiveTab!;
                    var reader = (PowerPointEditor)viewing.Editor;
                    await Click(reader, b => b.AccessibleName == "查看放映保护", "check read-only protection");
                    await Until(() => LifetimePart<TextBlock>(reader, "PART_ProtectionHeading") is { IsVisible: true, Text: "最终版 · 只读" } &&
                        LifetimePart<TextBlock>(reader, "PART_ProtectionSignature")?.Text == "未检测到文档签名" &&
                        LifetimePart<TextBlock>(reader, "PART_ProtectionPassword")?.Text == "未检测到密码" &&
                        FindButton(reader, b => b.AccessibleName == "查找只读演示文稿" && b.IsEnabled) is not null, "read-only toolbar");
                    if (FindButton(reader, b => b.AccessibleName is "发布只读放映副本" or "管理幻灯片分节" ||
                        b.Content is "排练计时" or "新建幻灯片" or "应用") is not null ||
                        LifetimePart<TextBox>(reader, "PART_DeckNotes") is not { IsReadOnly: true, PlaceholderText: "此页无演讲备注" })
                        throw new InvalidOperationException("A read-only presentation offered authoring controls.");
                    var rail = LifetimePart<ScrollViewer>(WorkspaceView, "PART_TabScroll")!;
                    var tabs = LifetimePart<WorkItemsControl>(WorkspaceView, "PART_OpenTabs")!;
                    string previousWidth = Px(ActualWidth), previousHeight = Px(ActualHeight);
                    bool Fits()
                    {
                        if (tabs.ItemContainerGenerator.ContainerFromItem(viewing) is not FrameworkElement item) return false;
                        double x = item.TranslatePoint(default, rail).X;
                        return rail.ScrollableWidth > 0 && x >= -1 && x + item.ActualWidth <= rail.ViewportWidth + 1;
                    }
                    try
                    {
                        await X("windowsize", id, Px(990), Px(700));
                        await Until(() => ActualWidth < 1010 && Fits(), "fit active slideshow tab after resize");
                        rail.ScrollToHorizontalOffset(0);
                        await LifetimeIdleAsync();
                        if (rail.HorizontalOffset > 1 || _model.ActiveTab != viewing)
                            throw new InvalidOperationException("The tab rail overrode manual scrolling.");
                        var later = LifetimePart<WorkButton>(WorkspaceView, "PART_LaterTabs")!;
                        if (!later.IsEnabled || !later.IsVisible || !later.Focus())
                            throw new InvalidOperationException("Tab navigation was unavailable to the keyboard.");
                        await Press("Return");
                        await Until(() => rail.HorizontalOffset > 0.5 && _model.ActiveTab == viewing,
                            "browse clipped document titles from the keyboard");
                        rail.ScrollToHorizontalOffset(0);
                        await LifetimeIdleAsync();
                        var tabOrder = _model.Tabs.ToArray();
                        var leading = (FrameworkElement)tabs.ItemContainerGenerator.ContainerFromItem(tabOrder[0])!;
                        var grabTab = leading.TranslatePoint(new(leading.ActualWidth * .4, leading.ActualHeight * .5), this);
                        var edge = rail.TranslatePoint(new(rail.ViewportWidth - 3, rail.ActualHeight * .5), this);
                        await X("mousemove", "--window", id, Px(grabTab.X), Px(grabTab.Y), "mousedown", "1");
                        try
                        {
                            await X("mousemove", "--window", id, Px(grabTab.X + 18), Px(grabTab.Y));
                            await Until(() => WorkspaceView.IsMouseCaptured && tabOrder[0].IsDragging, "capture document tab drag");
                            await X("mousemove", "--window", id, Px(edge.X), Px(edge.Y));
                            await Until(() => rail.HorizontalOffset >= rail.ScrollableWidth - 1 && Fits(),
                                "auto-scroll a dragged document to the far end");
                            await X("key", "Escape");
                            await Until(() => !WorkspaceView.IsMouseCaptured && !tabOrder[0].IsDragging, "cancel document tab drag");
                        }
                        finally { await X("mouseup", "1"); }
                        if (!tabOrder.SequenceEqual(_model.Tabs) || viewing != _model.ActiveTab)
                            throw new InvalidOperationException("Canceling a drag changed the active document or the tab order.");
                        Console.WriteLine("WORKS_TAB_EDGE_DRAG_OK");
                        Console.WriteLine("WORKS_ACTIVE_TAB_RESIZE_OK");
                    }
                    finally
                    {
                        await X("windowsize", id, previousWidth, previousHeight);
                    }
                    await Until(() => Px(ActualWidth) == previousWidth, "restore presentation viewport");
                    await Click(reader, b => b.AccessibleName == "关闭放映保护", "close read-only panel");
                    await _model.CloseTabAsync(viewing);
                    // An ordinary, unmarked slideshow should also remain read-only when launched for presentation.
                    await AtomicFile.WriteAsync(path, true, (stream, token) => DocumentStore.WriteCopyAsync(deck, stream,
                        DocumentFormat.Ppsx, cancellationToken: token));
                    await _model.OpenPathAsync(path, remember: false, autoShow: true);
                    var launched = _model.ActiveTab!;
                    if (launched.Editor is not PowerPointEditor player || !launched.Session.IsReadOnly ||
                        launched.Session.Snapshot.Document is not PresentationDocument { IsEditRestricted: false })
                        throw new InvalidOperationException("The slideshow did not open as an independent read-only session.");
                    var baseline = launched.Session.Snapshot;
                    await LifetimeIdleAsync();
                    _model.StartInitialSlideShow(path);
                    await Until(() => player.IsPresenting, "launch full-screen slideshow");
                    await LifetimeIdleAsync();
                    var audience = (await X("search", "--onlyvisible", "--name", "Jalium Works"))
                        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Single(handle => handle != id);
                    await X("windowfocus", "--sync", audience);
                    await Press("Escape");
                    await Until(() => !player.IsPresenting, "exit full-screen slideshow");
                    await X("windowfocus", "--sync", id);
                    if (!launched.Session.IsReadOnly || launched.Session.IsDirty || launched.Session.Snapshot != baseline ||
                        FindButton(player, b => b.Content is "新建幻灯片" or "排练计时") is not null)
                        throw new InvalidOperationException("Exiting a slideshow enabled editing or modified the presentation.");
                    await _model.CloseTabAsync(launched);
                    Console.WriteLine("WORKS_READONLY_SLIDESHOW_EXIT_OK");
                    if (!ReferenceEquals(snapshot.Document, deck.Snapshot.Document) || deck.IsReadOnly || snapshot.Revision != deck.Snapshot.Revision)
                        throw new InvalidOperationException("Publishing modified the source presentation.");
                    Console.WriteLine("WORKS_PRESENTATION_PROTECTION_DESKTOP_OK");
                }
                finally
                {
                    editor.SelectFinalCopyAsync = originalPicker;
                    File.Delete(path);
                }
            }

            async Task CheckAdministration()
            {
                var tenant = Guid.NewGuid();
                var admin = Guid.NewGuid();
                var member = Guid.NewGuid();
                var now = DateTimeOffset.UtcNow;
                var ceiling = new RemoteTenantPolicy(24, 2048, 256, true, true, []);
                var previous = new RemotePolicyRevision(0, DateTimeOffset.UnixEpoch, Guid.Empty, Guid.Empty, Guid.Empty, null, ceiling);
                var current = new RemotePolicyRevision(1, now, admin, Guid.NewGuid(), Guid.NewGuid(), null, ceiling with { ActiveJobs = 12 });
                var snapshot = new RemoteAdministration(tenant, admin, now, "0.1.0", true, 2, 4, 7, 2, 93L << 20,
                    new(3, 2, 18, 1, 0, 1274L << 20,
                        [new(Guid.NewGuid(), member, "Pdf", WorksJobState.Running, now, 1, null, false),
                         new(Guid.NewGuid(), admin, "Png", WorksJobState.Succeeded, now.AddMinutes(-3), 1, null, false),
                         new(Guid.NewGuid(), member, "Docx", WorksJobState.Failed, now.AddMinutes(-5), 2, "TASK_TIMEOUT", true)]),
                    ceiling, current.Policy, [current, previous], [new(admin, "周岚", true), new(member, "陈林", false)],
                    [new(now, admin, RemoteServiceOperation.ChangeTenantPolicy, RemoteAuditStage.Responded, 200, null, current.TraceId, 1),
                     new(now.AddMinutes(-5), member, RemoteServiceOperation.ExecuteConversion, RemoteAuditStage.WorkerFailed, null, "TASK_TIMEOUT", Guid.NewGuid(), null)]);
                var panel = new WorksServiceConsole { Snapshot = snapshot, Width = 816, Height = 510 };
                var dialog = new ContentDialog { Title = "服务控制台", Content = panel, Width = 870, CloseButtonText = "关闭" };
                int requests = 0;
                RemotePolicyChange? submitted = null;
                panel.Requested += (_, args) => { requests++; submitted = args.Change; };
                bool opened = false;
                dialog.Opened += (_, _) => opened = true;
                var shown = ShowContentDialogAsync(dialog);
                try
                {
                    async Task Hit(string name)
                    {
                        await Until(() => FindButton(panel, button => button.IsEnabled && button.AccessibleName == name) is not null, name);
                        await Click(panel, button => button.AccessibleName == name, name);
                    }
                    string? Text(string name) => LifetimePart<TextBlock>(panel, name)?.Text;
                    await Until(() => opened && panel.IsVisible && Text("PART_ConsoleActiveValue") == "5 / 12", "service overview");
                    await Hit("服务配额与开关");
                    await Until(() => LifetimePart<TextBox>(panel, "PART_ConsoleActive") is { IsVisible: true, Text: "12" }, "quota field");
                    await LifetimeIdleAsync();
                    var field = LifetimePart<TextBox>(panel, "PART_ConsoleActive")!;
                    var point = field.TranslatePoint(new(15, 15), this);
                    await X("mousemove", "--window", id, Px(point.X), Px(point.Y), "click", "1");
                    await Press("ctrl+a");
                    await Press("0");
                    await Hit("核对策略修改");
                    await Until(() => Text("PART_ConsoleStatus")?.Contains("整数") == true, "reject invalid limit");
                    await X("mousemove", "--window", id, Px(point.X), Px(point.Y), "click", "1");
                    await Press("ctrl+a");
                    await Press("8");
                    await Hit("切换新上传");
                    await Hit("服务组织成员");
                    await Hit("暂停提交 陈林");
                    await Until(() => FindButton(panel, button => button.AccessibleName == "恢复提交 陈林") is not null, "suspend member");
                    await Hit("核对策略修改");
                    await Until(() => Text("PART_ConsoleComparison")?.Contains("3 项变更") == true &&
                        LifetimePart<Grid>(panel, "PART_ConsoleSurface")?.ActualWidth > 800, "review changed fields");
                    await Hit("取消策略确认");
                    if (requests != 0) throw new InvalidOperationException("Preview or cancel sent a policy change.");
                    await Hit("核对策略修改");
                    await Hit("确认提交策略");
                    await Until(() => requests == 1, "submit policy once");
                    if (submitted is not { BaseRevision: 1, Policy: { ActiveJobs: 8, UploadsEnabled: false } policy } ||
                        submitted.TenantId != tenant || policy.SuspendedMembers is not [var paused] || paused != member)
                        throw new InvalidOperationException("The policy differs from the review.");
                    panel.ReportFailure("策略已由其他管理员更新。");
                    await Until(() => Text("PART_ConsoleStatus")?.Contains("请刷新") == true, "stale policy response");
                    await Hit("刷新服务控制台");
                    await Until(() => requests == 2 && submitted is null, "refresh after conflict");
                    panel.Snapshot = snapshot with { SampledAt = now.AddMinutes(1) };
                    await Hit("服务变更历史");
                    await Hit("恢复策略版本 0");
                    await Hit("确认提交策略");
                    await Until(() => requests == 3 && submitted is { RestoreRevision: 0, BaseRevision: 1, Policy: null }, "restore policy");
                    Console.WriteLine("WORKS_ADMINISTRATION_DESKTOP_OK");
                }
                finally { dialog.Hide(); await shown; }
            }

            async Task Click(DependencyObject root, Predicate<WorkButton> match, string label)
            {
                step = "click " + label;
                await LifetimeIdleAsync();
                var button = FindButton(root, match) ?? throw new InvalidOperationException("Could not locate " + label);
                var point = button.TranslatePoint(new(button.ActualWidth / 2, button.ActualHeight / 2), this);
                await X("mousemove", "--window", id, Px(point.X), Px(point.Y), "click", "1");
            }

            async Task Undo()
            {
                await Press("ctrl+z");
                await Until(() => !Formatted() && body.Document.GetText().Trim() == line, "undo format");
                await Press("ctrl+a");
                await Until(() => body.Selection.Text.Trim() == line, "restore selection");
            }
        }
        catch (Exception error)
        {
            var view = WorkspaceView.Palette;
            Console.Error.WriteLine($"Command verification failed at {step}. Query={palette.Query} Open={palette.IsOpen} " +
                $"Field={view?.QueryBox?.Text} Focus={view?.QueryBox?.IsKeyboardFocused} Selection={palette.SelectedLabel} " +
                $"Feedback={palette.Feedback}. {error}");
        }
        Application.Current!.Shutdown(exitCode);

        async Task Show()
        {
            await Press("ctrl+shift+p");
            await Until(() => palette.IsOpen && WorkspaceView.Palette is { IsVisible: true, QueryBox.IsKeyboardFocused: true } &&
                palette.Rows.Length > 0, "open search");
        }

        async Task Search(string query, string expected)
        {
            await X("type", "--delay", "45", query);
            await Until(() => palette.Query == query && palette.SelectedLabel == expected, "search " + query);
        }

        async Task Press(string key)
        {
            step = key;
            await X("key", "--clearmodifiers", key);
            await Task.Delay(160);
        }

        async Task Until(Func<bool> ready, string phase)
        {
            step = phase;
            for (int i = 0; i < 100; i++)
            {
                if (ready()) return;
                await Task.Delay(50);
            }
            throw new TimeoutException(phase);
        }

        static WorkButton? FindButton(DependencyObject node, Predicate<WorkButton> match)
        {
            if (node is WorkButton { IsVisible: true, ActualWidth: > 0 } button && match(button)) return button;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                if (FindButton(VisualTreeHelper.GetChild(node, i)!, match) is { } result) return result;
            return null;
        }

        static async Task<string> X(params string[] args)
        {
            var start = new ProcessStartInfo("xdotool") { UseShellExecute = false, RedirectStandardOutput = true };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start xdotool");
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(6));
            if (process.ExitCode != 0) throw new InvalidOperationException("xdotool failed for " + args[0]);
            return await process.StandardOutput.ReadToEndAsync();
        }
    }
}
#endif
