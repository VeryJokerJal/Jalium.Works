using System.Collections.Immutable;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Display = Jalium.Works.Engine.WorkbookPivotValueDisplay;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetPivotValueDisplayTests
{
    [Theory]
    [InlineData(Display.Normal, null, 20d)]
    [InlineData(Display.PercentOfGrandTotal, null, 20d / 120)]
    [InlineData(Display.PercentOfRowTotal, null, 20d / 25)]
    [InlineData(Display.PercentOfColumnTotal, null, 20d / 90)]
    [InlineData(Display.PercentOfParentRowTotal, null, 20d / 30)]
    [InlineData(Display.PercentOfParentColumnTotal, null, 20d / 25)]
    [InlineData(Display.PercentOfParentTotal, 0, 20d / 60)]
    [InlineData(Display.PercentOfParentTotal, 1, 20d / 30)]
    [InlineData(Display.PercentOfParentTotal, 2, 1d)]
    [InlineData(Display.PercentOfParentTotal, 3, 20d / 25)]
    [InlineData(Display.PercentOfParentTotal, 4, 1d)]
    public async Task CalculationsUseTheSelectedAxisEvenWithHiddenGrandTotals(Display display, int? baseField, double expected)
    {
        var (book, report, definition) = Fixture();
        await using var session = ExcelSdk.FromDocument(book);
        foreach (bool totals in new[] { true, false })
        {
            var layout = PivotFieldLayout.From(definition).ShowValuesAs(0, display, baseField);
            var draft = definition with { Measures = layout.Values, RowTotals = totals, ColumnTotals = totals };
            var preview = ExcelSdk.PreviewPivot(session, report.Id, draft);
            Assert.Equal(FormulaValueKind.Number, preview.ValueAt(A("D4")).Kind);
            Assert.Equal(expected, preview.ValueAt(A("D4")).Number, 13);
            if (display == Display.PercentOfParentTotal && baseField == 2)
                Assert.Equal(FormulaValue.Blank, preview.ValueAt(A("D6")));
        }
    }

    [Fact]
    public async Task ParentValueFieldsDistinguishMissingNumeratorsAndUnusableDenominators()
    {
        var (book, report, definition) = Fixture();
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetPivot(session, report.Id, definition);
        ExcelSdk.SetPivotValueDisplay(session, report.Id, definition.Id, 0, Display.PercentOfParentRowTotal);
        var pivot = ExcelSdk.GetPivotTables(session, report.Id).Single();
        var preview = ExcelSdk.PreviewPivot(session, report.Id, pivot.Definition);
        Assert.Equal(FormulaValue.Numeric(0), preview.ValueAt(A("E5")));
        Assert.Equal(FormulaValue.Blank, preview.ValueAt(A("F4")));
        Assert.Equal(FormulaValue.Blank, preview.ValueAt(A("D16")));
        Assert.Equal(FormulaValue.Numeric(0), preview.ValueAt(A("D20")));
        Assert.Equal(FormulaValue.Numeric(1), preview.ValueAt(A("G21")));
        Assert.Equal(new[] { 1 }, ExcelSdk.DrillDownPivot(session, report.Id, definition.Id, A("D4")).Records.Select(item => item.Row));

        ExcelSdk.SetPivotValueDisplay(session, report.Id, definition.Id, 0, Display.PercentOfRowTotal);
        Assert.Equal(FormulaValue.Error("#DIV/0!"), Value(session, report.Id, "D19"));
        ExcelSdk.SetPivotValueDisplay(session, report.Id, definition.Id, 0, Display.PercentOfParentRowTotal);
        var originalCache = ExcelSdk.GetPivotTables(session, report.Id).Single().Cache;
        ExcelSdk.SetPivotMemberDetails(session, report.Id, definition.Id, 0, FormulaValue.String("North"), expanded: false);
        Assert.Equal(60d / 90, Value(session, report.Id, "D4").Number, 13);
        Write(session, book.Sheets[0].Id, "F2", new Cell("50"));
        Assert.Same(originalCache, ExcelSdk.GetPivotTables(session, report.Id).Single().Cache);
        ExcelSdk.RefreshPivot(session, report.Id, definition.Id);
        Assert.Equal(90d / 120, Value(session, report.Id, "D4").Number, 13);
        Assert.True(session.Undo());
        Assert.Equal(60d / 90, Value(session, report.Id, "D4").Number, 13);
    }

    [Fact]
    public async Task DuplicateValuesRetainIndependentCalculationFormattingAndNativeMetadata()
    {
        var (book, report, definition) = Fixture();
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetPivot(session, report.Id, definition);
        var cache = ExcelSdk.GetPivotTables(session, report.Id).Single().Cache;
        var layout = PivotFieldLayout.From(definition).DuplicateValue(cache, 0)
            .ShowValuesAs(1, Display.PercentOfParentTotal, 1);
        layout = layout with { Values = layout.Values.SetItem(1, layout.Values[1] with { NumberFormatCode = "0.000%" }) };
        Assert.True(ExcelSdk.SetPivotFieldLayout(session, report.Id, definition.Id, layout).Changed);
        Assert.Equal(20d, Value(session, report.Id, "D5").Number);
        Assert.Equal(20d / 30, Value(session, report.Id, "E5").Number, 13);
        var worksheet = ExcelSdk.GetDocument(session).Sheets[1];
        Assert.Null(worksheet.Cells[A("D5")].Style?.NumberFormatCode);
        Assert.Equal("0.000%", worksheet.Cells[A("E5")].Style?.NumberFormatCode);

        long revision = session.GetSnapshot().Revision;
        Assert.Throws<WorksheetPivotException>(() => ExcelSdk.SetPivotValueDisplay(session, report.Id, definition.Id, 1,
            Display.PercentOfParentTotal, baseField: 5));
        Assert.Equal(revision, session.GetSnapshot().Revision);
        var move = new PivotFieldMove(new(PivotFieldArea.Row, 1), new(PivotFieldArea.Column, 0));
        Assert.Equal(1, layout.Move(cache, move, out _).Values[1].BaseField);
        Assert.Equal(Display.Normal, layout.Move(cache, new(move.From, new(PivotFieldArea.Source, 0)), out _).Values[1].ValueDisplay);

        foreach (var format in new[] { Format.Xlsx, Format.Works })
        {
            using var bytes = new MemoryStream();
            await session.SaveCopyAsync(bytes, format);
            if (format == Format.Xlsx)
            {
                using var native = SpreadsheetDocument.Open(new MemoryStream(bytes.ToArray()), false);
                Assert.Empty(new OpenXmlValidator(DocumentFormat.OpenXml.FileFormatVersions.Microsoft365).Validate(native));
            }
            bytes.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("Values" + DocumentStore.Extension(format)));
            var opened = Assert.Single(ExcelSdk.GetPivotTables(reopened, report.Id));
            Assert.Equal(layout.Values.ToArray(), opened.Definition.Measures.ToArray());
            Assert.Equal(20d / 30, Value(reopened, report.Id, "E5").Number, 13);
        }
    }

    [Fact]
    public async Task PercentagesPreserveTheExistingHeaderGeometryOfLegacyReports()
    {
        var (book, report, definition) = Fixture();
        definition = definition with { ReportLayout = null };
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetPivot(session, report.Id, definition);
        var before = ExcelSdk.GetPivotTables(session, report.Id).Single();
        ExcelSdk.SetPivotValueDisplay(session, report.Id, definition.Id, 0, Display.PercentOfParentRowTotal);
        Assert.Equal(before.Output, ExcelSdk.GetPivotTables(session, report.Id).Single().Output);

        using var bytes = new MemoryStream();
        await session.SaveCopyAsync(bytes, Format.Xlsx);
        bytes.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("Legacy.xlsx"));
        var restored = Assert.Single(ExcelSdk.GetPivotTables(reopened, report.Id));
        Assert.Null(restored.Definition.ReportLayout);
        Assert.Equal(before.Output, restored.Output);
        Assert.Equal(20d / 30, Value(reopened, report.Id, "D3").Number, 13);
    }

    [Fact]
    public async Task PercentagesOfAveragesUseRecordWeightsAndPreservePerCellDecoration()
    {
        var (book, report, definition) = Fixture();
        definition = definition with { Measures = [new(5, WorkbookPivotAggregate.Average)] };
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetPivot(session, report.Id, definition);
        var sheet = ExcelSdk.GetDocument(session).Sheets[1];
        Write(session, report.Id, "D4", sheet.Cells[A("D4")] with { Style = new(Bold: true, NumberFormat: CellNumberFormat.Currency) });
        ExcelSdk.SetPivotValueDisplay(session, report.Id, definition.Id, 0, Display.PercentOfParentRowTotal);
        Assert.Equal(20d / 15, Value(session, report.Id, "D4").Number, 13);
        Assert.Equal(new CellStyle(Bold: true, NumberFormat: CellNumberFormat.Percent), ExcelSdk.GetDocument(session).Sheets[1].Cells[A("D4")].Style);
        ExcelSdk.SetPivotValueDisplay(session, report.Id, definition.Id, 0, Display.Normal);
        Assert.Equal(new CellStyle(Bold: true), ExcelSdk.GetDocument(session).Sheets[1].Cells[A("D4")].Style);
        Assert.True(session.Undo());
        Assert.Equal(20d / 15, Value(session, report.Id, "D4").Number, 13);
    }

    private static (WorkbookDocument Workbook, Worksheet Report, WorkbookPivotDefinition Definition) Fixture()
    {
        string[] records =
        [
            "Region City Route Year Quarter Amount Team",
            "North Hill Store 2025 Q1 20 Red", "North Hill Web 2025 Q1 10 Red", "North Hill Store 2025 Q2 5 Blue",
            "North Park Store 2025 Q1 30 Red", "North Park App 2026 Q2 15 Blue",
            "South Hill Store 2025 Q1 30 Red", "South Park App 2026 Q2 10 Blue",
            "Zero Yard Store 2025 Q1 20 Red", "Zero Yard Web 2025 Q1 -20 Red", "Zero Yard App 2026 Q2 0 Blue"
        ];
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        for (int row = 0; row < records.Length; row++)
        {
            var fields = records[row].Split(' ');
            for (int column = 0; column < fields.Length; column++) cells.Add(new(row, column), new(fields[column]));
        }
        var source = Worksheet.Create("Sales") with { Cells = cells.ToImmutable() };
        var report = Worksheet.Create("Report");
        var definition = new WorkbookPivotDefinition(Guid.NewGuid(), "SalesByRoute", new(source.Id, new(A("A1"), A("G11"))),
            A("A1"), [0, 1, 2], [3, 4], [new(5, WorkbookPivotAggregate.Sum, "Revenue")])
        {
            ReportLayout = WorkbookPivotReportLayout.Uniform(WorkbookPivotReportForm.Tabular, [0, 1, 2], true,
                WorkbookPivotSubtotalPosition.Bottom)
        };
        return (new(Guid.NewGuid(), [source, report]), report, definition);
    }

    private static FormulaValue Value(WorksSession session, Guid sheet, string name) =>
        new WorkbookCalculation(ExcelSdk.GetDocument(session)).Value(sheet, A(name));

    private static CellAddress A(string name) => CellAddress.TryParse(name, out var address) ? address : throw new ArgumentException(name);

    private static void Write(WorksSession session, Guid sheet, string name, Cell cell) =>
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "test.pivot",
            [new SetCells(sheet, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(A(name), cell))]));
}
