using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Xml;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

public enum WorksheetAdvancedChartKind
{
    Waterfall, Histogram, Pareto, BoxAndWhisker, Treemap, Sunburst, Funnel, RegionMap, Stock, Surface, ThreeDimensional
}

public enum WorksheetChartPreviewKind { OriginalOnly, CachedValues, EmbeddedImage }

/// <summary>Capabilities for the original, retained chart type. Authoring uses a literal snapshot of the selection.</summary>
public sealed record WorksheetAdvancedChartProfile(WorksheetAdvancedChartKind Kind, string Name, string DataHint,
    bool CanCreateSnapshot, bool CanRenderCache);

/// <summary>Immutable projection. The authoritative native parts stay on Worksheet.DrawingPassthrough.</summary>
public sealed class WorksheetAdvancedChart
{
    internal WorksheetAdvancedChart(WorksheetDrawingPassthrough item, WorksheetAdvancedChartKind kind, string title,
        string description, bool print, RasterAsset? preview, AdvancedChartData? data)
    {
        Id = item.Id;
        DrawingOrder = item.DrawingOrder;
        Anchor = item.Anchor!;
        PrintWithSheet = print;
        Profile = WorksheetAdvancedCharts.Profile(kind);
        Title = string.IsNullOrWhiteSpace(title) ? Profile.Name : title;
        Description = description;
        Picture = preview;
        Data = data;
    }

    public Guid Id { get; }
    public int DrawingOrder { get; }
    public WorksheetChartAnchor Anchor { get; }
    public bool PrintWithSheet { get; }
    public WorksheetAdvancedChartProfile Profile { get; }
    public WorksheetAdvancedChartKind Kind => Profile.Kind;
    public string Title { get; }
    public string Description { get; }
    public RasterAsset? Picture { get; }
    internal AdvancedChartData? Data { get; }
    public WorksheetChartPreviewKind PreviewKind => Picture is not null ? WorksheetChartPreviewKind.EmbeddedImage :
        Data is not null ? WorksheetChartPreviewKind.CachedValues : WorksheetChartPreviewKind.OriginalOnly;
    public string PreviewDescription => PreviewKind switch
    {
        WorksheetChartPreviewKind.EmbeddedImage => "显示文件内的预览图，不随单元格变化。",
        WorksheetChartPreviewKind.CachedValues => "按图表缓存绘制，样式可能不同，不随单元格变化。",
        _ => "没有可用的预览，请在支持此图表的客户端查看。"
    };
}

internal sealed record AdvancedChartData(double[] Values, string[][] Labels)
{
    internal bool[] Totals { get; init; } = [];
    internal double[] Cumulative { get; init; } = [];
    internal BoxSummary[] Boxes { get; init; } = [];
    internal double[][] Quotes { get; init; } = [];
    internal string Label(int i) => Labels.Length > 0 ? Labels[^1][i] : (i + 1).ToString(CultureInfo.InvariantCulture);
}

internal sealed record BoxSummary(double Low, double Q1, double Median, double Q3, double High, double[] Outliers);

public static partial class WorksheetAdvancedCharts
{
    internal const string Relationship = "http://schemas.microsoft.com/office/2014/relationships/chartEx";
    internal const string ContentType = "application/vnd.ms-office.chartex+xml";
    internal static readonly XNamespace Cx = "http://schemas.microsoft.com/office/drawing/2014/chartex";
    private static readonly XNamespace C = "http://schemas.openxmlformats.org/drawingml/2006/chart";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Xdr = "http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing";
    private static readonly XNamespace Mc = "http://schemas.openxmlformats.org/markup-compatibility/2006";
    private const int MaxPoints = 4096;
    private const int MaxCategories = 128;
    private const int MaxSeries = 16;
    private static readonly ConditionalWeakTable<WorksheetDrawingPassthrough, Projection> Projections = new();
    private sealed record Projection(WorksheetAdvancedChart? Chart);

    public static ImmutableArray<WorksheetAdvancedChartProfile> Profiles { get; } =
    [
        new(WorksheetAdvancedChartKind.Waterfall, "瀑布图", "首列为阶段，第二列为有正负号的增减额。", true, true),
        new(WorksheetAdvancedChartKind.Histogram, "直方图", "单列数值，按样本分组统计频数。", true, true),
        new(WorksheetAdvancedChartKind.Pareto, "帕累托图", "首列为类别，第二列为非负数值。按类别汇总。", true, true),
        new(WorksheetAdvancedChartKind.BoxAndWhisker, "箱线图", "每列为一组数值，至少两行样本。", true, true),
        new(WorksheetAdvancedChartKind.Treemap, "树状图", "前 1–4 列为逐级分类，末列为非负权重。", true, true),
        new(WorksheetAdvancedChartKind.Sunburst, "旭日图", "前 1–4 列为逐级分类，末列为非负权重。", true, true),
        new(WorksheetAdvancedChartKind.Funnel, "漏斗图", "首列为阶段，第二列为非负数值，保持行顺序。", true, true),
        new(WorksheetAdvancedChartKind.RegionMap, "地图", "保留原始地理数据和文件内预览。", false, false),
        new(WorksheetAdvancedChartKind.Stock, "股价图", "首列为日期，其后按最高、最低、收盘排列，可在最高前加开盘。", true, true),
        new(WorksheetAdvancedChartKind.Surface, "曲面图", "保留原始曲面及文件内预览。", false, false),
        new(WorksheetAdvancedChartKind.ThreeDimensional, "三维图", "保留原始视角、系列及文件内预览。", false, false)
    ];

    public static WorksheetAdvancedChartProfile Profile(WorksheetAdvancedChartKind kind) =>
        (uint)kind < Profiles.Length ? Profiles[(int)kind] : throw new ArgumentOutOfRangeException(nameof(kind));

    public static ImmutableArray<WorksheetAdvancedChart> Get(Worksheet sheet)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        if (sheet.DrawingPassthrough.IsEmpty) return [];
        return [.. sheet.DrawingPassthrough.Select(Read).OfType<WorksheetAdvancedChart>().OrderBy(item => item.DrawingOrder)];
    }

    internal static WorksheetAdvancedChart? Read(WorksheetDrawingPassthrough item) =>
        item.Anchor is null || !item.Relationships.Any(edge => IsChart(edge.Type)) ? null :
            Projections.GetValue(item, static value => new(Parse(value))).Chart;

    private static bool IsChart(string type) => type == Relationship || type.EndsWith("/chart", StringComparison.Ordinal);

    private static WorksheetAdvancedChart? Parse(WorksheetDrawingPassthrough item)
    {
        try
        {
            using var input = new StringReader(item.Xml);
            using var reader = XmlReader.Create(input, Settings());
            var drawing = XElement.Load(reader);
            var frames = drawing.Descendants(Xdr + "graphicFrame").Where(node => !node.Ancestors(Mc + "Fallback").Any()).ToArray();
            if (frames.Length != 1) return null;
            var frame = frames[0];
            var graphic = frame.Element(A + "graphic")?.Element(A + "graphicData");
            var link = graphic?.Element(Cx + "chart") ?? graphic?.Element(C + "chart");
            if (link is null) return null;
            var ns = link.Name.Namespace;
            var target = Resolve(item, item.Relationships, (string?)link.Attribute(R + "id"),
                edge => ns == Cx ? edge.Type == Relationship : edge.Type.EndsWith("/chart", StringComparison.Ordinal));
            if (target is null || target.ContentType != (ns == Cx ? ContentType : "application/vnd.openxmlformats-officedocument.drawingml.chart+xml"))
                return null;
            using var stream = new MemoryStream(target.Bytes.ToArray(), writable: false);
            using var chartReader = XmlReader.Create(stream, Settings());
            var space = XElement.Load(chartReader);
            if (space.Name != ns + "chartSpace" || space.Element(ns + "chart") is not { } chart ||
                chart.Element(ns + "plotArea") is not { } plot) return null;
            var series = ns == Cx ? plot.Element(Cx + "plotAreaRegion")?.Elements(Cx + "series").Take(MaxSeries + 2).ToArray() ?? [] :
                plot.Elements().Where(node => node.Name.Namespace == C && node.Name.LocalName.EndsWith("Chart", StringComparison.Ordinal)).ToArray();
            if (Recognize(ns, series) is not { } kind) return null;
            var title = chart.Element(ns + "title")?.Element(ns + "tx");
            string caption = title?.Element(Cx + "txData")?.Element(Cx + "v")?.Value ??
                title?.Descendants(C + "v").FirstOrDefault()?.Value ?? string.Concat(title?.Descendants(A + "t").Select(text => text.Value) ?? []);
            string description = (string?)frame.Element(Xdr + "nvGraphicFramePr")?.Element(Xdr + "cNvPr")?.Attribute("descr") ?? "";
            var anchor = OpenXmlFormat.NativeAnchors(drawing).FirstOrDefault(node => node.Descendants().Contains(frame));
            bool print = (string?)anchor?.Element(Xdr + "clientData")?.Attribute("fPrintsWithSheet") is not ("0" or "false");
            var preview = Preview(item, target, space, drawing);
            var data = Profile(kind).CanRenderCache ? ReadData(space, kind, series) : null;
            return new(item, kind, Short(caption, 512), Short(description, 2048), print, preview, data);
        }
        catch (Exception error) when (error is XmlException or InvalidDataException or IOException)
        {
            return null;
        }
    }

    private static XmlReaderSettings Settings() => new()
    {
        DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
        MaxCharactersInDocument = WorksheetDrawings.MaximumPartBytes, IgnoreComments = true, IgnoreProcessingInstructions = true
    };

    private static WorksheetAdvancedChartKind? Recognize(XNamespace ns, XElement[] groups)
    {
        if (ns == Cx)
        {
            string? first = (string?)groups.FirstOrDefault()?.Attribute("layoutId");
            return first switch
            {
                "waterfall" => WorksheetAdvancedChartKind.Waterfall,
                "funnel" => WorksheetAdvancedChartKind.Funnel,
                "boxWhisker" => WorksheetAdvancedChartKind.BoxAndWhisker,
                "treemap" => WorksheetAdvancedChartKind.Treemap,
                "sunburst" => WorksheetAdvancedChartKind.Sunburst,
                "regionMap" => WorksheetAdvancedChartKind.RegionMap,
                "paretoLine" => WorksheetAdvancedChartKind.Pareto,
                "clusteredColumn" => groups.Any(group => (string?)group.Attribute("layoutId") == "paretoLine")
                    ? WorksheetAdvancedChartKind.Pareto : WorksheetAdvancedChartKind.Histogram,
                _ => null
            };
        }
        if (groups.Any(node => node.Name == C + "stockChart")) return WorksheetAdvancedChartKind.Stock;
        if (groups.Any(node => node.Name.LocalName is "surfaceChart" or "surface3DChart")) return WorksheetAdvancedChartKind.Surface;
        if (groups.Any(node => node.Name.LocalName is "bar3DChart" or "pie3DChart" or "area3DChart" or "line3DChart"))
            return WorksheetAdvancedChartKind.ThreeDimensional;
        return null;
    }

    private static WorksheetDrawingPart? Resolve(WorksheetDrawingPassthrough item,
        ImmutableArray<WorksheetDrawingRelationship> edges, string? id, Func<WorksheetDrawingRelationship, bool> predicate)
    {
        var edge = edges.FirstOrDefault(candidate => !candidate.External && candidate.Id == id && predicate(candidate));
        return edge is null ? null : item.Parts.FirstOrDefault(part => part.Path.Equals(edge.Target, StringComparison.OrdinalIgnoreCase));
    }

    private static RasterAsset? Preview(WorksheetDrawingPassthrough item, WorksheetDrawingPart chart, XElement space, XElement drawing)
    {
        static bool Image(WorksheetDrawingRelationship edge) => edge.Type.EndsWith("/image", StringComparison.Ordinal);
        RasterAsset? ReadImage(WorksheetDrawingPart? part)
        {
            if (part is null || part.ContentType is not ("image/png" or "image/jpeg")) return null;
            try { return RasterAsset.Read(part.Bytes.AsSpan()) with { Bytes = part.Bytes }; }
            catch (Exception error) when (error is InvalidDataException or NotSupportedException) { return null; }
        }

        var embedded = ReadImage(Resolve(item, chart.Relationships, (string?)space.Attribute("fallbackImg") ??
            (string?)space.Attribute(R + "fallbackImg"), Image));
        if (embedded is not null) return embedded;
        foreach (var picture in drawing.Descendants(Mc + "Fallback").Descendants(Xdr + "pic"))
        {
            string? id = (string?)picture.Element(Xdr + "blipFill")?.Element(A + "blip")?.Attribute(R + "embed");
            if (ReadImage(Resolve(item, item.Relationships, id, Image)) is { } fallback) return fallback;
        }
        return null;
    }

    private static string Short(string text, int length) =>
        text.Length <= length ? text : text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];
}
