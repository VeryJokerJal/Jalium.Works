#if WORKS_VERIFY_EDITOR_LIFETIME
using System.Collections.Immutable;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

public partial class WorksWindow
{
    private async Task VerifyLinkedChartWorkbookAsync(string profile)
    {
        string workbookPath = Path.Combine(profile, "门店经营数据.xlsx");
        string presentationPath = Path.Combine(profile, "运营简报.pptx");
        var workbookSheet = Worksheet.Create("门店数据");
        await WriteSourceAsync(28);

        var chartId = Guid.NewGuid();
        var chart = new SlideChart(WorksheetChartKind.Column, "渠道订单", ["试算"], [new("线上", [1d], "#7355C6")]);
        var slide = DocumentFactory.CreateSlide() with
        {
            Background = "#F8F7FC",
            Objects =
            [
                new(Guid.NewGuid(), SlideObjectKind.Text, new(73, 47, 780, 56), "门店运营简报", PointSize: 35, Bold: true),
                new(chartId, SlideObjectKind.Chart, new(75, 124, 806, 350)) { Chart = chart }
            ]
        };
        await using (var draft = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide])))
        {
            await PowerPointSdk.LinkChartWorkbookAsync(draft, slide.Id, chartId, workbookPath, workbookSheet.Name, new(new(0, 0), new(4, 2)));
            await draft.SaveAsync(presentationPath);
        }

        File.Delete(workbookPath);
        await _model.OpenPathAsync(presentationPath, remember: false, autoShow: true);
        await WaitAsync(() => _model.ActiveTab is { Editor: PowerPointEditor } tab && tab.Session.Path == presentationPath,
            "open the linked presentation with the workbook missing");
        var tab = _model.ActiveTab!;
        var editor = (PowerPointEditor)tab.Editor;
        if (!editor.LocateCompatibilityTarget(new(slide.Id, chartId)))
            throw new InvalidOperationException("The linked chart could not be selected.");
        await WaitAsync(() => Find<WorkButton>(editor, button => button.Content is "编辑图表" && button.IsEnabled) is not null,
            "linked chart selection");
        Find<WorkButton>(editor, button => button.Content is "编辑图表")!.PerformClick();
        await WaitAsync(() => LifetimePart<SlideChartPane>(editor, "PART_SlideCharts") is { IsVisible: true } ready &&
            LifetimePart<ChartWorkbookSourceCard>(ready, "PART_ChartWorkbookSource") is { } sourceCard &&
            LifetimePart<TextBlock>(sourceCard, "PART_ChartWorkbookName")?.Text == "门店经营数据.xlsx" &&
            LifetimePart<TextBlock>(sourceCard, "PART_ChartWorkbookCache")?.Text.StartsWith("缓存于", StringComparison.Ordinal) == true &&
            Find<TextBox>(ready, box => box.Text == "1 月" && box.IsReadOnly) is not null,
            "render the offline cache and source state");
        var pane = LifetimePart<SlideChartPane>(editor, "PART_SlideCharts")!;
        var card = LifetimePart<ChartWorkbookSourceCard>(pane, "PART_ChartWorkbookSource")!;
        Console.WriteLine("WORKS_LINKED_CHART_WORKBOOK_PANEL_READY");

        await using var session = new WorksSession(tab.Session, ownsSession: false);
        if (session.SourceAccess.GetHistory().Length != 0 || Chart().Series[0].Values[0] != 28)
            throw new InvalidOperationException("Opening the briefing attempted to read the linked file or lost its cache.");
        await WriteSourceAsync(53);
        await PowerPointSdk.RefreshChartWorkbookAsync(session, slide.Id, chartId, workbookPath);
        await WaitAsync(() => Find<TextBox>(pane, box => box.Text == "53" && box.IsReadOnly) is not null, "show the refreshed values");

        LifetimePart<WorkButton>(card, "PART_EmbedChartWorkbook")!.PerformClick();
        await WaitAsync(() => Chart().WorkbookLink is null && Find<TextBox>(pane, box => box.Text == "53" && !box.IsReadOnly) is not null,
            "embed the cache and enable editing");
        tab.UndoCommand.Execute(null);
        await WaitAsync(() => Chart().WorkbookLink is { CanRefresh: true } &&
            LifetimePart<WorkButton>(card, "PART_RefreshChartWorkbook") is { IsVisible: true, IsEnabled: true },
            "restore the external source with undo");
        Console.WriteLine("WORKS_LINKED_CHART_WORKBOOK_DESKTOP_OK");

        SlideChart Chart() => PowerPointSdk.GetChart(session, slide.Id, chartId);

        Task WriteSourceAsync(int orders)
        {
            var cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(new(0, 0), new("月份")).Add(new(0, 1), new("线上")).Add(new(0, 2), new("到店"));
            for (int row = 1; row <= 4; row++)
                cells = cells.Add(new(row, 0), new($"{row} 月"))
                    .Add(new(row, 1), new((orders + row - 1).ToString(System.Globalization.CultureInfo.InvariantCulture)))
                    .Add(new(row, 2), new((row * 6 + 22).ToString(System.Globalization.CultureInfo.InvariantCulture)));
            var book = new WorkbookDocument(Guid.NewGuid(), [workbookSheet with { Cells = cells }]);
            return DocumentStore.SaveFileAsync(new DocumentSession(book), workbookPath);
        }
    }
}
#endif
