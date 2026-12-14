using System.Collections.Immutable;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string EmbeddedWorkbookMime = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    private const int MaximumEmbeddedChartBytes = 4 * 1024 * 1024;
    private const string LinkedChartExtension = "https://works.jalium.app/linked-chart/1";

    private static XElement? SlideChartElement(XElement shape) => shape.Name == P + "graphicFrame"
        ? shape.Element(A + "graphic")?.Element(A + "graphicData")?.Element(ChartXml + "chart") : null;

    private static SlideChart? ReadSlideChart(PackageReader package, string slidePart, XElement link, string identity,
        CompatibilityTarget target, ImmutableArray<CompatibilityNotice>.Builder notices, Action<OfficeChartPackageSource> nativeSource) =>
        ReadEmbeddedOfficeChart(package, slidePart, link, identity, "PPT", notices, out _, target, nativeSource);

    private static SlideChart? ReadEmbeddedOfficeChart(PackageReader package, string hostPart, XElement link, string identity,
        string hostCode, ImmutableArray<CompatibilityNotice>.Builder notices, out bool sourceUnavailable,
        CompatibilityTarget? chartTarget = null, Action<OfficeChartPackageSource>? nativeSource = null)
    {
        sourceUnavailable = false;
        if (RelationshipId(link) is not { } id || package.Related(hostPart, "chart", id) is not { } part ||
            package.TryXml(part) is not { } root ||
            ReadWorksheetChart(package, root, part, identity + ":chart", new(default), true, notices,
                reportWorksheetDesign: false) is not { } model ||
            model.Kind.UsesNumericX() || model.Kind is WorksheetChartKind.Radar or WorksheetChartKind.Combo)
            return null;

        var chart = root.Element(ChartXml + "chart");
        var plot = chart?.Element(ChartXml + "plotArea");
        var group = plot!.Elements().Single(el => el.Name.Namespace == ChartXml &&
            el.Name.LocalName.EndsWith("Chart", StringComparison.Ordinal));
        var workbookLink = chartTarget is not null ? ReadLinkedChartWorkbook(package, part, root, model) : null;
        bool reduced = Val(group, "overlap") is { } overlap &&
                overlap != (model.Grouping == WorksheetChartGrouping.Standard ? "0" : "100") ||
            Val(chart, "dispBlanksAs") is "zero" or "span" || model.DateAxis ||
            plot.Elements(ChartXml + "valAx").Count() > 1 ||
            plot.Elements(ChartXml + "catAx").Count() > 1 ||
            root.Descendants().Any(el => el.Name.Namespace == ChartXml && el.Name.LocalName is
                "errBars" or "trendline" or "pivotSource" or "dPt" or "multiLvlStrRef" or "manualLayout" or
                "minorGridlines" or "userShapes" or "logBase" or "majorUnit" or "minorUnit" or "min" or "max" ||
                el.Name == ChartXml + "extLst" && (el.Parent != root || el.Elements().Any(extension => !IsLinkedChartExtension(extension)))) ||
            root.Element(ChartXml + "spPr") is not null ||
            chart?.Element(ChartXml + "title")?.Descendants(ChartXml + "strRef").Any() == true ||
            Val(chart?.Element(ChartXml + "legend"), "legendPos") is { } position && position != "b";

        Worksheet? dataSheet = null;
        WorkbookCalculation? calculation = null;
        EmbeddedChartWorkbook? embeddedData = null;
        if (workbookLink is not null)
        {
            sourceUnavailable = true;
        }
        else if (root.Element(ChartXml + "externalData") is { } external)
        {
            try
            {
                if (RelationshipId(external) is not { } relationship || package.Related(part, "package", relationship) is not { } embedded ||
                    !embedded.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("图表数据源不是嵌入的 XLSX。");
                byte[] bytes = package.ReadEmbeddedPart(embedded, MaximumEmbeddedChartBytes);
                using var workbookPackage = new PackageReader(bytes, package.Cancellation);
                if (workbookPackage.Related("", "officeDocument") is not { } workbookPart ||
                    workbookPackage.Xml(workbookPart) is not { } workbookXml || workbookXml.Name != S + "workbook")
                    throw new InvalidDataException("嵌入数据部件不是 XLSX 工作簿。");
                var inspector = nativeSource is not null && !workbookPackage.HasPackageSignatures &&
                    package.IsExclusivelyRelated(part) && package.IsExclusivelyRelated(embedded) &&
                    root.Elements(ChartXml + "externalData").Count() == 1
                    ? new WorkbookPackageInspector(workbookPackage, workbookPart, workbookXml) : null;
                var workbook = ReadWorkbook(workbookPackage, workbookPart, workbookXml, ImmutableArray.CreateBuilder<CompatibilityNotice>(),
                    inspector: inspector);
                if (inspector is not null) embeddedData = new(embedded, relationship, bytes, workbook, inspector.Layout());
                dataSheet = workbook.Sheets.FirstOrDefault();
                calculation = new WorkbookCalculation(workbook);
                reduced |= workbook.Sheets.Length != 1 || workbook.Sheets.Any(sheet => sheet.Cells.Values.Any(cell => cell.IsFormula)) ||
                    workbookPackage.HasUnmodeledExternalRelationships || workbookPackage.HasPackageSignatures;
            }
            catch (Exception error) when (error is InvalidDataException or NotSupportedException or XmlException or EndOfStreamException)
            {
                reduced = true;
                sourceUnavailable = true;
            }
        }
        else if (model.Series.Any(item => item.Values.Formula is not null ||
                 item.Categories?.Formula is not null || item.NameSource?.Formula is not null))
        {
            reduced = true;
            sourceUnavailable = true;
        }

        var resolved = model.Series.Select(item => (item, Values: ReadSource(item.Values), Categories: ReadSource(item.Categories),
            Names: ReadSource(item.NameSource))).ToArray();
        int count = resolved.Length == 0 ? 0 : resolved.Max(item => Math.Max(item.Values.Length, item.Categories.Length));
        if (count == 0 && workbookLink is not null) count = 1;
        if (count is < 1 or > SlideChart.MaximumCategories) return null;
        var category = resolved.FirstOrDefault(item => !item.Categories.IsEmpty).Categories;
        if (category.IsDefault) category = [];
        bool differentCategories = resolved.Any(item => !item.Categories.IsEmpty && !item.Categories.SequenceEqual(category));
        reduced |= differentCategories;

        var labels = Enumerable.Range(0, count).Select(index => index < category.Length
            ? category[index].Display(culture: CultureInfo.InvariantCulture) : (index + 1).ToString(CultureInfo.InvariantCulture)).ToImmutableArray();
        var nativeSeries = group.Elements(ChartXml + "ser").ToArray();
        var labelsElement = group.Element(ChartXml + "dLbls");
        bool showLabels = Val(labelsElement, "showVal") is "1" or "true";
        if (labelsElement?.Elements().Any(child => child.Name.LocalName is not ("showVal" or "dLblPos") &&
            ((string?)child.Attribute("val") is not ("0" or "false"))) == true ||
            nativeSeries.Any(el => el.Element(ChartXml + "dLbls") is not null))
            reduced = true;

        var series = resolved.Select((row, index) =>
        {
            var properties = nativeSeries[index].Element(ChartXml + "spPr");
            string? color = HexColor((string?)properties?.Descendants(A + "srgbClr").FirstOrDefault()?.Attribute("val"));
            bool pie = model.Kind is WorksheetChartKind.Pie or WorksheetChartKind.Doughnut;
            if (properties is not null && (pie || color is null || properties.Elements().Any(el => el.Name.LocalName is not ("ln" or "solidFill"))))
                reduced = true;
            string name = row.Names.IsEmpty ? row.item.Name : row.Names[0].Display(culture: CultureInfo.InvariantCulture);
            if (string.IsNullOrWhiteSpace(name)) name = $"系列 {index + 1}";
            return new SlideChartSeries(name, Enumerable.Range(0, count).Select(i => i < row.Values.Length &&
                row.Values[i].Kind == FormulaValueKind.Number ? (double?)row.Values[i].Number : null).ToImmutableArray(),
                pie || string.Equals(color, SlideChart.DefaultColor(index), StringComparison.OrdinalIgnoreCase) ? null : color);
        }).ToImmutableArray();
        var result = new SlideChart(model.Kind, model.Title, labels, series, model.ShowLegend, showLabels,
            ReadTitle(plot.Element(ChartXml + "catAx") ?? plot.Element(ChartXml + "dateAx")), ReadTitle(plot.Element(ChartXml + "valAx")))
        { Grouping = model.Grouping, WorkbookLink = workbookLink };
        result.Validate();
        if (workbookLink is { CanRefresh: true } && LinkedChartCaches(root, workbookLink) is not null)
            nativeSource?.Invoke(new(part));
        else if (embeddedData is not null && !differentCategories && resolved.All(DataMatchesModel) &&
            chartTarget?.ObjectId is { } chartId &&
            InspectEmbeddedChart(package, part, root, model, result, chartId, embeddedData) is { } embeddedSource)
            nativeSource?.Invoke(embeddedSource);
        if (workbookLink is not null && chartTarget is not null)
            notices.Add(new(hostCode + "-CHART-LINK", part, CompatibilityImpact.Limited,
                "此图表使用演示文稿内保存的数据缓存。可在图表数据面板选择工作簿并刷新。")
                { Targets = [chartTarget] });
        if (reduced)
            notices.Add(Loss(hostCode + "-CHART-DESIGN", part, workbookLink is null
                ? "图表的部分样式、轴设置、原始数据公式或外部来源只随原件保留。编辑副本将可见数据写入新嵌入工作簿。"
                : "此图表的部分样式或轴设置只能随原件保留。编辑副本将保留数据链接和当前缓存。"));
        return result;

        static bool DataMatchesModel((WorksheetChartSeries item, ImmutableArray<FormulaValue> Values,
            ImmutableArray<FormulaValue> Categories, ImmutableArray<FormulaValue> Names) resolved) =>
            resolved.Names is [var name] && !string.IsNullOrWhiteSpace(name.Display(culture: CultureInfo.InvariantCulture)) &&
            resolved.Values.All(value => value.Kind is FormulaValueKind.Number or FormulaValueKind.Blank) &&
            (resolved.item.Categories is not { Kind: WorksheetChartDataKind.Numbers } labels ||
                resolved.Categories.SequenceEqual(labels.Cache));

        ImmutableArray<FormulaValue> ReadSource(WorksheetChartSource? source)
        {
            if (source is null) return [];
            if (source.Formula is not null && calculation is not null && dataSheet is not null)
            {
                var vector = calculation.ReadChartSource(dataSheet.Id, source, SlideChart.MaximumCategories);
                if (vector.Warning is null) return vector.Points.Select(point => point.Value).ToImmutableArray();
                reduced = true;
            }
            return source.Cache;
        }

        static string ReadTitle(XElement? axis) =>
            string.Concat(axis?.Element(ChartXml + "title")?.Descendants(A + "t").Select(item => item.Value) ?? []);
    }

    private static SlideChartWorkbookLink? ReadLinkedChartWorkbook(PackageReader package, string part, XElement root,
        WorksheetChart chart)
    {
        if (RelationshipId(root.Element(ChartXml + "externalData")) is not { } id ||
            SlideChartWorkbookLink.NormalizeTarget(package.ExternalRelationship(part, id, "oleObject") ??
                package.ExternalRelationship(part, id, "package")) is not { } target)
            return null;

        DateTimeOffset? refreshedAt = null;
        var metadata = root.Element(ChartXml + "extLst")?.Elements().FirstOrDefault(IsLinkedChartExtension)?.Element(Id + "linkedChart");
        if (DateTimeOffset.TryParseExact(Attr(metadata, "refreshedAt"), "O", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var timestamp)) refreshedAt = timestamp;
        var link = new SlideChartWorkbookLink(target,
            [.. chart.Series.Select(series => new SlideChartWorkbookSeries(series.Values.Formula,
                series.Categories?.Formula, series.NameSource?.Formula))], refreshedAt);
        try { link.Validate(chart.Series.Length); }
        catch (InvalidDataException) { return null; }
        package.PreserveExternal(part, id);
        return link;
    }

    private static bool IsLinkedChartExtension(XElement extension) =>
        extension.Name == ChartXml + "ext" && Attr(extension, "uri") == LinkedChartExtension &&
        extension.Elements().Count() == 1 && extension.Element(Id + "linkedChart") is not null;

    private static XElement WriteSlideChart(PackageWriter package, SlideObject item, SlideChart chart, int slideNumber,
        int shapeId, XElement? action, List<(string Id, string Type, string Target)> slideRelations)
    {
        string stem = $"slide{slideNumber}-shape{shapeId}";
        string chartRel = $"rIdChart{shapeId}";
        string chartName = WriteEmbeddedOfficeChart(package, "ppt", stem, item.Id, chart);
        slideRelations.Add((chartRel, "chart", "../charts/" + chartName));
        return WriteSlideChartFrame(item, shapeId, chartRel, action);
    }

    private static XElement WriteSlideChartFrame(SlideObject item, int shapeId, string chartRel, XElement? action = null)
    {
        var bounds = item.Bounds;
        return new XElement(P + "graphicFrame",
            new XElement(P + "nvGraphicFramePr",
                new XElement(P + "cNvPr", new XAttribute("id", shapeId), new XAttribute("name", $"Chart {shapeId - 1}"),
                    item.AlternateText.Length > 0 ? new XAttribute("descr", item.AlternateText) : null, action),
                new XElement(P + "cNvGraphicFramePr", new XElement(A + "graphicFrameLocks", new XAttribute("noGrp", 1))),
                new XElement(P + "nvPr")),
            new XElement(P + "xfrm", item.Rotation != 0 ? new XAttribute("rot", (int)Math.Round(item.Rotation % 360 * 60_000)) : null,
                XY("off", bounds.X, bounds.Y), Ext("ext", bounds.Width, bounds.Height)),
            new XElement(A + "graphic", new XElement(A + "graphicData", new XAttribute("uri", ChartXml.NamespaceName),
                new XElement(ChartXml + "chart", new XAttribute(R + "id", chartRel)))));
    }

    private static string WriteEmbeddedOfficeChart(PackageWriter package, string directory, string stem, Guid objectId, SlideChart chart)
    {
        string chartName = stem + ".xml", workbookName = stem + ".xlsx";
        string chartPath = directory + "/charts/" + chartName;
        var root = WriteOfficeChartPart(objectId, chart, "rIdWorkbook");
        if (chart.WorkbookLink is { } link)
            package.Relationships(chartPath, [], [("rIdWorkbook", "oleObject", link.Target)]);
        else
        {
            package.AddEmbeddedPart(directory + "/embeddings/" + workbookName,
                Write(BuildChartWorkbook(objectId, chart), DocumentFormat.Xlsx, package.Cancellation), EmbeddedWorkbookMime);
            package.Relationships(chartPath, ("rIdWorkbook", "package", "../embeddings/" + workbookName));
        }
        package.Add(chartPath, root, ChartMime);
        return chartName;
    }

    private static string AppendOfficeChart(PackageReader package, string owner, string directory, Guid objectId, SlideChart chart,
        Dictionary<string, XElement> parts, Dictionary<string, byte[]> binaries, out OfficeChartPackageSource source)
    {
        if (chart.WorkbookLink is not null) throw new InvalidDataException("原包只能追加带内嵌数据的图表。");
        string stem = $"works-chart-{objectId:N}";
        string chartPath = AttachPackagePart(package, owner, directory + "/charts/", stem, ".xml",
            OfficeRelationship + "chart", ChartMime, "rIdWorksChart", parts, binaries, out string relationship);
        string workbookPath = AttachPackagePart(package, chartPath, directory + "/embeddings/", stem, ".xlsx",
            OfficeRelationship + "package", EmbeddedWorkbookMime, "rIdWorkbook", parts, binaries, out string workbookRelationship);
        binaries.Add(workbookPath, Write(BuildChartWorkbook(objectId, chart), DocumentFormat.Xlsx, package.Cancellation));
        parts.Add(chartPath, WriteOfficeChartPart(objectId, chart, workbookRelationship));
        source = new(chartPath, new(workbookPath, workbookRelationship, true, []));
        return relationship;
    }

    private static XElement WriteOfficeChartPart(Guid objectId, SlideChart chart, string workbookRelationship)
    {
        var root = WriteWorksheetChart(chart.Project(objectId, workbookReferences: true));
        root.Add(new XAttribute(XNamespace.Xmlns + "r", R));
        root.Add(new XElement(ChartXml + "externalData", new XAttribute(R + "id", workbookRelationship), ChartValue("autoUpdate", 0)));
        var plot = root.Element(ChartXml + "chart")!.Element(ChartXml + "plotArea")!;
        var group = plot.Elements().First();
        foreach (var (series, index) in group.Elements(ChartXml + "ser").Select((series, index) => (series, index)))
        {
            var fill = SolidFill(chart.Series[index].Color ?? SlideChart.DefaultColor(index));
            bool pie = chart.Kind is WorksheetChartKind.Pie or WorksheetChartKind.Doughnut;
            if (!pie)
            {
                var paint = chart.Kind == WorksheetChartKind.Line ? new XElement(A + "ln", new XAttribute("w", 25_400), fill) : fill;
                series.Element(ChartXml + "tx")!.AddAfterSelf(new XElement(ChartXml + "spPr", paint));
            }
        }
        if (chart.ShowDataLabels)
            group.Elements(ChartXml + "ser").Last().AddAfterSelf(new XElement(ChartXml + "dLbls", ChartValue("showVal", 1)));
        AddAxisTitle("catAx", chart.CategoryAxisTitle);
        AddAxisTitle("valAx", chart.ValueAxisTitle);
        if (chart.WorkbookLink is { } link) WriteLinkedChartStamp(root, link);
        return root;

        void AddAxisTitle(string axis, string title)
        {
            if (title.Length == 0 || plot.Element(ChartXml + axis) is not { } axisElement) return;
            var text = new XElement(ChartXml + "title", new XElement(ChartXml + "tx", new XElement(ChartXml + "rich",
                new XElement(A + "bodyPr"), new XElement(A + "lstStyle"),
                new XElement(A + "p", new XElement(A + "r", new XElement(A + "t", title))))));
            (axisElement.Element(ChartXml + "majorGridlines") ?? axisElement.Element(ChartXml + "axPos"))!.AddAfterSelf(text);
        }
    }

    private static void WriteLinkedChartStamp(XElement root, SlideChartWorkbookLink link)
    {
        var extensions = root.Element(ChartXml + "extLst");
        var extension = extensions?.Elements().FirstOrDefault(IsLinkedChartExtension);
        if (link.RefreshedAt is not { } time)
        {
            extension?.Remove();
            if (extensions is { HasElements: false }) extensions.Remove();
            return;
        }
        if (extensions is null)
        {
            extensions = new XElement(ChartXml + "extLst");
            root.Add(extensions);
        }
        var metadata = extension?.Element(Id + "linkedChart");
        if (metadata is null)
        {
            metadata = new XElement(Id + "linkedChart");
            extensions.Add(new XElement(ChartXml + "ext", new XAttribute("uri", LinkedChartExtension), metadata));
        }
        metadata.SetAttributeValue("refreshedAt", time.ToString("O", CultureInfo.InvariantCulture));
    }

    private static List<XElement>? LinkedChartCaches(XElement root, SlideChartWorkbookLink link)
    {
        var plots = root.Element(ChartXml + "chart")?.Element(ChartXml + "plotArea")?.Elements()
            .Where(element => element.Name.Namespace == ChartXml && element.Name.LocalName.EndsWith("Chart", StringComparison.Ordinal))
            .ToArray();
        if (plots is not [var plot]) return null;
        var series = plot.Elements(ChartXml + "ser").ToArray();
        if (series.Length != link.Series.Length) return null;
        var caches = new List<XElement>();
        for (int i = 0; i < series.Length; i++)
        {
            var binding = link.Series[i];
            if (!Add(series[i], "val", "num", binding.Values) || !Add(series[i], "cat", "str", binding.Categories) ||
                !Add(series[i], "tx", "str", binding.Name)) return null;
        }
        return caches;

        bool Add(XElement row, string field, string type, string? formula)
        {
            if (formula is null) return true;
            var reference = row.Element(ChartXml + field)?.Element(ChartXml + (type + "Ref"));
            if (reference is null || reference.Element(ChartXml + "f")?.Value != formula[1..] ||
                reference.Element(ChartXml + (type + "Cache")) is not { } cache ||
                cache.Elements().Any(point => point.Name != ChartXml + "ptCount" &&
                    point.Name != ChartXml + "formatCode" && point.Name != ChartXml + "pt"))
                return false;
            caches.Add(cache);
            return true;
        }
    }

    private static void PatchLinkedChartCache(XElement root, SlideChart chart)
    {
        if (chart.WorkbookLink is not { } link || LinkedChartCaches(root, link) is not { } before ||
            LinkedChartCaches(WriteWorksheetChart(chart.Project(Guid.Empty, workbookReferences: true)), link) is not { } after ||
            before.Count != after.Count)
            throw new InvalidDataException("原生图表缓存与保存预检不一致。");
        for (int i = 0; i < before.Count; i++)
        {
            before[i].Elements().Where(IsPointData).Remove();
            before[i].Add(after[i].Elements().Where(IsPointData).Select(element => new XElement(element)));
        }
        WriteLinkedChartStamp(root, link);

        static bool IsPointData(XElement element) => element.Name == ChartXml + "ptCount" || element.Name == ChartXml + "pt";
    }

    private static WorkbookDocument BuildChartWorkbook(Guid id, SlideChart chart)
    {
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        cells[new(0, 0)] = new Cell("类别", CellValueKind.Text);
        for (int row = 0; row < chart.Categories.Length; row++)
            cells[new(row + 1, 0)] = new Cell(chart.Categories[row], CellValueKind.Text);
        for (int column = 0; column < chart.Series.Length; column++)
        {
            var series = chart.Series[column];
            cells[new(0, column + 1)] = new Cell(series.Name, CellValueKind.Text);
            for (int row = 0; row < series.Values.Length; row++)
                if (series.Values[row] is { } value)
                    cells[new(row + 1, column + 1)] = new Cell(value.ToString("R", CultureInfo.InvariantCulture), CellValueKind.Number);
        }
        string key = id.ToString("N");
        return new WorkbookDocument(StableIds.From(key, "chartWorkbook"),
            [new Worksheet(StableIds.From(key, "chartSheet"), "ChartData", cells.ToImmutable())]);
    }
}
