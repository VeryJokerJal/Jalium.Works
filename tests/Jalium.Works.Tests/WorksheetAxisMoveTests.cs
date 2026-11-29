using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetAxisMoveTests
{
    [Theory]
    [InlineData(5, "1,4,5,2,3,6", "1:5,2:2,2:3,4:5,2:6,5:6", 4)]
    [InlineData(0, "2,3,1,4,5,6", "3:3,1:4,2:5,1:2,1:6,2:6", 1)]
    public async Task InsertCutMatchesExcelAcrossRelativeAbsoluteAndWholeRowReferences(int before, string order, string ranges, int first)
    {
        var sheet = Sheet("Sheet Data", Enumerable.Range(1, 6).Select(row => ($"A{row}", row.ToString())).ToArray());
        var report = Worksheet.Create("Audit");
        string[] references = ["1:3", "2:4", "3:5", "2:3", "2:6", "3:6"];
        var values = Enumerable.Range(0, references.Length)
            .ToImmutableDictionary(index => new CellAddress(0, index), index => new Cell(Formula(references[index])));
        report = report with
        {
            Cells = values.Add(A("H1"), new("='Sheet Data'!$A$2")).Add(A("I1"), new("=SUM('Sheet Data'!$2:$3)"))
                .Add(A("J1"), new("=SUM([Other.xlsx]'Sheet Data'!A2:A3)"))
        };
        var named = new WorkbookDefinedName(Guid.NewGuid(), "TrackedRows", null, "='Sheet Data'!$A$1:$A$3");
        var original = new WorkbookDocument(Guid.NewGuid(), [sheet, report]) { DefinedNames = [named] };
        await using var session = ExcelSdk.FromDocument(original);
        Assert.True(ExcelSdk.MoveRows(session, sheet.Id, 1, 2, before).Changed);
        var moved = Book(session);
        Assert.Equal(order.Split(','), Enumerable.Range(0, 6).Select(row => moved.Sheets[0].Cells[new(row, 0)].Input));
        Assert.Equal(ranges.Split(',').Select(Formula), Enumerable.Range(0, references.Length)
            .Select(column => moved.Sheets[1].Cells[new(0, column)].Input));
        Assert.Equal($"='Sheet Data'!$A${first}", Input(moved.Sheets[1], "H1"));
        Assert.Equal($"=SUM('Sheet Data'!${first}:${first + 1})", Input(moved.Sheets[1], "I1"));
        Assert.Equal(Input(report, "J1"), Input(moved.Sheets[1], "J1"));
        Assert.Equal(before == 0 ? "='Sheet Data'!$A$3:$A$3" : "='Sheet Data'!$A$1:$A$5", moved.DefinedNames[0].Formula);
        Assert.Equal(5, new WorkbookCalculation(moved).Value(report.Id, A("I1")).Number);
        Assert.True(session.Undo());
        Assert.Same(original, Book(session));
        Assert.True(session.Redo());
        Assert.Same(moved, Book(session));

        static string Formula(string span)
        {
            var ends = span.Split(':');
            return $"=SUM('Sheet Data'!A{ends[0]}:A{ends[1]})";
        }
    }

    [Fact]
    public async Task WholeTableMovesWithChartCoverageValidationAndNotesThroughNativeFormats()
    {
        var table = new WorkbookTable(Guid.NewGuid(), "SalesBlock", R("B2", "D6"),
            [new("Net"), new("Units"), new("Stock")]);
        var note = new WorksheetNote(Guid.NewGuid(), "Team", "Check the first sale");
        var rule = new WorksheetConditionalFormat(Guid.NewGuid(), [R("B3", "D6")], new FormulaCondition("=B3>0"), new(Fill: "#228044"));
        var validation = new WorksheetValidation(Guid.NewGuid(), R("C3", "C6"), WorksheetValidationKind.Custom)
            { FirstFormula = "=C3>=$B$3" };
        var chart = new WorksheetChart(Guid.NewGuid(), "Net", WorksheetChartKind.Column, new(new(A("B2")), new(A("D7"))),
            [new(Guid.NewGuid(), "Net", new("='Data'!$B$3:$B$6"))], IncludeHiddenRows: true);
        var sheet = Sheet("Data", ("B2", "Net"), ("C2", "Units"), ("D2", "Stock"), ("B3", "6"), ("C3", "8"),
            ("B4", "7"), ("B5", "10"), ("B6", "12"), ("H1", "=SUM(SalesBlock[Net])")) with
        {
            Tables = [table], ConditionalFormats = [rule], Validations = [validation], Charts = [chart],
            Notes = ImmutableDictionary<CellAddress, WorksheetNote>.Empty.Add(A("B3"), note),
            FrozenPane = new(2, 1),
            ManuallyHiddenRows = [2, 7],
            RowHeights = ImmutableDictionary<int, double>.Empty.Add(1, 38)
        };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var result = ExcelSdk.MoveRows(session, sheet.Id, 1, 5, 8, expectedRevision: session.GetSnapshot().Revision);
        Assert.True(result.Changed);
        Check(Book(session));
        foreach (var format in new[] { WorksFormat.Xlsx, WorksFormat.Works })
        {
            using var output = new MemoryStream();
            await session.SaveCopyAsync(output, format);
            output.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(output, new WorksOpenOptions("move" + DocumentStore.Extension(format)));
            Check(Book(reopened));
        }

        void Check(WorkbookDocument book)
        {
            var data = book.Sheets[0];
            Assert.Equal(R("B4", "D8"), Assert.Single(data.Tables).Range);
            Assert.Equal(table.Id, data.Tables[0].Id);
            Assert.Equal(R("B5", "D8"), Assert.Single(Assert.Single(data.ConditionalFormats).Areas));
            Assert.Equal("=B5>0", Assert.IsType<FormulaCondition>(data.ConditionalFormats[0].Condition).Formula);
            Assert.Equal(R("C5", "C8"), Assert.Single(data.Validations).Range);
            Assert.Equal("=C5>=$B$5", data.Validations[0].FirstFormula);
            Assert.Equal(note, data.Notes[A("B5")]);
            Assert.Equal(new FrozenWorksheetPane(2, 1), data.FrozenPane);
            Assert.Equal(new[] { 2, 4 }, data.ManuallyHiddenRows);
            Assert.Equal(38, data.RowHeights[3]);
            var drawn = Assert.Single(data.Charts);
            Assert.Equal(A("B4"), drawn.Anchor.From.Cell);
            Assert.Equal("='Data'!$B$5:$B$8", drawn.Series[0].Values.Formula);
            var calculation = new WorkbookCalculation(book);
            Assert.Equal(35, calculation.Value(data.Id, A("H1")).Number);
            Assert.Equal(new[] { 6.0, 7, 10, 12 }, calculation.CalculateChart(data.Id, drawn).Series[0].Values.Points.Select(point => point.Value.Number));
        }
    }

    [Fact]
    public async Task ReordersTableColumnsAndPivotFieldsWithTheirData()
    {
        var range = R("B2", "D4");
        var sheet = Sheet("Data", ("B2", "Region"), ("C2", "Amount"), ("D2", "Units"), ("B3", "North"), ("C3", "20"),
            ("D3", "5"), ("B4", "South"), ("C4", "31"), ("D4", "6"), ("H1", "=SUM(SalesBlock[Amount])"));
        var table = new WorkbookTable(Guid.NewGuid(), "SalesBlock", range, [new("Region"), new("Amount"), new("Units")])
        {
            FilterColumns = [new(0, new WorksheetValueFilter(["North"]))]
        };
        var report = Worksheet.Create("Report");
        var pivot = new WorkbookPivotDefinition(Guid.NewGuid(), "RegionalSummary", new(sheet.Id, range), A("A1"), [0], [],
            [new(1, WorkbookPivotAggregate.Sum)]);
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet with { Tables = [table] }, report]));
        var request = new ApplyRequest(session.GetSnapshot().Document.Id, 0, Guid.NewGuid(), "test", [new SetWorksheetPivot(report.Id, pivot)]);
        session.ApplyCommands(request);

        ExcelSdk.MoveColumns(session, sheet.Id, 1, 1, 3);
        var result = Book(session);
        var moved = Assert.Single(result.Sheets[0].Tables);
        Assert.Equal(range, moved.Range);
        Assert.Equal(new[] { "Amount", "Region", "Units" }, moved.Columns.Select(column => column.Title));
        Assert.Equal(1, Assert.Single(moved.FilterColumns).Column);
        Assert.Equal("North", Input(result.Sheets[0], "C3"));
        Assert.Equal("20", Input(result.Sheets[0], "B3"));
        Assert.Equal(51, new WorkbookCalculation(result).Value(sheet.Id, A("H1")).Number);
        var summary = Assert.Single(result.Sheets[1].PivotTables);
        Assert.Equal(new[] { "Amount", "Region", "Units" }, summary.Cache.Fields);
        Assert.Equal(1, Assert.Single(summary.Definition.RowFields));
        Assert.Equal(0, Assert.Single(summary.Definition.Measures).Field);
        Assert.Equal(20, summary.Cache.Records[0].Values[0].Number);
        Assert.Equal("North", summary.Cache.Records[0].Values[1].Text);
    }

    [Fact]
    public void SplitRangesKeepExactCoverageAndRegenerateRelativeRuleAnchors()
    {
        var condition = new WorksheetConditionalFormat(Guid.NewGuid(), [R("B1", "B3")], new FormulaCondition("=B1>0"), new(Fill: "#228044"));
        var validation = new WorksheetValidation(Guid.NewGuid(), R("B1", "B3"), WorksheetValidationKind.Custom) { FirstFormula = "=B1>=$C$2" };
        var sheet = Sheet("Data", ("B1", "4"), ("B2", "3"), ("B3", "2")) with { ConditionalFormats = [condition], Validations = [validation] };
        var original = new WorkbookDocument(Guid.NewGuid(), [sheet]);
        var session = DocumentSession.FromDocument(original);
        var move = new MoveWorksheetAxis(sheet.Id, WorksheetAxis.Row, 1, 2, 5);
        session.Execute(move);
        var data = Assert.IsType<WorkbookDocument>(session.Snapshot.Document).Sheets[0];
        Assert.Equal(new[] { R("B1", "B1"), R("B4", "B5") }, Assert.Single(data.ConditionalFormats).Areas);
        Assert.Equal(new[] { "=B1>=$C$4", "=B4>=$C$4" }, data.Validations.Select(rule => rule.FirstFormula));
        Assert.Equal(validation.Id, data.Validations[0].Id);
        Assert.NotEqual(validation.Id, data.Validations[1].Id);
        Assert.True(session.Undo());
        session.Execute(move);
        Assert.Equal(data.Validations.ToArray(), Assert.IsType<WorkbookDocument>(session.Snapshot.Document).Sheets[0].Validations.ToArray());
    }

    [Fact]
    public async Task SparseBoundaryIdentityAndStaleRevisionBehaveAtomically()
    {
        var sheet = Sheet("Data", ("A1", "First"), ("XFD1048576", "Last"), ("A2", "=XFD1048576"));
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        Assert.False(ExcelSdk.MoveRows(session, sheet.Id, 0, 2, 2).Changed);
        Assert.Equal(0, session.GetSnapshot().Revision);
        ExcelSdk.MoveRows(session, sheet.Id, 0, 1, CellAddress.RowCount);
        Assert.Throws<WorksSdkException>(() => ExcelSdk.MoveColumns(session, sheet.Id, 0, 1, CellAddress.ColumnCount, expectedRevision: 0));
        ExcelSdk.MoveColumns(session, sheet.Id, 0, 1, CellAddress.ColumnCount);
        var moved = Book(session).Sheets[0];
        Assert.Equal(3, moved.Cells.Count);
        Assert.Equal("First", Input(moved, "XFD1048576"));
        Assert.Equal("Last", Input(moved, "XFC1048575"));
        Assert.Equal("=XFC1048575", Input(moved, "XFD1"));
    }

    [Fact]
    public void RejectsSplitMergesAndProtectedMovesWithoutChangingTheWorkbook()
    {
        var sheet = Sheet("Data", ("A2", "Merged")) with { Merges = [new(Guid.NewGuid(), R("A2", "A4"))] };
        var protectedSheet = Worksheet.Create("Protected") with { Protection = new WorksheetProtection() };
        var workbook = new WorkbookDocument(Guid.NewGuid(), [sheet, protectedSheet]);
        var session = DocumentSession.FromDocument(workbook);
        var edit = new MoveWorksheetAxis(sheet.Id, WorksheetAxis.Row, 2, 1, 6);
        Assert.Throws<InvalidOperationException>(() => session.Execute(edit));
        Assert.Throws<SpreadsheetProtectionException>(() => session.Execute(edit with { SheetId = protectedSheet.Id }));
        Assert.Throws<SpreadsheetProtectionException>(() => session.Execute(new EditBatch([
            edit with { Index = 1, Count = 3 }, edit with { SheetId = protectedSheet.Id }
        ])));
        Assert.Same(workbook, session.Snapshot.Document);
        Assert.Equal(0, session.Snapshot.Revision);
    }

    private static Worksheet Sheet(string name, params (string Address, string Input)[] values)
        => Worksheet.Create(name) with { Cells = values.ToImmutableDictionary(item => A(item.Address), item => new Cell(item.Input)) };

    private static WorkbookDocument Book(WorksSession session) => Assert.IsType<WorkbookDocument>(session.GetSnapshot().Document);
    private static string Input(Worksheet sheet, string address) => sheet.Cells[A(address)].Input;
    private static CellAddress A(string label) => CellAddress.TryParse(label, out var address) ? address : throw new ArgumentException(label);
    private static CellRange R(string first, string last) => new(A(first), A(last));
}
