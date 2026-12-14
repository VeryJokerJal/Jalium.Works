#if WORKS_VERIFY_EDITOR_LIFETIME
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

namespace Jalium.Works.Desktop;

public partial class WorksWindow
{
    private async Task VerifyChartClipboardAsync(string profile)
    {
        const string color = "#8059C8";
        const string description = "发布批次的实际交付数量";
        string sourcePath = Path.Combine(profile, "发布批次.xlsx");
        string wordPath = Path.Combine(profile, "发布纪要.docx");
        string slidesPath = Path.Combine(profile, "发布评审.pptx");
        var sheet = Worksheet.Create("批次") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(new(0, 0), new("阶段")).Add(new(0, 1), new("实际"))
                .Add(new(1, 0), new("预览")).Add(new(1, 1), new("=12+6"))
                .Add(new(2, 0), new("试点")).Add(new(2, 1), new("27", CellValueKind.Number))
                .Add(new(3, 0), new("正式")).Add(new(3, 1), new("42", CellValueKind.Number))
        };
        await using (var workbook = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet])))
        {
            var chart = ExcelSdk.CreateChart(workbook, sheet.Id, new(new(0, 0), new(3, 1)), WorksheetChartKind.Column, "发布进度");
            chart = chart with
            {
                Series = [chart.Series[0] with { Formatting = new(color) }],
                Formatting = new(Description: description)
            };
            workbook.ApplyCommands(new(workbook.DocumentId, 0, Guid.NewGuid(), "chart clipboard fixture",
                [new SetWorksheetChart(sheet.Id, chart.Id, chart)]));
            await workbook.SaveAsync(sourcePath);
        }

        var anchor = TextParagraph.Create("以下图表展示发布各阶段的交付数量。");
        await using (var word = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(),
            [TextParagraph.Create("发布纪要", ParagraphRole.Title), anchor], new())))
            await word.SaveAsync(wordPath);
        await using (var slides = PowerPointSdk.Create())
            await slides.SaveAsync(slidesPath);

        var excel = await OpenAsync<ExcelEditor>(sourcePath);
        await OpenInsertAsync(excel);
        await ClickAsync(excel, "PART_ToggleCharts");
        await ClickAsync(excel, "PART_CopyWorksheetChart");
        await WaitAsync(() => ClipboardChart() is { AlternateText: description, Chart.Title: "发布进度" }, "copy the Excel worksheet chart");

        var wordEditor = await OpenAsync<WordEditor>(wordPath);
        var wordTab = _model.ActiveTab!;
        await OpenInsertAsync(wordEditor);
        await WaitAsync(() => Find<WorkButton>(wordEditor, button => button.Content is "图形" && button.IsEnabled) is not null,
            "open the Word figure tools");
        Find<WorkButton>(wordEditor, button => button.Content is "图形")!.PerformClick();
        if (!wordEditor.LocateCompatibilityTarget(new(anchor.Id)))
            throw new InvalidOperationException("The Word chart paste could not locate its body paragraph.");
        var initial = wordTab.Session.Snapshot;
        await ClickAsync(wordEditor, "PART_PasteWordChart");
        var review = await ReviewAsync();
        Console.WriteLine("WORKS_CHART_CLIPBOARD_REVIEW_READY");
        LifetimePart<Button>(review, "PART_CloseButton")!.PerformClick();
        await WaitAsync(() => FindReview() is null, "cancel the editable chart paste");
        if (!ReferenceEquals(wordTab.Session.Snapshot, initial))
            throw new InvalidOperationException("Canceling the Word chart paste changed the document.");

        await ClickAsync(wordEditor, "PART_PasteWordChart");
        LifetimePart<Button>(await ReviewAsync(), "PART_PrimaryButton")!.PerformClick();
        await WaitAsync(() => wordTab.Session.Snapshot.Document is TextDocument { Figures: [{ Root.Chart: not null } figure] } &&
            figure.AnchorParagraphId == anchor.Id && figure.Root.Chart.Series[0] is { Color: color } &&
            LifetimePart<WordChartDataPane>(wordEditor, "PART_ChartData") is { IsVisible: true }, "insert the reviewed Word chart");
        var wordChart = ((TextDocument)wordTab.Session.Snapshot.Document).Figures[0].Root.Id;
        if (!await _model.SaveAsync(wordTab, saveAs: false))
            throw new InvalidOperationException("The pasted Word chart could not be saved to the current file.");
        var wordData = LifetimePart<WordChartDataPane>(wordEditor, "PART_ChartData")!;
        await WaitAsync(() => Find<TextBox>(wordData, box => !box.IsReadOnly && box.Text == "18") is not null,
            "find the editable Word chart value");
        Find<TextBox>(wordData, box => !box.IsReadOnly && box.Text == "18")!.Text = "24";
        await ClickAsync(wordData, "PART_ApplyChart");
        await WaitAsync(() => wordTab.Session.Snapshot.Document is TextDocument { Figures: [{ Root.Chart: { } chart }] } &&
            chart.Series[0].Values[0] == 24, "apply the Word chart data edit");
        if (!await _model.SaveAsync(wordTab, saveAs: false) || wordTab.Session.IsDirty)
            throw new InvalidOperationException("The Word chart data edit could not be saved in place.");
        await using (var savedWord = await WordSdk.OpenAsync(wordPath))
            if (WordSdk.GetChart(savedWord, wordChart).Series[0].Values[0] != 24)
                throw new InvalidOperationException("The saved Word chart did not retain its edited data.");
        wordTab.UndoCommand.Execute(null);
        await WaitAsync(() => wordTab.Session.Snapshot.Document is TextDocument { Figures: [{ Root.Chart: { } chart }] } &&
            chart.Series[0].Values[0] == 18, "undo the Word chart data edit");
        await ClickAsync(wordEditor, "PART_CopyWordChart");
        await WaitAsync(() => ClipboardChart() is { AlternateText: description, Chart.Series.Length: 1, Notices.IsEmpty: true },
            "copy the editable chart from Word");

        var presentation = await OpenAsync<PowerPointEditor>(slidesPath);
        var slidesTab = _model.ActiveTab!;
        await ClickAsync(presentation, "PART_PasteSlideChart");
        LifetimePart<Button>(await ReviewAsync(), "PART_SecondaryButton")!.PerformClick();
        await WaitAsync(() => slidesTab.Session.Snapshot.Document is PresentationDocument { Slides: [{ Objects: [{ Chart: { } chart }] }] } &&
            chart.Series[0].Values.SequenceEqual(new double?[] { 18, 27, 42 }) && chart.Series[0].Color is null,
            "match the PowerPoint theme and preserve the chart values");
        var chartSlide = ((PresentationDocument)slidesTab.Session.Snapshot.Document).Slides[0];
        var slideChart = chartSlide.Objects[0].Id;
        if (!await _model.SaveAsync(slidesTab, saveAs: false))
            throw new InvalidOperationException("The pasted PowerPoint chart could not be saved to the current file.");
        var slideData = LifetimePart<SlideChartPane>(presentation, "PART_SlideCharts")!;
        await WaitAsync(() => Find<TextBox>(slideData, box => !box.IsReadOnly && box.Text == "18") is not null,
            "find the editable PowerPoint chart value");
        Find<TextBox>(slideData, box => !box.IsReadOnly && box.Text == "18")!.Text = "33";
        await ClickAsync(slideData, "PART_ApplyChart");
        await WaitAsync(() => slidesTab.Session.Snapshot.Document is PresentationDocument { Slides: [{ Objects: [{ Chart: { } chart }] }] } &&
            chart.Series[0].Values[0] == 33, "apply the PowerPoint chart data edit");
        if (!await _model.SaveAsync(slidesTab, saveAs: false) || slidesTab.Session.IsDirty)
            throw new InvalidOperationException("The PowerPoint chart data edit could not be saved in place.");
        await using (var savedDeck = await PowerPointSdk.OpenAsync(slidesPath))
            if (PowerPointSdk.GetChart(savedDeck, chartSlide.Id, slideChart).Series[0].Values[0] != 33)
                throw new InvalidOperationException("The saved PowerPoint chart did not retain its edited data.");
        slidesTab.UndoCommand.Execute(null);
        await WaitAsync(() => slidesTab.Session.Snapshot.Document is PresentationDocument { Slides: [{ Objects: [{ Chart: { } chart }] }] } &&
            chart.Series[0].Values[0] == 18, "undo the PowerPoint chart data edit");
        await ClickAsync(presentation, "PART_CopySlideChart");
        await WaitAsync(() => ClipboardChart() is { AlternateText: description } copy && copy.Chart.Series[0].Color is null,
            "copy the editable chart from PowerPoint");
        slidesTab.UndoCommand.Execute(null);
        await WaitAsync(() => slidesTab.Session.Snapshot.Document is PresentationDocument { Slides: [{ Objects.IsEmpty: true }] },
            "undo the entire presentation chart paste");

        wordEditor = await OpenAsync<WordEditor>(wordPath);
        await WaitAsync(() => LifetimePart<WordPageView>(wordEditor, "PART_PageView") is { IsVisible: true } page &&
            Find<WorkButton>(page, button => button.Content is "编辑页面" && button.IsEnabled) is not null, "return to the fixed Word page");
        var pageView = LifetimePart<WordPageView>(wordEditor, "PART_PageView")!;
        Find<WorkButton>(pageView, button => button.Content is "编辑页面")!.PerformClick();
        await WaitAsync(() => pageView.ChartPastePosition is not null, "locate the fixed-page chart insertion point");
        if (!wordEditor.TryPasteFixedPageChart(pageView)) throw new InvalidOperationException("The fixed Word page did not accept the chart clipboard.");
        LifetimePart<Button>(await ReviewAsync(), "PART_PrimaryButton")!.PerformClick();
        await WaitAsync(() => wordTab.Session.Snapshot.Document is TextDocument { Figures.Length: 2 },
            "paste the presentation chart into the fixed Word page");

        excel = await OpenAsync<ExcelEditor>(sourcePath);
        var excelTab = _model.ActiveTab!;
        var target = new CellAddress(6, 0);
        await WaitAsync(() => LifetimePart<CellGrid>(excel, "PART_Grid")?.Sheet?.Id == sheet.Id, "find the Excel paste destination");
        var pasteGrid = LifetimePart<CellGrid>(excel, "PART_Grid")!;
        pasteGrid.Select(target, target, scroll: true);
        pasteGrid.Focus();
        await WaitAsync(() => pasteGrid.IsKeyboardFocused, "focus the Excel destination grid");
        var workbookBefore = excelTab.Session.Snapshot;
        await SendClipboardShortcutAsync("ctrl+v");
        var worksheetReview = await ReviewAsync();
        if (worksheetReview.Content is not WorksPasteReview { Summary: var summary } ||
            !summary.Contains("图表数据 1", StringComparison.Ordinal) || !summary.Contains(target.ToString(), StringComparison.Ordinal))
            throw new InvalidOperationException("The worksheet chart review did not identify the destination and source data sheet.");
        LifetimePart<Button>(worksheetReview, "PART_PrimaryButton")!.PerformClick();
        await WaitAsync(() => excelTab.Session.Snapshot.Document is WorkbookDocument { Sheets: [{ Charts.Length: 2 }, { Name: "图表数据 1" }] },
            "paste the presentation chart and its editable data into the workbook");
        var pastedBook = (WorkbookDocument)excelTab.Session.Snapshot.Document;
        var pastedChart = pastedBook.Sheets[0].Charts[^1];
        var dataSheet = pastedBook.Sheets[1];
        if (pastedChart.Anchor.From.Cell != target || pastedChart.Formatting?.Description != description ||
            excelTab.Session.Snapshot.Revision != workbookBefore.Revision + 1)
            throw new InvalidOperationException("The chart paste lost its cell location, description or atomic revision.");
        if (LifetimePart<WorkButton>(excel, "PART_ChartFormatting")?.IsVisible != true)
        {
            await OpenInsertAsync(excel);
            await ClickAsync(excel, "PART_ToggleCharts");
        }
        await ClickAsync(excel, "PART_ChartDataSource");
        await WaitAsync(() => LifetimePart<CellGrid>(excel, "PART_Grid") is { } grid &&
            grid.Sheet?.Id == dataSheet.Id && grid.Anchor == new CellAddress(1, 1) && grid.Display(new(1, 1)) == "18",
            "show the pasted chart's editable source cells");
        excelTab.Session.Execute(EditCommand.Create(excelTab.Session.Snapshot,
            new SetCells(dataSheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(1, 1), new("39", CellValueKind.Number))), "Verification"));
        await OpenSheetAsync(pastedBook.Sheets[0]);
        await WaitAsync(() => Find<WorksheetChartView>(excel, view => view.IsVisible && view.Projection is { } projection &&
            projection.Chart.Id == pastedChart.Id && projection.Series[0].Values.Points[0].Value == FormulaValue.Numeric(39)) is not null,
            "redraw the pasted chart after editing its worksheet data");
        using var savedWorkbook = new MemoryStream();
        var saved = await DocumentStore.WriteCopyAsync(excelTab.Session, savedWorkbook, DocumentFormat.Xlsx);
        savedWorkbook.Position = 0;
        await using (var reloaded = await ExcelSdk.OpenAsync(savedWorkbook, new("图表验证.xlsx")))
        {
            if (!saved.Preview.Notices.Any(item => item.Code == "XLS-PACKAGE-CHART-APPEND") ||
                ExcelSdk.GetDocument(reloaded).Sheets[0].Charts.Length != 2 ||
                ExcelSdk.CalculateChart(reloaded, sheet.Id, pastedChart.Id).Series[0].Values.Points[0].Value != FormulaValue.Numeric(39))
                throw new InvalidOperationException("The native XLSX save did not preserve the existing chart and the pasted data references.");
        }
        excelTab.UndoCommand.Execute(null);
        await WaitAsync(() => excelTab.Session.Snapshot.Document is WorkbookDocument { Sheets: [_, { } restored] } &&
            restored.Cells[new(1, 1)].Input == "18", "undo the chart's data edit");
        excelTab.UndoCommand.Execute(null);
        await WaitAsync(() => excelTab.Session.Snapshot.Document is WorkbookDocument { Sheets: [{ Charts.Length: 1 }] },
            "undo the worksheet chart and its data sheet together");
        Console.WriteLine("WORKS_EMBEDDED_CHART_EDIT_DESKTOP_OK");
        Console.WriteLine("WORKS_CHART_CLIPBOARD_DESKTOP_OK");

        async Task<T> OpenAsync<T>(string path) where T : DocumentPane
        {
            await _model.OpenPathAsync(path, remember: false, autoShow: true);
            await WaitAsync(() => _model.ActiveTab is { Editor: T } tab && tab.Session.Path == path, $"open {Path.GetFileName(path)}");
            return (T)_model.ActiveTab!.Editor;
        }

        async Task OpenInsertAsync(Control editor)
        {
            await WaitAsync(() => Find<WorkButton>(editor, button => button.Content is "插入") is not null, "find the insert tab");
            Find<WorkButton>(editor, button => button.Content is "插入")!.PerformClick();
        }

        async Task ClickAsync(Control editor, string part)
        {
            await WaitAsync(() => LifetimePart<WorkButton>(editor, part) is { IsVisible: true, IsEnabled: true }, $"find {part}");
            LifetimePart<WorkButton>(editor, part)!.PerformClick();
        }

        async Task OpenSheetAsync(Worksheet destination)
        {
            WorkButton? Button() => Find<WorkButton>(excel, button => button.AccessibleName == destination.Name &&
                button.IsVisible && button.IsEnabled);
            await WaitAsync(() => Button() is not null, $"find worksheet {destination.Name}");
            Button()!.PerformClick();
            await WaitAsync(() => LifetimePart<CellGrid>(excel, "PART_Grid")?.Sheet?.Id == destination.Id,
                $"open worksheet {destination.Name}");
        }

        async Task<ContentDialog> ReviewAsync()
        {
            await WaitAsync(() => FindReview()?.Content is WorksPasteReview review &&
                LifetimePart<WorksChartSurface>(review, "PART_ChartPreview") is { IsVisible: true, ActualWidth: > 150 } visual &&
                visual.Chart is { Title: "发布进度" } chart && chart.Series[0].Values[0] == 18, "render the chart paste preview");
            return FindReview()!;
        }

        ContentDialog? FindReview() => Find<ContentDialog>(this, dialog => dialog.Content is WorksPasteReview);
        WorksChartClipboard? ClipboardChart() => Clipboard.GetDataObject() is { } data ? WorksClipboardHost.ReadChart(data) : null;
    }

    private async Task SendClipboardShortcutAsync(string key)
    {
        var shortcut = new ProcessStartInfo("xdotool") { UseShellExecute = false };
        shortcut.ArgumentList.Add("windowfocus");
        shortcut.ArgumentList.Add("--sync");
        shortcut.ArgumentList.Add(((nuint)Handle).ToString(CultureInfo.InvariantCulture));
        shortcut.ArgumentList.Add("key");
        shortcut.ArgumentList.Add("--clearmodifiers");
        shortcut.ArgumentList.Add(key);
        using var input = Process.Start(shortcut) ?? throw new InvalidOperationException($"Could not send {key} to the editor.");
        await input.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(6));
        if (input.ExitCode != 0) throw new InvalidOperationException($"{key} did not reach the editor.");
    }
}
#endif
