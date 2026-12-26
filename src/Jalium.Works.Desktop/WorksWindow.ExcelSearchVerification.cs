#if WORKS_VERIFY_EDITOR_LIFETIME
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

public partial class WorksWindow
{
    private async Task VerifyWorksheetSearchAsync(string profile)
    {
        var budget = SampleSheet("预算", "FY26 采购", "FY26A 试算", " FY27 调整");
        var sales = SampleSheet("销售", "FY28 华东", "𐐀FY26", "FY29华南");
        string path = Path.Combine(profile, "年度经营预算.xlsx");
        await using (var seed = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [budget, sales])))
            await seed.SaveAsync(path);
        await _model.OpenPathAsync(path, remember: false, autoShow: true);
        await WaitAsync(() => _model.ActiveTab is { Editor: ExcelEditor } tab && tab.Session.Path == path, "open the search workbook");
        var active = _model.ActiveTab!;
        var editor = (ExcelEditor)active.Editor;
        await WaitAsync(() => LifetimePart<CellGrid>(editor, "PART_Grid")?.Sheet is not null, "show the budget sheet");
        var grid = Part<CellGrid>("PART_Grid");
        var before = active.Session.Snapshot;
        grid.Focus();
        await SendClipboardShortcutAsync("ctrl+h");
        await WaitAsync(() => Part<TextBox>("PART_SheetSearch").IsKeyboardFocusWithin &&
            Part<TextBox>("PART_SheetReplacement").IsVisible, "focus workbook search in replacement mode");
        var query = Part<TextBox>("PART_SheetSearch");
        var replacement = Part<TextBox>("PART_SheetReplacement");
        var results = Part<ListBox>("PART_ExcelSearchResults");
        var settings = Part<WorkButton>("PART_SheetSearchOptions");
        var preview = Part<WorkButton>("PART_PreviewSheetReplacement");
        var confirm = Part<WorkButton>("PART_ConfirmSheetReplacement");
        settings.PerformClick();
        var pattern = Part<ComboBox>("PART_SheetSearchPattern");
        await WaitAsync(() => pattern.IsVisible && settings.IsCurrent, "show workbook matching options");
        Part<ComboBox>("PART_SheetSearchScope").SelectedIndex = 1;
        pattern.SelectedIndex = 2;
        Part<CheckBox>("PART_SheetSearchWholeWord").IsChecked = true;
        query.SetCurrentValue(TextBox.TextProperty, @"FY\d{2}");
        replacement.SetCurrentValue(TextBox.TextProperty, "本年度");
        await WaitAsync(() => results.Items.Count == 3 && preview.IsEnabled, "match complete year codes across two sheets");
        preview.PerformClick();
        await WaitAsync(() => !settings.IsCurrent && results.IsVisible &&
            confirm is { IsVisible: true, IsEnabled: true, Content: "替换 3 个" }, "preview exactly three workbook edits");
        if (!ReferenceEquals(before, active.Session.Snapshot)) throw new InvalidOperationException("Search preview changed the workbook.");
        Width = 1010;
        Height = 676;
        await WaitAsync(() => ActualHeight <= 690 && results.ActualHeight >= 75 &&
            results.ItemContainerGenerator.ContainerFromItem(results.Items[0]!) is FrameworkElement { ActualHeight: > 40 },
            "keep the first preview visible in a short window");
        await LifetimeIdleAsync();
        var first = (FrameworkElement)results.ItemContainerGenerator.ContainerFromItem(results.Items[0]!)!;
        double top = first.TranslatePoint(default, results).Y;
        double bottom = top + first.ActualHeight;
        if (top < -1 || bottom > results.ActualHeight + 1 || results.TranslatePoint(default, confirm).Y + bottom > 1)
            throw new InvalidOperationException($"The replacement preview is clipped ({top}, {bottom} in {results.ActualHeight}).");
        confirm.PerformClick();
        await WaitAsync(() => active.Session.Snapshot.Document is WorkbookDocument book &&
            book.Sheets[0].Cells[new(1, 0)].Input == "本年度 采购" &&
            book.Sheets[0].Cells[new(2, 0)].Input == "FY26A 试算" &&
            book.Sheets[0].Cells[new(3, 0)].Input == " 本年度 调整" &&
            book.Sheets[1].Cells[new(1, 0)].Input == "本年度 华东" &&
            book.Sheets[1].Cells[new(2, 0)].Input == "𐐀FY26" &&
            book.Sheets[1].Cells[new(3, 0)].Input == "FY29华南", "apply only whole-word replacements");
        query.Focus();
        await SendClipboardShortcutAsync("Escape");
        await WaitAsync(() => !query.IsVisible && grid.IsKeyboardFocusWithin, "return focus to the worksheet");
        await SendClipboardShortcutAsync("ctrl+z");
        await WaitAsync(() => ReferenceEquals(active.Session.Snapshot.Document, before.Document), "undo all workbook replacements together");
        Console.WriteLine("WORKS_EXCEL_REGEX_SEARCH_DESKTOP_OK");

        T Part<T>(string name) where T : FrameworkElement =>
            LifetimePart<T>(editor, name) ?? throw new InvalidOperationException($"Missing worksheet search template part {name}.");

        static Worksheet SampleSheet(string name, params string[] rows)
        {
            var sheet = Worksheet.Create(name);
            var cells = sheet.Cells.ToBuilder();
            cells.Add(new(0, 0), new("项目"));
            cells.Add(new(0, 1), new("预算金额"));
            for (int index = 0; index < rows.Length; index++)
            {
                cells.Add(new(index + 1, 0), new(rows[index]));
                cells.Add(new(index + 1, 1), new(((index + 1) * 12000).ToString(System.Globalization.CultureInfo.InvariantCulture)));
            }
            return sheet with { Cells = cells.ToImmutable() };
        }
    }
}
#endif
