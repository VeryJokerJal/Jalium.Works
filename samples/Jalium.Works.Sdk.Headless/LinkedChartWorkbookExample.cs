using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

internal static class LinkedChartWorkbookExample
{
    private const string Sheet = "华东 O'Brien";

    internal static async Task VerifyAsync(CancellationToken token)
    {
        var folder = Directory.CreateTempSubdirectory("works-linked-chart-");
        try
        {
            string path = Path.Combine(folder.FullName, "本季度.xlsx");
            string moved = Path.Combine(folder.FullName, "更新表.xlsx");
            await WriteWorkbookAsync(path, 16, "春季", token);
            var objectId = Guid.NewGuid();
            var chart = new SlideChart(WorksheetChartKind.Column, "季度订单", ["示例"],
                [new("系列", [1d])], ValueAxisTitle: "件");
            var slide = DocumentFactory.CreateSlide() with
            {
                Objects = [new(objectId, SlideObjectKind.Chart, new(75, 72, 640, 340)) { Chart = chart }]
            };
            await using var source = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide]));

            source.SourceAccess.AuthorizeAsync = (_, _) => ValueTask.FromResult(false);
            try
            {
                await PowerPointSdk.LinkChartWorkbookAsync(source, slide.Id, objectId, moved, Sheet, new(new(0, 0), new(2, 1)),
                    cancellationToken: token);
                throw new InvalidDataException("The denied workbook source was used.");
            }
            catch (WorksSdkException error) when (error.Diagnostic.Code == "SOURCE_ACCESS_DENIED") { }
            if (source.GetSnapshot().Revision != 0 || source.SourceAccess.GetHistory()[0].Status != WorksSourceStatus.Denied)
                throw new InvalidDataException("The rejected read left an edit or an inaccurate record.");
            source.SourceAccess.AuthorizeAsync = null;
            await PowerPointSdk.LinkChartWorkbookAsync(source, slide.Id, objectId, path, Sheet, new(new(0, 0), new(2, 1)),
                cancellationToken: token);

            var linked = PowerPointSdk.GetChart(source, slide.Id, objectId);
            if (linked.WorkbookLink is not { CanRefresh: true, RefreshedAt: not null } link ||
                linked.Categories[0] != "春季" || linked.Series[0].Values[0] != 16 || linked.Series[0].Values[1] != 8)
                throw new InvalidDataException("Linking the workbook did not use its ordered data and calculated values.");
            var preflight = source.PreflightSave(Format.Odp);
            if (preflight.State != SavePreflightState.RequiresConfirmation ||
                !preflight.Notices.Any(notice => notice.Code == "EXPORT-PPT-CHART-LINK" &&
                    notice.Targets.AsSpan().SequenceEqual([new CompatibilityTarget(slide.Id, objectId)])))
                throw new InvalidDataException("The ODP compatibility review lost the workbook relationship.");

            using var presentation = new MemoryStream();
            await source.SaveCopyAsync(presentation, Format.Pptx, cancellationToken: token);
            CheckNativeLink(presentation, link.Target);
            using var works = new MemoryStream();
            await source.SaveCopyAsync(works, Format.Works, cancellationToken: token);

            await VerifyOriginalRefreshAsync(folder.FullName, path, presentation, slide.Id, objectId, token);
            File.Delete(path);
            works.Position = 0;
            await using var native = await PowerPointSdk.OpenAsync(works, new("cache.jwork"), token);
            if (!PowerPointSdk.GetChart(native, slide.Id, objectId).HasSameData(linked))
                throw new InvalidDataException("JWORK lost the offline data or source.");
            presentation.Position = 0;
            await using var reopened = await PowerPointSdk.OpenAsync(presentation, new("cache.pptx"), token);
            var reopenedChart = PowerPointSdk.GetChart(reopened, slide.Id, objectId);
            var noticeLocation = reopened.GetCompatibilityReport().Items.Single(item => item.Notice.Code == "PPT-CHART-LINK").Locations.Single();
            if (!reopenedChart.HasSameData(linked) || !noticeLocation.CanLocate || noticeLocation.Target.ObjectId != objectId ||
                reopened.SourceAccess.GetHistory().Length != 0)
                throw new InvalidDataException("Opening the linked chart lost its cache, location, or passive source behavior.");

            try
            {
                await PowerPointSdk.RefreshChartWorkbookAsync(reopened, slide.Id, objectId, path, cancellationToken: token);
                throw new InvalidDataException("A missing workbook unexpectedly refreshed the chart.");
            }
            catch (FileNotFoundException) { }
            if (reopened.GetSnapshot().Revision != 0 || !PowerPointSdk.GetChart(reopened, slide.Id, objectId).HasSameData(linked))
                throw new InvalidDataException("A failed refresh replaced the saved cache.");
            using var oldPng = new MemoryStream();
            await reopened.RenderPagePngAsync(oldPng, new PngPageOptions(Dpi: 72), cancellationToken: token);

            await WriteWorkbookAsync(moved, 34, "夏季", token);
            await PowerPointSdk.RefreshChartWorkbookAsync(reopened, slide.Id, objectId, moved, cancellationToken: token);
            var refreshed = PowerPointSdk.GetChart(reopened, slide.Id, objectId);
            using var newPng = new MemoryStream();
            await reopened.RenderPagePngAsync(newPng, new PngPageOptions(Dpi: 72), cancellationToken: token);
            if (refreshed.Categories[0] != "夏季" || refreshed.Series[0].Values[1] != 17 ||
                refreshed.WorkbookLink is not { } updated || updated.Target != new Uri(moved).AbsoluteUri ||
                updated.Series[0].Values?.Contains("[更新表.xlsx]", StringComparison.Ordinal) != true ||
                oldPng.ToArray().AsSpan().SequenceEqual(newPng.ToArray()) || !reopened.Undo() ||
                !PowerPointSdk.GetChart(reopened, slide.Id, objectId).HasSameData(linked))
                throw new InvalidDataException("Refresh, rendering or undo lost the linked chart state.");

            PowerPointSdk.EmbedChartWorkbook(reopened, slide.Id, objectId);
            using var embedded = new MemoryStream();
            await reopened.SaveCopyAsync(embedded, Format.Pptx, cancellationToken: token);
            embedded.Position = 0;
            using (var package = new ZipArchive(embedded, ZipArchiveMode.Read, leaveOpen: true))
                if (!package.Entries.Any(entry => entry.FullName.StartsWith("ppt/embeddings/", StringComparison.Ordinal)))
                    throw new InvalidDataException("Embedding the cache did not produce a local data workbook.");
            Console.WriteLine("WORKS_LINKED_CHART_WORKBOOK_SDK_OK");
        }
        finally { folder.Delete(recursive: true); }
    }

    private static async Task VerifyOriginalRefreshAsync(string folder, string workbookPath, MemoryStream original,
        Guid slideId, Guid objectId, CancellationToken token)
    {
        XNamespace charts = "http://schemas.openxmlformats.org/drawingml/2006/chart";
        XNamespace vendor = "https://example.test/linked-chart-style";
        XName extension = vendor + "preserved";
        string presentationPath = Path.Combine(folder, "保留图表样式.pptx");
        using var modified = new MemoryStream();
        await modified.WriteAsync(original.ToArray(), token);
        using (var zip = new ZipArchive(modified, ZipArchiveMode.Update, leaveOpen: true))
        {
            var chart = zip.Entries.Single(entry => entry.FullName.StartsWith("ppt/charts/slide", StringComparison.Ordinal));
            string part = chart.FullName;
            XDocument xml;
            using (var input = chart.Open()) xml = XDocument.Load(input);
            xml.Root!.Element(charts + "extLst")!.Add(new XElement(charts + "ext",
                new XAttribute("uri", vendor.NamespaceName), new XElement(extension, "源图表样式")));
            chart.Delete();
            using var output = zip.CreateEntry(part).Open();
            xml.Save(output);
        }
        await File.WriteAllBytesAsync(presentationPath, modified.ToArray(), token);
        File.Delete(workbookPath);
        await WriteWorkbookAsync(workbookPath, 44, "冬季", token);
        await using var document = await PowerPointSdk.OpenAsync(presentationPath, token);
        await PowerPointSdk.RefreshChartWorkbookAsync(document, slideId, objectId, workbookPath, cancellationToken: token);
        var preflight = document.PreflightSave(presentationPath);
        if (preflight.State != SavePreflightState.PreservesSource)
            throw new InvalidDataException("A cache-only refresh unexpectedly required rebuilding the source presentation.");

        await document.SaveAsync(presentationPath, new Jalium.Works.Engine.SaveOptions { Preflight = preflight }, token);
        await using var reopened = await PowerPointSdk.OpenAsync(presentationPath, token);
        var updated = PowerPointSdk.GetChart(reopened, slideId, objectId);
        using var result = new MemoryStream(await File.ReadAllBytesAsync(presentationPath, token));
        CheckNativeLink(result, new Uri(workbookPath).AbsoluteUri);
        result.Position = 0;
        using var saved = new ZipArchive(result, ZipArchiveMode.Read);
        using var updatedPart = saved.Entries.Single(entry => entry.FullName.StartsWith("ppt/charts/slide", StringComparison.Ordinal)).Open();
        if (updated.Series[0].Values[0] != 44 || updated.Categories[0] != "冬季" ||
            XDocument.Load(updatedPart).Descendants(extension).Single().Value != "源图表样式")
            throw new InvalidDataException("The native cache patch lost the updated values or untouched chart metadata.");

        PowerPointSdk.SetChart(reopened, slideId, objectId, updated with
        {
            WorkbookLink = updated.WorkbookLink! with { RefreshedAt = null }
        });
        var clearTime = reopened.PreflightSave(presentationPath);
        await reopened.SaveAsync(presentationPath, new Jalium.Works.Engine.SaveOptions { Preflight = clearTime }, token);
        await using var withoutTime = await PowerPointSdk.OpenAsync(presentationPath, token);
        if (PowerPointSdk.GetChart(withoutTime, slideId, objectId).WorkbookLink is not { CanRefresh: true, RefreshedAt: null })
            throw new InvalidDataException("Clearing the cache timestamp persisted stale metadata.");
    }

    private static void CheckNativeLink(Stream presentation, string target)
    {
        XNamespace chart = "http://schemas.openxmlformats.org/drawingml/2006/chart";
        XNamespace rel = "http://schemas.openxmlformats.org/package/2006/relationships";
        XNamespace link = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        presentation.Position = 0;
        using var zip = new ZipArchive(presentation, ZipArchiveMode.Read, leaveOpen: true);
        var xml = Read(zip.Entries.Single(entry => entry.FullName.StartsWith("ppt/charts/slide", StringComparison.Ordinal)));
        var ids = Read(zip.Entries.Single(entry => entry.FullName.StartsWith("ppt/charts/_rels/", StringComparison.Ordinal)));
        var data = xml.Root!.Element(chart + "externalData")!;
        var relationship = ids.Root!.Elements(rel + "Relationship").Single(edge =>
            (string?)edge.Attribute("Id") == (string?)data.Attribute(link + "id"));
        if ((string?)relationship.Attribute("Target") != target || (string?)relationship.Attribute("TargetMode") != "External" ||
            (string?)relationship.Attribute("Type") != link.NamespaceName + "/oleObject" ||
            (string?)data.Element(chart + "autoUpdate")?.Attribute("val") != "0" ||
            !xml.Descendants(chart + "f").Any(formula => formula.Value.Contains("[本季度.xlsx]", StringComparison.Ordinal)) ||
            zip.Entries.Any(entry => entry.FullName.StartsWith("ppt/embeddings/", StringComparison.Ordinal)))
            throw new InvalidDataException("The native chart did not contain its safe external relationship and range references.");

        static XDocument Read(ZipArchiveEntry entry)
        {
            using var input = entry.Open();
            return XDocument.Load(input);
        }
    }

    private static async Task WriteWorkbookAsync(string path, int orders, string label, CancellationToken token)
    {
        var sheet = Worksheet.Create(Sheet) with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(new(0, 0), new("季度"))
                .Add(new(0, 1), new("实际订单"))
                .Add(new(1, 0), new(label))
                .Add(new(1, 1), new(orders.ToString(System.Globalization.CultureInfo.InvariantCulture), CellValueKind.Number))
                .Add(new(2, 0), new("目标"))
                .Add(new(2, 1), new("=B2/2"))
        };
        await using var document = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        await document.SaveAsync(path, cancellationToken: token);
    }
}
