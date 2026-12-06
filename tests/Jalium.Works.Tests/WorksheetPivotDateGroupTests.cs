using System.Collections.Immutable;
using System.Globalization;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;
using Unit = Jalium.Works.Engine.WorkbookPivotDateUnit;

namespace Jalium.Works.Tests;

public sealed class WorksheetPivotDateGroupTests
{
    [Theory]
    [InlineData(WorkbookDateSystem.Excel1900)]
    [InlineData(WorkbookDateSystem.Excel1904)]
    public async Task CalendarGroupsRoundTripWithLeapDayAndPhysicalDrilldown(WorkbookDateSystem dateSystem)
    {
        var (book, source, report, definition) = Fixture(dateSystem);
        await using var session = ExcelSdk.FromDocument(book);
        Assert.True(ExcelSdk.SetPivot(session, report.Id, definition).Changed);
        var group = new WorkbookPivotDateGrouping([Unit.Years, Unit.Quarters, Unit.Months, Unit.Days]);
        Assert.True(ExcelSdk.SetPivotDateGrouping(session, report.Id, definition.Id, 0, group).Changed);
        Assert.False(ExcelSdk.SetPivotDateGrouping(session, report.Id, definition.Id, 0, group).Changed);
        var pivot = ExcelSdk.GetPivotTables(session, report.Id).Single();
        Assert.Equal(new[] { "Date", "Ship date", "Amount" }, pivot.Cache.Fields.ToArray());
        Assert.Equal(dateSystem, pivot.Cache.DateSystem);
        Assert.Equal(new[] { 0, 1 }, pivot.Cache.DateFields.ToArray());
        var layoutCache = ExcelSdk.GetPivotFieldCache(session, report.Id, definition.Id);
        Assert.Equal(new[] { "年(Date)", "季度(Date)", "月(Date)", "天(Date)" },
            pivot.Definition.RowFields.Select(field => layoutCache.Fields[field]).ToArray());
        var projection = ExcelSdk.PreviewPivot(session, report.Id, pivot.Definition);
        Assert.Equal("<2024-01-05", projection.Rows[1][0].Text);
        Assert.Equal(5, projection.Rows[1][4].Number);
        Assert.Equal("2024年", projection.Rows[2][0].Text);
        Assert.Equal("2月29日", projection.Rows[3][3].Text);
        Assert.Equal(70, projection.Rows[3][4].Number);
        Assert.Equal(245, projection.Rows[^1][4].Number);
        var details = ExcelSdk.DrillDownPivot(session, report.Id, definition.Id, A("E5"));
        Assert.Equal(pivot.Cache.Fields, details.Fields);
        Assert.Equal(new[] { 2, 5 }, details.Records.Select(row => row.Row).ToArray());
        Assert.Equal(dateSystem == WorkbookDateSystem.Excel1900 ? 45351d : 43889d, details.Records[0].Values[0].Number);
        Assert.Same(source, ExcelSdk.GetDocument(session).Sheets[0]);

        foreach (var format in new[] { Format.Xlsx, Format.Works })
        {
            using var file = new MemoryStream();
            await session.SaveCopyAsync(file, format);
            if (format == Format.Xlsx)
            {
                using var package = SpreadsheetDocument.Open(new MemoryStream(file.ToArray()), false);
                Assert.Empty(new OpenXmlValidator(DocumentFormat.OpenXml.FileFormatVersions.Microsoft365).Validate(package));
            }
            file.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(file, new WorksOpenOptions("Grouped" + DocumentStore.Extension(format)));
            var saved = Assert.Single(ExcelSdk.GetPivotTables(reopened, report.Id));
            Assert.Equal(projection.Range, saved.Output);
            Assert.Equal(pivot.Definition.DateGroups.Select(group => group.Unit), saved.Definition.DateGroups.Select(group => group.Unit));
            Assert.Equal(projection.Rows.SelectMany(row => row), ExcelSdk.PreviewPivot(reopened, report.Id, saved.Definition).Rows.SelectMany(row => row));
            Assert.Equal(3, saved.Cache.Fields.Length);
            Assert.True(ExcelSdk.SetPivotDateGrouping(reopened, report.Id, definition.Id, 0, null).Changed);
            var ungrouped = Assert.Single(ExcelSdk.GetPivotTables(reopened, report.Id));
            Assert.Empty(ungrouped.Definition.DateGroups);
            Assert.Equal(new[] { 0 }, ungrouped.Definition.RowFields.ToArray());
            Assert.Contains(ExcelSdk.GetDocument(reopened).Sheets[1].Cells.Values, cell => cell.Style?.NumberFormat == CellNumberFormat.Date);
        }
    }

    [Fact]
    public async Task FixedDayIntervalsKeepDatesOutsideBoundsAndIncludeEndMidnight()
    {
        var (book, _, report, definition) = Fixture();
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetPivot(session, report.Id, definition);
        var choice = new WorkbookPivotDateGrouping([Unit.Days])
        {
            Start = new(2024, 2, 26), End = new(2024, 12, 31), DayInterval = 7
        };
        ExcelSdk.SetPivotDateGrouping(session, report.Id, definition.Id, 0, choice);
        var pivot = ExcelSdk.GetPivotTables(session, report.Id).Single();
        var preview = ExcelSdk.PreviewPivot(session, report.Id, pivot.Definition);
        var rows = preview.Rows.Skip(1).ToDictionary(row => row[0].Text!, row => row[1].Number);
        Assert.Equal(15, rows["<2024-02-26"]);
        Assert.Equal(70, rows["2024-02-26 - 2024-03-03"]);
        Assert.Equal(60, rows["2024-12-30 - 2024-12-31"]);
        Assert.Equal(100, rows[">2024-12-31"]);
        Assert.Equal(245, rows["Grand Total"]);
        Assert.Throws<WorksheetPivotException>(() => ExcelSdk.SetPivotDateGrouping(session, report.Id, definition.Id, 0,
            choice with { Units = [Unit.Months, Unit.Days] }));
        Assert.Throws<WorksheetPivotException>(() => ExcelSdk.SetPivotDateGrouping(session, report.Id, definition.Id, 0,
            choice with { Start = new(2025, 1, 1) }));
        Assert.Same(pivot, ExcelSdk.GetPivotTables(session, report.Id).Single());
    }

    [Fact]
    public async Task RegroupingKeepsOtherCalendarFieldsFiltersAndPercentageBases()
    {
        var (book, _, report, definition) = Fixture();
        await using var session = ExcelSdk.FromDocument(book);
        var initial = definition with { ColumnFields = [1] };
        ExcelSdk.SetPivot(session, report.Id, initial);
        ExcelSdk.SetPivotDateGrouping(session, report.Id, definition.Id, 0, new([Unit.Years, Unit.Months]));
        ExcelSdk.SetPivotDateGrouping(session, report.Id, definition.Id, 1, new([Unit.Years]));
        var old = ExcelSdk.GetPivotTables(session, report.Id).Single();
        var layout = PivotFieldLayout.From(old.Definition).Move(ExcelSdk.GetPivotFieldCache(session, report.Id, definition.Id),
            new(new(PivotFieldArea.Row, 1), new(PivotFieldArea.Filter, 0)), out _);
        layout = layout with { Filters = [layout.Filters[0] with { AllMembers = false, Member = FormulaValue.String("2月") }] };
        ExcelSdk.SetPivotFieldLayout(session, report.Id, definition.Id, layout);
        ExcelSdk.SetPivotValueDisplay(session, report.Id, definition.Id, 0, WorkbookPivotValueDisplay.PercentOfParentTotal,
            baseField: layout.Columns[0]);
        ExcelSdk.SetPivotDateGrouping(session, report.Id, definition.Id, 0, new([Unit.Years, Unit.Quarters, Unit.Months]));
        var current = ExcelSdk.GetPivotTables(session, report.Id).Single();
        var fieldCache = ExcelSdk.GetPivotFieldCache(session, report.Id, definition.Id);
        Assert.Equal(new[] { "年(Date)", "季度(Date)" }, current.Definition.RowFields.Select(field => fieldCache.Fields[field]).ToArray());
        Assert.Equal("年(Ship date)", fieldCache.Fields[current.Definition.ColumnFields[0]]);
        Assert.Equal("月(Date)", fieldCache.Fields[current.Definition.Filters[0].Field]);
        Assert.Equal("2月", current.Definition.Filters[0].Member.Text);
        Assert.Equal(current.Definition.ColumnFields[0], current.Definition.Measures[0].BaseField);
        ExcelSdk.SetPivotDateGrouping(session, report.Id, definition.Id, 0, null);
        var removed = ExcelSdk.GetPivotTables(session, report.Id).Single().Definition;
        Assert.Equal(new[] { 0 }, removed.RowFields.ToArray());
        Assert.Equal(1, removed.DateGroups.Single().SourceField);
        Assert.Empty(removed.Filters);
        Assert.Equal(removed.ColumnFields[0], removed.Measures[0].BaseField);
    }

    [Fact]
    public async Task RefreshRecomputesAutoYearsAndRetainsCollapsedParentsUntilDataChanges()
    {
        var (book, source, report, definition) = Fixture();
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetPivot(session, report.Id, definition);
        ExcelSdk.SetPivotDateGrouping(session, report.Id, definition.Id, 0, new([Unit.Years, Unit.Months]));
        var pivot = ExcelSdk.GetPivotTables(session, report.Id).Single();
        ExcelSdk.SetPivotMemberDetails(session, report.Id, definition.Id, pivot.Definition.RowFields[0], FormulaValue.String("2024年"), false);
        long before = session.GetSnapshot().Revision;
        Write(session, source.Id, "A2", DateCell(new(2026, 5, 1), book.DateSystem));
        Assert.True(ExcelSdk.RefreshPivot(session, report.Id, definition.Id).Changed);
        var refreshed = ExcelSdk.GetPivotTables(session, report.Id).Single();
        Assert.Single(refreshed.Definition.CollapsedMembers);
        Assert.Contains("2026年", refreshed.Definition.DateGroups.Single(g => g.Unit == Unit.Years).SavedMembers!.Labels);
        var fields = ExcelSdk.GetPivotFieldCache(session, report.Id, definition.Id);
        Assert.DoesNotContain(FormulaValue.String("2025年"), WorkbookPivots.MembersFor(fields, refreshed.Definition.RowFields[0]));
        Assert.Throws<WorksSdkException>(() => ExcelSdk.SetPivotDateGrouping(session, report.Id, definition.Id, 0, null, before));
        Write(session, source.Id, "A2", new("unknown"));
        long invalid = session.GetSnapshot().Revision;
        Assert.Throws<WorksSdkException>(() => ExcelSdk.RefreshPivot(session, report.Id, definition.Id));
        Assert.Equal(invalid, session.GetSnapshot().Revision);
        Assert.Same(refreshed, ExcelSdk.GetPivotTables(session, report.Id).Single());
    }

    private static (WorkbookDocument Book, Worksheet Source, Worksheet Report, WorkbookPivotDefinition Definition)
        Fixture(WorkbookDateSystem system = WorkbookDateSystem.Excel1900)
    {
        var rows = new (DateTime? Day, int Amount)[]
        {
            (new(2025, 1, 5), 20), (new(2024, 2, 29), 30), (new(2024, 1, 5), 10), (null, 5),
            (new(2024, 2, 29), 40), (new(2024, 12, 31), 60), (new(2024, 12, 31, 12, 0, 0), 80)
        };
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        cells[A("A1")] = new("Date");
        cells[A("B1")] = new("Ship date");
        cells[A("C1")] = new("Amount");
        for (int index = 0; index < rows.Length; index++)
        {
            int row = index + 1;
            if (rows[index].Day is { } date) cells[new(row, 0)] = DateCell(date, system);
            cells[new(row, 1)] = DateCell(new DateTime(2024, 11, 2).AddMonths(index), system);
            cells[new(row, 2)] = new(rows[index].Amount.ToString(CultureInfo.InvariantCulture));
        }
        var source = Worksheet.Create("Dates") with { Cells = cells.ToImmutable() };
        var report = Worksheet.Create("Report");
        return (new WorkbookDocument(Guid.NewGuid(), [source, report]) { DateSystem = system }, source, report,
            new(Guid.NewGuid(), "DateSummary", new(source.Id, new(A("A1"), A("C8"))), A("A2"), [0], [],
                [new(2, WorkbookPivotAggregate.Sum, "Amount total")]));
    }

    private static Cell DateCell(DateTime value, WorkbookDateSystem system)
    {
        Assert.True(WorkbookCalendar.TryGetSerial(DateOnly.FromDateTime(value), TimeOnly.FromDateTime(value), system, out double serial));
        return new(serial.ToString("R", CultureInfo.InvariantCulture), Style: new(NumberFormat: CellNumberFormat.DateTime));
    }

    private static CellAddress A(string name) => CellAddress.TryParse(name, out var address) ? address : throw new ArgumentException(name);

    private static void Write(WorksSession session, Guid sheet, string name, Cell? value) =>
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "test.pivot.date",
            [new SetCells(sheet, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(A(name), value))]));
}
