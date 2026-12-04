using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetCellClipboardTests
{
    private static readonly CellStyle SourceStyle = new(Bold: true, Fill: "#BFE8D7", NumberFormat: CellNumberFormat.Decimal);
    private static readonly CellStyle TargetStyle = new(Italic: true, Fill: "#F1E4DA") { Locked = false };

    [Fact]
    public async Task CopiesAcrossSheetsAndKeepsAbsoluteAxesAndStoredTypesThroughBothFormats()
    {
        var source = Sheet("Source", ("B2", new("=B3+C2+$A2+B$1+$A$1", Style: SourceStyle)),
            ("C2", new("=plain", CellValueKind.Text)), ("B3", Number(16)), ("C3", new("TRUE", CellValueKind.Boolean)));
        var target = Sheet("Target", ("E4", new("old", Style: TargetStyle)));
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [source, target]));
        var packet = WorksheetCellClipboard.Decode(ExcelSdk.CopyCells(session, source.Id, Range("B2", "C3")).Encode());
        var preview = ExcelSdk.PreviewPasteCells(session, target.Id, Addr("E4"), packet);
        Assert.Equal(Range("E4", "F5"), preview.Range);
        Assert.Equal(4, preview.WrittenCells);
        Assert.True(ExcelSdk.PasteCells(session, preview).Changed);
        var pasted = Current(session, target);
        Assert.Equal("=E5+F4+$A4+E$1+$A$1", pasted.Cells[Addr("E4")].Input);
        Assert.Equal(SourceStyle with { Locked = false }, pasted.Cells[Addr("E4")].Style);
        Assert.Equal(new Cell("=plain", CellValueKind.Text), pasted.Cells[Addr("F4")]);
        Assert.Equal(new Cell("TRUE", CellValueKind.Boolean), pasted.Cells[Addr("F5")]);
        Assert.True(session.Undo());
        Assert.Same(target, Current(session, target));
        Assert.True(session.Redo());
        foreach (var format in new[] { WorksFormat.Works, WorksFormat.Xlsx })
        {
            using var file = new MemoryStream();
            await session.SaveCopyAsync(file, format);
            file.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(file, new WorksOpenOptions("clipboard" + DocumentStore.Extension(format)));
            var actual = Current(reopened, target);
            Assert.Equal(pasted.Cells[Addr("E4")].Input, actual.Cells[Addr("E4")].Input);
            Assert.Equal(pasted.Cells[Addr("F4")], actual.Cells[Addr("F4")]);
        }
    }

    [Theory]
    [InlineData(WorksheetCellPasteMode.All, "=\"\"", CellValueKind.Auto, true)]
    [InlineData(WorksheetCellPasteMode.Values, "", CellValueKind.Text, false)]
    [InlineData(WorksheetCellPasteMode.Formulas, "=\"\"", CellValueKind.Auto, false)]
    [InlineData(WorksheetCellPasteMode.Formats, "previous", CellValueKind.Text, true)]
    public async Task SelectiveModesSkipTrueBlanksButRecognizeEmptyTextAndKeepTheExpectedStyle(
        WorksheetCellPasteMode mode, string expected, CellValueKind kind, bool copiedStyle)
    {
        var source = Sheet("Source", ("H1", Number(50, SourceStyle)), ("I1", new("", Style: SourceStyle)),
            ("J1", new("=\"\"", Style: SourceStyle)), ("K1", new("=1/0", Style: SourceStyle)));
        var prior = new Cell("previous", CellValueKind.Text, TargetStyle);
        var target = Sheet("Target", ("E4", prior), ("F4", prior), ("G4", prior), ("H4", prior));
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [source, target]));
        var packet = ExcelSdk.CopyCells(session, source.Id, Range("H1", "K1"));
        Paste(session, target, "E4", packet, new(mode, SkipBlanks: true));
        var cells = Current(session, target).Cells;
        Assert.Equal(prior, cells[Addr("F4")]);
        Assert.Equal(new Cell(expected, kind, copiedStyle ? SourceStyle with { Locked = false } : TargetStyle), cells[Addr("G4")]);
        Assert.Equal(mode == WorksheetCellPasteMode.Formats ? "previous" : "50", cells[Addr("E4")].Input);
        if (mode == WorksheetCellPasteMode.Values) Assert.Equal(new Cell("#DIV/0!", CellValueKind.Error, TargetStyle), cells[Addr("H4")]);
    }

    [Theory]
    [InlineData("=B3+C2+$A2+B$1+$A$1", "B2", "E8", "=F8+E9+$A2+B$1+$A$1")]
    [InlineData("=COUNT(A1:$B2,$A$1:C3,Other!A1:$B2)", "D2", "F10", "=COUNT(E7:F$8,$E$7:G9,Other!E7:F$8)")]
    [InlineData("=SUM(C:D,2:3,$A:B,$2:3,Other!B2,Other!$B2)", "D1", "M7", "=SUM($M6:$XFD7,N$4:O$1048576,$A:B,$2:3,Other!N5,Other!$B2)")]
    [InlineData("=COUNT($A$1:$B$2,$A1:$B2,A$1:B$2,D2:D2,\"A1:$B2\")", "D2", "H10", "=COUNT($A$1:$B$2,$A1:$B2,A$1:B$2,H10:H10,\"A1:$B2\")")]
    [InlineData("=A1+A1:B2+\"A1\"", "B2", "A1", "=#REF!+#REF!+\"A1\"")]
    public void TransposeUsesExcelReferenceGeometry(string input, string source, string destination, string result) =>
        Assert.Equal(result, WorkbookReferences.Transpose(input, Addr(source), Addr(destination)));

    [Fact]
    public async Task FilteredCopyPacksSourceAndOnlySkipsHiddenTargetsByExplicitOption()
    {
        var source = Sheet("Source", ("A1", new("Filter")), ("A2", new("Show")), ("A3", new("Hide")), ("A4", new("Show")),
            ("B2", Number(7)), ("B3", Number(8)), ("B4", Number(9)), ("C2", new("=B2*2")), ("C4", new("=B4*2"))) with
        {
            AutoFilter = new(Range("A1", "C4"), [new(0, new WorksheetValueFilter(["Show"]))])
        };
        var target = Sheet("Target") with { ManuallyHiddenRows = [3, 7], ManuallyHiddenColumns = [9] };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [source, target]));
        var packet = ExcelSdk.CopyCells(session, source.Id, Range("B2", "C4"));
        Assert.Equal(new[] { 1, 3 }, packet.Rows.AsEnumerable());
        Assert.Equal(new[] { 1, 2, 3 }, ExcelSdk.CopyCells(session, source.Id, Range("B2", "C4"), visibleOnly: false).Rows.AsEnumerable());
        Paste(session, target, "E3", packet);
        Paste(session, target, "I7", packet, new(VisibleDestinationOnly: true));
        var result = Current(session, target).Cells;
        Assert.Equal("=E4*2", result[Addr("F4")].Input); // Physically hidden destination row.
        Assert.Equal("=I9*2", result[Addr("K9")].Input);
        Assert.False(result.ContainsKey(Addr("J7")));
        Assert.False(result.ContainsKey(Addr("I8")));

        Paste(session, target, "M7", packet, new(Transpose: true));
        result = Current(session, target).Cells;
        Assert.Equal("=N7*2", result[Addr("N8")].Input);
        Assert.Equal(Number(9), result[Addr("N7")]);
    }

    [Fact]
    public async Task CopiedConditionsReplaceOnlyDestinationScopeEvenWhenBlankInputsAreSkipped()
    {
        var sourceRule = Conditional(Range("U1", "V2"), "=U1>10", "#89CAAA");
        var targetRule = Conditional(Range("U4", "W8"), "=U4>50", "#FFE7A3");
        var source = Sheet("Source", ("U1", Number(12))) with { ConditionalFormats = [sourceRule] };
        var target = Sheet("Target", ("V5", Number(88))) with { ConditionalFormats = [targetRule] };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [source, target]));
        var packet = WorksheetCellClipboard.Decode(ExcelSdk.CopyCells(session, source.Id, Range("U1", "V2")).Encode());
        Paste(session, target, "U5", packet, new(SkipBlanks: true));
        var current = Current(session, target);
        Assert.Equal("88", current.Cells[Addr("V5")].Input);
        Assert.Equal(2, current.ConditionalFormats.Length);
        var newRule = current.ConditionalFormats[0];
        Assert.Equal(new FormulaCondition("=U5>10"), newRule.Condition);
        Assert.Equal(Range("U5", "V6"), Assert.Single(newRule.Areas));
        Assert.NotEqual(sourceRule.Id, newRule.Id);
        Assert.Equal(targetRule.Id, current.ConditionalFormats[1].Id);
        Assert.Contains(current.ConditionalFormats[1].Areas, range => range.Contains(Addr("W7")));
        Assert.DoesNotContain(current.ConditionalFormats[1].Areas, range => range.Contains(Addr("V5")));
        Assert.True(session.Undo());
        Assert.Equal(targetRule, Assert.Single(Current(session, target).ConditionalFormats));
        var blanks = ExcelSdk.CopyCells(session, source.Id, Range("A1", "B1"));
        Paste(session, target, "U7", blanks, new(WorksheetCellPasteMode.Formats));
        Assert.DoesNotContain(Assert.Single(Current(session, target).ConditionalFormats).Areas, range => range.Contains(Addr("U7")));
    }

    [Fact]
    public async Task CrossCalendarPasteRetainsDatesAndRecalculatesFormulasWithoutShiftingTimesOrAmounts()
    {
        var date = new CellStyle(NumberFormat: CellNumberFormat.Date);
        var mixedFormat = new CellStyle { NumberFormatCode = "[>=30000]yyyy-mm-dd hh:mm:ss;0.00" };
        var source = Sheet("Source", ("A1", new("40729.5", CellValueKind.Number, mixedFormat)),
            ("A2", new("=DATE(2011,7,5)", Style: date)), ("A3", new("0.5", CellValueKind.Number, new(NumberFormat: CellNumberFormat.Time))),
            ("A4", new("2.5", CellValueKind.Number, new CellStyle { NumberFormatCode = "[h]:mm:ss" })),
            ("A5", Number(45000)), ("A6", new("0021", CellValueKind.Text, date)),
            ("A7", Number(1462, new CellStyle { BuiltInNumberFormatId = 14 })), ("A8", Number(12, mixedFormat)));
        var target = Sheet("Target", ("A12", new("", Style: date)));
        await using var from = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [source]));
        await using var to = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [target]) { DateSystem = WorkbookDateSystem.Excel1904 });
        var packet = WorksheetCellClipboard.Decode(ExcelSdk.CopyCells(from, source.Id, Range("A1", "A8")).Encode());
        var paste = ExcelSdk.PreviewPasteCells(to, target.Id, Addr("A1"), packet);
        Assert.Equal(2, paste.ConvertedDateCells);
        ExcelSdk.PasteCells(to, paste);
        var values = ExcelSdk.PreviewPasteCells(to, target.Id, Addr("A11"), packet, new(WorksheetCellPasteMode.Values));
        Assert.Equal(3, values.ConvertedDateCells);
        ExcelSdk.PasteCells(to, values);
        var calculation = new WorkbookCalculation(Book(to));
        Assert.Equal(new double[] { 39267.5, 39267, .5, 2.5, 45000 }, Enumerable.Range(1, 5).Select(row => Value(row).Number));
        Assert.Equal(FormulaValue.String("0021"), Value(6));
        Assert.Equal(FormulaValue.Numeric(0), Value(7));
        Assert.Equal(FormulaValue.Numeric(12), Value(8));
        Assert.Equal("=DATE(2011,7,5)", Current(to, target).Cells[Addr("A2")].Input);
        Assert.Equal(FormulaValue.Numeric(39267.5), Value(11));
        Assert.Equal(Number(39267, date), Current(to, target).Cells[Addr("A12")]);
        Assert.Equal("2011-07-05 12:00:00", Value(1).Display(Current(to, target).Cells[Addr("A1")].Style,
            System.Globalization.CultureInfo.InvariantCulture, WorkbookDateSystem.Excel1904));
        Assert.True(to.Undo());
        Assert.False(Current(to, target).Cells.ContainsKey(Addr("A11")));
        Assert.True(to.Redo());

        foreach (var format in new[] { WorksFormat.Xlsx, WorksFormat.Works })
        {
            using var output = new MemoryStream();
            await to.SaveCopyAsync(output, format);
            output.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(output, new("clipboard" + DocumentStore.Extension(format)));
            var reopenedBook = Book(reopened);
            var sheet = Assert.Single(reopenedBook.Sheets);
            Assert.Equal(WorkbookDateSystem.Excel1904, reopenedBook.DateSystem);
            var reopenedValues = new WorkbookCalculation(reopenedBook);
            Assert.Equal(Value(1), reopenedValues.Value(sheet.Id, Addr("A1")));
            Assert.Equal(Value(11), reopenedValues.Value(sheet.Id, Addr("A11")));
            Assert.Equal(Value(12), reopenedValues.Value(sheet.Id, Addr("A12")));
        }

        FormulaValue Value(int row) => calculation.Value(target.Id, Addr($"A{row}"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(59)]
    [InlineData(60.5)]
    [InlineData(61)]
    [InlineData(-1)]
    public async Task UnrepresentableCalendarDatesLeaveGroupPasteUntouchedUntilRawSerialsAreRequested(double serial)
    {
        var date = new CellStyle(NumberFormat: CellNumberFormat.DateTime);
        var source = Sheet("Source", ("A1", Number(45000, date)), ("A2", new(
            serial.ToString(System.Globalization.CultureInfo.InvariantCulture), CellValueKind.Number, date)));
        var first = Sheet("First", ("B2", Number(21)));
        var second = Sheet("Second", ("B2", Number(22)));
        await using var from = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [source]));
        await using var to = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [first, second]) { DateSystem = WorkbookDateSystem.Excel1904 });
        var packet = ExcelSdk.CopyCells(from, source.Id, Range("A1", "A2"));
        var error = Assert.Throws<WorksSdkException>(() =>
            ExcelSdk.PreviewWorksheetGroupPaste(to, [first.Id, second.Id], Addr("B2"), packet));
        Assert.Equal("EXCEL_PASTE_DATE_RANGE", error.Diagnostic.Code);
        Assert.Equal("Source!A2", error.Diagnostic.Location);
        Assert.Same(first, Current(to, first));
        Assert.Same(second, Current(to, second));
        Assert.Equal(0, to.GetSnapshot().Revision);

        var paste = ExcelSdk.PreviewWorksheetGroupPaste(to, [first.Id, second.Id], Addr("B2"), packet,
            new WorksheetCellPasteOptions { PreserveDateSerials = true });
        ExcelSdk.ApplyWorksheetGroupEdit(to, paste);
        var calculation = new WorkbookCalculation(Book(to));
        Assert.All(new[] { first.Id, second.Id }, id =>
        {
            Assert.Equal(FormulaValue.Numeric(45000), calculation.Value(id, Addr("B2")));
            Assert.Equal(FormulaValue.Numeric(serial), calculation.Value(id, Addr("B3")));
        });
        Assert.True(to.Undo());
        Assert.Equal(Number(21), Current(to, first).Cells[Addr("B2")]);
        Assert.Equal(Number(22), Current(to, second).Cells[Addr("B2")]);
    }

    [Fact]
    public async Task ReverseCalendarPasteUsesTheEffectiveNamedFormatAndDoesNotRoundAcrossMidnight()
    {
        var dateTime = new CellStyle(NumberFormat: CellNumberFormat.DateTime);
        var named = new WorksheetNamedStyle("Meeting", dateTime, WorksheetStyleParts.Number);
        var namedCell = new CellStyle { NamedStyle = new(named.Name, WorksheetStyleParts.Number) };
        var source = Sheet("Source", ("A1", new("59.5", CellValueKind.Number, namedCell)),
            ("A2", new(Math.BitDecrement(1d).ToString("R", System.Globalization.CultureInfo.InvariantCulture), CellValueKind.Number, dateTime)));
        var target = Sheet("Target", ("B1", Number(123)));
        await using var from = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [source])
        {
            DateSystem = WorkbookDateSystem.Excel1904, NamedCellStyles = [named]
        });
        await using var to = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [target]));
        var packet = ExcelSdk.CopyCells(from, source.Id, Range("A1", "A2"));
        var formats = ExcelSdk.PreviewPasteCells(to, target.Id, Addr("B1"), packet, new(WorksheetCellPasteMode.Formats));
        Assert.Equal(0, formats.ConvertedDateCells);
        ExcelSdk.PasteCells(to, formats);
        Assert.Equal("123", Current(to, target).Cells[Addr("B1")].Input);
        var paste = ExcelSdk.PreviewPasteCells(to, target.Id, Addr("B1"), packet, new(Transpose: true));
        Assert.Equal(2, paste.ConvertedDateCells);
        ExcelSdk.PasteCells(to, paste);
        var calculations = new WorkbookCalculation(Book(to));
        Assert.Equal(1521.5, calculations.Value(target.Id, Addr("B1")).Number);
        Assert.Equal(Math.BitDecrement(1463d), calculations.Value(target.Id, Addr("C1")).Number);
        Assert.Equal(CellNumberFormat.DateTime, Current(to, target).Cells[Addr("B1")].Style?.NumberFormat);
    }

    [Fact]
    public async Task MergesAndSpillsCopyWithinTheirSupportedShapes()
    {
        var source = Sheet("Source", ("A1", new("heading")), ("D1", new("=SEQUENCE(2,2)")),
            ("E1", new("", Style: SourceStyle))) with
        { Merges = [new(Guid.NewGuid(), Range("A1", "B1"))] };
        var target = Sheet("Target", ("C2", new("old")), ("D2", new("covered")));
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [source, target]));
        var merged = ExcelSdk.CopyCells(session, source.Id, Range("A1", "B1"));
        Paste(session, target, "C2", merged);
        Assert.Equal(Range("C2", "D2"), Assert.Single(Current(session, target).Merges).Range);
        Assert.False(Current(session, target).Cells.ContainsKey(Addr("D2")));
        Paste(session, target, "G2", merged, new(Transpose: true));
        Assert.Contains(Current(session, target).Merges, range => range.Range == Range("G2", "G3"));
        var array = ExcelSdk.CopyCells(session, source.Id, Range("D1", "E2"));
        Assert.Equal(Range("D1", "E2"), Assert.Single(array.CompleteSpills));
        Paste(session, target, "H4", array);
        var calc = new WorkbookCalculation(Book(session));
        Assert.Equal(Range("H4", "I5"), calc.SpillAt(target.Id, Addr("H4"))?.Range);
        Assert.Equal(FormulaValue.Numeric(4), calc.Value(target.Id, Addr("I5")));
        var projection = ExcelSdk.CopyCells(session, source.Id, Range("E1", "E1"));
        Paste(session, target, "K4", projection);
        Assert.Equal(Number(2, SourceStyle), Current(session, target).Cells[Addr("K4")]);
        Paste(session, target, "K6", array, new(Transpose: true));
        Assert.Equal(Number(3), Current(session, target).Cells[Addr("L6")]);
    }

    [Fact]
    public async Task BoundRevisionRejectsConflictsAndFailedMergeLeavesOriginalState()
    {
        var source = Sheet("Source", ("A1", new("title"))) with { Merges = [new(Guid.NewGuid(), Range("A1", "B1"))] };
        var target = Sheet("Target", ("C3", Number(8)), ("D3", Number(9)));
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [source, target]));
        var packet = ExcelSdk.CopyCells(session, source.Id, Range("A1", "B1"));
        var conflict = ExcelSdk.PreviewPasteCells(session, target.Id, Addr("C3"), packet);
        Paste(session, target, "F7", packet);
        var prior = Book(session);
        Assert.Equal("REVISION_CONFLICT", Assert.Throws<WorksSdkException>(() => ExcelSdk.PasteCells(session, conflict)).Diagnostic.Code);
        var format = ExcelSdk.PreviewPasteCells(session, target.Id, Addr("C3"), packet, new(WorksheetCellPasteMode.Formats));
        Assert.Equal("MERGED_CELL_CONFLICT", Assert.Throws<WorksSdkException>(() => ExcelSdk.PasteCells(session, format)).Diagnostic.Code);
        Assert.Same(prior, Book(session));
    }

    [Fact]
    public async Task ProtectedFormulasNeverAppearInPacketsAndStopValidationRollsBackWholePaste()
    {
        var source = Sheet("Source", ("C2", new("=120+3", Style: new CellStyle { HiddenFormula = true })), ("D2", Number(5))) with
        { Protection = new WorksheetProtection() };
        var target = Sheet("Target") with
        { Validations = [new(Guid.NewGuid(), Range("B1", "B1"), WorksheetValidationKind.Whole, WorksheetValidationOperator.Greater, 10)] };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [source, target]));
        var packet = WorksheetCellClipboard.Decode(ExcelSdk.CopyCells(session, source.Id, Range("C2", "D2")).Encode());
        Assert.Equal(Number(123), packet.Cells[0].Source);
        var paste = ExcelSdk.PreviewPasteCells(session, target.Id, Addr("A1"), packet);
        Assert.Equal("CELL_VALIDATION_FAILED", Assert.Throws<WorksSdkException>(() => ExcelSdk.PasteCells(session, paste)).Diagnostic.Code);
        Assert.Same(target, Current(session, target));
        Assert.Throws<InvalidDataException>(() => WorksheetCellClipboard.Decode("{}"u8));
        Assert.Throws<InvalidDataException>(() => ExcelSdk.CopyCells(session, source.Id, Range("A1", "Z1000")));
    }

    private static void Paste(WorksSession session, Worksheet sheet, string start, WorksheetCellClipboard source, WorksheetCellPasteOptions options = default)
        => ExcelSdk.PasteCells(session, ExcelSdk.PreviewPasteCells(session, sheet.Id, Addr(start), source, options));

    private static WorkbookDocument Book(WorksSession session) => (WorkbookDocument)session.GetSnapshot().Document;
    private static Worksheet Current(WorksSession session, Worksheet sheet) => Book(session).Sheets.Single(item => item.Id == sheet.Id);
    private static Worksheet Sheet(string name, params (string Address, Cell Value)[] cells) => Worksheet.Create(name) with
    { Cells = cells.ToImmutableDictionary(cell => Addr(cell.Address), cell => cell.Value) };
    private static WorksheetConditionalFormat Conditional(CellRange range, string formula, string fill) =>
        new(Guid.NewGuid(), [range], new FormulaCondition(formula), new(Fill: fill));
    private static Cell Number(int number, CellStyle? style = null) => new(number.ToString(System.Globalization.CultureInfo.InvariantCulture), CellValueKind.Number, style);
    private static CellRange Range(string start, string end) => new(Addr(start), Addr(end));
    private static CellAddress Addr(string address) => CellAddress.TryParse(address, out var result) ? result : throw new ArgumentException(address);
}
