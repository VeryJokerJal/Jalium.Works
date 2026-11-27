using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

internal static class WordChartExample
{
    internal static async Task<int> RunAsync(string directory, CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        var title = TextParagraph.Create("Quarterly delivery review", ParagraphRole.Title);
        var context = TextParagraph.Create("The chart compares actual deliveries against the plan for the first three quarters.");
        var summary = TextParagraph.Create("The second-quarter actual is updated in the reopened DOCX.");
        var data = new SlideChart(WorksheetChartKind.Column, "Quarterly deliveries", ["Q1", "Q2", "Q3"],
            [new SlideChartSeries("Actual", [34, 48, 61]), new SlideChartSeries("Plan", [30, 42, 56])],
            ShowDataLabels: true, CategoryAxisTitle: "Quarter", ValueAxisTitle: "Deliveries");
        Guid chartId = Guid.NewGuid();
        var chart = new TextFigure(context.Id, new TextPictureAnchor(TextPictureHorizontalReference.Margin,
            TextPictureVerticalReference.Paragraph, 12, 24, Wrap: TextPictureWrap.TopAndBottom, AllowOverlap: false, ZOrder: 1),
            new TextFigureNode(chartId, TextFigureKind.Chart, new LogicalBounds(0, 0, 390, 245), "Actual versus plan") { Chart = data });
        await using (var initial = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [title, context, summary], new()) { Figures = [chart] }))
        {
            await WriteDocxAsync(initial, "word-chart.docx");
        }

        var edited = data with { Series = data.Series.SetItem(0, data.Series[0] with { Values = [34, 57, 61] }) };
        await using (var reopened = await WordSdk.OpenAsync(Path.Combine(directory, "word-chart.docx"), token))
        {
            if (!data.HasSameData(WordSdk.GetChart(reopened, chartId)) || !reopened.Compatibility.IsEmpty)
                throw new InvalidDataException("The DOCX did not retain the editable chart and its embedded data.");
            if (!WordSdk.SetChart(reopened, chartId, edited, reopened.GetSnapshot().Revision).Changed)
                throw new InvalidOperationException("The chart data edit did not create a revision.");
            await WriteDocxAsync(reopened, "word-chart-edited.docx");
        }

        await using var verified = await WordSdk.OpenAsync(Path.Combine(directory, "word-chart-edited.docx"), token);
        if (!edited.HasSameData(WordSdk.GetChart(verified, chartId)) || !verified.Compatibility.IsEmpty ||
            WordSdk.GetFigures(verified).Single().AnchorParagraphId != context.Id)
            throw new InvalidDataException("The updated chart or its placement changed after reopening the DOCX.");
        try
        {
            var output = await DocumentOutput.RenderPdfAsync(verified.GetSnapshot(), "Quarterly delivery review", token);
            var pdf = ImmutableArray.Create(output.Bytes);
            if ((await DocumentOutput.FindPdfAsync(pdf, "Quarterly deliveries", token)).IsEmpty ||
                (await DocumentOutput.FindPdfAsync(pdf, "57", token)).IsEmpty)
                throw new InvalidDataException("The chart title or the edited data label is missing from fixed output.");
            await File.WriteAllBytesAsync(Path.Combine(directory, "word-chart.pdf"), output.Bytes, token);
        }
        catch (Exception error) when (error is PlatformNotSupportedException or DllNotFoundException ||
            error is TypeInitializationException { InnerException: DllNotFoundException })
        {
            Console.WriteLine("Fixed-page rendering is unavailable on this host.");
        }

        Console.WriteLine("WORD_CHART_OK");
        return 0;

        async Task WriteDocxAsync(WorksSession session, string filename)
        {
            await using var file = File.Create(Path.Combine(directory, filename));
            await session.SaveCopyAsync(file, DocumentFormat.Docx, cancellationToken: token);
        }
    }
}
