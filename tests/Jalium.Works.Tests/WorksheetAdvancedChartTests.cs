using System.Collections.Immutable;
using System.Text;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using SkiaSharp;
using Format = Jalium.Works.Engine.DocumentFormat;
using Kind = Jalium.Works.Engine.WorksheetAdvancedChartKind;
using Preview = Jalium.Works.Engine.WorksheetChartPreviewKind;

namespace Jalium.Works.Tests;

public sealed class WorksheetAdvancedChartTests
{
    private static readonly XNamespace Cx = "http://schemas.microsoft.com/office/drawing/2014/chartex";
    private static readonly XNamespace C = "http://schemas.openxmlformats.org/drawingml/2006/chart";
    private static readonly XNamespace Mc = "http://schemas.openxmlformats.org/markup-compatibility/2006";
    private static readonly XNamespace Xdr = "http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly CellRange Pairs = new(new(0, 0), new(4, 1));

    [Fact]
    public void ProfilesCoverAllKinds()
    {
        Assert.Equal(Enum.GetValues<Kind>(), WorksheetAdvancedCharts.Profiles.Select(profile => profile.Kind));
        Assert.Equal(8, WorksheetAdvancedCharts.Profiles.Count(profile => profile.CanCreateSnapshot));
        Assert.All(WorksheetAdvancedCharts.Profiles, profile =>
        {
            Assert.Equal(profile, WorksheetAdvancedCharts.Profile(profile.Kind));
            Assert.NotEmpty(profile.DataHint);
        });
    }

    [Theory]
    [InlineData(Kind.Waterfall, 0, 1)]
    [InlineData(Kind.Histogram, 1, 1)]
    [InlineData(Kind.Pareto, 0, 1)]
    [InlineData(Kind.BoxAndWhisker, 1, 2)]
    [InlineData(Kind.Treemap, 0, 2)]
    [InlineData(Kind.Sunburst, 0, 2)]
    [InlineData(Kind.Funnel, 0, 1)]
    [InlineData(Kind.Stock, 0, 3)]
    [InlineData(Kind.Stock, 0, 4)]
    public async Task NativeLiteralChartsSurviveSaveAndDoNotReplaceOriginals(Kind kind, int first, int last)
    {
        var sheet = Sample();
        if (kind == Kind.Stock && last == 3)
            sheet = sheet with { Cells = sheet.Cells.SetItems(Enumerable.Range(1, 4).SelectMany(row =>
                Enumerable.Range(1, 3).Select(column => KeyValuePair.Create(new CellAddress(row, column), sheet.Cells[new(row, column + 1)])))) };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var id = Guid.NewGuid();
        var options = new WorksheetAdvancedChartOptions
        {
            Description = "月度数据的对比", BinCount = kind == Kind.Histogram ? 3 : null,
            Subtotals = kind == Kind.Waterfall ? [0, 3] : [],
            InclusiveMedian = kind == Kind.BoxAndWhisker,
            Anchor = new(new(new(3, 6))), PrintWithSheet = false
        };
        var range = new CellRange(new(0, first), new(4, last));
        var preview = ExcelSdk.PreviewAdvancedChart(session, sheet.Id, range, kind, "季度汇总", options);
        Assert.Equal(Preview.CachedValues, preview.PreviewKind);
        Assert.Empty(ExcelSdk.GetAdvancedCharts(session, sheet.Id));
        ExcelSdk.InsertAdvancedChart(session, sheet.Id, id, range, kind, "季度汇总", options);
        var original = Assert.Single(ExcelSdk.GetDocument(session).Sheets[0].DrawingPassthrough);
        var bytes = Assert.Single(original.Parts).Bytes.ToArray();
        foreach (var format in new[] { Format.Xlsx, Format.Works })
        {
            using var memory = new MemoryStream();
            await session.SaveCopyAsync(memory, format);
            if (format == Format.Xlsx)
            {
                using var file = SpreadsheetDocument.Open(new MemoryStream(memory.ToArray()), false);
                var issues = new OpenXmlValidator(DocumentFormat.OpenXml.FileFormatVersions.Office2021).Validate(file)
                    .Select(issue => issue.Description + " " + issue.Path?.XPath).ToArray();
                Assert.True(issues.Length == 0, string.Join("\n", issues));
                var drawing = Assert.Single(file.WorkbookPart!.WorksheetParts).DrawingsPart!;
                if (kind == Kind.Stock) Assert.Single(drawing.ChartParts);
                else Assert.Single(drawing.ExtendedChartParts);
                Assert.Empty(drawing.ImageParts);
            }
            memory.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(memory, new(format == Format.Xlsx ? "Chart.xlsx" : "Chart.jwork"));
            var tab = Assert.Single(ExcelSdk.GetDocument(reopened).Sheets);
            var chart = Assert.Single(ExcelSdk.GetAdvancedCharts(reopened, tab.Id));
            Assert.Equal(kind, chart.Kind);
            Assert.Equal(id, chart.Id);
            Assert.Equal(options.Anchor, chart.Anchor);
            Assert.Equal("季度汇总", chart.Title);
            Assert.Equal(options.Description, chart.Description);
            Assert.False(chart.PrintWithSheet);
            Assert.Equal(Preview.CachedValues, chart.PreviewKind);
            Assert.Empty(tab.Drawings);
            Assert.Empty(tab.Charts);
            Assert.Equal(bytes, Assert.Single(Assert.Single(tab.DrawingPassthrough).Parts).Bytes.ToArray());
            if (format == Format.Xlsx)
            {
                var notice = Assert.Single(reopened.GetCompatibilityReport().Items, item => item.Notice.Code == "XLS-ADVANCED-CHART");
                Assert.True(Assert.Single(notice.Locations).CanLocate);
                Assert.DoesNotContain(reopened.GetCompatibilityReport().Items, item => item.Notice.Code == "XLS-DRAWING-OBJECT");
            }
        }
    }

    [Fact]
    public async Task MovingAndRemovingAreRevisionCheckedAndUndoable()
    {
        var sheet = Sample();
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var id = Guid.NewGuid();
        long revision = session.GetSnapshot().Revision;
        ExcelSdk.InsertAdvancedChart(session, sheet.Id, id, Pairs, Kind.Waterfall, "流量", expectedRevision: revision);
        var chart = Assert.Single(ExcelSdk.GetAdvancedCharts(session, sheet.Id));
        var anchor = new WorksheetChartAnchor(new(new(4, 5)));
        Assert.Equal("REVISION_CONFLICT", Assert.Throws<WorksSdkException>(
            () => ExcelSdk.MoveAdvancedChart(session, sheet.Id, id, anchor, revision)).Diagnostic.Code);
        ExcelSdk.MoveAdvancedChart(session, sheet.Id, id, anchor);
        Assert.Equal(anchor, Assert.Single(ExcelSdk.GetAdvancedCharts(session, sheet.Id)).Anchor);
        ExcelSdk.RemoveAdvancedChart(session, sheet.Id, id);
        Assert.Empty(ExcelSdk.GetAdvancedCharts(session, sheet.Id));
        Assert.True(session.Undo());
        Assert.Equal(anchor, Assert.Single(ExcelSdk.GetAdvancedCharts(session, sheet.Id)).Anchor);
        Assert.True(session.Undo());
        Assert.Equal(chart.Anchor, Assert.Single(ExcelSdk.GetAdvancedCharts(session, sheet.Id)).Anchor);
        Assert.True(session.Undo());
        Assert.Empty(ExcelSdk.GetAdvancedCharts(session, sheet.Id));
    }

    [Fact]
    public async Task InvalidDataAndUnsupportedTypesDoNotCreatePartialDrawings()
    {
        var sheet = Sample();
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        foreach (var kind in new[] { Kind.RegionMap, Kind.ThreeDimensional, Kind.Surface, Kind.Stock, Kind.Histogram })
            Assert.Equal("INVALID_ARGUMENT", Assert.Throws<WorksSdkException>(
                () => ExcelSdk.InsertAdvancedChart(session, sheet.Id, Guid.NewGuid(), Pairs, kind, "")).Diagnostic.Code);
        Assert.Throws<ArgumentException>(() => ExcelSdk.PreviewAdvancedChart(session, sheet.Id, Pairs, Kind.Waterfall, "",
            new() { Subtotals = [0, 0] }));
        Assert.Throws<ArgumentException>(() => ExcelSdk.PreviewAdvancedChart(session, sheet.Id, Pairs, Kind.Waterfall, "",
            new() { Subtotals = [4] }));
        Assert.Throws<ArgumentException>(() => ExcelSdk.PreviewAdvancedChart(session, sheet.Id, new(new(0, 1), new(4, 1)),
            Kind.Histogram, "", new() { BinCount = 0 }));
        Assert.Throws<ArgumentException>(() => ExcelSdk.PreviewAdvancedChart(session, sheet.Id,
            new(new(0, 0), new(6, 1)), Kind.Pareto, ""));
        Assert.Empty(ExcelSdk.GetAdvancedCharts(session, sheet.Id));
        Assert.Empty(ExcelSdk.GetDocument(session).Sheets[0].DrawingPassthrough);
    }

    [Fact]
    public async Task AlternateContentRetainsOriginalAndRebasesBothAnchorsAfterEditingCells()
    {
        var sheet = Sample();
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        ExcelSdk.InsertAdvancedChart(session, sheet.Id, Guid.NewGuid(), Pairs, Kind.Funnel, "转化",
            new() { Anchor = new(new(new(4, 4))) });
        var item = Assert.Single(ExcelSdk.GetDocument(session).Sheets[0].DrawingPassthrough);
        using var bitmap = new SKBitmap(20, 12);
        bitmap.Erase(SKColors.OrangeRed);
        var png = bitmap.Encode(SKEncodedImageFormat.Png, 100).ToArray();
        var anchor = XElement.Parse(item.Xml);
        var backup = new XElement(anchor);
        backup.Element(Xdr + "graphicFrame")!.ReplaceWith(new XElement(Xdr + "pic",
            new XElement(Xdr + "nvPicPr", new XElement(Xdr + "cNvPr", new XAttribute("id", 1), new XAttribute("name", "预览")),
                new XElement(Xdr + "cNvPicPr")),
            new XElement(Xdr + "blipFill", new XElement(A + "blip", new XAttribute(R + "embed", "image")),
                new XElement(A + "stretch", new XElement(A + "fillRect"))),
            new XElement(Xdr + "spPr", new XElement(A + "prstGeom", new XAttribute("prst", "rect"), new XElement(A + "avLst")))));
        var wrapper = new XElement(Mc + "AlternateContent", new XAttribute(XNamespace.Xmlns + "mc", Mc),
            new XAttribute(XNamespace.Xmlns + "cx", Cx),
            new XElement(Mc + "Choice", new XAttribute("Requires", "cx"), anchor), new XElement(Mc + "Fallback", backup));
        const string path = "xl/media/preview.png";
        var native = item with
        {
            Xml = wrapper.ToString(),
            Parts = item.Parts.Add(new(path, "image/png", [.. png], [])),
            Relationships = item.Relationships.Add(new("image", R.NamespaceName + "/image", path))
        };
        await using var original = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet with { DrawingPassthrough = [native] }]));
        using var input = new MemoryStream();
        await original.SaveCopyAsync(input, Format.Xlsx);
        input.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(input, new("预览.xlsx"));
        var before = Assert.Single(ExcelSdk.GetAdvancedCharts(reopened, sheet.Id));
        Assert.Equal(Preview.EmbeddedImage, before.PreviewKind);
        Assert.Equal(png, before.Picture!.Bytes.ToArray());
        reopened.ApplyCommands(new(reopened.DocumentId, reopened.GetSnapshot().Revision, Guid.NewGuid(), "test",
            [new InsertWorksheetAxis(sheet.Id, WorksheetAxis.Row, 1, 2), new SetCells(sheet.Id,
                ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(2, 0), new("新标题")))]));
        using var copy = new MemoryStream();
        var plan = reopened.PreflightSave(Format.Xlsx);
        Assert.DoesNotContain(plan.Notices, notice => notice.Impact == CompatibilityImpact.PotentialLoss);
        await reopened.SaveCopyAsync(copy, Format.Xlsx);
        copy.Position = 0;
        await using var again = await ExcelSdk.OpenAsync(copy, new("更新.xlsx"));
        var after = Assert.Single(ExcelSdk.GetAdvancedCharts(again, sheet.Id));
        Assert.Equal(new CellAddress(6, 4), after.Anchor.From.Cell);
        Assert.Equal(png, after.Picture!.Bytes.ToArray());
        var preserved = Assert.Single(ExcelSdk.GetDocument(again).Sheets[0].DrawingPassthrough);
        var xml = XElement.Parse(preserved.Xml);
        Assert.Equal(2, xml.Descendants(Xdr + "row").Count());
        Assert.All(xml.Descendants(Xdr + "row"), row => Assert.Equal("6", row.Value));
        Assert.Equal(item.Parts[0].Bytes.ToArray(), Assert.Single(preserved.Parts, part => part.ContentType.EndsWith("+xml")).Bytes.ToArray());
        Assert.Single(xml.Descendants(Cx + "chart"));
        Assert.Single(xml.Descendants(Xdr + "pic"));
        Assert.Empty(ExcelSdk.GetDocument(again).Sheets[0].Drawings);
        using var image = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(again.GetSnapshot(), image, new(1, 72));
        using var pixels = SKBitmap.Decode(image.ToArray());
        Assert.Contains(SKColors.OrangeRed, pixels.Pixels);
        if (OperatingSystem.IsWindows())
        {
            var pdf = await DocumentOutput.RenderPdfAsync(again.GetSnapshot(), "Fallback");
            using var read = UglyToad.PdfPig.PdfDocument.Open(pdf.Bytes);
            Assert.Single(read.GetPage(1).GetImages());
        }
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("gap")]
    [InlineData("nan")]
    [InlineData("geography")]
    [InlineData("3d")]
    [InlineData("surface")]
    public async Task UnsupportedProjectionsKeepTheNativeBytes(string scenario)
    {
        var sheet = Sample();
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        bool classic = scenario is "3d" or "surface";
        var range = classic ? new CellRange(new(0, 0), new(4, 4)) : Pairs;
        ExcelSdk.InsertAdvancedChart(session, sheet.Id, Guid.NewGuid(), range, classic ? Kind.Stock : Kind.Waterfall, "保留");
        var item = Assert.Single(ExcelSdk.GetDocument(session).Sheets[0].DrawingPassthrough);
        var part = item.Parts[0];
        var xml = ReadChartXml(part);
        if (classic) xml.Descendants(C + "stockChart").Single().Name = C + (scenario == "3d" ? "bar3DChart" : "surface3DChart");
        else if (scenario == "geography") xml.Descendants(Cx + "series").Single().SetAttributeValue("layoutId", "regionMap");
        else
        {
            var point = xml.Descendants(Cx + "numDim").Descendants(Cx + "pt").Last();
            if (scenario == "duplicate") point.SetAttributeValue("idx", 0);
            else if (scenario == "gap") point.Remove();
            else point.Value = "NaN";
        }
        byte[] bytes = Encoding.UTF8.GetBytes(xml.ToString());
        var modified = item with { Parts = [part with { Bytes = [.. bytes] }] };
        await using var altered = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet with { DrawingPassthrough = [modified] }]));
        using var saved = new MemoryStream();
        await altered.SaveCopyAsync(saved, Format.Xlsx);
        saved.Position = 0;
        await using var restored = await ExcelSdk.OpenAsync(saved, new("Native.xlsx"));
        var tab = ExcelSdk.GetDocument(restored).Sheets[0];
        var chart = Assert.Single(WorksheetAdvancedCharts.Get(tab));
        Assert.Equal(Preview.OriginalOnly, chart.PreviewKind);
        Assert.Equal(scenario switch
        {
            "geography" => Kind.RegionMap, "3d" => Kind.ThreeDimensional,
            "surface" => Kind.Surface, _ => Kind.Waterfall
        }, chart.Kind);
        Assert.Equal(bytes, Assert.Single(Assert.Single(tab.DrawingPassthrough).Parts).Bytes.ToArray());
    }

    [Fact]
    public async Task ValuesMatchIntervalsCategoriesAndQuartileRules()
    {
        var sheet = Sample();
        var cells = sheet.Cells.SetItem(new(4, 0), new("二月"))
            .SetItem(new(1, 1), new("1")).SetItem(new(2, 1), new("2")).SetItem(new(3, 1), new("3"))
            .SetItem(new(4, 1), new("4")).Add(new(5, 1), new("50"));
        sheet = sheet with { Cells = cells };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var histogram = ExcelSdk.PreviewAdvancedChart(session, sheet.Id, new(new(0, 1), new(3, 1)),
            Kind.Histogram, "", new() { BinCount = 2 });
        Assert.Equal(new double[] { 2, 1 }, histogram.Data!.Values);
        var pareto = ExcelSdk.PreviewAdvancedChart(session, sheet.Id, Pairs, Kind.Pareto, "");
        Assert.Equal(new[] { "二月", "三月", "一月" }, pareto.Data!.Labels.Single());
        Assert.Equal(new double[] { 6, 3, 1 }, pareto.Data.Values);
        Assert.Equal(new double[] { .6, .9, 1 }, pareto.Data.Cumulative);
        var boxes = new CellRange(new(0, 1), new(5, 1));
        var inclusive = Assert.Single(ExcelSdk.PreviewAdvancedChart(session, sheet.Id, boxes, Kind.BoxAndWhisker, "",
            new() { InclusiveMedian = true }).Data!.Boxes);
        Assert.Equal((1d, 2d, 3d, 4d, 4d), (inclusive.Low, inclusive.Q1, inclusive.Median, inclusive.Q3, inclusive.High));
        Assert.Equal(50d, Assert.Single(inclusive.Outliers));
        var exclusive = Assert.Single(ExcelSdk.PreviewAdvancedChart(session, sheet.Id, boxes, Kind.BoxAndWhisker, "").Data!.Boxes);
        Assert.Equal((1.5, 27d), (exclusive.Q1, exclusive.Q3));
        Assert.Empty(exclusive.Outliers);
        var id = Guid.NewGuid();
        ExcelSdk.InsertAdvancedChart(session, sheet.Id, id, Pairs, Kind.Waterfall, "净额", new() { Subtotals = [0, 3] });
        var chart = Assert.Single(ExcelSdk.GetAdvancedCharts(session, sheet.Id));
        Assert.Equal(new[] { true, false, false, true }, chart.Data!.Totals);
        Assert.Contains(session.PreviewSave(Format.Csv).Notices, item => item.Code == "EXPORT-CHARTS");
        Assert.Contains(session.PreviewSave(Format.Ods).Notices, item => item.Code == "EXPORT-ODS-ADVANCED-CHART");
    }

    [Fact]
    public async Task ProtectedSheetOnlyAllowsReadingTheSnapshot()
    {
        var sheet = Sample();
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var id = Guid.NewGuid();
        ExcelSdk.InsertAdvancedChart(session, sheet.Id, id, Pairs, Kind.Pareto, "总额");
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "protect",
            [new SetWorksheetProtection(sheet.Id, new())]));
        var locked = session.GetSnapshot().Revision;
        Assert.Equal("WORKSHEET_PROTECTED", Assert.Throws<WorksSdkException>(
            () => ExcelSdk.InsertAdvancedChart(session, sheet.Id, Guid.NewGuid(), Pairs, Kind.Funnel, "漏斗")).Diagnostic.Code);
        Assert.Equal("WORKSHEET_PROTECTED", Assert.Throws<WorksSdkException>(
            () => ExcelSdk.MoveAdvancedChart(session, sheet.Id, id, new(new(new(8, 5))))).Diagnostic.Code);
        Assert.Equal("WORKSHEET_PROTECTED", Assert.Throws<WorksSdkException>(
            () => ExcelSdk.RemoveAdvancedChart(session, sheet.Id, id)).Diagnostic.Code);
        Assert.Equal(locked, session.GetSnapshot().Revision);
        Assert.Equal(id, Assert.Single(ExcelSdk.GetAdvancedCharts(session, sheet.Id)).Id);
    }

    [Fact]
    public async Task OnlyExplicitPreviewRelationshipsAreEligibleForDisplay()
    {
        var sheet = Sample();
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        ExcelSdk.InsertAdvancedChart(session, sheet.Id, Guid.NewGuid(), Pairs, Kind.Funnel, "销售转化");
        var item = ExcelSdk.GetDocument(session).Sheets.Single().DrawingPassthrough.Single();
        var part = item.Parts.Single();
        var xml = ReadChartXml(part);
        using var bitmap = new SKBitmap(17, 10);
        bitmap.Erase(SKColors.MediumPurple);
        var png = bitmap.Encode(SKEncodedImageFormat.Png, 100).ToArray();
        const string source = "xl/media/texture.png";
        var edge = new WorksheetDrawingRelationship("fill", R.NamespaceName + "/image", source);
        var texture = new WorksheetDrawingPart(source, "image/png", [.. png], []);
        var alternate = part with { Relationships = [edge] };
        var drawing = item with { Parts = [alternate, texture] };
        var cached = WorksheetAdvancedCharts.Get(sheet with { DrawingPassthrough = [drawing] }).Single();
        Assert.Equal(Preview.CachedValues, cached.PreviewKind);
        Assert.Null(cached.Picture);
        xml.SetAttributeValue("fallbackImg", "fill");
        alternate = alternate with { Bytes = [.. Encoding.UTF8.GetBytes(xml.ToString())] };
        drawing = drawing with { Parts = [alternate, texture] };
        var saved = WorksheetAdvancedCharts.Get(sheet with { DrawingPassthrough = [drawing] }).Single();
        Assert.Equal(Preview.EmbeddedImage, saved.PreviewKind);
        Assert.Equal(png, saved.Picture!.Bytes.ToArray());
        var damaged = drawing with { Parts = [alternate, texture with { Bytes = [0, 1, 2, 3] }] };
        Assert.Equal(Preview.CachedValues, WorksheetAdvancedCharts.Get(sheet with { DrawingPassthrough = [damaged] }).Single().PreviewKind);
    }

    [Fact]
    public async Task NativeChartFormulaFollowsReferenceEditsWithoutLosingTheCache()
    {
        var sheet = Sample();
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        ExcelSdk.InsertAdvancedChart(session, sheet.Id, Guid.NewGuid(), Pairs, Kind.Waterfall, "销售变化");
        var item = ExcelSdk.GetDocument(session).Sheets.Single().DrawingPassthrough.Single();
        var part = item.Parts.Single();
        var xml = ReadChartXml(part);
        xml.Descendants(Cx + "numDim").Single().AddFirst(new XElement(Cx + "f", "'明细'!$B$2:$B$5"));
        var linked = item with { Parts = [part with { Bytes = [.. Encoding.UTF8.GetBytes(xml.ToString())] }] };
        await using var original = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet with { DrawingPassthrough = [linked] }]));
        using var input = new MemoryStream();
        await original.SaveCopyAsync(input, Format.Xlsx);
        input.Position = 0;
        await using var edited = await ExcelSdk.OpenAsync(input, new("Linked.xlsx"));
        edited.ApplyCommands(new(edited.DocumentId, edited.GetSnapshot().Revision, Guid.NewGuid(), "structure",
            [new InsertWorksheetAxis(sheet.Id, WorksheetAxis.Row, 1, 2), new RenameWorksheet(sheet.Id, "年度 明细")]));
        using var output = new MemoryStream();
        await edited.SaveCopyAsync(output, Format.Xlsx);
        output.Position = 0;
        await using var next = await ExcelSdk.OpenAsync(output, new("Structure.xlsx"));
        var result = ExcelSdk.GetDocument(next).Sheets.Single();
        var revised = result.DrawingPassthrough.Single().Parts.Single();
        var reference = ReadChartXml(revised).Descendants(Cx + "f").Single().Value;
        Assert.Equal("'年度 明细'!$B$4:$B$7", reference);
        Assert.Equal(new double[] { 15, 12, 5, 9 }, Assert.Single(WorksheetAdvancedCharts.Get(result)).Data!.Values);
    }

    private static XElement ReadChartXml(WorksheetDrawingPart part)
    {
        using var content = new MemoryStream(part.Bytes.ToArray());
        return XElement.Load(content);
    }

    private static Worksheet Sample()
    {
        string[][] rows =
        [
            ["阶段", "开盘", "最高", "最低", "收盘"],
            ["一月", "15", "20", "9", "16"],
            ["二月", "12", "14", "8", "9"],
            ["三月", "5", "8", "2", "6"],
            ["四月", "9", "12", "6", "9"]
        ];
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        for (int row = 0; row < rows.Length; row++)
            for (int column = 0; column < rows[row].Length; column++)
                cells[new(row, column)] = new(rows[row][column]);
        return Worksheet.Create("明细") with { Cells = cells.ToImmutable() };
    }
}
