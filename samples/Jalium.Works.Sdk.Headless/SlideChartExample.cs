using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

internal static class SlideChartExample
{
    internal const string Verified = "Reopened editable PPTX chart data and verified chart labels in fixed-page output.";

    internal static async Task VerifyAsync(CancellationToken token)
    {
        var chart = new SlideChart(WorksheetChartKind.Column, "Delivery volumes", ["January", "February", "March"],
            [new SlideChartSeries("Actual", [17, 22, 31], "#2B6B8C")],
            ShowDataLabels: true, CategoryAxisTitle: "Month", ValueAxisTitle: "Orders");
        var item = new SlideObject(Guid.NewGuid(), SlideObjectKind.Chart, new LogicalBounds(70, 75, 540, 320),
            AlternateText: "Delivery by month") { Chart = chart };
        var slide = DocumentFactory.CreateSlide() with { Objects = [item] };
        var edited = chart with { Series = [chart.Series[0] with { Values = [17, 42, 31] }] };
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide]));
        var result = PowerPointSdk.SetChart(session, slide.Id, item.Id, edited);
        if (result.Revision != 1 || !session.Undo() || !chart.HasSameData(PowerPointSdk.GetChart(session, slide.Id, item.Id)) ||
            !session.Redo() || !edited.HasSameData(PowerPointSdk.GetChart(session, slide.Id, item.Id)))
            throw new InvalidDataException("Chart editing did not retain the backing values through undo and redo.");
        foreach (var format in new[] { DocumentFormat.Pptx, DocumentFormat.Works })
        {
            using var copy = new MemoryStream();
            await session.SaveCopyAsync(copy, format, cancellationToken: token);
            copy.Position = 0;
            await using var reopened = await PowerPointSdk.OpenAsync(copy, new WorksOpenOptions("delivery" + DocumentStore.Extension(format)), token);
            if (!edited.HasSameData(PowerPointSdk.GetChart(reopened, slide.Id, item.Id)) || !reopened.Compatibility.IsEmpty)
                throw new InvalidDataException("The editable chart changed on reopen.");
            var layout = await reopened.LayoutAsync(cancellationToken: token);
            var accessible = WorksLayout.GetAccessibilityTree(layout, 1, layout.Pages[0].Bounds);
            if (!accessible.Children.Any(node => node.Role == LayoutRole.Chart && node.Name == item.AlternateText) ||
                (await DocumentOutput.FindPdfAsync(layout.FixedPagePdf, "Delivery volumes", token)).IsEmpty ||
                (await DocumentOutput.FindPdfAsync(layout.FixedPagePdf, "42", token)).IsEmpty)
                throw new InvalidDataException("Fixed output did not expose the chart title and edited data label.");
        }
        Console.WriteLine(Verified);
    }
}
