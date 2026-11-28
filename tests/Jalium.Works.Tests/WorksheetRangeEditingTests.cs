using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetRangeEditingTests
{
    [Fact]
    public async Task CrossSheetMovePreservesFormulaTargetsRebindsObserversAndRoundTrips()
    {
        var source = Sheet("Original Data", ("B2", N(7)), ("F1", N(20)), ("A1", C("=B2")), ("A2", C("=B3")),
            ("A3", C("=SUM(B2:C3)")), ("A4", C("=SUM(B2:B5)")), ("A5", C("=SUM(B1:B3)")), ("A6", C("=SUM(B1:B5)")),
            ("A7", C("=COUNT(B:B,2:3)")), ("C2", C("=B2+F$1+$B$2+'Original Data'!B2+Observer!A1")),
            ("C3", C("=B3+$F$1+LocalRate+SUM(F:F)")));
        var target = Sheet("Final points", ("A1", C("='Original Data'!B2")), ("I5", N(555)), ("H5", N(55)));
        var observer = Sheet("Observer", ("A1", N(2)), ("B1", C("='Original Data'!$B$2")), ("B2", C("=SUM('Original Data'!B1:B5)")));
        var name = new WorkbookDefinedName(Guid.NewGuid(), "MovingInput", null, "='Original Data'!$B$2");
        var local = new WorkbookDefinedName(Guid.NewGuid(), "LocalRate", source.Id, "=4");
        var workbook = new WorkbookDocument(Guid.NewGuid(), [source, target, observer]) { DefinedNames = [name, local] };
        await using var session = ExcelSdk.FromDocument(workbook);
        var move = Move(source, "B2", "C3", target, "H4");
        var revision = session.GetSnapshot().Revision;
        var preview = ExcelSdk.PreviewMoveCells(session, move, revision);
        Assert.Equal(new WorksheetRangeMovePreview(R("H4", "I5"), 2, 0), preview);
        Assert.Equal("RANGE_MOVE_OVERWRITE", Assert.Throws<WorksSdkException>(() => ExcelSdk.MoveCells(session, move)).Diagnostic.Code);
        Assert.Same(workbook, Book(session));
        var accepted = move with { MoveId = Guid.NewGuid(), AllowOverwrite = true };
        var result = ExcelSdk.MoveCells(session, accepted, revision);
        Assert.True(result.Changed);
        Assert.Equal(result, ExcelSdk.MoveCells(session, accepted, revision));
        var from = Current(session, source);
        var to = Current(session, target);
        Assert.Equal("='Final points'!H4", Input(from, "A1"));
        Assert.Equal("='Final points'!H5", Input(from, "A2"));
        Assert.Equal("=SUM('Final points'!H4:I5)", Input(from, "A3"));
        Assert.Equal("=SUM(B4:B5)", Input(from, "A4"));
        Assert.Equal("=SUM(B1:B1)", Input(from, "A5"));
        Assert.Equal("=SUM(B1:B5)", Input(from, "A6"));
        Assert.Equal("=COUNT(B:B,2:3)", Input(from, "A7"));
        Assert.False(from.Cells.ContainsKey(A("B2")));
        Assert.False(to.Cells.ContainsKey(A("H5")));
        Assert.Equal("='Final points'!H4", Input(to, "A1"));
        Assert.Equal("=H4+'Original Data'!F$1+$H$4+'Final points'!H4+Observer!A1", Input(to, "I4"));
        Assert.Equal("=H5+'Original Data'!$F$1+'Original Data'!LocalRate+SUM('Original Data'!F:F)", Input(to, "I5"));
        Assert.Equal("='Final points'!$H$4", Input(Current(session, observer), "B1"));
        Assert.Equal("=SUM('Original Data'!B1:B5)", Input(Current(session, observer), "B2"));
        Assert.Equal("='Final points'!$H$4", Book(session).DefinedNames[0].Formula);
        var calculation = new WorkbookCalculation(Book(session));
        Assert.Equal(FormulaValue.Numeric(43), calculation.Value(target.Id, A("I4")));
        Assert.Equal(FormulaValue.Numeric(44), calculation.Value(target.Id, A("I5")));
        Assert.True(session.Undo());
        Assert.Same(workbook, Book(session));
        Assert.True(session.Redo());

        foreach (var format in new[] { WorksFormat.Xlsx, WorksFormat.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format);
            stream.Position = 0;
            await using var opened = await ExcelSdk.OpenAsync(stream, new WorksOpenOptions("moving" + DocumentStore.Extension(format)));
            Assert.Equal(Input(to, "I4"), Input(Current(opened, target), "I4"));
            Assert.Equal(Book(session).DefinedNames[0].Formula, Book(opened).DefinedNames.Single(item => item.Name == name.Name).Formula);
        }
    }

    [Fact]
    public async Task OverlappingMoveUsesOriginalRectangleAndPreservesMixedReferenceMarkers()
    {
        var sheet = Sheet("Source", ("B9", N(1)), ("C9", N(2)), ("D9", C("=B9+C9+$C$9")), ("F6", C("=$B9+C$9+\"C9\"")),
            ("A9", C("=SUM(B9:D9)")), ("A10", C("=SUM(B9:B10)")), ("A11", C("=SUM(A9:C9)")));
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var move = Move(sheet, "B9", "D9", sheet, "C9");
        Assert.False(ExcelSdk.PreviewMoveCells(session, move).RequiresConfirmation);
        ExcelSdk.MoveCells(session, move);
        var moved = Current(session, sheet);
        Assert.Equal("1", Input(moved, "C9"));
        Assert.Equal("2", Input(moved, "D9"));
        Assert.Equal("=C9+D9+$D$9", Input(moved, "E9"));
        Assert.Equal("=$C9+D$9+\"C9\"", Input(moved, "F6"));
        Assert.Equal("=SUM(C9:E9)", Input(moved, "A9"));
        Assert.Equal("=SUM(B9:B10)", Input(moved, "A10"));
        Assert.Equal("=SUM(A9:D9)", Input(moved, "A11"));
        Assert.False(moved.Cells.ContainsKey(A("B9")));
    }

    [Fact]
    public async Task MoveTransfersNotesAndMergesAndClipsConditionalFormattingAtBothEnds()
    {
        var note = new WorksheetNote(Guid.NewGuid(), "Editor", "Moved note");
        var merge = new WorksheetMerge(Guid.NewGuid(), R("B2", "C3"));
        var fromRule = Rule("B2", "E3", "=B2<>\"\"", "#C8EBD8");
        var toRule = Rule("D4", "G6", "=D4>0", "#F5E4C0");
        var styled = new Cell("merged", CellValueKind.Text, new CellStyle(Bold: true, Color: "#185F43"));
        var from = Sheet("From", ("B2", styled), ("D2", N(15))) with
        {
            Notes = ImmutableDictionary<CellAddress, WorksheetNote>.Empty.Add(A("B2"), note),
            Merges = [merge], ConditionalFormats = [fromRule]
        };
        var to = Sheet("To", ("E4", C("old"))) with { ConditionalFormats = [toRule] };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [from, to]));
        Assert.Throws<WorksheetMergeException>(() => ExcelSdk.PreviewMoveCells(session, Move(from, "C3", "D4", to, "E4")));
        ExcelSdk.MoveCells(session, Move(from, "B2", "C3", to, "E4") with { AllowOverwrite = true });
        var source = Current(session, from);
        var target = Current(session, to);
        Assert.Empty(source.Notes);
        Assert.Empty(source.Merges);
        Assert.Equal(note, target.Notes[A("E4")]);
        Assert.Equal(merge with { Range = R("E4", "F5") }, Assert.Single(target.Merges));
        Assert.Equal(styled, target.Cells[A("E4")]);
        var sourceRule = Assert.Single(source.ConditionalFormats);
        Assert.Equal(R("D2", "E3"), Assert.Single(sourceRule.Areas));
        Assert.Equal(new FormulaCondition("=D2<>\"\""), sourceRule.Condition);
        Assert.Equal(new FormulaCondition("=E4<>\"\""), target.ConditionalFormats[0].Condition);
        Assert.Equal(R("E4", "F5"), Assert.Single(target.ConditionalFormats[0].Areas));
        Assert.DoesNotContain(target.ConditionalFormats[1].Areas, area => area.Contains(A("E4")));
        Assert.Contains(target.ConditionalFormats[1].Areas, area => area.Contains(A("G6")));
    }

    [Fact]
    public async Task CompleteSpillAndItsReferencesMoveButPartialSpillsAreRejected()
    {
        var sheet = Sheet("Calc", ("B2", C("=SEQUENCE(2,2)")), ("A1", C("=SUM(B2#)")), ("A2", C("=C3")));
        var other = Sheet("Forecast");
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet, other]));
        Assert.Throws<WorksheetSpillEditException>(() => ExcelSdk.PreviewMoveCells(session, Move(sheet, "C2", "C2", other, "A1")));
        ExcelSdk.MoveCells(session, Move(sheet, "B2", "C3", other, "G5"));
        Assert.Equal("=SUM(Forecast!G5#)", Input(Current(session, sheet), "A1"));
        Assert.Equal("=Forecast!H6", Input(Current(session, sheet), "A2"));
        var calculation = new WorkbookCalculation(Book(session));
        Assert.Equal(FormulaValue.Numeric(10), calculation.Value(sheet.Id, A("A1")));
        Assert.Equal(FormulaValue.Numeric(4), calculation.Value(sheet.Id, A("A2")));
        Assert.Equal(R("G5", "H6"), calculation.SpillAt(other.Id, A("G5"))?.Range);
    }

    [Fact]
    public async Task MovingFixedArrayAndSourceRelinksChartAndSparkline()
    {
        var source = Sheet("Source", ("D1", N(10)), ("D2", N(20)), ("A1", C("=SUM(B2:C3)")));
        var target = Sheet("Target");
        var arrayId = Guid.NewGuid();
        var chart = new WorksheetChart(Guid.NewGuid(), "Values", WorksheetChartKind.Column, new(new(A("K1"))),
            [new(Guid.NewGuid(), "Samples", new("=Source!$D$1:$D$2"))]);
        var sparkline = new WorksheetSparklineGroup(Guid.NewGuid(), WorksheetSparklineKind.Line,
            [new(A("H2"), source.Id, R("D1", "D2"))]);
        target = target with { Charts = [chart], SparklineGroups = [sparkline] };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [source, target]));
        var start = session.GetSnapshot();
        session.ApplyCommands(new(start.Document.Id, start.Revision, Guid.NewGuid(), "test.array", [
            new SetWorksheetArrayFormula(source.Id, arrayId, R("B2", "C3"), "=SEQUENCE(2,2)")
        ]));
        var bounds = R("B2", "C3");
        Assert.Throws<WorksheetArrayEditException>(() => ExcelSdk.PreviewMoveCells(session, Move(source, "B2", "B3", target, "E1")));
        ExcelSdk.MoveCells(session, new(source.Id, bounds, target.Id, A("E1"), Guid.NewGuid()));
        var fixedArray = Assert.Single(Current(session, target).ArrayFormulas);
        Assert.Equal(arrayId, fixedArray.Id);
        Assert.Equal(R("E1", "F2"), fixedArray.Range);
        Assert.Equal("=SUM(Target!E1:F2)", Input(Current(session, source), "A1"));
        ExcelSdk.MoveCells(session, Move(source, "D1", "D2", target, "E7"));
        var moved = Current(session, target);
        Assert.Equal("=Target!$E$7:$E$8", Assert.Single(Assert.Single(moved.Charts).Series).Values.Formula);
        Assert.Equal(new WorksheetSparkline(A("H2"), target.Id, R("E7", "E8")), Assert.Single(Assert.Single(moved.SparklineGroups).Members));
        Assert.Equal(FormulaValue.Numeric(10), new WorkbookCalculation(Book(session)).Value(source.Id, A("A1")));
    }

    [Fact]
    public async Task FailedValidationAndStaleMovesLeaveBothSheetsAtTheirOriginalRevision()
    {
        var source = Sheet("From", ("B2", N(7)), ("A1", C("=B2")));
        var target = Sheet("To") with
        {
            Validations = [new(Guid.NewGuid(), R("E4", "E4"), WorksheetValidationKind.Whole, WorksheetValidationOperator.Greater, 8)]
        };
        var workbook = new WorkbookDocument(Guid.NewGuid(), [source, target]);
        await using var session = ExcelSdk.FromDocument(workbook);
        var revision = session.GetSnapshot().Revision;
        var move = Move(source, "B2", "B2", target, "E4");
        Assert.Equal("CELL_VALIDATION_FAILED", Assert.Throws<WorksSdkException>(() => ExcelSdk.MoveCells(session, move, revision)).Diagnostic.Code);
        Assert.Same(workbook, Book(session));
        var permitted = Move(source, "B2", "B2", target, "E5");
        ExcelSdk.MoveCells(session, permitted, revision);
        Assert.Equal("REVISION_CONFLICT", Assert.Throws<WorksSdkException>(() => ExcelSdk.MoveCells(session, move, revision)).Diagnostic.Code);
        var protectedBook = workbook with { Sheets = [source with { Protection = new WorksheetProtection() }, target] };
        Assert.Throws<SpreadsheetProtectionException>(() => move.Preview(protectedBook));
    }

    [Fact]
    public async Task AutoFillExtendsIndependentLanesAndRepeatsFormulaPatterns()
    {
        var sheet = Sheet("Sheet", ("A1", N(2)), ("B1", N(2)), ("B2", N(4)), ("C1", N(1)), ("C2", N(2)), ("C3", N(4)),
            ("D1", C("=A1+$B$1")), ("D2", C("=A2+$B$2")), ("E3", N(10)), ("E4", N(15)),
            ("A8", N(9)), ("B8", N(11)), ("A9", N(1)), ("B9", N(3)));
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        Fill(session, sheet, "A1", "A1", "A1", "A5");
        Fill(session, sheet, "B1", "B2", "B1", "B5");
        Fill(session, sheet, "C1", "C3", "C1", "C6");
        Fill(session, sheet, "D1", "D2", "D1", "D5");
        Fill(session, sheet, "E3", "E4", "E1", "E4");
        Fill(session, sheet, "A8", "B9", "A8", "D9");
        var result = Current(session, sheet);
        var calc = new WorkbookCalculation(Book(session));
        Assert.Equal("2", Input(result, "A5"));
        Assert.Equal("10", Input(result, "B5"));
        Assert.Equal(16d / 3, calc.Value(sheet.Id, A("C4")).Number, 12);
        Assert.Equal("=A3+$B$1", Input(result, "D3"));
        Assert.Equal("=A4+$B$2", Input(result, "D4"));
        Assert.Equal("0", Input(result, "E1"));
        Assert.Equal("5", Input(result, "E2"));
        Assert.Equal("15", Input(result, "D8"));
        Assert.Equal("7", Input(result, "D9"));
        Assert.True(session.Undo());
        Assert.False(Current(session, sheet).Cells.ContainsKey(A("D8")));
    }

    [Fact]
    public async Task AutoFillRecognizesNamedSeriesAndNumbersAnywhereInLabels()
    {
        var sheet = Sheet("Calendar", ("A1", T("Jan")), ("B1", T("Monday")), ("C1", T("Rack 009-A")),
            ("D1", T("Part-007")), ("D2", T("Part-010")), ("E1", T("周五")), ("F1", T("山茶")));
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        Fill(session, sheet, "A1", "C1", "A1", "C5");
        Fill(session, sheet, "D1", "D2", "D1", "D5");
        Fill(session, sheet, "E1", "F1", "E1", "F5");
        var result = Current(session, sheet);
        Assert.Equal(T("May"), result.Cells[A("A5")]);
        Assert.Equal(T("Friday"), result.Cells[A("B5")]);
        Assert.Equal(T("Rack 013-A"), result.Cells[A("C5")]);
        Assert.Equal(T("Part-019"), result.Cells[A("D5")]);
        Assert.Equal(T("周日"), result.Cells[A("E3")]);
        Assert.Equal(T("山茶"), result.Cells[A("F5")]);
    }

    [Fact]
    public async Task CalendarFillHonors1904MonthEndsWeekendsAndVisibleRows()
    {
        const WorkbookDateSystem calendar = WorkbookDateSystem.Excel1904;
        var style = new CellStyle(NumberFormat: CellNumberFormat.Date);
        var sheet = Sheet("Schedule", ("A1", Date(2025, 1, 31)), ("B1", Date(2025, 1, 31)), ("C1", N(2)), ("C2", N(99)),
            ("D1", N(2)), ("D2", N(4))) with { ManuallyHiddenRows = [1] };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]) { DateSystem = calendar });
        Fill(session, sheet, "A1", "A1", "A1", "A3", WorksheetFillMode.Months);
        Fill(session, sheet, "B1", "B1", "B1", "B3", WorksheetFillMode.Weekdays);
        Fill(session, sheet, "C1", "C1", "C1", "C4", WorksheetFillMode.Linear, visibleOnly: true);
        Fill(session, sheet, "D1", "D2", "D1", "D5", WorksheetFillMode.Growth);
        var result = Current(session, sheet);
        Assert.Equal(Date(2025, 2, 28), result.Cells[A("A2")]);
        Assert.Equal(Date(2025, 3, 31), result.Cells[A("A3")]);
        Assert.Equal(Date(2025, 2, 3), result.Cells[A("B2")]);
        Assert.Equal(Date(2025, 2, 4), result.Cells[A("B3")]);
        Assert.Equal("99", Input(result, "C2"));
        Assert.Equal("3", Input(result, "C3"));
        Assert.Equal("4", Input(result, "C4"));
        Assert.Equal(32, new WorkbookCalculation(Book(session)).Value(sheet.Id, A("D5")).Number, 9);

        Cell Date(int y, int m, int d)
        {
            Assert.True(WorkbookCalendar.TryGetSerial(new(y, m, d), default, calendar, out double serial));
            return N((int)serial) with { Style = style };
        }
    }

    [Fact]
    public async Task AutoFillDoesNotExposeHiddenFormulasOrWriteInvalidSeriesPartway()
    {
        var valid = Sheet("Values", ("A1", N(2))) with
        { Validations = [new(Guid.NewGuid(), R("A5", "A5"), WorksheetValidationKind.Whole, WorksheetValidationOperator.Less, 5)] };
        var secret = Sheet("Protected", ("B2", C("=137+5") with { Style = new CellStyle { HiddenFormula = true } }),
            ("B3", N(30) with { Style = new CellStyle { Locked = false } })) with { Protection = new() };
        var book = new WorkbookDocument(Guid.NewGuid(), [valid, secret]);
        await using var session = ExcelSdk.FromDocument(book);
        Assert.Equal("CELL_VALIDATION_FAILED", Assert.Throws<WorksSdkException>(() => Fill(session, valid, "A1", "A1", "A1", "A5", WorksheetFillMode.Linear)).Diagnostic.Code);
        Assert.Equal("WORKSHEET_PROTECTED", Assert.Throws<WorksSdkException>(() => Fill(session, secret, "B2", "B2", "B2", "B3")).Diagnostic.Code);
        Assert.Same(book, Book(session));
    }

    private static void Fill(WorksSession session, Worksheet sheet, string first, string last, string start, string end,
        WorksheetFillMode mode = WorksheetFillMode.Automatic, bool visibleOnly = false) =>
        ExcelSdk.AutoFill(session, new(sheet.Id, R(first, last), R(start, end), mode, visibleOnly));
    private static MoveWorksheetRange Move(Worksheet origin, string first, string last, Worksheet target, string address) =>
        new(origin.Id, R(first, last), target.Id, A(address), Guid.NewGuid());
    private static WorksheetConditionalFormat Rule(string start, string end, string formula, string fill) =>
        new(Guid.NewGuid(), [R(start, end)], new FormulaCondition(formula), new(Fill: fill));
    private static WorkbookDocument Book(WorksSession session) => ExcelSdk.GetDocument(session);
    private static Worksheet Current(WorksSession session, Worksheet sheet) => Book(session).Sheets.Single(candidate => candidate.Id == sheet.Id);
    private static Worksheet Sheet(string name, params (string Address, Cell Cell)[] cells) => Worksheet.Create(name) with
    { Cells = cells.ToImmutableDictionary(item => A(item.Address), item => item.Cell) };
    private static string Input(Worksheet sheet, string address) => sheet.Cells[A(address)].Input;
    private static Cell C(string input) => new(input);
    private static Cell T(string text) => new(text, CellValueKind.Text);
    private static Cell N(int number) => new(number.ToString(System.Globalization.CultureInfo.InvariantCulture), CellValueKind.Number);
    private static CellRange R(string start, string end) => new(A(start), A(end));
    private static CellAddress A(string text) => CellAddress.TryParse(text, out var address) ? address : throw new ArgumentException(text);
}
