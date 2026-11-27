using System.Collections.Immutable;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using SkiaSharp;
using Format = Jalium.Works.Engine.DocumentFormat;
using Version = DocumentFormat.OpenXml.FileFormatVersions;

namespace Jalium.Works.Tests;

public sealed class WorksheetSparklineTests
{
    [Fact]
    public async Task GroupsUseSharedBoundsAndRecalculateFromTheirSourceIncludingFormulas()
    {
        var source = Sheet("Source", ("A1", "-2"), ("C1", "=1+3"), ("D1", "1"), ("A2", "3"), ("B2", "7"), ("D2", "12"));
        var dashboard = Sheet("Dashboard", ("F1", "label"));
        var group = Group(source.Id);
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [dashboard, source]));
        var saved = ExcelSdk.SetSparklineGroup(session, dashboard.Id, group, expectedRevision: 0);
        var first = ExcelSdk.GetSparkline(session, dashboard.Id, A("F1"))!;
        var second = ExcelSdk.GetSparkline(session, dashboard.Id, A("F2"))!;
        Assert.Equal((-2d, 12d), (first.Minimum, first.Maximum));
        Assert.Equal((first.Minimum, first.Maximum, first.AxisY), (second.Minimum, second.Maximum, second.AxisY));
        Assert.Equal(2, first.Segments.Length);
        Assert.Equal((0d, 2d / 3), (first.Segments[0].X1, first.Segments[0].X2));
        Assert.Equal(group.Colors.Negative, first.Markers[0].Color);
        Assert.Equal(group.Colors.High, first.Markers[1].Color);

        Apply(session, new SetCells(source.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(A("D2"), new("24"))));
        Assert.Equal(24d, ExcelSdk.GetSparkline(session, dashboard.Id, A("F1"))!.Maximum);
        Assert.Equal(12d, ExcelSdk.GetSparkline(session, dashboard.Id, A("F1"), saved.Revision)!.Maximum);
        Assert.False(ExcelSdk.SetSparklineGroup(session, dashboard.Id, group with { Members = [.. group.Members.Select(member => member with { })] }).Changed);
        ExcelSdk.DeleteSparkline(session, dashboard.Id, group.Id, A("F1"));
        Assert.Null(ExcelSdk.GetSparkline(session, dashboard.Id, A("F1")));
        Assert.Equal(3d, ExcelSdk.GetSparkline(session, dashboard.Id, A("F2"))!.Minimum);
        Assert.Equal("label", ExcelSdk.GetDocument(session).Sheets[0].Cells[A("F1")].Input);
        Assert.True(session.Undo());
        Assert.NotNull(ExcelSdk.GetSparkline(session, dashboard.Id, A("F1")));
    }

    [Fact]
    public void GapZeroHiddenErrorsAndWinLossSignsUseTheirOwnPlotRules()
    {
        var source = Sheet("Values", ("A1", "-2"), ("D1", "=1/0"), ("E1", "6"), ("F1", "500")) with { ManuallyHiddenColumns = [5] };
        var member = new WorksheetSparkline(A("G1"), source.Id, R("A1", "F1"));
        var group = new WorksheetSparklineGroup(Guid.NewGuid(), WorksheetSparklineKind.Line, [member]) { ShowAxis = true };

        var gap = Project(group);
        Assert.Empty(gap.Segments);
        Assert.Equal(2, gap.NumericCount);
        Assert.Equal(2, gap.Markers.Length);
        Assert.Empty(Project(group with { Blanks = WorksheetSparklineBlanks.Connect }).Segments);
        var zero = Project(group with { Blanks = WorksheetSparklineBlanks.Zero });
        Assert.Equal(4, zero.NumericCount);
        Assert.Equal(2, zero.Segments.Length);
        Assert.Equal(500d, Project(group with { IncludeHidden = true }).Maximum);
        var winLoss = Project(group with { Kind = WorksheetSparklineKind.WinLoss, RightToLeft = true, Points = WorksheetSparklinePoints.Negative });
        Assert.Equal(2, winLoss.Bars.Length);
        Assert.Equal((-1d, 1d, .5d), (winLoss.Minimum, winLoss.Maximum, winLoss.AxisY));
        Assert.Equal(.5, winLoss.Bars[0].Height);
        Assert.Equal(winLoss.Bars[0].Height, winLoss.Bars[1].Height);
        Assert.True(winLoss.Bars[0].X > winLoss.Bars[1].X);
        Assert.Equal(group.Colors.Negative, winLoss.Bars[0].Color);

        WorksheetSparklineProjection Project(WorksheetSparklineGroup item) =>
            new WorkbookCalculation(new(Guid.NewGuid(), [source with { SparklineGroups = [item] }])).CalculateSparkline(source.Id, member.Destination)!;
    }

    [Fact]
    public async Task NativeX14AndJworkPreserveGroupsSettingsAndCrossSheetBindings()
    {
        var source = Sheet("Q1 O'Brien", ("A1", "-2"), ("C1", "4"), ("D1", "1"), ("A2", "3"), ("D2", "12"));
        var dashboard = Sheet("Dashboard");
        var group = Group(source.Id) with
        {
            Kind = WorksheetSparklineKind.Column, Minimum = new(WorksheetSparklineAxisMode.Custom, -20),
            RightToLeft = true, IncludeHidden = true, LineWeight = 1.25, Colors = new(Series: "#173F7B")
        };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [dashboard, source]));
        ExcelSdk.SetSparklineGroup(session, dashboard.Id, group);
        foreach (var format in new[] { Format.Xlsx, Format.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format);
            if (format == Format.Xlsx)
            {
                using var native = SpreadsheetDocument.Open(new MemoryStream(stream.ToArray()), false);
                Assert.Empty(new OpenXmlValidator(Version.Microsoft365).Validate(native).Select(error => error.Description));
                XNamespace x14 = "http://schemas.microsoft.com/office/spreadsheetml/2009/9/main";
                XNamespace xm = "http://schemas.microsoft.com/office/excel/2006/main";
                var worksheet = native.WorkbookPart!.WorksheetParts.Select(part => XElement.Load(part.GetStream()))
                    .Single(part => part.Descendants(x14 + "sparklineGroup").Any());
                var element = Assert.Single(worksheet.Descendants(x14 + "sparklineGroup"));
                Assert.Equal("span", (string?)element.Attribute("displayEmptyCellsAs"));
                Assert.Equal("-20", (string?)element.Attribute("manualMin"));
                Assert.Equal("group", (string?)element.Attribute("maxAxisType"));
                Assert.Equal("FF173F7B", (string?)element.Element(x14 + "colorSeries")!.Attribute("rgb"));
                Assert.Equal(new[] { "'Q1 O''Brien'!A1:D1", "'Q1 O''Brien'!A2:D2" }, element.Descendants(xm + "f").Select(node => node.Value));
                Assert.Equal(new[] { "F1", "F2" }, element.Descendants(xm + "sqref").Select(node => node.Value));
            }
            stream.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(stream, new WorksOpenOptions("Sparkline" + DocumentStore.Extension(format)));
            Assert.DoesNotContain(reopened.Compatibility, notice => notice.Code == "XLS-SPARKLINE-LIMITED");
            var restored = Assert.Single(ExcelSdk.GetSparklineGroups(reopened, dashboard.Id));
            Assert.Equal(group with { Members = restored.Members }, restored);
            Assert.Equal(group.Members, restored.Members.AsEnumerable());
            Assert.Equal(3, ExcelSdk.GetSparkline(reopened, dashboard.Id, A("F1"))!.Bars.Length);
        }
    }

    [Fact]
    public async Task InvalidGroupOrStructuralEditRollsBackAndSourceShiftsRebase()
    {
        var source = Sheet("Data", ("B2", "2"), ("B3", "3"));
        var dashboard = Sheet("Dashboard");
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [dashboard, source]));
        var group = new WorksheetSparklineGroup(Guid.NewGuid(), WorksheetSparklineKind.Column, [new(A("D2"), source.Id, R("B2", "B3"))]);
        ExcelSdk.SetSparklineGroup(session, dashboard.Id, group);
        Assert.Throws<WorksSdkException>(() => ExcelSdk.SetSparklineGroup(session, dashboard.Id, group with { Id = Guid.NewGuid() }));
        Assert.Throws<WorksSdkException>(() => ExcelSdk.SetSparklineGroup(session, dashboard.Id, group with
        {
            Minimum = new(WorksheetSparklineAxisMode.Custom, 5), Maximum = new(WorksheetSparklineAxisMode.Custom, 1)
        }));
        Assert.Throws<WorksSdkException>(() => Apply(session, new DeleteWorksheet(source.Id)));
        Assert.Throws<WorksSdkException>(() => Apply(session, new DeleteWorksheetAxis(source.Id, WorksheetAxis.Column, 1, 1)));
        Assert.Equal(1, session.GetSnapshot().Revision);
        Apply(session, new InsertWorksheetAxis(source.Id, WorksheetAxis.Row, 0, 1));
        Apply(session, new InsertWorksheetAxis(dashboard.Id, WorksheetAxis.Column, 0, 1));
        var shifted = Assert.Single(Assert.Single(ExcelSdk.GetSparklineGroups(session, dashboard.Id)).Members);
        Assert.Equal(R("B3", "B4"), shifted.Source);
        Assert.Equal(A("E2"), shifted.Destination);
        Assert.Equal(3d, ExcelSdk.GetSparkline(session, dashboard.Id, shifted.Destination)!.Maximum);
    }

    [Fact]
    public async Task ABlankDestinationPrintsItsLiveSeriesWhenSourceIsOutsideThePrintArea()
    {
        var sheet = Sheet("Printable", ("A1", "2"), ("A2", "8"), ("A3", "-4"));
        var group = new WorksheetSparklineGroup(Guid.NewGuid(), WorksheetSparklineKind.Column, [new(A("C7"), sheet.Id, R("A1", "A3"))])
        {
            Points = WorksheetSparklinePoints.Negative, Colors = new(Series: "#2D8A55", Negative: "#B42751")
        };
        var settings = new WorksheetPrintSettings { PrintArea = R("C7", "C7"), Margins = new(.5, .5, .5, .5) };
        var model = new WorkbookDocument(Guid.NewGuid(), [sheet with { SparklineGroups = [group], PrintSettings = settings }]);
        var snapshot = new DocumentSnapshot(0, model);
        var pdf = await DocumentOutput.RenderPdfAsync(snapshot, "Cell plots");
        Assert.Equal(1, pdf.PageCount);
        using var painted = await Picture(snapshot);
        Assert.True(painted.Pixels.Count(color => color == new SKColor(45, 138, 85)) > 15);
        Assert.True(painted.Pixels.Count(color => color == new SKColor(180, 39, 81)) > 10);
        using var draft = await Picture(new(1, model with { Sheets = [model.Sheets[0] with { PrintSettings = settings with { Draft = true } }] }));
        Assert.DoesNotContain(draft.Pixels, color => color == new SKColor(45, 138, 85));

        static async Task<SKBitmap> Picture(DocumentSnapshot source)
        {
            using var png = new MemoryStream();
            await DocumentOutput.RenderPagePngAsync(source, png, new(1, 96));
            return SKBitmap.Decode(png.ToArray()) ?? throw new InvalidDataException();
        }
    }

    private static WorksheetSparklineGroup Group(Guid source) => new(Guid.NewGuid(), WorksheetSparklineKind.Line,
        [new(A("F1"), source, R("A1", "D1")), new(A("F2"), source, R("A2", "D2"))])
    {
        Blanks = WorksheetSparklineBlanks.Connect,
        Points = WorksheetSparklinePoints.Negative | WorksheetSparklinePoints.High,
        Minimum = new(WorksheetSparklineAxisMode.Group), Maximum = new(WorksheetSparklineAxisMode.Group), ShowAxis = true
    };

    private static Worksheet Sheet(string name, params (string Address, string Text)[] values) => Worksheet.Create(name) with
    {
        Cells = values.ToImmutableDictionary(value => A(value.Address), value => new Cell(value.Text))
    };
    private static CellAddress A(string address) => CellAddress.TryParse(address, out var value) ? value : throw new ArgumentException(address);
    private static CellRange R(string first, string last) => new(A(first), A(last));
    private static void Apply(WorksSession session, DocumentEdit edit) =>
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "tests.sparkline", [edit]));
}
