#if WORKS_VERIFY_EDITOR_LIFETIME
using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

namespace Jalium.Works.Desktop;

public partial class WorksWindow
{
    private async Task VerifyWordLinkedChartAsync(string profile)
    {
        string workbookPath = Path.Combine(profile, "交付台账.xlsx");
        string documentPath = Path.Combine(profile, "季度交付纪要.docx");
        await WriteWorkbookAsync(34);

        var title = TextParagraph.Create("季度交付纪要", ParagraphRole.Title);
        var anchor = TextParagraph.Create("本季度按三个批次完成交付。图表取自项目台账。");
        var body = TextParagraph.Create("下季度计划在复盘后更新。");
        Guid chartId = Guid.NewGuid();
        var chart = new SlideChart(WorksheetChartKind.Column, "交付数量", ["初稿"],
            [new("实际", [1d], "#7355C6")], ShowDataLabels: true);
        var figure = new TextFigure(anchor.Id, new TextPictureAnchor(TextPictureHorizontalReference.Margin,
            TextPictureVerticalReference.Paragraph, 10, 28, Wrap: TextPictureWrap.TopAndBottom, AllowOverlap: false),
            new TextFigureNode(chartId, TextFigureKind.Chart, new(0, 0, 424, 250), "交付数量") { Chart = chart });
        await using (var draft = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [title, anchor, body], new()) { Figures = [figure] }))
        {
            await WordSdk.LinkChartWorkbookAsync(draft, chartId, workbookPath, "季度台账", new(new(0, 0), new(3, 1)));
            await draft.SaveAsync(documentPath);
        }

        File.Delete(workbookPath);
        await _model.OpenPathAsync(documentPath, remember: false, autoShow: true);
        await WaitAsync(() => _model.ActiveTab is { Editor: WordEditor } tab && tab.Session.Path == documentPath,
            "open a Word document with its linked workbook offline");
        var tab = _model.ActiveTab!;
        var editor = (WordEditor)tab.Editor;
        if (!editor.LocateCompatibilityTarget(new(anchor.Id, chartId)))
            throw new InvalidOperationException("The Word chart report target did not select the figure.");

        await WaitAsync(() => LifetimePart<WordPageView>(editor, "PART_PageView") is { IsVisible: true } &&
            Pane() is { IsVisible: true } pane && Card(pane) is { } card &&
            LifetimePart<TextBlock>(card, "PART_ChartWorkbookName")?.Text == "交付台账.xlsx" &&
            LifetimePart<TextBlock>(card, "PART_ChartWorkbookCache")?.Text.StartsWith("缓存于", StringComparison.Ordinal) == true &&
            Find<TextBox>(pane, box => box.Text == "34" && box.IsReadOnly) is not null &&
            PreviewValue(pane) == 34, "locate the Word chart and show its offline cache");
        Console.WriteLine("WORKS_WORD_LINKED_CHART_PANEL_READY");

        await using var session = new WorksSession(tab.Session, ownsSession: false);
        if (session.SourceAccess.GetHistory().Length != 0)
            throw new InvalidOperationException("Opening Word accessed the workbook without a refresh request.");
        await WriteWorkbookAsync(58);
        await WordSdk.RefreshChartWorkbookAsync(session, chartId, workbookPath);
        await WaitAsync(() => Pane() is { IsVisible: true } pane && PreviewValue(pane) == 58, "refresh the Word chart preview");
        await WaitAsync(() => Pane() is { } pane && Find<TextBox>(pane, box => box.Text == "58" && box.IsReadOnly) is not null,
            "show refreshed Word chart values in the data fields");

        var workbookCard = Card(Pane()!)!;
        var embed = LifetimePart<WorkButton>(workbookCard, "PART_EmbedChartWorkbook");
        if (embed is not { IsEnabled: true, IsVisible: true })
            throw new InvalidOperationException("The Word chart could not be embedded from the page view.");
        embed.PerformClick();
        await WaitAsync(() => WordSdk.GetChart(session, chartId).WorkbookLink is null &&
            Pane() is { } pane && Find<TextBox>(pane, box => box.Text == "58" && !box.IsReadOnly) is not null,
            "embed the Word chart cache and enable editing");
        tab.UndoCommand.Execute(null);
        await WaitAsync(() => WordSdk.GetChart(session, chartId).WorkbookLink is { CanRefresh: true } &&
            Pane() is { } pane && Card(pane) is { } card &&
            LifetimePart<WorkButton>(card, "PART_RefreshChartWorkbook") is { IsVisible: true, IsEnabled: true } &&
            Find<TextBox>(pane, box => box.Text == "58" && box.IsReadOnly) is not null, "restore the Word workbook link with undo");
        Console.WriteLine("WORKS_WORD_LINKED_CHART_DESKTOP_OK");

        WordChartDataPane? Pane() => LifetimePart<WordChartDataPane>(editor, "PART_ChartData");
        ChartWorkbookSourceCard? Card(WordChartDataPane pane) =>
            LifetimePart<ChartWorkbookSourceCard>(pane, "PART_ChartWorkbookSource");
        double? PreviewValue(WordChartDataPane pane) =>
            LifetimePart<WordChartSurface>(pane, "PART_ChartPreview")?.Chart?.Series[0].Values[0];

        async Task WriteWorkbookAsync(int units)
        {
            var sheet = Worksheet.Create("季度台账") with
            {
                Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                    .Add(new(0, 0), new("批次")).Add(new(0, 1), new("实际"))
                    .Add(new(1, 0), new("第一批")).Add(new(1, 1), new(units.ToString(CultureInfo.InvariantCulture), CellValueKind.Number))
                    .Add(new(2, 0), new("第二批")).Add(new(2, 1), new("42", CellValueKind.Number))
                    .Add(new(3, 0), new("第三批")).Add(new(3, 1), new("64", CellValueKind.Number))
            };
            await using var workbook = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
            await workbook.SaveAsync(workbookPath);
        }
    }
}
#endif
