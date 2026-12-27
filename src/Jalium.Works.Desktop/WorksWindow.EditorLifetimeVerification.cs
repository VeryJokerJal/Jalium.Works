#if WORKS_VERIFY_EDITOR_LIFETIME
using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Data;
using Jalium.UI.Threading;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Pdf;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

namespace Jalium.Works.Desktop;

public partial class WorksWindow
{
    private async Task VerifySdkEditorLifetimeAsync(string suite)
    {
        int exitCode = 1;
        var workspace = Content;
        try
        {
            string profile = Environment.GetEnvironmentVariable("JALIUM_WORKS_DATA")
                ?? throw new InvalidOperationException("Missing isolated workspace profile.");
            if (suite is "1" or "editors")
            {
                await VerifyWordBindingAsync();
                await VerifyCustomFunctionsAsync();
                await VerifyWorksheetChartsAsync();
                await VerifyEmbeddedChartGroupingAsync();
                await VerifyDiagramInspectorAsync();
                await VerifyClosedViewerAsync(new ExcelEditor(), ExcelSdk.Create(),
                    editor => LifetimePart<CellGrid>(editor, "PART_Grid")?.Sheet is not null);
                await VerifyClosedViewerAsync(new PowerPointEditor(), PowerPointSdk.Create(),
                    editor => LifetimePart<SlideStage>(editor, "PART_Stage") is { } stage &&
                        LifetimePart<SlideArtwork>(stage, "PART_SlideArtwork")?.Scene is not null);
                await VerifyClosedViewerAsync(new PdfReader(), await PdfSdk.OpenAsync(Path.Combine(profile, "lifetime.pdf")),
                    editor => LifetimePart<Image>(editor, "PART_PdfImage")?.Source is not null);
                Content = workspace;
                await LifetimeIdleAsync();
                Console.WriteLine("WORKS_SDK_EDITOR_LIFETIME_DESKTOP_OK");
            }
            if (suite is "1" or "workspace")
            {
                await VerifyTemplateGalleryAsync(profile);
                await VerifyFileSourcesAsync(profile);
                await VerifyCompatibilityReviewAsync(profile);
                await VerifyLinkedChartWorkbookAsync(profile);
                await VerifyWordLinkedChartAsync(profile);
            }
            if (suite is "1" or "charts") await VerifyChartClipboardAsync(profile);
            if (suite is "1" or "shapes") await VerifyShapeClipboardAsync(profile);
            if (suite is "1" or "search") await VerifyWorksheetSearchAsync(profile);
            exitCode = 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Native editor verification failed ({suite}): {error}");
        }
        finally
        {
            Content = workspace;
        }
        Application.Current!.Shutdown(exitCode);
    }

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(LifetimeHost))]
    private async Task VerifyWordBindingAsync()
    {
        await using var first = WordSession("First session");
        await using var second = WordSession("Second session");
        await using var third = WordSession("Third session");
        using var observer = new LifetimeObserver();

        // Keep the UI dispatcher from draining the old change until after A -> B -> A.
        observer.SdkSession = first;
        Task.Run(() =>
        {
            var snapshot = first.GetSnapshot();
            first.ApplyCommands(new ApplyRequest(first.DocumentId, snapshot.Revision, Guid.NewGuid(), "verification",
                [new ReplaceParagraphs([TextParagraph.Create("Updated first session")])]));
        }).GetAwaiter().GetResult();
        observer.SdkSession = second;
        observer.SdkSession = first;
        int attachedRefreshes = observer.Refreshes;
        await LifetimeIdleAsync();
        if (observer.Refreshes != attachedRefreshes || observer.ShownRevision != first.GetSnapshot().Revision)
            throw new InvalidOperationException("An old queued revision refreshed a later binding to the same session.");

        using var editor = new WordEditor();
        var host = new LifetimeHost { Current = first };
        var expression = BindingOperations.SetBinding(editor, DocumentPane.SdkSessionProperty,
            new Binding(nameof(LifetimeHost.Current)) { Source = host, Mode = BindingMode.TwoWay });
        Content = editor;
        await LifetimeIdleAsync();
        if (!DisplaysWord(editor, "Updated first session"))
            throw new InvalidOperationException("The Word template did not display the bound SDK document.");
        var bold = editor.GetEditorCommands().Single(item => item.Id == "word.bold");
        var text = LifetimePart<RichTextBox>(editor, "PART_Text")!;
        long beforeFormat = first.GetSnapshot().Revision;
        text.Focus();
        text.Selection.Select(text.Document.ContentStart, text.Document.ContentEnd);
        if (!bold.TryExecute() || !WordSdk.GetDocument(first).Paragraphs[0].Runs.Any(run => run.Format.Bold) ||
            !first.Undo() || WordSdk.GetDocument(first).Paragraphs[0].Runs.Any(run => run.Format.Bold))
            throw new InvalidOperationException("The SDK command did not format and undo the selected text.");
        await LifetimeIdleAsync();

        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
        await using (var events = first.SubscribeChanges(beforeFormat, deadline.Token).GetAsyncEnumerator())
        {
            if (!await events.MoveNextAsync() || events.Current.Origin == "Host" || events.Current.Targets.IsEmpty ||
                !await events.MoveNextAsync() || events.Current.Origin != "Undo")
                throw new InvalidOperationException("The Word command and its undo did not reach the SDK event stream.");
            var objects = first.GetObjects();
            var paragraph = objects.Read(WorksObjectKind.Paragraph).Items[0];
            var plan = first.PrepareObjects(objects, [WorksObjectEdit.ReplaceRange(paragraph, 0, 7, "Reviewed")], Guid.NewGuid(), "host");
            if (!first.ApplyObjects(plan).Changed || !await events.MoveNextAsync() || events.Current.Origin != "Objects" ||
                !events.Current.Targets.Contains(paragraph.Key.Id))
                throw new InvalidOperationException("An SDK paragraph edit missed the common event stream.");
            await LifetimeIdleAsync();
            if (!DisplaysWord(editor, "Reviewed first session") || !first.Undo())
                throw new InvalidOperationException("The bound Word editor did not adopt the SDK change.");
            await LifetimeIdleAsync();
            if (!DisplaysWord(editor, "Updated first session")) throw new InvalidOperationException("Undo did not restore the bound editor.");
        }
        Console.WriteLine("WORKS_OBJECT_EDITOR_EVENTS_OK");

        // The old close callback is queued while the host attaches a replacement.
        Task.Run(() => first.DisposeAsync().AsTask()).GetAwaiter().GetResult();
        host.Current = second;
        await LifetimeIdleAsync();
        if (observer.Session is not null || !ReferenceEquals(editor.SdkSession, second) || !DisplaysWord(editor, "Second session"))
            throw new InvalidOperationException("Closing the old session affected the replacement or left another editor attached.");
        if (bold.CanExecute || bold.TryExecute() || second.GetSnapshot().Revision != 0)
            throw new InvalidOperationException("An old format command was redirected to a new session.");
        Console.WriteLine("WORKS_EDITOR_COMMAND_SDK_OK");

        var previousEngine = second.GetEditorSession();
        var previousSnapshot = previousEngine.Snapshot;
        await Task.Run(() => second.DisposeAsync().AsTask());
        await LifetimeIdleAsync();
        if (editor.Session is not null || editor.SdkSession is not null ||
            !ReferenceEquals(host.Current, second) ||
            !ReferenceEquals(BindingOperations.GetBindingExpression(editor, DocumentPane.SdkSessionProperty), expression) ||
            LifetimePart<RichTextBox>(editor, "PART_Text") is not { IsReadOnly: true } empty ||
            !string.IsNullOrWhiteSpace(empty.Document.GetText()))
            throw new InvalidOperationException("The closed Word session retained its view or changed the host's binding.");

        try
        {
            previousEngine.Execute(new ReplaceParagraphs([TextParagraph.Create("Late edit")]));
            throw new IOException("The closed engine accepted an edit through an old editor reference.");
        }
        catch (InvalidOperationException) when (ReferenceEquals(previousEngine.Snapshot, previousSnapshot)) { }

        host.Current = third;
        await LifetimeIdleAsync();
        if (!ReferenceEquals(editor.SdkSession, third) || !DisplaysWord(editor, "Third session"))
            throw new InvalidOperationException("The same Word template did not accept a new session through its original binding.");

        observer.Dispose();
        observer.SdkSession = third;
        await LifetimeIdleAsync();
        if (observer.Session is not null || observer.SdkSession is not null)
            throw new InvalidOperationException("A disposed document pane attached to another session.");
    }

    private async Task VerifyWorksheetChartsAsync()
    {
        await using var session = ExcelSdk.Create();
        var sheet = ExcelSdk.GetDocument(session).Sheets[0];
        string[,] source =
        {
            { "单价", "销量", "销售额" }, { "24", "84", "2016" }, { "35", "62", "2170" },
            { "48", "46", "2208" }, { "76", "57", "4332" }, { "90", "28", "2520" }
        };
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
        for (int row = 0; row < source.GetLength(0); row++)
        for (int column = 0; column < source.GetLength(1); column++)
            cells.Add(new(row, column), new Cell(source[row, column]));
        session.ApplyCommands(new(session.DocumentId, 0, Guid.NewGuid(), "chart-source", [new SetCells(sheet.Id, cells.ToImmutable())]));
        using var editor = new ExcelEditor { SdkSession = session };
        Content = editor;
        await LifetimeIdleAsync();
        var before = session.GetSnapshot();
        Part<CellGrid>("PART_Grid").Select(new(0, 0), new(5, 2), scroll: true);
        Run("PART_ToggleCharts");
        await LifetimeIdleAsync();
        var kind = Part<ComboBox>("PART_ChartKind");
        var preview = Part<WorksheetChartView>("PART_ChartPreview");
        kind.SelectedIndex = (int)WorksheetChartKind.Bubble;
        await LifetimeIdleAsync();
        var scale = Part<TextBox>("PART_BubbleScale");
        scale.Text = "125";
        await LifetimeIdleAsync();
        if (!ReferenceEquals(before, session.GetSnapshot()) || preview is not { IsVisible: true, ActualWidth: > 150 } ||
            preview.Projection is not { Chart.Bubble.ScalePercent: 125 } projection || projection.CountBubbles() != 5)
            throw new InvalidOperationException($"Invalid bubble preview: {preview.Projection?.Chart.Kind} {preview.Projection?.Chart.Bubble} {preview.ActualWidth}.");
        Run("PART_ApplyChart");
        await LifetimeIdleAsync();
        var bubble = ExcelSdk.GetDocument(session).Sheets[0].Charts.Single();
        var sizeSource = Part<TextBox>("PART_BubbleSource");
        if (bubble.Kind != WorksheetChartKind.Bubble || bubble.Bubble?.ScalePercent != 125 ||
            sizeSource.Text != bubble.Series[0].BubbleSizes?.Formula)
            throw new InvalidOperationException("Bubble settings did not reach the editable series.");
        Console.WriteLine("WORKS_EXCEL_CHART_BUBBLE_OK");
        kind.SelectedIndex = (int)WorksheetChartKind.Radar;
        await LifetimeIdleAsync();
        Part<ComboBox>("PART_RadarStyle").SelectedIndex = (int)WorksheetRadarStyle.Filled;
        await LifetimeIdleAsync();
        if (preview.Projection?.Chart is not { Kind: WorksheetChartKind.Radar, RadarStyle: WorksheetRadarStyle.Filled } ||
            ExcelSdk.GetDocument(session).Sheets[0].Charts.Single().Kind != WorksheetChartKind.Bubble)
            throw new InvalidOperationException("Radar preview was missing or committed prematurely.");
        Run("PART_ApplyChart");
        await LifetimeIdleAsync();
        var radar = ExcelSdk.GetDocument(session).Sheets[0].Charts.Single();
        if (radar.Id != bubble.Id || radar.RadarStyle != WorksheetRadarStyle.Filled || radar.Series[0].BubbleSizes is not null)
            throw new InvalidOperationException("Switching to radar did not preserve the chart identity and clear sizes.");
        Console.WriteLine("WORKS_EXCEL_CHART_RADAR_OK");
        if (!session.Undo() || ExcelSdk.GetDocument(session).Sheets[0].Charts.Single() != bubble)
            throw new InvalidOperationException("Chart conversion did not undo atomically.");
        await LifetimeIdleAsync();

        if (!session.Undo()) throw new InvalidOperationException("Missing chart insertion history.");
        Run("PART_ToggleCharts");
        await LifetimeIdleAsync();
        string[,] distribution =
        {
            { "月份", "直营", "合作渠道", "线上" }, { "一月", "48", "22", "30" }, { "二月", "55", "26", "44" },
            { "三月", "43", "38", "64" }, { "四月", "68", "32", "60" }, { "五月", "75", "33", "92" }
        };
        cells.Clear();
        for (int r = 0; r < distribution.GetLength(0); r++)
        for (int c = 0; c < distribution.GetLength(1); c++)
            cells.Add(new(r, c), new Cell(distribution[r, c]));
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "channel-sales",
            [new SetCells(sheet.Id, cells.ToImmutable())]));
        await LifetimeIdleAsync();
        Part<CellGrid>("PART_Grid").Select(new(0, 0), new(5, 3), scroll: true);
        Run("PART_ToggleCharts");
        await LifetimeIdleAsync();
        var baseRevision = session.GetSnapshot();
        var picker = Part<Jalium.Works.Sdk.UI.ChartGroupingPicker>("PART_ChartGrouping");
        void Pick(string name)
        {
            var choice = LifetimePart<WorkButton>(picker, name);
            if (choice is not { IsVisible: true, ActualWidth: > 42 } || choice.Command?.CanExecute(null) != true)
                throw new InvalidOperationException($"Missing chart grouping button {name}.");
            choice.Command.Execute(null);
            if (!choice.IsCurrent) throw new InvalidOperationException("Grouping button selection was not updated.");
        }
        Pick("PART_Stacked");
        await LifetimeIdleAsync();
        if (preview.Projection is not { Chart.Grouping: WorksheetChartGrouping.Stacked } stack ||
            stack.GetStackedPoints(2)[4]?.End != 200)
            throw new InvalidOperationException($"Invalid stacked preview {preview.Projection?.Chart.Grouping}.");
        Pick("PART_PercentStacked");
        await LifetimeIdleAsync();
        if (!ReferenceEquals(baseRevision, session.GetSnapshot()) ||
            preview.Projection is not { Chart.Grouping: WorksheetChartGrouping.PercentStacked } normalized ||
            normalized.GetStackedPoints(2)[4]?.End != 1)
            throw new InvalidOperationException("The percent preview changed the workbook or used raw heights.");
        Console.WriteLine("WORKS_EXCEL_STACK_PREVIEW_OK");
        Run("PART_ApplyChart");
        await LifetimeIdleAsync();
        if (ExcelSdk.GetDocument(session).Sheets[0].Charts.Single().Grouping != WorksheetChartGrouping.PercentStacked)
            throw new InvalidOperationException("Stacking was not committed.");
        kind.SelectedIndex = (int)WorksheetChartKind.Combo;
        await LifetimeIdleAsync();
        Part<ComboBox>("PART_ComboSeries").SelectedIndex = 0;
        await LifetimeIdleAsync();
        Pick("PART_Stacked");
        await LifetimeIdleAsync();
        if (preview.Projection is not { Chart.HasSecondaryAxis: true } grouped ||
            grouped.Chart.Series[0].Combo?.Grouping != WorksheetChartGrouping.Stacked ||
            grouped.Chart.Series[1].Combo?.Grouping != WorksheetChartGrouping.Stacked ||
            grouped.Chart.Series[2].Combo?.Grouping != WorksheetChartGrouping.Standard ||
            grouped.GetStackedPoints(1)[0]?.End != 70)
            throw new InvalidOperationException("The combination selection changed an unrelated series group.");
        Run("PART_ApplyChart");
        await LifetimeIdleAsync();
        if (!session.Undo() || ExcelSdk.GetDocument(session).Sheets[0].Charts.Single().Grouping != WorksheetChartGrouping.PercentStacked)
            throw new InvalidOperationException("A combo group edit did not undo.");
        await LifetimeIdleAsync();
        if (!session.Undo()) throw new InvalidOperationException("Stacked chart insertion did not undo.");
        Run("PART_ToggleCharts");
        await LifetimeIdleAsync();
        Console.WriteLine("WORKS_EXCEL_STACK_PANEL_OK");
        string[,] metrics =
        {
            { "月份", "营业收入", "毛利率" }, { "一月", "2300", "0.34" }, { "二月", "2900", "0.42" },
            { "三月", "2600", "0.56" }, { "四月", "3700", "0.48" }, { "五月", "4200", "0.62" }
        };
        cells.Clear();
        for (int r = 0; r < metrics.GetLength(0); r++)
        for (int c = 0; c < metrics.GetLength(1); c++)
            cells.Add(new(r, c), new Cell(metrics[r, c], Style: r > 0 && c == 2 ? new(NumberFormat: CellNumberFormat.Percent) : null));
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "monthly-metrics",
            [new SetCells(sheet.Id, cells.ToImmutable())]));
        await LifetimeIdleAsync();
        Part<CellGrid>("PART_Grid").Select(new(0, 0), new(5, 2), scroll: true);
        Run("PART_ToggleCharts");
        await LifetimeIdleAsync();
        var unchanged = session.GetSnapshot();
        kind.SelectedIndex = (int)WorksheetChartKind.Combo;
        await LifetimeIdleAsync();
        var series = Part<ComboBox>("PART_ComboSeries");
        var shape = Part<ComboBox>("PART_ComboShape");
        var right = Part<CheckBox>("PART_ComboRight");
        if (preview.Projection?.Chart is not { Kind: WorksheetChartKind.Combo, HasSecondaryAxis: true } ||
            !series.IsVisible || series.SelectedIndex != 1 || shape.SelectedIndex != 1 || right.IsChecked != true)
            throw new InvalidOperationException($"Combo defaults: {preview.Projection?.Chart.Kind}, {series.SelectedIndex}, {shape.SelectedIndex}, {right.IsChecked}.");
        right.IsChecked = false;
        await LifetimeIdleAsync();
        if (preview.Projection?.Chart.HasSecondaryAxis != false) throw new InvalidOperationException("Shared scale preview missing.");
        right.IsChecked = true;
        series.SelectedIndex = 0;
        shape.SelectedIndex = 2;
        await LifetimeIdleAsync();
        if (preview.Projection?.Chart.Series[0].Combo?.Kind != WorksheetChartKind.Area ||
            preview.Projection.Chart.Series[1].Combo?.SecondaryAxis != true)
            throw new InvalidOperationException("Changing shape affected the wrong axis.");
        shape.SelectedIndex = 0;
        series.SelectedIndex = 1;
        Run("PART_ChartFormatting");
        await LifetimeIdleAsync();
        Part<ComboBox>("PART_ChartAxis").SelectedIndex = 2;
        await LifetimeIdleAsync();
        Part<TextBox>("PART_ChartAxisTitle").Text = "毛利率";
        Part<TextBox>("PART_ChartAxisMax").Text = "1";
        Run("PART_ChartFormatting");
        await LifetimeIdleAsync();
        if (!ReferenceEquals(unchanged, session.GetSnapshot()) ||
            preview.Projection?.Chart.Formatting?.SecondaryValueAxis is not { Title: "毛利率", Maximum: 1 })
            throw new InvalidOperationException("Secondary axis preview did not stay in the draft.");
        Console.WriteLine("WORKS_EXCEL_COMBO_PANEL_OK");
        Run("PART_ApplyChart");
        await LifetimeIdleAsync();
        var combo = ExcelSdk.GetDocument(session).Sheets[0].Charts.Single();
        if (combo.Series[1].Combo != new WorksheetComboSeries(WorksheetChartKind.Line, true) ||
            combo.Formatting?.SecondaryValueAxis?.Maximum != 1 || combo.Formatting.ValueAxis?.Maximum is not null)
            throw new InvalidOperationException("Secondary scale lost on insert.");
        series.SelectedIndex = 0;
        shape.SelectedIndex = 2;
        await LifetimeIdleAsync();
        Run("PART_ApplyChart");
        await LifetimeIdleAsync();
        var changed = ExcelSdk.GetDocument(session).Sheets[0].Charts.Single();
        if (changed.Id != combo.Id || changed.Series[0].Id != combo.Series[0].Id ||
            changed.Series[0].Combo?.Kind != WorksheetChartKind.Area || changed.Formatting != combo.Formatting ||
            !session.Undo() || ExcelSdk.GetDocument(session).Sheets[0].Charts.Single() != combo)
            throw new InvalidOperationException("Combination edit, identity or undo failed.");
        await LifetimeIdleAsync();

        var priorDesign = session.GetSnapshot();
        Run("PART_ChartFormatting");
        await LifetimeIdleAsync();
        var designPreview = Part<WorksheetChartView>("PART_ChartDesignPreview");
        var showTable = Part<CheckBox>("PART_ShowChartTable");
        var vertical = Part<CheckBox>("PART_ChartTableVertical");
        showTable.IsChecked = true;
        await LifetimeIdleAsync();
        vertical.IsChecked = false;
        var blue = Part<WorkButton>("PART_ChartOcean");
        blue.Command!.Execute(blue.CommandParameter);
        await LifetimeIdleAsync();
        if (!ReferenceEquals(priorDesign, session.GetSnapshot()) || !designPreview.IsVisible ||
            designPreview.Projection is not { Chart.Formatting.DataTable.VerticalBorders: false } designed ||
            designed.Chart.Series[0].Formatting?.Color != "#225DA8" || designed.GetDataTable().CategoryCount != 5 ||
            !Part<WorkButton>("PART_OpenChartTemplate").IsVisible || !Part<WorkButton>("PART_SaveChartTemplate").IsVisible)
            throw new InvalidOperationException($"Chart design did not reach the draft: {designPreview.Projection?.Chart.Formatting?.DataTable}.");
        var crtx = editor.CaptureChartTemplate().ToCrtx();
        showTable.IsChecked = false;
        var violet = Part<WorkButton>("PART_ChartOrchid");
        violet.Command!.Execute(violet.CommandParameter);
        await LifetimeIdleAsync();
        if (designPreview.Projection?.Chart.Series[0].Formatting?.Color != "#6949BA" ||
            designPreview.Projection.Chart.Formatting?.DataTable is not null)
            throw new InvalidOperationException("Chart design fields did not update the preview.");
        editor.PreviewChartTemplate(WorksheetChartTemplate.FromCrtx(crtx));
        await LifetimeIdleAsync();
        if (!ReferenceEquals(priorDesign, session.GetSnapshot()) || showTable.IsChecked != true || vertical.IsChecked == true ||
            designPreview.Projection?.Chart.Series[1].Formatting?.Color != "#009890")
            throw new InvalidOperationException("Staging a CRTX changed the document or lost the palette.");
        Console.WriteLine("WORKS_EXCEL_TEMPLATE_PANEL_OK");
        Run("PART_ApplyChart");
        await LifetimeIdleAsync();
        var committedDesign = ExcelSdk.GetDocument(session).Sheets[0].Charts.Single();
        if (committedDesign.Formatting?.DataTable?.VerticalBorders != false ||
            committedDesign.Series[1].Id != combo.Series[1].Id || committedDesign.Series[0].Formatting?.Color != "#225DA8" ||
            committedDesign.Formatting.SecondaryValueAxis?.Title != "毛利率" ||
            !session.Undo() || ExcelSdk.GetDocument(session).Sheets[0].Charts.Single() != combo)
            throw new InvalidOperationException("Applying a chart template did not produce one reversible edit.");
        await LifetimeIdleAsync();

        T Part<T>(string name) where T : FrameworkElement =>
            LifetimePart<T>(editor, name) ?? throw new InvalidOperationException($"Missing chart part {name}.");
        void Run(string name)
        {
            var command = Part<WorkButton>(name).Command;
            if (command?.CanExecute(null) != true) throw new InvalidOperationException($"Unavailable chart command {name}.");
            command.Execute(null);
        }
    }

    private async Task VerifyDiagramInspectorAsync()
    {
        static T Part<T>(Control owner, string key) where T : FrameworkElement =>
            LifetimePart<T>(owner, key) ?? throw new InvalidOperationException($"Missing diagram part {key}.");
        static void Press(Control owner, string key)
        {
            var button = Part<WorkButton>(owner, key);
            if (button.Command?.CanExecute(button.CommandParameter) != true)
                throw new InvalidOperationException($"Unavailable diagram command {key}.");
            button.Command.Execute(button.CommandParameter);
        }

        await using var session = PowerPointSdk.Create();
        using var editor = new PowerPointEditor { SdkSession = session };
        Content = editor;
        await LifetimeIdleAsync();
        Press(editor, "PART_InsertDiagram");
        await LifetimeIdleAsync();
        var pane = Part<SlideDiagramPane>(editor, "PART_SlideDiagrams");
        var label = Part<TextBox>(pane, "PART_NodeText");
        if (!pane.IsVisible || label.Text != "产品发布")
            throw new InvalidOperationException("The diagram inspector is missing its initial selection.");
        label.Text = "年度计划";
        Press(pane, "PART_NewChild");
        await LifetimeIdleAsync();
        label.Text = "试点上线";
        Press(pane, "PART_DiagramApply");
        Press(pane, "PART_DiagramCycle");
        await LifetimeIdleAsync();
        var group = PowerPointSdk.GetDocument(session).Slides[0].Objects.Single(item => item.Group?.Diagram is not null);
        var model = SlideDiagram.FromShape(group);
        if (model.Layout != SlideDiagramLayout.Cycle || model.Nodes[0].Text != "年度计划" ||
            model.Nodes[^1].Text != "试点上线" || model.Nodes[^1].ParentId != model.Nodes[0].Id ||
            group.Group!.Children.Count(child => child.Connector is not null) != model.Nodes.Length)
            throw new InvalidOperationException("Diagram changes did not reach the shared slide model.");
        Press(pane, "PART_DiagramDone");
        await LifetimeIdleAsync();
        if (pane.IsVisible || !session.Undo() || SlideDiagram.FromShape(
                PowerPointSdk.GetDocument(session).Slides[0].Objects.Single(item => item.Id == group.Id)).Layout != SlideDiagramLayout.Hierarchy)
            throw new InvalidOperationException("Closing the diagram inspector or undoing the layout failed.");
    }

    private async Task VerifyEmbeddedChartGroupingAsync()
    {
        static T Part<T>(Control owner, string name) where T : FrameworkElement =>
            LifetimePart<T>(owner, name) ?? throw new InvalidOperationException($"Missing chart part {name} on {owner.GetType().Name}.");
        static void Run(Control owner, string name)
        {
            var button = Part<WorkButton>(owner, name);
            if (button.Command?.CanExecute(button.CommandParameter) != true)
                throw new InvalidOperationException($"Unavailable chart command {name}.");
            button.Command.Execute(button.CommandParameter);
        }

        await using var session = PowerPointSdk.Create();
        using var editor = new PowerPointEditor { SdkSession = session };
        Content = editor;
        await LifetimeIdleAsync();
        Run(editor, "PART_InsertChart");
        await LifetimeIdleAsync();
        var pane = Part<SlideChartPane>(editor, "PART_SlideCharts");
        Run(pane, "PART_ChartDesign");
        await LifetimeIdleAsync();
        var choice = Part<ChartGroupingPicker>(pane, "PART_ChartGrouping");
        var before = session.GetSnapshot();
        Run(choice, "PART_Stacked");
        await LifetimeIdleAsync();
        if (!choice.IsVisible || !ReferenceEquals(before, session.GetSnapshot()))
            throw new InvalidOperationException("The PowerPoint chart draft was not isolated.");
        Run(pane, "PART_ApplyChart");
        await LifetimeIdleAsync();
        var chart = PowerPointSdk.GetDocument(session).Slides[0].Objects.Single(s => s.Chart is not null).Chart!;
        if (chart.Grouping != WorksheetChartGrouping.Stacked || !session.Undo())
            throw new InvalidOperationException("The PowerPoint chart did not commit its grouping.");
        await LifetimeIdleAsync();

        var node = new TextFigureNode(Guid.NewGuid(), TextFigureKind.Chart, new(0, 0, 380, 240), "Forecast")
        {
            Chart = chart with { Series = chart.Series.Add(new("计划", [30, 32, 40, 48])) }
        };
        var word = new WordChartDataPane { Width = 334, CanModify = true, Figure = node };
        WordChartDataChange? change = null;
        word.ApplyRequested += (_, request) => change = request;
        Content = word;
        await LifetimeIdleAsync();
        var picker = Part<ChartGroupingPicker>(word, "PART_ChartGrouping");
        if (picker.Grouping != WorksheetChartGrouping.Stacked) throw new InvalidOperationException("Word ignored the saved grouping.");
        Run(picker, "PART_PercentStacked");
        await LifetimeIdleAsync();
        if (change is not null || Part<WordChartSurface>(word, "PART_ChartPreview").Chart?.Grouping != WorksheetChartGrouping.PercentStacked)
            throw new InvalidOperationException("Word did not preview the requested grouping.");
        Run(word, "PART_ApplyChart");
        if (change?.FigureId != node.Id || change.Chart.Grouping != WorksheetChartGrouping.PercentStacked ||
            node.Chart.Grouping != WorksheetChartGrouping.Stacked)
            throw new InvalidOperationException("Word changed the wrong chart.");
        Console.WriteLine("WORKS_EMBEDDED_STACK_PANEL_OK");
    }

    private async Task VerifyCustomFunctionsAsync()
    {
        await using var session = ExcelSdk.Create();
        var sheet = ExcelSdk.GetDocument(session).Sheets[0];
        var data = ImmutableDictionary<CellAddress, Cell?>.Empty
            .Add(new(0, 0), new("编号ＡＢ００７！", CellValueKind.Text))
            .Add(new(0, 1), new("=WORKS.NARROW(A1)"))
            .Add(new(0, 2), new("=WORKS.WIDE(B1)"));
        session.ApplyCommands(new(session.DocumentId, 0, Guid.NewGuid(), "verify", [new SetCells(sheet.Id, data)]));
        var snapshot = session.GetSnapshot();
        using var editor = new ExcelEditor { SdkSession = session };
        editor.SetCustomFunctions(DocumentTab.WorkbookTextFunctions);
        Content = editor;
        await LifetimeIdleAsync();
        var grid = LifetimePart<CellGrid>(editor, "PART_Grid") ?? throw new InvalidOperationException("Missing workbook grid.");
        FormulaValue? Read(int column) => grid.Calculation?.Value(sheet.Id, new(0, column));
        if (Read(1) != FormulaValue.Error("#NAME?") || grid.Display(new(0, 1)) != "待运行")
            throw new InvalidOperationException("Binding did not keep the registered function pending.");
        Run("PART_ToggleCalculation");
        await LifetimeIdleAsync();
        var panel = LifetimePart<Border>(editor, "PART_CustomFunctions");
        if (panel is not { IsVisible: true, ActualWidth: > 160 }) throw new InvalidOperationException("Missing custom function card.");
        Run("PART_RunFunctions");
        await UntilAsync(() => Read(1) == FormulaValue.String("编号AB007！") &&
            Read(2) == FormulaValue.String("编号ＡＢ００７！") && Ready("PART_ClearFunctionResults"));
        Run("PART_ClearFunctionResults");
        await UntilAsync(() => Read(1) == FormulaValue.Error("#NAME?") && grid.Display(new(0, 1)) == "待运行");
        if (!ReferenceEquals(snapshot, session.GetSnapshot())) throw new InvalidOperationException("Function evaluation changed the workbook.");
        Console.WriteLine("WORKS_EXCEL_CUSTOM_PANEL_OK");

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        editor.SetCustomFunctions(new([
            new("WORKS.NARROW", [ExcelFunctionParameter.Text], async (_, token) =>
            {
                started.TrySetResult();
                try { await Task.Delay(TimeSpan.FromSeconds(25), token); }
                finally { if (token.IsCancellationRequested) cancelled.TrySetResult(); }
                return FormulaValue.String("late");
            })
        ], ["WORKS.NARROW"], new() { Timeout = TimeSpan.FromSeconds(30) }));
        Run("PART_ToggleCalculation");
        await LifetimeIdleAsync();
        Run("PART_RunFunctions");
        await UntilAsync(() => started.Task.IsCompleted && Ready("PART_CancelCalculation"));
        Run("PART_CancelCalculation");
        await UntilAsync(() => cancelled.Task.IsCompleted && Ready("PART_RunFunctions") &&
            LifetimePart<TextBlock>(editor, "PART_CalculationStatus")?.Text == "已取消重算");
        if (Read(1) != FormulaValue.Error("#NAME?")) throw new InvalidOperationException("Cancelled value reached the grid.");
        await using var next = ExcelSdk.Create();
        editor.SdkSession = next;
        await LifetimeIdleAsync();
        Run("PART_ToggleCalculation");
        await LifetimeIdleAsync();
        if (panel.IsVisible || Ready("PART_RunFunctions")) throw new InvalidOperationException("Host grants leaked into another workbook.");
        Console.WriteLine("WORKS_EXCEL_CUSTOM_CANCEL_OK");

        bool Ready(string name) => LifetimePart<WorkButton>(editor, name)?.Command?.CanExecute(null) == true;

        void Run(string name)
        {
            var command = LifetimePart<WorkButton>(editor, name)?.Command;
            if (command?.CanExecute(null) != true) throw new InvalidOperationException($"Missing Excel command {name}.");
            command.Execute(null);
        }

        async Task UntilAsync(Func<bool> ready)
        {
            var elapsed = Stopwatch.StartNew();
            do
            {
                await Task.Delay(20);
                await LifetimeIdleAsync();
                if (ready()) return;
            }
            while (elapsed.Elapsed < TimeSpan.FromSeconds(8));
            throw new InvalidOperationException($"Custom function state did not settle. {Read(1)} {Read(2)} " +
                LifetimePart<TextBlock>(editor, "PART_CalculationStatus")?.Text);
        }
    }

    private async Task VerifyClosedViewerAsync<T>(T editor, WorksSession session, Func<T, bool> displaysDocument)
        where T : DocumentPane
    {
        using (editor)
        {
            await using (session)
            {
                editor.SdkSession = session;
                Content = editor;
                var wait = Stopwatch.StartNew();
                do
                {
                    await LifetimeIdleAsync();
                    if (displaysDocument(editor)) break;
                    await Task.Delay(40);
                }
                while (wait.Elapsed < TimeSpan.FromSeconds(16));
                if (!displaysDocument(editor))
                    throw new InvalidOperationException($"The {session.Kind} editor did not render its SDK document.");
                var commands = editor.GetEditorCommands();
                if (commands.Count == 0 || !commands.Any(command => command.CanExecute) ||
                    commands.DistinctBy(command => command.Id).Count() != commands.Count)
                    throw new InvalidOperationException($"The {session.Kind} command catalog is empty or ambiguous.");

                await Task.Run(() => session.DisposeAsync().AsTask());
                await LifetimeIdleAsync();
                if (commands.Any(command => command.CanExecute || command.TryExecute()) || editor.GetEditorCommands().Count != 0)
                    throw new InvalidOperationException("An editor command survived its document binding.");
                if (editor.Session is not null || editor.SdkSession is not null || displaysDocument(editor))
                    throw new InvalidOperationException($"The {session.Kind} editor retained its closed SDK document.");
            }
        }
    }

    private async Task LifetimeIdleAsync()
    {
        await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
        UpdateLayout();
    }

    private static T? LifetimePart<T>(Control control, string name) where T : FrameworkElement =>
        control.Template?.FindName(name, control) as T;

    private static bool DisplaysWord(WordEditor editor, string text) =>
        LifetimePart<RichTextBox>(editor, "PART_Text")?.Document.GetText().Contains(text, StringComparison.Ordinal) == true;

    private static WorksSession WordSession(string text) =>
        WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [TextParagraph.Create(text)], new()));

    private sealed class LifetimeObserver() : DocumentPane(DocumentKind.Text)
    {
        internal int Refreshes { get; private set; }
        internal long ShownRevision { get; private set; }

        public override void Find() { }

        protected override void Refresh(DocumentSnapshot snapshot)
        {
            Refreshes++;
            ShownRevision = snapshot.Revision;
        }
    }

    private sealed class LifetimeHost : INotifyPropertyChanged
    {
        private WorksSession? _current;
        public event PropertyChangedEventHandler? PropertyChanged;

        public WorksSession? Current
        {
            get => _current;
            set
            {
                if (ReferenceEquals(_current, value)) return;
                _current = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Current)));
            }
        }
    }
}
#endif
