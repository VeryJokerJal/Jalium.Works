using System.Collections.Immutable;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetPivotReportTests
{
    [Theory]
    [InlineData(WorkbookPivotReportForm.Compact, WorkbookPivotSubtotalPosition.None, false, "D21")]
    [InlineData(WorkbookPivotReportForm.Compact, WorkbookPivotSubtotalPosition.Top, false, "D21")]
    [InlineData(WorkbookPivotReportForm.Compact, WorkbookPivotSubtotalPosition.Bottom, false, "D28")]
    [InlineData(WorkbookPivotReportForm.Outline, WorkbookPivotSubtotalPosition.None, false, "F21")]
    [InlineData(WorkbookPivotReportForm.Outline, WorkbookPivotSubtotalPosition.Top, true, "F21")]
    [InlineData(WorkbookPivotReportForm.Outline, WorkbookPivotSubtotalPosition.Bottom, true, "F28")]
    [InlineData(WorkbookPivotReportForm.Tabular, WorkbookPivotSubtotalPosition.None, false, "F14")]
    [InlineData(WorkbookPivotReportForm.Tabular, WorkbookPivotSubtotalPosition.None, true, "F14")]
    [InlineData(WorkbookPivotReportForm.Tabular, WorkbookPivotSubtotalPosition.Bottom, false, "F21")]
    public async Task ReportFormsPreserveGroupingSubtotalsAndLabelsInBothFormats(WorkbookPivotReportForm form,
        WorkbookPivotSubtotalPosition subtotal, bool repeat, string end)
    {
        var (book, source, report, definition) = Fixture();
        var layout = WorkbookPivotReportLayout.Uniform(form, definition.RowFields, repeat, subtotal);
        definition = definition with { ReportLayout = layout };
        await using var session = ExcelSdk.FromDocument(book);
        var draft = ExcelSdk.PreviewPivot(session, report.Id, definition);
        Assert.Equal(new CellRange(A("A2"), A(end)), draft.Range);
        Assert.Equal(145, draft.ValueAt(A(end)).Number);
        Assert.Equal(form == WorkbookPivotReportForm.Compact ? "Row Labels" : "Region", draft.ValueAt(A("A5")).Text);
        bool tabular = form == WorkbookPivotReportForm.Tabular;
        Assert.Equal("North", draft.ValueAt(A("A6")).Text);
        if (tabular)
        {
            Assert.Equal("Hill", draft.ValueAt(A("B6")).Text);
            Assert.Equal(20, draft.ValueAt(A("D6")).Number);
            Assert.Equal(repeat ? FormulaValue.String("North") : FormulaValue.Blank, draft.ValueAt(A("A7")));
            Assert.Equal(repeat ? FormulaValue.String("Hill") : FormulaValue.Blank, draft.ValueAt(A("B7")));
        }
        else
        {
            Assert.Equal("Hill", draft.ValueAt(A(form == WorkbookPivotReportForm.Compact ? "A7" : "B7")).Text);
            string value = form == WorkbookPivotReportForm.Compact ? "B6" : "D6";
            Assert.Equal(subtotal == WorkbookPivotSubtotalPosition.Top ? FormulaValue.Numeric(37) : FormulaValue.Blank, draft.ValueAt(A(value)));
            if (form == WorkbookPivotReportForm.Outline && repeat)
                Assert.Equal("North", draft.ValueAt(A("A8")).Text);
        }

        Assert.True(ExcelSdk.SetPivot(session, report.Id, definition).Changed);
        Assert.Same(source, ExcelSdk.GetDocument(session).Sheets[0]);
        foreach (var format in new[] { Format.Xlsx, Format.Works })
        {
            using var bytes = new MemoryStream();
            await session.SaveCopyAsync(bytes, format);
            if (format == Format.Xlsx)
            {
                using var signed = SpreadsheetDocument.Open(new MemoryStream(bytes.ToArray()), false);
                Assert.Empty(new OpenXmlValidator(DocumentFormat.OpenXml.FileFormatVersions.Microsoft365).Validate(signed));
            }
            bytes.Position = 0;
            await using var reopen = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("Report" + DocumentStore.Extension(format)));
            var restored = Assert.Single(ExcelSdk.GetPivotTables(reopen, report.Id));
            Assert.Equal(layout.Form, restored.Definition.ReportLayout!.Form);
            Assert.Equal(layout.RowFields.ToArray(), restored.Definition.ReportLayout.RowFields.ToArray());
            Assert.Equal(draft.Range, restored.Output);
            var projection = ExcelSdk.PreviewPivot(reopen, report.Id, restored.Definition);
            for (int row = 0; row < draft.Rows.Length; row++) Assert.Equal(draft.Rows[row].ToArray(), projection.Rows[row].ToArray());
        }
    }

    [Fact]
    public async Task ReportConversionChecksTheDestinationAndCarriesValueFormatsAndUndo()
    {
        var (book, source, report, definition) = Fixture();
        var tabular = WorkbookPivotReportLayout.Uniform(WorkbookPivotReportForm.Tabular, definition.RowFields);
        var compact = WorkbookPivotReportLayout.Uniform(WorkbookPivotReportForm.Compact, definition.RowFields,
            subtotals: WorkbookPivotSubtotalPosition.Top);
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetPivot(session, report.Id, definition with { ReportLayout = tabular });
        var oldValue = ExcelSdk.GetDocument(session).Sheets[1].Cells[A("D6")];
        var style = new CellStyle(Fill: "#E5F3E8", NumberFormat: CellNumberFormat.Decimal) { NumberFormatCode = "0.00" };
        Write(session, report.Id, "D6", oldValue with { Style = style });
        Write(session, report.Id, "A18", new("Reserved"));
        long revision = session.GetSnapshot().Revision;
        var previous = Assert.Single(ExcelSdk.GetPivotTables(session, report.Id));
        Assert.Equal("PIVOT_EDIT_CONFLICT", Assert.Throws<WorksSdkException>(() =>
            ExcelSdk.SetPivotReportLayout(session, report.Id, definition.Id, compact, revision)).Diagnostic.Code);
        Assert.Equal(revision, session.GetSnapshot().Revision);
        Assert.Same(previous, Assert.Single(ExcelSdk.GetPivotTables(session, report.Id)));
        Write(session, report.Id, "A18", null);
        var destinationStyle = new CellStyle(Fill: "#EDF4F8");
        Write(session, report.Id, "B17", new("", Style: destinationStyle));
        Assert.True(ExcelSdk.SetPivotReportLayout(session, report.Id, definition.Id, compact).Changed);
        var current = Assert.Single(ExcelSdk.GetPivotTables(session, report.Id));
        var updated = ExcelSdk.GetDocument(session);
        Assert.Same(source, updated.Sheets[0]);
        Assert.Same(previous.Cache, current.Cache);
        Assert.Equal(style, updated.Sheets[1].Cells[A("B8")].Style);
        Assert.Equal(destinationStyle, updated.Sheets[1].Cells[A("B17")].Style);
        Assert.Equal(2, updated.Sheets[1].Cells[A("A8")].Style!.Indent);
        Assert.True(session.Undo());
        Assert.Equal(WorkbookPivotReportForm.Tabular, Assert.Single(ExcelSdk.GetPivotTables(session, report.Id)).Definition.ReportLayout!.Form);
        Assert.Equal(style, ExcelSdk.GetDocument(session).Sheets[1].Cells[A("D6")].Style);
        Assert.True(session.Redo());
        Assert.Equal("D21", Assert.Single(ExcelSdk.GetPivotTables(session, report.Id)).Output.End.ToString());
    }

    [Fact]
    public async Task SubtotalsDrillToPrefixGroupsAndSurviveCollapseAndRefresh()
    {
        var (book, source, report, definition) = Fixture();
        var layout = WorkbookPivotReportLayout.Uniform(WorkbookPivotReportForm.Compact, definition.RowFields, subtotals: WorkbookPivotSubtotalPosition.Top);
        definition = definition with { ReportLayout = layout, Measures = [new(3, WorkbookPivotAggregate.Average)] };
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetPivot(session, report.Id, definition);
        var branch = Assert.Single(ExcelSdk.GetPivotBranches(session, report.Id, definition.Id), item => item.Address == A("A6"));
        Assert.Equal(0, branch.Member.Field);
        Assert.True(branch.IsExpanded);
        var subtotal = ExcelSdk.DrillDownPivot(session, report.Id, definition.Id, A("D6"));
        Assert.Equal(new[] { 1, 3, 5, 7, 10 }, subtotal.Records.Select(row => row.Row));
        Assert.Equal(14, Value(session, report.Id, "D6").Number);
        Assert.True(ExcelSdk.SetPivotMemberDetails(session, report.Id, definition.Id, 0, FormulaValue.String("North"), false).Changed);
        var folded = Assert.Single(ExcelSdk.GetPivotTables(session, report.Id));
        Assert.Equal(A("D16"), folded.Output.End);
        Assert.Equal(14, Value(session, report.Id, "D6").Number);
        Assert.False(Assert.Single(ExcelSdk.GetPivotBranches(session, report.Id, definition.Id), item => item.Address == A("A6")).IsExpanded);

        var additional = new Dictionary<CellAddress, Cell?>
        {
            [A("A12")] = new("North"), [A("B12")] = new("Hill"), [A("C12")] = new("Popup"),
            [A("D12")] = new("20"), [A("E12")] = new("Q2"), [A("F12")] = new("Red")
        };
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "test.pivot",
            [new SetCells(source.Id, additional.ToImmutableDictionary())]));
        Assert.True(ExcelSdk.RefreshPivot(session, report.Id, definition.Id).Changed);
        var refreshed = Assert.Single(ExcelSdk.GetPivotTables(session, report.Id));
        Assert.Equal(A("D16"), refreshed.Output.End);
        Assert.Equal(15, Value(session, report.Id, "D6").Number);
        Assert.Equal(new[] { 1, 3, 5, 7, 10, 11 },
            ExcelSdk.DrillDownPivot(session, report.Id, definition.Id, A("D6")).Records.Select(row => row.Row));

        var fields = PivotFieldLayout.From(refreshed.Definition) with { Rows = [1, 2, 0] };
        var changed = fields.ApplyTo(refreshed.Definition, refreshed.Cache);
        Assert.DoesNotContain(changed.ReportLayout!.RowFields, field => field.Field == 0 && field.Subtotal != WorkbookPivotSubtotalPosition.None);
        Assert.Empty(changed.CollapsedMembers);
    }

    [Fact]
    public async Task MultipleMeasuresAndGrandTotalTogglesKeepWeightedSubtotals()
    {
        var (book, _, report, definition) = Fixture();
        var compact = WorkbookPivotReportLayout.Uniform(WorkbookPivotReportForm.Compact, definition.RowFields,
            subtotals: WorkbookPivotSubtotalPosition.Top);
        definition = definition with
        {
            ReportLayout = compact, RowTotals = false, ColumnTotals = false,
            Measures = [new(3, WorkbookPivotAggregate.Sum), new(3, WorkbookPivotAggregate.Average)]
        };
        await using var session = ExcelSdk.FromDocument(book);
        var projected = ExcelSdk.PreviewPivot(session, report.Id, definition);
        Assert.Equal(new CellRange(A("A2"), A("E21")), projected.Range);
        Assert.Equal(37, projected.ValueAt(A("B7")).Number);
        Assert.Equal(37d / 3, projected.ValueAt(A("C7")).Number);
        Assert.Equal(33, projected.ValueAt(A("D7")).Number);
        Assert.Equal(16.5d, projected.ValueAt(A("E7")).Number);
        ExcelSdk.SetPivot(session, report.Id, definition);
        var contributing = ExcelSdk.DrillDownPivot(session, report.Id, definition.Id, A("C7"));
        Assert.Equal(new[] { 1, 5, 10 }, contributing.Records.Select(row => row.Row));

        ExcelSdk.SetPivot(session, report.Id, definition with { RowTotals = true, ColumnTotals = true });
        var completed = Assert.Single(ExcelSdk.GetPivotTables(session, report.Id));
        Assert.Equal(new CellRange(A("A2"), A("G22")), completed.Output);
        Assert.Equal(145, Value(session, report.Id, "F22").Number);
        Assert.Equal(14.5d, Value(session, report.Id, "G22").Number);
        Assert.Equal(14d, Value(session, report.Id, "G7").Number);

        using var bytes = new MemoryStream();
        await session.SaveCopyAsync(bytes, Format.Xlsx);
        bytes.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("Totals.xlsx"));
        Assert.Equal(WorkbookPivotReportForm.Compact, Assert.Single(ExcelSdk.GetPivotTables(reopened, report.Id)).Definition.ReportLayout!.Form);
        Assert.Equal(14.5d, Value(reopened, report.Id, "G22").Number);
    }

    private static (WorkbookDocument Book, Worksheet Source, Worksheet Report, WorkbookPivotDefinition Definition) Fixture()
    {
        var contents = new string[,]
        {
            { "Region", "City", "Route", "Amount", "Quarter", "Team" },
            { "North", "Hill", "Store", "20", "Q1", "Red" },
            { "South", "Hill", "Store", "10", "Q1", "Green" },
            { "North", "Park", "Web", "30", "Q2", "Red" },
            { "South", "Hill", "Web", "40", "Q2", "Green" },
            { "North", "Hill", "Web", "12", "Q1", "Red" },
            { "South", "Park", "Store", "15", "Q2", "Green" },
            { "North", "Hill", "Store", "3", "Q2", "Red" },
            { "South", "", "App", "8", "Q1", "Green" },
            { "South", "Park", "", "2", "Q2", "Green" },
            { "North", "Park", "Web", "5", "Q1", "Red" }
        };
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        for (int row = 0; row < contents.GetLength(0); row++)
            for (int column = 0; column < contents.GetLength(1); column++)
                if (contents[row, column].Length > 0) cells.Add(new(row, column), new(contents[row, column]));
        var source = Worksheet.Create("Sales") with { Cells = cells.ToImmutable() };
        var report = Worksheet.Create("Report");
        var definition = new WorkbookPivotDefinition(Guid.NewGuid(), "RouteSales", new(source.Id, new(A("A1"), A("F12"))),
            A("A2"), [0, 1, 2], [4], [new(3, WorkbookPivotAggregate.Sum, "Revenue")])
        {
            Filters = [new(5, FormulaValue.Blank) { AllMembers = true }]
        };
        return (new(Guid.NewGuid(), [source, report]), source, report, definition);
    }

    private static CellAddress A(string name) => CellAddress.TryParse(name, out var address) ? address : throw new ArgumentException(name);

    private static FormulaValue Value(WorksSession session, Guid sheet, string name) =>
        new WorkbookCalculation(ExcelSdk.GetDocument(session)).Value(sheet, A(name));

    private static void Write(WorksSession session, Guid sheet, string name, Cell? value) =>
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "test.pivot",
            [new SetCells(sheet, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(A(name), value))]));
}
