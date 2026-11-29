using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetSplitViewTests
{
    private static readonly XNamespace Sheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    [Theory]
    [InlineData(3675, 1710, WorksheetPane.BottomRight)]
    [InlineData(0, 1995, WorksheetPane.BottomLeft)]
    [InlineData(3675, 0, WorksheetPane.TopRight)]
    public async Task NativeAndXlsxKeepEachSplitTopology(double x, double y, WorksheetPane active)
    {
        var session = DocumentSession.Create(DocumentKind.Workbook);
        var id = Workbook(session).Sheets[0].Id;
        var layout = View(x, y, active);
        session.Execute(new SetWorksheetSplitView(id, layout));

        using var xlsx = new MemoryStream(await Copy(session, WorksFormat.Xlsx));
        var native = Part(xlsx, "xl/worksheets/sheet1.xml").Descendants(Sheet + "pane").Single();
        Assert.Equal(x == 0 ? null : (double?)x, (double?)native.Attribute("xSplit"));
        Assert.Equal(y == 0 ? null : (double?)y, (double?)native.Attribute("ySplit"));
        Assert.Equal("split", (string?)native.Attribute("state"));
        Assert.Equal("K31", (string?)native.Attribute("topLeftCell"));
        xlsx.Position = 0;
        var opened = await DocumentStore.OpenAsync(xlsx, "Split.xlsx");
        Assert.Empty(opened.Notices);
        var split = Assert.IsType<WorksheetSplitView>(Workbook(opened).Sheets[0].SplitView);
        Compare(layout, split);
        if (y > 0) Assert.Equal(new CellAddress(30, 1), split.Origin(WorksheetPane.BottomLeft));
        if (x > 0) Assert.Equal(new CellAddress(2, 10), split.Origin(WorksheetPane.TopRight));

        using var jwork = new MemoryStream(await Copy(opened, WorksFormat.Works));
        Compare(layout, Workbook(await DocumentStore.OpenAsync(jwork, "Split.jwork")).Sheets[0].SplitView!);
    }

    [Fact]
    public async Task ExcelDefaultStateAndLiveViewChangesPatchOnlyViewsInAnOriginalCopy()
    {
        var initial = DocumentSession.Create(DocumentKind.Workbook);
        var id = Workbook(initial).Sheets[0].Id;
        var layout = View(3675, 1995, WorksheetPane.BottomRight);
        initial.Execute(new SetWorksheetSplitView(id, layout));
        using var source = new MemoryStream();
        source.Write(await Copy(initial, WorksFormat.Xlsx));
        using (var package = new ZipArchive(source, ZipArchiveMode.Update, leaveOpen: true))
        {
            var first = package.GetEntry("xl/worksheets/sheet1.xml")!;
            using var stream = first.Open();
            var xml = XElement.Load(stream);
            var view = xml.Descendants(Sheet + "sheetView").Single();
            view.Element(Sheet + "pane")!.SetAttributeValue("state", null);
            view.SetAttributeValue("showZeros", "0");
            var secondary = new XElement(Sheet + "sheetView", new XAttribute("workbookViewId", 1), new XAttribute("zoomScale", 140));
            view.AddAfterSelf(secondary);
            stream.Position = 0;
            stream.SetLength(0);
            xml.Save(stream);
        }
        source.Position = 0;
        await using var session = await ExcelSdk.OpenAsync(source, new("Source.xlsx"));
        id = ExcelSdk.GetDocument(session).Sheets.Single().Id;
        Compare(layout, ExcelSdk.GetWorksheetSplitView(session, id)!);
        Assert.Contains(session.Compatibility, notice => notice.Code == "XLS-VIEW-LAYOUT");
        var changed = layout with { UpperLeft = A("D8"), LowerRight = A("Q50"), ActivePane = WorksheetPane.TopRight };
        ExcelSdk.UpdateWorksheetSplitViewport(session, id, changed);
        Assert.Equal(0, session.GetSnapshot().Revision);
        Compare(changed, ExcelSdk.GetWorksheetSplitView(session, id)!);

        using var target = new MemoryStream();
        await session.SaveCopyAsync(target, WorksFormat.Xlsx);
        target.Position = 0;
        var xmlView = Part(target, "xl/worksheets/sheet1.xml").Descendants(Sheet + "sheetView").ToArray();
        Assert.Equal("0", (string?)xmlView[0].Attribute("showZeros"));
        Assert.Equal("D8", (string?)xmlView[0].Attribute("topLeftCell"));
        Assert.Equal("Q50", (string?)xmlView[0].Element(Sheet + "pane")!.Attribute("topLeftCell"));
        Assert.Equal("140", (string?)xmlView[1].Attribute("zoomScale"));
        Assert.Equal(Part(source, "xl/styles.xml").ToString(), Part(target, "xl/styles.xml").ToString());

        Assert.True(ExcelSdk.SetWorksheetSplit(session, id, changed with { ColumnSplitTwips = 4920 }).Changed);
        using var resized = new MemoryStream();
        await session.SaveCopyAsync(resized, WorksFormat.Xlsx);
        var resizedViews = Part(resized, "xl/worksheets/sheet1.xml").Descendants(Sheet + "sheetView").ToArray();
        Assert.Equal(4920, (double?)resizedViews[0].Element(Sheet + "pane")!.Attribute("xSplit"));
        Assert.Equal("140", (string?)resizedViews[1].Attribute("zoomScale"));
        Assert.True(ExcelSdk.SetWorksheetSplit(session, id, null).Changed);
        using var cleared = new MemoryStream();
        await session.SaveCopyAsync(cleared, WorksFormat.Xlsx);
        var unsplit = Part(cleared, "xl/worksheets/sheet1.xml").Descendants(Sheet + "sheetView").ToArray();
        Assert.Null(unsplit[0].Element(Sheet + "pane"));
        Assert.Equal("0", (string?)unsplit[0].Attribute("showZeros"));
        Assert.Equal("140", (string?)unsplit[1].Attribute("zoomScale"));
    }

    [Fact]
    public async Task SplitConfigurationIsAtomicWithFreezeAndLiveStateDoesNotDirtyTheDocument()
    {
        var initial = DocumentSession.Create(DocumentKind.Workbook);
        var id = Workbook(initial).Sheets[0].Id;
        var frozen = new FrozenWorksheetPane(3, 2);
        initial.Execute(new SetFrozenPane(id, frozen));
        var split = View(0, 1995, WorksheetPane.BottomLeft);
        initial.Execute(new SetWorksheetSplitView(id, split));
        Assert.Equal(default, Workbook(initial).Sheets[0].FrozenPane);
        Assert.True(initial.Undo());
        Assert.Equal(frozen, Workbook(initial).Sheets[0].FrozenPane);
        Assert.True(initial.Redo());
        var invalid = split with { ActivePane = WorksheetPane.TopRight };
        Assert.Throws<ArgumentException>(() => initial.Execute(new SetWorksheetSplitView(id, invalid)));
        Assert.Contains(DocumentStore.PreviewSave(initial, WorksFormat.Csv).Notices, notice => notice.Code == "EXPORT-PANES");

        using var bytes = new MemoryStream(await Copy(initial, WorksFormat.Xlsx));
        await using var session = await ExcelSdk.OpenAsync(bytes, new("View.xlsx"));
        id = ExcelSdk.GetDocument(session).Sheets[0].Id;
        var updated = split with { LowerRight = A("B99") };
        ExcelSdk.UpdateWorksheetSplitViewport(session, id, updated);
        Assert.False(session.IsDirty);
        Assert.False(session.Undo());
        Assert.Same(updated, ExcelSdk.GetWorksheetSplitView(session, id));
        var resized = updated with { RowSplitTwips = 2250 };
        Assert.True(ExcelSdk.SetWorksheetSplit(session, id, resized).Changed);
        var later = resized with { LowerRight = A("B105") };
        ExcelSdk.UpdateWorksheetSplitViewport(session, id, later);
        Assert.True(session.Undo());
        Compare(updated, ExcelSdk.GetWorksheetSplitView(session, id)!);
        Assert.True(session.Redo());
        Compare(later, ExcelSdk.GetWorksheetSplitView(session, id)!);
        Assert.True(session.Undo());
        Compare(updated, ExcelSdk.GetWorksheetSplitView(session, id)!);
        using var native = new MemoryStream();
        await session.SaveCopyAsync(native, WorksFormat.Works);
        native.Position = 0;
        var written = await DocumentStore.OpenAsync(native, "View.jwork");
        var recovered = Assert.IsType<WorkbookDocument>(DocumentStore.CaptureRecovery(written, "View").Document);
        Compare(updated, recovered.Sheets[0].SplitView!);
        initial.Execute(new SetFrozenPane(Workbook(initial).Sheets[0].Id, frozen));
        Assert.Null(Workbook(initial).Sheets[0].SplitView);
    }

    private static WorksheetSplitView View(double x, double y, WorksheetPane active)
    {
        var result = new WorksheetSplitView(x, y)
        {
            UpperLeft = A("B3"), LowerRight = A("K31"), ActivePane = active
        };
        return result with
        {
            Selections = [.. result.Panes.Select(pane => new WorksheetPaneSelection(pane, A("D5"),
                [new(A("C4"), A("E7")), new(A("N9"), A("P9"))]))]
        };
    }

    private static void Compare(WorksheetSplitView expected, WorksheetSplitView actual)
    {
        Assert.Equal(expected.ColumnSplitTwips, actual.ColumnSplitTwips);
        Assert.Equal(expected.RowSplitTwips, actual.RowSplitTwips);
        Assert.Equal(expected.UpperLeft, actual.UpperLeft);
        Assert.Equal(expected.LowerRight, actual.LowerRight);
        Assert.Equal(expected.ActivePane, actual.ActivePane);
        Assert.Equal(expected.Panes, actual.Panes);
        Assert.All(expected.Selections, selection =>
        {
            var roundTrip = Assert.Single(actual.Selections, item => item.Pane == selection.Pane);
            Assert.Equal(selection.ActiveCell, roundTrip.ActiveCell);
            Assert.Equal(selection.Areas.ToArray(), roundTrip.Areas.ToArray());
        });
    }

    private static CellAddress A(string name) => CellAddress.TryParse(name, out var address) ? address : throw new ArgumentException(nameof(name));
    private static WorkbookDocument Workbook(DocumentSession session) => Assert.IsType<WorkbookDocument>(session.Snapshot.Document);
    private static async Task<byte[]> Copy(DocumentSession session, WorksFormat format)
    {
        using var stream = new MemoryStream();
        await DocumentStore.WriteCopyAsync(session, stream, format);
        return stream.ToArray();
    }

    private static XElement Part(MemoryStream stream, string path)
    {
        stream.Position = 0;
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        using var part = archive.GetEntry(path)!.Open();
        return XElement.Load(part);
    }
}
