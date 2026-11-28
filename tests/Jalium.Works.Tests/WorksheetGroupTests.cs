using System.Collections.Immutable;
using System.IO.Compression;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetGroupTests
{
    private static readonly CellAddress First = new(0, 0);
    private static readonly CellAddress Second = new(0, 1);

    [Fact]
    public async Task GroupedInputPreservesLocalStylesAndCalculatesAndUndoesAsOneEdit()
    {
        var north = Worksheet.Create("North") with { Cells = Cells(new("12", Style: new(Bold: true))) };
        var central = Worksheet.Create("Central") with { Cells = Cells(new("33")) };
        var south = Worksheet.Create("South") with { Cells = Cells(new("21", Style: new(Fill: "#21694F"))) };
        var original = new WorkbookDocument(Guid.NewGuid(), [north, central, south]);
        await using var session = ExcelSdk.FromDocument(original);
        var selection = ExcelSdk.SelectWorksheetTabs(session, south.Id, [south.Id, north.Id]);
        Assert.Equal(new[] { north.Id, south.Id }, selection.SelectedSheetIds);
        Assert.Equal(0, session.GetSnapshot().Revision);
        Assert.False(session.Undo());

        var edit = ExcelSdk.PreviewWorksheetGroupInput(session, selection.SelectedSheetIds,
            ImmutableDictionary<CellAddress, WorksheetCellInput>.Empty.Add(Second, new("=A1*2")));
        Assert.Empty(edit.ValidationIssues);
        Guid key = Guid.NewGuid();
        var result = ExcelSdk.ApplyWorksheetGroupEdit(session, edit, idempotencyKey: key);
        Assert.Equal(1, result.Revision);
        Assert.Equal(result, ExcelSdk.ApplyWorksheetGroupEdit(session, edit, idempotencyKey: key));
        var calculations = new WorkbookCalculation(ExcelSdk.GetDocument(session));
        Assert.Equal(24, calculations.Value(north.Id, Second).Number);
        Assert.Equal(42, calculations.Value(south.Id, Second).Number);
        Assert.Same(central, ExcelSdk.GetDocument(session).Sheets[1]);
        Assert.True(session.Undo());
        Assert.Same(original, ExcelSdk.GetDocument(session));
        Assert.Equal(south.Id, ExcelSdk.GetWorksheetTabSelection(session).ActiveSheetId);

        var replacement = ExcelSdk.PreviewWorksheetGroupInput(session, selection.SelectedSheetIds,
            ImmutableDictionary<CellAddress, WorksheetCellInput>.Empty.Add(First, new("7", CellValueKind.Number)));
        ExcelSdk.ApplyWorksheetGroupEdit(session, replacement);
        var edited = ExcelSdk.GetDocument(session);
        Assert.Equal(north.Cells[First].Style, edited.Sheets[0].Cells[First].Style);
        Assert.Equal(south.Cells[First].Style, edited.Sheets[2].Cells[First].Style);
        Assert.Throws<WorksSdkException>(() => ExcelSdk.ApplyWorksheetGroupEdit(session, edit));
    }

    [Fact]
    public async Task GroupedValidationSeesAllPendingValuesAndBlockedEditsDoNotChangeAnySheet()
    {
        var north = Worksheet.Create("North") with
        {
            Cells = Cells(new("1")),
            Validations = [new(Guid.NewGuid(), new(First, First), WorksheetValidationKind.Custom) { FirstFormula = "=South!A1=A1" }]
        };
        var south = Worksheet.Create("South") with
        {
            Cells = Cells(new("1")),
            Validations = [new(Guid.NewGuid(), new(First, First), WorksheetValidationKind.Whole, WorksheetValidationOperator.LessOrEqual, 9)
            { Alert = WorksheetValidationAlert.Warning }]
        };
        var book = new WorkbookDocument(Guid.NewGuid(), [north, south]);
        await using var session = ExcelSdk.FromDocument(book);
        var group = ImmutableArray.Create(north.Id, south.Id);
        var inputs = ImmutableDictionary<CellAddress, WorksheetCellInput>.Empty.Add(First, new("10"));
        var pending = ExcelSdk.PreviewWorksheetGroupInput(session, group, inputs);
        var issue = Assert.Single(pending.ValidationIssues);
        Assert.Equal(south.Id, issue.SheetId);
        Assert.Equal(WorksheetValidationAlert.Warning, issue.Alert);
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.ApplyWorksheetGroupEdit(session, pending));
        Assert.Same(book, ExcelSdk.GetDocument(session));
        ExcelSdk.ApplyWorksheetGroupEdit(session, pending, acceptWarnings: true);
        Assert.All(ExcelSdk.GetDocument(session).Sheets, sheet => Assert.Equal("10", sheet.Cells[First].Input));

        var stoppingBook = book with { Sheets = [north, south with { Validations = [south.Validations[0] with { Alert = WorksheetValidationAlert.Stop }] }] };
        await using var stopping = ExcelSdk.FromDocument(stoppingBook);
        var blocked = ExcelSdk.PreviewWorksheetGroupInput(stopping, group, inputs);
        var stopped = Assert.Throws<WorksheetValidationException>(() => ExcelSdk.ApplyWorksheetGroupEdit(stopping, blocked, acceptWarnings: true));
        Assert.Equal(south.Id, stopped.SheetId);
        Assert.Same(stoppingBook, ExcelSdk.GetDocument(stopping));

        var protectedBook = book with { Sheets = [north, south with { Protection = new WorksheetProtection() }] };
        await using var secured = ExcelSdk.FromDocument(protectedBook);
        var rejection = Assert.Throws<SpreadsheetProtectionException>(() => ExcelSdk.PreviewWorksheetGroupInput(secured, group, inputs));
        Assert.Equal(south.Id, rejection.SheetId);
        Assert.Same(protectedBook, ExcelSdk.GetDocument(secured));
        Assert.Equal(0, secured.GetSnapshot().Revision);
    }

    [Fact]
    public async Task ChangingOnlyTheExternalXlsxViewPreservesUnmodeledParts()
    {
        var first = Worksheet.Create("North") with { Cells = Cells(new("12")) };
        var second = Worksheet.Create("South") with { Cells = Cells(new("21")) };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [first, second]));
        string path = Path.Combine(Path.GetTempPath(), $"works-source-view-{Guid.NewGuid():N}.xlsx");
        const string unmodeled = "xl/custom-view-test.xml";
        const string content = "<extension><content>External workbook data</content></extension>";
        try
        {
            await session.SaveAsync(path);
            using (var package = ZipFile.Open(path, ZipArchiveMode.Update))
            using (var output = new StreamWriter(package.CreateEntry(unmodeled).Open()))
                output.Write(content);

            await using var external = await ExcelSdk.OpenAsync(path);
            Assert.Contains(external.Compatibility, notice => notice.Code == "OOXML-PART" && notice.Location == unmodeled);
            ExcelSdk.SelectWorksheetTabs(external, second.Id, [first.Id, second.Id]);
            Assert.False(external.PreviewSave(path).RequiresConfirmation);
            await external.SaveAsync(path);
            using (var package = ZipFile.OpenRead(path))
            using (var input = new StreamReader(package.GetEntry(unmodeled)!.Open()))
                Assert.Equal(content, await input.ReadToEndAsync());
            await using var restored = await ExcelSdk.OpenAsync(path);
            Assert.Equal(second.Id, ExcelSdk.GetWorksheetTabSelection(restored).ActiveSheetId);
            Assert.Equal(new[] { first.Id, second.Id }, ExcelSdk.GetWorksheetTabSelection(restored).SelectedSheetIds);
            Assert.Equal("12", ExcelSdk.GetDocument(restored).Sheets[0].Cells[First].Input);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task FillAcrossTransfersTheRequestedAspectAtTheSameAddresses()
    {
        var north = Worksheet.Create("North") with
        {
            Cells = Cells(new("12")).Add(Second, new("=A1*2", Style: new(Bold: true)))
        };
        var south = Worksheet.Create("South") with { Cells = Cells(new("50")).Add(Second, new("7", Style: new(Fill: "#21694F"))) };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [north, south]));
        var group = ImmutableArray.Create(north.Id, south.Id);
        var range = new CellRange(Second, Second);
        var formats = ExcelSdk.PreviewFillAcrossWorksheets(session, north.Id, group, range, WorksheetCellPasteMode.Formats);
        Assert.Equal(south.Id, Assert.Single(formats.SheetIds));
        ExcelSdk.ApplyWorksheetGroupEdit(session, formats);
        var afterFormats = ExcelSdk.GetDocument(session).Sheets[1].Cells[Second];
        Assert.Equal("7", afterFormats.Input);
        Assert.True(afterFormats.Style!.Bold);

        var formulas = ExcelSdk.PreviewFillAcrossWorksheets(session, north.Id, group, range, WorksheetCellPasteMode.Formulas);
        ExcelSdk.ApplyWorksheetGroupEdit(session, formulas);
        var current = ExcelSdk.GetDocument(session);
        Assert.Same(north, current.Sheets[0]);
        Assert.Equal("=A1*2", current.Sheets[1].Cells[Second].Input);
        Assert.Equal(100, new WorkbookCalculation(current).Value(south.Id, Second).Number);
    }

    [Fact]
    public async Task GroupVisibilityReconcilesAfterHideAndRejectsDivergentVisiblePasteMaps()
    {
        var north = Worksheet.Create("North") with { Cells = Cells(new("12")).Add(new(1, 0), new("34")) };
        var south = Worksheet.Create("South") with { ManuallyHiddenRows = [1] };
        var archive = Worksheet.Create("Archive") with { Visibility = WorksheetVisibility.VeryHidden };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [north, south, archive]));
        var group = ImmutableArray.Create(north.Id, south.Id);
        Assert.Throws<ArgumentException>(() => ExcelSdk.SelectWorksheetTabs(session, north.Id, [north.Id, archive.Id]));
        Assert.Throws<ArgumentException>(() => ExcelSdk.SelectWorksheetTabs(session, north.Id, [north.Id, north.Id]));
        var packet = ExcelSdk.CopyCells(session, north.Id, new(First, new(1, 0)));
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.PreviewWorksheetGroupPaste(session, group, First, packet,
            new(VisibleDestinationOnly: true)));
        Assert.False(session.Undo());

        ExcelSdk.SelectWorksheetTabs(session, north.Id, group);
        ExcelSdk.SetWorksheetVisibility(session, north.Id, WorksheetVisibility.Hidden);
        var remaining = ExcelSdk.GetWorksheetTabSelection(session);
        Assert.Equal(south.Id, remaining.ActiveSheetId);
        Assert.Equal(south.Id, Assert.Single(remaining.SelectedSheetIds));
        Assert.True(session.Undo());
        Assert.Equal(south.Id, Assert.Single(ExcelSdk.GetWorksheetTabSelection(session).SelectedSheetIds));
    }

    [Theory]
    [InlineData(Format.Xlsx, "xlsx")]
    [InlineData(Format.Works, "jwork")]
    public async Task ViewOnlyChangesSaveWithoutAddingAnUndoEntry(Format format, string extension)
    {
        var north = Worksheet.Create("North");
        var central = Worksheet.Create("Central");
        var south = Worksheet.Create("South");
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [north, central, south]));
        string path = Path.Combine(Path.GetTempPath(), $"works-sheet-group-{Guid.NewGuid():N}.{extension}");
        try
        {
            var before = await session.SaveAsync(path);
            var view = ExcelSdk.SelectWorksheetTabs(session, south.Id, [south.Id, north.Id]);
            Assert.Equal(south.Id, view.ActiveSheetId);
            Assert.Equal(before.Revision, session.GetSnapshot().Revision);
            Assert.False(session.Undo());
            var grouped = await session.SaveAsync(path);
            Assert.NotEqual(before.Sha256, grouped.Sha256);
            Assert.Equal(grouped.Sha256, (await session.SaveAsync(path)).Sha256);
            if (format == Format.Xlsx)
            {
                using var package = SpreadsheetDocument.Open(path, false);
                Assert.Empty(new OpenXmlValidator().Validate(package));
            }
            await using var reopened = await ExcelSdk.OpenAsync(path);
            var restored = ExcelSdk.GetWorksheetTabSelection(reopened);
            Assert.Equal(south.Id, restored.ActiveSheetId);
            Assert.Equal(new[] { north.Id, south.Id }, restored.SelectedSheetIds);
            ExcelSdk.SelectWorksheetTabs(reopened, central.Id, [central.Id]);
            await reopened.SaveAsync(path);
            await using var ungrouped = await ExcelSdk.OpenAsync(path);
            Assert.Equal(central.Id, Assert.Single(ExcelSdk.GetWorksheetTabSelection(ungrouped).SelectedSheetIds));
        }
        finally { File.Delete(path); }
    }

    private static ImmutableDictionary<CellAddress, Cell> Cells(Cell value) => ImmutableDictionary<CellAddress, Cell>.Empty.Add(First, value);
}
