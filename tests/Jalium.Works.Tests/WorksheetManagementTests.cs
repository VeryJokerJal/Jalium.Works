using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetManagementTests
{
    [Fact]
    public async Task CopyTracesNamesRebindsFormulaAndChartSourcesAndKeepsPrintSettings()
    {
        var plan = Worksheet.Create("Planning");
        var rates = Worksheet.Create("Rates") with { Cells = Cells(("A1", "7")) };
        var table = new WorkbookTable(Guid.NewGuid(), "Budget", Range("A3", "B5"), [new("Period"), new("Amount")]);
        var chart = new WorksheetChart(Guid.NewGuid(), "Revenue", WorksheetChartKind.Column, new(new(Address("D8"))),
            [new(Guid.NewGuid(), "Amount", new("=Planning!$B$4:$B$5"), new("=Planning!$A$4:$A$5", WorksheetChartDataKind.Labels))]);
        var print = new WorksheetPrintSettings
        {
            PrintArea = Range("A1", "H22"), RepeatRows = new(0, 0), Orientation = WorksheetPageOrientation.Landscape, PrintGridLines = true
        };
        var merge = new WorksheetMerge(Guid.NewGuid(), Range("F4", "G4"));
        plan = plan with
        {
            Cells = Cells(("A1", "11"), ("B1", "=Planning!A1"), ("C1", "=Rates!A1"), ("D1", "=LocalRate"), ("E1", "=SharedRate"),
                ("F1", "=Planning!LocalRate"), ("G1", "=CombinedRate"), ("H1", "=ForeignRate"), ("A3", "Period"), ("B3", "Amount"),
                ("A4", "Jan"), ("B4", "4"), ("A5", "Feb"), ("B5", "5"), ("A7", "=SUM(Budget[Amount])"), ("B7", "=SUM(Budget)"),
                ("C7", "=LET(Budget,3,Budget+SUM(Budget[Amount]))"), ("D7", "=LAMBDA(Budget,Budget)(2)+SUM(Budget)"),
                ("E7", "=\"Planning!Budget\"")),
            Tables = [table], Charts = [chart], PrintSettings = print, Merges = [merge], TabColor = "#5071C8"
        };
        var local = new WorkbookDefinedName(Guid.NewGuid(), "LocalRate", plan.Id, "=Planning!$A$1");
        var shared = new WorkbookDefinedName(Guid.NewGuid(), "SharedRate", null, "=Planning!$A$1");
        var combined = new WorkbookDefinedName(Guid.NewGuid(), "CombinedRate", null, "=SharedRate+ForeignRate");
        var foreign = new WorkbookDefinedName(Guid.NewGuid(), "ForeignRate", null, "=Rates!$A$1");
        var tableReference = new WorkbookDefinedName(Guid.NewGuid(), "TableAmount", null, "=Budget[Amount]");
        var book = new WorkbookDocument(Guid.NewGuid(), [plan, rates])
        {
            DefinedNames = [local, shared, combined, foreign, tableReference, new(Guid.NewGuid(), "Budget_2", null, "=42")]
        };
        await using var session = ExcelSdk.FromDocument(book);
        var preview = ExcelSdk.PreviewCopyWorksheet(session, plan.Id, requestedName: "Planning");
        Assert.Equal("Planning (2)", preview.Result.Name);
        Assert.Equal(1, preview.Result.Position);
        Assert.Equal("Budget_3", Assert.Single(preview.Result.NameChanges, item => item.OriginalId == table.Id).Copy);
        Assert.Equal(new[] { "SharedRate", "CombinedRate", "TableAmount" },
            preview.Result.NameChanges.Where(item => item.Kind == WorksheetCopyNameKind.DefinedNameScope).Select(item => item.Original));

        Guid key = Guid.NewGuid();
        var edit = ExcelSdk.ApplyWorksheetCopy(session, preview, key);
        Assert.True(edit.Changed);
        Assert.Equal(edit, ExcelSdk.ApplyWorksheetCopy(session, preview, key));
        var after = ExcelSdk.GetDocument(session);
        var copy = after.Sheets[1];
        Assert.Same(plan, after.Sheets[0]);
        Assert.Equal(preview.Result.SheetId, copy.Id);
        Assert.Equal(print, copy.PrintSettings);
        Assert.Equal(plan.TabColor, copy.TabColor);
        Assert.NotEqual(merge.Id, Assert.Single(copy.Merges).Id);
        Assert.NotEqual(chart.Id, Assert.Single(copy.Charts).Id);
        Assert.NotEqual(chart.Series[0].Id, copy.Charts[0].Series[0].Id);
        Assert.Equal("='Planning (2)'!$B$4:$B$5", copy.Charts[0].Series[0].Values.Formula);
        Assert.Equal("='Planning (2)'!A1", copy.Cells[Address("B1")].Input);
        Assert.Equal("=Rates!A1", copy.Cells[Address("C1")].Input);
        Assert.Equal("='Planning (2)'!LocalRate", copy.Cells[Address("F1")].Input);
        Assert.Equal("=SUM(Budget_3)", copy.Cells[Address("B7")].Input);
        Assert.Equal("=LET(Budget,3,Budget+SUM(Budget_3[Amount]))", copy.Cells[Address("C7")].Input);
        Assert.Equal("=LAMBDA(Budget,Budget)(2)+SUM(Budget_3)", copy.Cells[Address("D7")].Input);
        Assert.Equal(plan.Cells[Address("E7")], copy.Cells[Address("E7")]);
        Assert.Equal("=Budget_3[Amount]", after.DefinedNames.Single(item => item.Name == "TableAmount" && item.WorksheetId == copy.Id).Formula);
        Assert.Equal("='Planning (2)'!SharedRate+[0]!ForeignRate",
            after.DefinedNames.Single(item => item.Name == "CombinedRate" && item.WorksheetId == copy.Id).Formula);

        Assert.True(session.Undo());
        Assert.Same(book, ExcelSdk.GetDocument(session));
        Assert.True(session.Redo());
        Edit(session, new SetCells(copy.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(Address("A1"), new("20"))
            .Add(Address("B4"), new("8"))));
        CheckResults(session);

        using var xlsx = new MemoryStream();
        await session.SaveCopyAsync(xlsx, Format.Xlsx);
        xlsx.Position = 0;
        using (var package = SpreadsheetDocument.Open(xlsx, false))
            Assert.Empty(new OpenXmlValidator().Validate(package));
        xlsx.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(xlsx, new WorksOpenOptions("worksheet-copy.xlsx"));
        CheckResults(reopened);
        var loaded = ExcelSdk.GetDocument(reopened).Sheets[1];
        Assert.Equal(print, loaded.PrintSettings);
        Assert.Equal("='Planning (2)'!$B$4:$B$5", loaded.Charts[0].Series[0].Values.Formula);

        void CheckResults(WorksSession current)
        {
            var calculated = new WorkbookCalculation(ExcelSdk.GetDocument(current));
            Assert.Equal(11, calculated.Value(plan.Id, Address("E1")).Number);
            Assert.Equal(20, calculated.Value(copy.Id, Address("B1")).Number);
            Assert.Equal(20, calculated.Value(copy.Id, Address("E1")).Number);
            Assert.Equal(27, calculated.Value(copy.Id, Address("G1")).Number);
            Assert.Equal(7, calculated.Value(copy.Id, Address("H1")).Number);
            Assert.Equal(9, calculated.Value(plan.Id, Address("A7")).Number);
            Assert.Equal(13, calculated.Value(copy.Id, Address("A7")).Number);
            Assert.Equal(16, calculated.Value(copy.Id, Address("C7")).Number);
        }
    }

    [Fact]
    public async Task CopiesAnnotationAndPivotIdentitiesAndLocalSourcePointers()
    {
        var sheet = Worksheet.Create("Region") with { Cells = Cells(("A1", "Region"), ("B1", "Sales"), ("A2", "West"), ("B2", "11")) };
        var person = new WorksheetCommentPerson(Guid.NewGuid(), "Reviewer");
        var root = new WorksheetCommentMessage(Guid.NewGuid(), person.Id, "Please confirm.");
        var reply = new WorksheetCommentMessage(Guid.NewGuid(), person.Id, "Confirmed.", ParentId: root.Id);
        var thread = new WorksheetCommentThread(root) { Replies = [reply] };
        var note = new WorksheetNote(Guid.NewGuid(), "Reviewer", "Footer note");
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var pivot = new WorkbookPivotDefinition(Guid.NewGuid(), "SalesPivot", new(sheet.Id, Range("A1", "B2")), Address("E3"),
            [0], [], [new(1, WorkbookPivotAggregate.Sum)]);
        ExcelSdk.SetPivot(session, sheet.Id, pivot);
        ExcelSdk.SetCommentThread(session, sheet.Id, Address("C5"), thread, [person]);
        Edit(session, new SetWorksheetNote(sheet.Id, Address("C6"), note));
        var plan = ExcelSdk.PreviewCopyWorksheet(session, sheet.Id);
        ExcelSdk.ApplyWorksheetCopy(session, plan);
        var copy = ExcelSdk.GetDocument(session).Sheets[1];
        var copiedThread = copy.CommentThreads[Address("C5")];
        Assert.NotEqual(thread.Id, copiedThread.Id);
        Assert.NotEqual(reply.Id, Assert.Single(copiedThread.Replies).Id);
        Assert.Equal(copiedThread.Id, copiedThread.Replies[0].ParentId);
        Assert.Equal(person.Id, copiedThread.Root.PersonId);
        Assert.NotEqual(note.Id, copy.Notes[Address("C6")].Id);
        Assert.Equal(note.Text, copy.Notes[Address("C6")].Text);
        var projected = Assert.Single(copy.PivotTables);
        Assert.NotEqual(pivot.Id, projected.Definition.Id);
        Assert.Equal(copy.Id, projected.Definition.Source.SheetId);
        Assert.Equal("SalesPivot_2", projected.Definition.Name);
        var newValue = new SetCells(copy.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(Address("B2"), new("17")));
        Edit(session, newValue);
        ExcelSdk.RefreshPivot(session, copy.Id, projected.Definition.Id);
        int field = Assert.Single(projected.Definition.Measures).Field;
        Assert.Equal(17, ExcelSdk.GetPivotTables(session, copy.Id)[0].Cache.Records[0].Values[field].Number);
        Assert.Equal(11, ExcelSdk.GetPivotTables(session, sheet.Id)[0].Cache.Records[0].Values[field].Number);
    }

    [Fact]
    public async Task NativeFilesPreserveOrderVisibilityAndTabColorAndNormalSearchSkipsHiddenSheets()
    {
        var hidden = Worksheet.Create("Archive") with { Cells = Cells(("A1", "archive secret")), Visibility = WorksheetVisibility.Hidden };
        var visible = Worksheet.Create("Visible") with { Cells = Cells(("A1", "public data")) };
        var veryHidden = Worksheet.Create("Input") with { Cells = Cells(("A1", "source secret")), Visibility = WorksheetVisibility.VeryHidden };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [hidden, visible, veryHidden]));
        ExcelSdk.SetWorksheetTabColor(session, visible.Id, "#d08730");
        ExcelSdk.MoveWorksheet(session, veryHidden.Id, visible.Id);
        var current = ExcelSdk.GetDocument(session);
        Assert.Equal(new[] { hidden.Id, veryHidden.Id, visible.Id }, current.Sheets.Select(sheet => sheet.Id));
        Assert.Equal("#D08730", current.Sheets[2].TabColor);
        Assert.Empty((await ExcelSdk.FindMatchesAsync(session, new("secret"))).Matches);
        var matches = (await ExcelSdk.FindMatchesAsync(session, new("secret", VisibleOnly: false))).Matches;
        Assert.Equal(2, matches.Length);
        Assert.All(matches, match => Assert.False(match.IsVisible));
        Assert.Equal(1, (await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Visible worksheets")).PageCount);
        using var delimited = new MemoryStream();
        await session.SaveCopyAsync(delimited, Format.Csv, allowLoss: true);
        Assert.Contains("public data", Encoding.UTF8.GetString(delimited.ToArray()), StringComparison.Ordinal);
        Assert.DoesNotContain("secret", Encoding.UTF8.GetString(delimited.ToArray()), StringComparison.Ordinal);

        using var native = new MemoryStream();
        await session.SaveCopyAsync(native, Format.Xlsx);
        native.Position = 0;
        XNamespace spreadsheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        using (var zip = new ZipArchive(native, ZipArchiveMode.Read, leaveOpen: true))
        {
            using var workbookPart = zip.GetEntry("xl/workbook.xml")!.Open();
            var content = XElement.Load(workbookPart);
            Assert.Equal("2", (string?)content.Descendants(spreadsheet + "workbookView").Single().Attribute("activeTab"));
            Assert.Equal(new string?[] { "hidden", "veryHidden", null }, content.Descendants(spreadsheet + "sheet").Select(item => (string?)item.Attribute("state")));
        }
        native.Position = 0;
        await using var roundTrip = await ExcelSdk.OpenAsync(native, new WorksOpenOptions("ordered.xlsx"));
        var reopened = ExcelSdk.GetDocument(roundTrip);
        Assert.Equal(current.Sheets.Select(sheet => sheet.Visibility), reopened.Sheets.Select(sheet => sheet.Visibility));
        Assert.Equal("#D08730", reopened.Sheets[2].TabColor);
        Assert.DoesNotContain(roundTrip.Compatibility, item => item.Code is "XLS-SHEET-DESIGN" or "XLS-SHEET-TAB");

        using var work = new MemoryStream();
        await roundTrip.SaveCopyAsync(work, Format.Works);
        work.Position = 0;
        await using var restored = await ExcelSdk.OpenAsync(work, new WorksOpenOptions("ordered.jwork"));
        Assert.Equal(current.Sheets.Select(sheet => (sheet.Name, sheet.Visibility, sheet.TabColor)),
            ExcelSdk.GetDocument(restored).Sheets.Select(sheet => (sheet.Name, sheet.Visibility, sheet.TabColor)));
    }

    [Fact]
    public void StructuralProtectionAndLastVisibleSheetAreEnforcedInCommands()
    {
        var source = Worksheet.Create("Plan") with { Protection = new WorksheetProtection() };
        var hidden = Worksheet.Create("Archive") with { Visibility = WorksheetVisibility.Hidden };
        var book = new WorkbookDocument(Guid.NewGuid(), [source, hidden]) { Protection = new WorkbookProtection(LockStructure: true) };
        var session = DocumentSession.FromDocument(book);
        var copy = new CopyWorksheet(source.Id, Guid.NewGuid());
        Assert.Throws<SpreadsheetProtectionException>(() => session.Execute(copy));
        Assert.Throws<SpreadsheetProtectionException>(() => session.Execute(new MoveWorksheet(hidden.Id, source.Id)));
        Assert.Throws<SpreadsheetProtectionException>(() => session.Execute(new SetWorksheetVisibility(hidden.Id, WorksheetVisibility.Visible)));
        Assert.Throws<SpreadsheetProtectionException>(() => session.Execute(new SetWorksheetTabColor(source.Id, "#112233")));
        Assert.Same(book, session.Snapshot.Document);
        session.Execute(new SetWorkbookProtection(null));
        Assert.Throws<InvalidOperationException>(() => session.Execute(new SetWorksheetVisibility(source.Id, WorksheetVisibility.Hidden)));
        Assert.Throws<InvalidOperationException>(() => session.Execute(new DeleteWorksheet(source.Id)));
        Assert.True(session.Execute(copy).Changed);
        Assert.True(session.Execute(new SetWorksheetVisibility(source.Id, WorksheetVisibility.VeryHidden)).Changed);
        Assert.True(session.Undo());
        Assert.True(session.Undo());
        Assert.Equal(2, Assert.IsType<WorkbookDocument>(session.Snapshot.Document).Sheets.Length);
    }

    [Fact]
    public async Task CopyPreviewKeepsNamesWithinLimitsAndRejectsStaleRevisions()
    {
        string name = new string('表', 26) + "🗂甲乙丙";
        var source = Worksheet.Create(name);
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [source]));
        var old = ExcelSdk.PreviewCopyWorksheet(session, source.Id);
        Assert.Equal(new string('表', 26) + " (2)", old.Result.Name);
        ExcelSdk.SetWorksheetTabColor(session, source.Id, "#112233");
        Assert.Throws<WorksSdkException>(() => ExcelSdk.ApplyWorksheetCopy(session, old));
        Assert.Single(ExcelSdk.GetDocument(session).Sheets);
        var current = ExcelSdk.PreviewCopyWorksheet(session, source.Id);
        Assert.True(ExcelSdk.ApplyWorksheetCopy(session, current).Changed);
    }

    private static CellAddress Address(string address) => CellAddress.TryParse(address, out var value) ? value : throw new FormatException(address);
    private static CellRange Range(string first, string last) => new(Address(first), Address(last));
    private static ImmutableDictionary<CellAddress, Cell> Cells(params (string Address, string Text)[] cells) =>
        cells.ToImmutableDictionary(item => Address(item.Address), item => new Cell(item.Text));
    private static EditResult Edit(WorksSession session, DocumentEdit edit) =>
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "workbook-test", [edit]));
}
