using System.Collections.Immutable;
using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;
using SaveOptions = Jalium.Works.Engine.SaveOptions;

internal static class WordLinkedChartExample
{
    private static readonly XNamespace ChartNamespace = "http://schemas.openxmlformats.org/drawingml/2006/chart";
    private static readonly XNamespace DrawingNamespace = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";
    private static readonly XNamespace VendorNamespace = "https://example.test/chart-extension";

    internal static async Task VerifyAsync(CancellationToken token)
    {
        var folder = Directory.CreateTempSubdirectory("works-word-linked-chart-");
        try
        {
            string workbook = Path.Combine(folder.FullName, "项目产量.xlsx");
            string path = Path.Combine(folder.FullName, "季度纪要.docx");
            var anchor = TextParagraph.Create("下图展示本季度项目进度。");
            var body = TextParagraph.Create("统计待更新。");
            Guid id = Guid.NewGuid();
            await SaveWorkbookAsync(workbook, 34, token);
            using var portable = new MemoryStream();
            await using (var draft = CreateDocument(anchor, body, id))
            {
                await WordSdk.LinkChartWorkbookAsync(draft, id, workbook, "交付", new(new(0, 0), new(2, 1)),
                    cancellationToken: token);
                await draft.SaveAsync(path, cancellationToken: token);
                await draft.SaveCopyAsync(portable, Format.Works, cancellationToken: token);
            }

            var inlineMarkup = SetInlineAndAddVendorStyle(path);
            File.Delete(workbook);
            portable.Position = 0;
            await using var works = await WordSdk.OpenAsync(portable, new("纪要.jwork"), token);
            if (WordSdk.GetChart(works, id).WorkbookLink is not { CanRefresh: true, RefreshedAt: not null })
                throw new InvalidDataException("The Word workbook link was lost in JWORK.");

            await using var opened = await WordSdk.OpenAsync(path, token);
            var chart = WordSdk.GetChart(opened, id);
            var target = opened.GetCompatibilityReport().Items.Single(item => item.Notice.Code == "DOC-CHART-LINK").Locations.Single();
            if (chart.WorkbookLink is not { CanRefresh: true } || chart.Series[0].Values[1] != 17 ||
                !target.CanLocate || target.Target != new CompatibilityTarget(anchor.Id, id) ||
                opened.SourceAccess.GetHistory().Length != 0)
                throw new InvalidDataException("The inline chart lost its offline data, editable link or location.");

            try
            {
                await WordSdk.RefreshChartWorkbookAsync(opened, id, workbook, cancellationToken: token);
                throw new InvalidDataException("The missing workbook unexpectedly refreshed the chart.");
            }
            catch (FileNotFoundException) { }
            if (!WordSdk.GetChart(opened, id).HasSameData(chart))
                throw new InvalidDataException("An unavailable source changed the saved chart cache.");

            await SaveWorkbookAsync(workbook, 52, token);
            await WordSdk.RefreshChartWorkbookAsync(opened, id, workbook, cancellationToken: token);
            WordSdk.ReplaceText(opened, new(body.Id, 0), new(body.Id, body.Text.Length), "统计已复核。");
            var preflight = opened.PreflightSave(path);
            if (preflight.State != SavePreflightState.PreservesSource)
                throw new InvalidDataException("Refreshing a native Word chart and editing plain text should preserve the source package.");
            await opened.SaveAsync(path, new SaveOptions { Preflight = preflight }, token);

            await using var reopened = await WordSdk.OpenAsync(path, token);
            var refreshed = WordSdk.GetChart(reopened, id);
            var layout = await WordSdk.LayoutFiguresAsync(reopened, cancellationToken: token);
            if (refreshed.Series[0].Values[0] != 52 || refreshed.Series[0].Values[1] != 26 ||
                refreshed.WorkbookLink?.RefreshedAt is null || WordSdk.GetDocument(reopened).Paragraphs[1].Text != "统计已复核。" ||
                layout.Placements.Single().Figure.Root.Id != id)
                throw new InvalidDataException("The patched source lost its chart, refresh timestamp, or the independent text edit.");
            VerifyOriginalXml(path, inlineMarkup);

            WordSdk.EmbedChartWorkbook(reopened, id);
            if (WordSdk.GetChart(reopened, id).WorkbookLink is not null || !reopened.Undo() ||
                !WordSdk.GetChart(reopened, id).HasSameData(refreshed))
                throw new InvalidDataException("Word did not embed or restore the cached chart data and workbook relationship.");

            Console.WriteLine("WORKS_WORD_LINKED_CHART_SDK_OK");
        }
        finally { folder.Delete(recursive: true); }
    }

    internal static WorksSession CreateDocument(TextParagraph anchor, TextParagraph body, Guid chartId)
    {
        var chart = new SlideChart(WorksheetChartKind.Column, "季度交付", ["占位"],
            [new("实际", [1d], "#6552B5")], ShowDataLabels: true);
        var figure = new TextFigure(anchor.Id, new TextPictureAnchor(TextPictureHorizontalReference.Margin,
            TextPictureVerticalReference.Paragraph, 12, 24, Wrap: TextPictureWrap.TopAndBottom, AllowOverlap: false),
            new TextFigureNode(chartId, TextFigureKind.Chart, new(0, 0, 420, 250), "季度交付") { Chart = chart });
        return WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [anchor, body], new()) { Figures = [figure] });
    }

    internal static async Task SaveWorkbookAsync(string path, int value, CancellationToken token)
    {
        var sheet = Worksheet.Create("交付") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(new(0, 0), new("分组")).Add(new(0, 1), new("实际"))
                .Add(new(1, 0), new("第一批")).Add(new(1, 1), new(value.ToString(CultureInfo.InvariantCulture), CellValueKind.Number))
                .Add(new(2, 0), new("第二批")).Add(new(2, 1), new("=B2/2"))
        };
        await using var source = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        await source.SaveAsync(path, cancellationToken: token);
    }

    private static XElement SetInlineAndAddVendorStyle(string path)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Update);
        const string bodyPath = "word/document.xml";
        var body = Read(zip, bodyPath);
        var anchor = body.Descendants(DrawingNamespace + "anchor").Single();
        var inline = new XElement(DrawingNamespace + "inline", anchor.Elements().Where(element =>
            element.Name.LocalName is "extent" or "effectExtent" or "docPr" or "cNvGraphicFramePr" or "graphic"));
        anchor.ReplaceWith(inline);
        Replace(zip, bodyPath, body);
        string chartPath = ChartPart(zip);
        var chart = Read(zip, chartPath);
        chart.Root!.Element(ChartNamespace + "extLst")!.Add(new XElement(ChartNamespace + "ext",
            new XAttribute("uri", VendorNamespace.NamespaceName), new XElement(VendorNamespace + "label", "保留图表扩展")));
        Replace(zip, chartPath, chart);
        return Read(zip, bodyPath).Descendants(DrawingNamespace + "inline").Single();
    }

    private static void VerifyOriginalXml(string path, XElement expectedDrawing)
    {
        using var zip = ZipFile.OpenRead(path);
        var inline = Read(zip, "word/document.xml").Descendants(DrawingNamespace + "inline").Single();
        var chart = Read(zip, ChartPart(zip));
        if (!XNode.DeepEquals(inline, expectedDrawing))
            throw new InvalidDataException($"The source save changed the inline drawing. Expected {expectedDrawing}, actual {inline}.");
        if (chart.Descendants(VendorNamespace + "label").Single().Value != "保留图表扩展")
            throw new InvalidDataException("The source save changed the chart's original vendor extension.");
        if (zip.Entries.Any(entry => entry.FullName.StartsWith("word/embeddings/", StringComparison.Ordinal)))
            throw new InvalidDataException("The source save embedded a workbook during an external cache refresh.");
    }

    private static string ChartPart(ZipArchive zip) =>
        zip.Entries.Single(entry => entry.FullName.StartsWith("word/charts/chart", StringComparison.Ordinal)).FullName;

    private static XDocument Read(ZipArchive zip, string part)
    {
        using var source = zip.GetEntry(part)!.Open();
        return XDocument.Load(source);
    }

    private static void Replace(ZipArchive zip, string part, XDocument xml)
    {
        zip.GetEntry(part)!.Delete();
        using var destination = zip.CreateEntry(part).Open();
        xml.Save(destination);
    }
}
