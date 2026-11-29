using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorkbookWindowTests
{
    private static readonly XNamespace Sheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    [Fact]
    public async Task WindowsShareEditsAndUndoWhileKeepingIndependentViewState()
    {
        var (engine, north, south) = Workbook();
        await using var session = new WorksSession(engine);
        bool wasDirty = session.IsDirty;
        var primary = Assert.Single(ExcelSdk.GetWorkbookWindows(session));
        var firstView = new WorksheetViewportState(115, A("B3"), A("D5"), [new(A("C4"), A("F7"))]);
        ExcelSdk.SetWorkbookWindowViewport(session, primary.Id, north.Id, firstView);
        var second = ExcelSdk.CreateWorkbookWindow(session, primary.Id);
        Assert.Same(firstView, second.Worksheets[north.Id].Viewport);
        Assert.Equal(0, session.GetSnapshot().Revision);
        Assert.False(session.Undo());

        ExcelSdk.SelectWorkbookWindowTabs(session, second.Id, south.Id, [south.Id]);
        var secondView = new WorksheetViewportState(80, A("D20"), A("F24"), [new(A("F24"), A("F24")), new(A("I26"), A("J26"))]);
        ExcelSdk.SetSecondaryWorkbookWorksheetView(session, second.Id, south.Id, new(new(2, 1), Viewport: secondView));

        var windows = ExcelSdk.GetWorkbookWindows(session);
        Assert.Equal(north.Id, windows[0].Tabs.ActiveSheetId);
        Assert.Equal(south.Id, windows[1].Tabs.ActiveSheetId);
        Assert.Equal(default, ExcelSdk.GetWorkbookWindowWorksheetView(session, primary.Id, south.Id).FrozenPane);
        Assert.Same(secondView, ExcelSdk.GetWorkbookWindowWorksheetView(session, second.Id, south.Id).Viewport);
        Assert.Equal(wasDirty, session.IsDirty);

        engine.Execute(new SetCells(north.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(A("B2"), new("7"))));
        Assert.Equal(21, new WorkbookCalculation(ExcelSdk.GetDocument(session)).Value(south.Id, A("B2")).Number);
        Assert.True(session.Undo());
        Assert.Equal(33, new WorkbookCalculation(ExcelSdk.GetDocument(session)).Value(south.Id, A("B2")).Number);
        Assert.Same(secondView, ExcelSdk.GetWorkbookWindowWorksheetView(session, second.Id, south.Id).Viewport);
    }

    [Fact]
    public async Task XlsxJworkAndRecoveryKeepIndexedWindowViews()
    {
        var (engine, north, south) = Workbook();
        await using var session = new WorksSession(engine);
        var primary = Assert.Single(ExcelSdk.GetWorkbookWindows(session));
        ExcelSdk.SetWorkbookWindowViewport(session, primary.Id, north.Id, new(110, A("A1"), A("D5"), [new(A("D5"), A("D5"))]));
        var second = ExcelSdk.CreateWorkbookWindow(session);
        ExcelSdk.SelectWorkbookWindowTabs(session, second.Id, south.Id, [south.Id]);
        var bounds = new WorkbookWindowBounds(300, 600, 15300, 9900);
        ExcelSdk.SetWorkbookWindowBounds(session, second.Id, bounds);
        var split = new WorksheetSplitView(0, 2700)
        {
            UpperLeft = A("A4"), LowerRight = A("A17"), ActivePane = WorksheetPane.BottomLeft,
            Selections = [new(WorksheetPane.BottomLeft, A("F24"), [new(A("F24"), A("G24"))])]
        };
        ExcelSdk.SetSecondaryWorkbookWorksheetView(session, second.Id, south.Id,
            new(SplitView: split, Viewport: new(85, A("A4"), A("F24"), [])));

        using var xlsx = new MemoryStream();
        await session.SaveCopyAsync(xlsx, WorksFormat.Xlsx);
        var bookViews = Part(xlsx, "xl/workbook.xml").Descendants(Sheet + "workbookView").ToArray();
        Assert.Equal(new[] { 0, 1 }, bookViews.Select(view => (int)view.Attribute("activeTab")!));
        var southViews = Part(xlsx, "xl/worksheets/sheet2.xml").Descendants(Sheet + "sheetView").ToArray();
        Assert.Equal(new[] { 0, 1 }, southViews.Select(view => (int)view.Attribute("workbookViewId")!));
        Assert.Equal("85", (string?)southViews[1].Attribute("zoomScale"));
        Assert.Equal("A17", (string?)southViews[1].Element(Sheet + "pane")!.Attribute("topLeftCell"));
        xlsx.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(xlsx, new("Windows.xlsx"));
        AssertWindow(reopened);

        using var jwork = new MemoryStream();
        await session.SaveCopyAsync(jwork, WorksFormat.Works);
        jwork.Position = 0;
        await using var native = await ExcelSdk.OpenAsync(jwork, new("Windows.jwork"));
        AssertWindow(native);
        var recovery = Assert.IsType<WorkbookDocument>(DocumentStore.CaptureRecovery(engine, "Windows").Document);
        Assert.Equal(second.Id, Assert.Single(recovery.AdditionalWindows).Id);

        void AssertWindow(WorksSession opened)
        {
            var book = ExcelSdk.GetDocument(opened);
            var views = ExcelSdk.GetWorkbookWindows(opened);
            Assert.Equal(2, views.Length);
            Assert.Equal(bounds, views[1].Bounds);
            Assert.Equal(second.Id, views[1].Id);
            Assert.Equal(book.Sheets[1].Id, views[1].Tabs.ActiveSheetId);
            var state = views[1].Worksheets[book.Sheets[1].Id];
            Assert.Equal(85, state.Viewport!.ZoomPercent);
            Assert.Equal(A("A17"), state.SplitView!.LowerRight);
            Assert.Equal(A("F24"), Assert.Single(state.SplitView.Selections).ActiveCell);
        }
    }

    [Fact]
    public async Task ClosingPrimaryPromotesSurvivingWindowAndPatchesExistingPackage()
    {
        var (engine, _, _) = Workbook();
        using var bytes = new MemoryStream();
        await DocumentStore.WriteCopyAsync(engine, bytes, WorksFormat.Xlsx);
        using (var archive = new ZipArchive(bytes, ZipArchiveMode.Update, leaveOpen: true))
        {
            using var stream = archive.GetEntry("xl/worksheets/sheet2.xml")!.Open();
            var xml = XElement.Load(stream);
            var views = new XElement(Sheet + "sheetViews", new XElement(Sheet + "sheetView", new XAttribute("workbookViewId", 0),
                new XAttribute("showZeros", 0)));
            if (xml.Element(Sheet + "sheetViews") is { } existing) existing.ReplaceWith(views);
            else if (xml.Element(Sheet + "dimension") is { } dimension) dimension.AddAfterSelf(views);
            else xml.AddFirst(views);
            stream.Position = 0;
            stream.SetLength(0);
            xml.Save(stream);
        }
        bytes.Position = 0;
        await using var session = await ExcelSdk.OpenAsync(bytes, new("Original.xlsx"));
        var book = ExcelSdk.GetDocument(session);
        var primary = Assert.Single(ExcelSdk.GetWorkbookWindows(session));
        var second = ExcelSdk.CreateWorkbookWindow(session);
        ExcelSdk.SelectWorkbookWindowTabs(session, second.Id, book.Sheets[1].Id, [book.Sheets[1].Id]);
        ExcelSdk.SetWorkbookWindowViewport(session, second.Id, book.Sheets[1].Id, new(80, A("H40"), A("J45"), [new(A("J45"), A("J45"))]));
        using var both = new MemoryStream();
        await session.SaveCopyAsync(both, WorksFormat.Xlsx);
        var parts = Part(both, "xl/worksheets/sheet2.xml").Descendants(Sheet + "sheetView").ToArray();
        Assert.Equal("0", (string?)parts[0].Attribute("showZeros"));
        Assert.Equal("H40", (string?)parts[1].Attribute("topLeftCell"));
        Assert.Equal(Part(bytes, "xl/styles.xml").ToString(), Part(both, "xl/styles.xml").ToString());

        ExcelSdk.CloseWorkbookWindow(session, primary.Id);
        Assert.Equal(second.Id, Assert.Single(ExcelSdk.GetWorkbookWindows(session)).Id);
        using var saved = new MemoryStream();
        await session.SaveCopyAsync(saved, WorksFormat.Xlsx);
        Assert.Equal("1", (string?)Part(saved, "xl/workbook.xml").Descendants(Sheet + "workbookView").Single().Attribute("activeTab"));
        var view = Part(saved, "xl/worksheets/sheet2.xml").Descendants(Sheet + "sheetView").Single();
        Assert.Equal("0", (string?)view.Attribute("workbookViewId"));
        Assert.Equal("H40", (string?)view.Attribute("topLeftCell"));
        saved.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(saved, new("Saved.xlsx"));
        Assert.Equal(second.Id, Assert.Single(ExcelSdk.GetWorkbookWindows(reopened)).Id);
        Assert.Equal(WorksNumber, ExcelSdk.GetDocument(reopened).Sheets[0].Cells[A("B2")].Input);
    }

    private const string WorksNumber = "11";

    private static (DocumentSession Session, Worksheet North, Worksheet South) Workbook()
    {
        var north = Worksheet.Create("North");
        north = north with { Cells = north.Cells.Add(A("B2"), new Cell(WorksNumber)) };
        var south = Worksheet.Create("South");
        south = south with { Cells = south.Cells.Add(A("B2"), new Cell("=North!B2*3")) };
        return (DocumentSession.FromDocument(new WorkbookDocument(Guid.NewGuid(), [north, south])), north, south);
    }

    private static CellAddress A(string address) => CellAddress.TryParse(address, out var cell)
        ? cell : throw new ArgumentException(nameof(address));

    private static XElement Part(MemoryStream source, string path)
    {
        source.Position = 0;
        using var archive = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
        using var content = archive.GetEntry(path)!.Open();
        return XElement.Load(content);
    }
}
