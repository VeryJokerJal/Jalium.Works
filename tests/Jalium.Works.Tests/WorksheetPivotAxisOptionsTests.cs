using System.Collections.Immutable;
using System.Globalization;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;
using Op = Jalium.Works.Engine.WorkbookPivotFilterOperator;

namespace Jalium.Works.Tests;

public sealed class WorksheetPivotAxisOptionsTests
{
    [Fact]
    public async Task SequentialValueFiltersPreserveOppositeAxisItemsAndUseVisibleRecordsForDetails()
    {
        var (workbook, source, report, definition) = Fixture();
        definition = definition with { RowFields = [0, 1], ColumnFields = [2] };
        await using var session = ExcelSdk.FromDocument(workbook);
        ExcelSdk.SetPivot(session, report.Id, definition);
        var region = new WorkbookPivotValueFilter(0, "Revenue", Op.Less, 56);
        var channel = new WorkbookPivotValueFilter(2, "Revenue", Op.BottomCount, 1);
        var options = new WorkbookPivotAxisOptions { ValueFilters = [channel, region] };
        ExcelSdk.SetPivotAxisOptions(session, report.Id, definition.Id, options);
        var pivot = ExcelSdk.GetPivotTables(session, report.Id).Single();
        var preview = ExcelSdk.PreviewPivot(session, report.Id, pivot.Definition);
        Assert.Equal(152, preview.Rows[^1][^1].Number);
        Assert.Contains(preview.Rows, row => row[0].Text == "Central" && row[1].Text == "Shared" && row[^1] == FormulaValue.Blank);
        Assert.DoesNotContain(preview.Rows, row => row[0].Text == "West");
        Assert.All(ExcelSdk.DrillDownPivot(session, report.Id, definition.Id, preview.Range.End).Records,
            record => Assert.Equal("Web", record.Values[2].Text));

        ExcelSdk.SetPivotAxisOptions(session, report.Id, definition.Id, options with { ValueFilters = [region, channel] });
        pivot = ExcelSdk.GetPivotTables(session, report.Id).Single();
        preview = ExcelSdk.PreviewPivot(session, report.Id, pivot.Definition);
        Assert.Equal(5, preview.Rows[^1][^1].Number);
        var details = ExcelSdk.DrillDownPivot(session, report.Id, definition.Id, preview.Range.End);
        var record = Assert.Single(details.Records);
        Assert.Equal("East", record.Values[0].Text);
        Assert.Equal("Birch", record.Values[1].Text);
        Assert.Same(source, ExcelSdk.GetDocument(session).Sheets[0]);
    }

    [Fact]
    public async Task ZeroValueFilterCanSelectAnItemWithNoRecordsInTheOppositeGroup()
    {
        var (book, source, report, definition) = Fixture();
        await using var session = ExcelSdk.FromDocument(book);
        Write(session, source.Id, "C12", new("Store"));
        ExcelSdk.SetPivot(session, report.Id, definition with { ColumnFields = [2] });
        ExcelSdk.SetPivotAxisOptions(session, report.Id, definition.Id, new()
        {
            ValueFilters = [new(2, "Revenue", Op.BottomCount, 1), new(0, "Revenue", Op.Equal, 0)]
        });
        var pivot = ExcelSdk.GetPivotTables(session, report.Id).Single();
        var preview = ExcelSdk.PreviewPivot(session, report.Id, pivot.Definition);
        Assert.Equal("East", preview.Rows[^2][0].Text);
        Assert.Equal(FormulaValue.Blank, preview.Rows[^2][1]);
        Assert.Equal(FormulaValue.Blank, preview.Rows[^1][^1]);
        Assert.Empty(ExcelSdk.DrillDownPivot(session, report.Id, definition.Id, preview.Range.End).Records);
    }

    [Theory]
    [InlineData(Op.TopPercent, -252, 4)]
    [InlineData(Op.BottomPercent, -239, 2)]
    public async Task RankPercentUsesTheDirectionOfANegativeTotal(Op direction, double result, int groups)
    {
        var (book, source, report, definition) = Fixture();
        source = source with
        {
            Cells = source.Cells.ToImmutableDictionary(item => item.Key, item => item.Key is { Row: > 0, Column: 3 }
                ? item.Value with { Input = "-" + item.Value.Input } : item.Value)
        };
        book = book with { Sheets = book.Sheets.SetItem(0, source) };
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetPivot(session, report.Id, definition);
        ExcelSdk.SetPivotAxisOptions(session, report.Id, definition.Id, new()
        {
            ValueFilters = [new(0, "Revenue", direction, 35)]
        });
        var pivot = ExcelSdk.GetPivotTables(session, report.Id).Single();
        var preview = ExcelSdk.PreviewPivot(session, report.Id, pivot.Definition);
        Assert.Equal(result, preview.Rows[^1][^1].Number);
        Assert.Equal(groups + 2, preview.Rows.Length);
    }

    [Fact]
    public async Task TopItemsUseTheirParentAndKeepAllItemsTiedAtTheCutoff()
    {
        var (workbook, _, report, definition) = Fixture();
        definition = definition with { RowFields = [0, 1] };
        await using var session = ExcelSdk.FromDocument(workbook);
        ExcelSdk.SetPivot(session, report.Id, definition);
        var options = new WorkbookPivotAxisOptions
        {
            Sorts = [new(0, WorkbookPivotSortDirection.Ascending)],
            ValueFilters = [new(1, "Revenue", Op.TopCount, 1)],
            LabelFilters = [new(1, Op.NotContains, "Z")]
        };
        ExcelSdk.SetPivotAxisOptions(session, report.Id, definition.Id, options);
        var pivot = ExcelSdk.GetPivotTables(session, report.Id).Single();
        var preview = ExcelSdk.PreviewPivot(session, report.Id, pivot.Definition);
        Assert.Equal(300, preview.Rows[^1][^1].Number);
        Assert.Equal(new[] { "Shared", "Shared", "Shared", "Maple", "Aster", "Maple" },
            preview.Rows.Skip(1).SkipLast(1).Select(row => row[1].Text).ToArray());

        var ordered = pivot.Definition with
        {
            RowFields = [0],
            AxisOptions = options with { LabelFilters = [], ValueFilters = [new(0, "Revenue", Op.TopCount, 3)] }
        };
        var before = ExcelSdk.PreviewPivot(session, report.Id, ordered);
        Assert.Equal(321, before.Rows[^1][^1].Number);
        Write(session, workbook.Sheets[0].Id, "D7", new("50"));
        ExcelSdk.SetPivot(session, report.Id, ordered);
        ExcelSdk.RefreshPivot(session, report.Id, definition.Id);
        preview = ExcelSdk.PreviewPivot(session, report.Id, ExcelSdk.GetPivotTables(session, report.Id).Single().Definition);
        Assert.Equal(new[] { "North", "Northeast", "South", "West" }, preview.Rows.Skip(1).SkipLast(1).Select(row => row[0].Text).ToArray());
        Assert.Equal(383, preview.Rows[^1][^1].Number);
    }

    [Fact]
    public async Task SortingByAnOppositeAxisItemUsesRawMeasureAndSurvivesReorderedValues()
    {
        var (book, _, report, definition) = Fixture();
        definition = definition with { ColumnFields = [2], Measures = [definition.Measures[0], new(4, WorkbookPivotAggregate.Sum, "Costs")] };
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetPivot(session, report.Id, definition);
        ExcelSdk.SetPivotValueDisplay(session, report.Id, definition.Id, 0, WorkbookPivotValueDisplay.PercentOfRowTotal);
        var sort = new WorkbookPivotSort(0, WorkbookPivotSortDirection.Descending) { Measure = "Revenue", OppositeAxisPath = [Text("Store")] };
        ExcelSdk.SetPivotAxisOptions(session, report.Id, definition.Id, new() { Sorts = [sort] });
        string[] expected = ["North", "South", "Central", "Northeast", "East", "West"];
        var pivot = ExcelSdk.GetPivotTables(session, report.Id).Single();
        var layout = PivotFieldLayout.From(pivot.Definition);
        Assert.Equal(expected, RowNames(session, report.Id, pivot.Definition));

        ExcelSdk.SetPivotFieldLayout(session, report.Id, definition.Id, layout with { Values = [layout.Values[1], layout.Values[0]] });
        pivot = ExcelSdk.GetPivotTables(session, report.Id).Single();
        Assert.Equal(expected, RowNames(session, report.Id, pivot.Definition));
        Assert.Equal("Revenue", pivot.Definition.AxisOptions!.Sorts.Single().Measure);
        var saved = await Reopen(session, report.Id, Format.Xlsx);
        await using var reopened = saved.Session;
        Assert.Equal(expected, RowNames(reopened, report.Id, saved.Pivot.Definition));
        Assert.Equal("Store", saved.Pivot.Definition.AxisOptions!.Sorts.Single().OppositeAxisPath.Single().Text);

        ExcelSdk.SetPivotFieldLayout(session, report.Id, definition.Id, layout with { Values = [layout.Values[1]] });
        Assert.Null(ExcelSdk.GetPivotTables(session, report.Id).Single().Definition.AxisOptions);
    }

    [Theory]
    [InlineData(WorkbookDateSystem.Excel1900)]
    [InlineData(WorkbookDateSystem.Excel1904)]
    public async Task DateRulesPreserveInstantsAndWholeDaysInXlsxAndWorks(WorkbookDateSystem system)
    {
        var (book, _, report, definition) = Fixture(system);
        definition = definition with { RowFields = [5] };
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetPivot(session, report.Id, definition);
        var rule = new WorkbookPivotDateFilter(5, Op.Equal, new(2024, 2, 29));
        ExcelSdk.SetPivotAxisOptions(session, report.Id, definition.Id, new() { DateFilters = [rule] });
        var pivot = ExcelSdk.GetPivotTables(session, report.Id).Single();
        Assert.Equal(83, ExcelSdk.PreviewPivot(session, report.Id, pivot.Definition).Rows[^1][^1].Number);
        var settings = new WorkbookPivotAxisOptions
        {
            DateFilters = [rule with { WholeDays = true }],
            Sorts = [new(5, WorkbookPivotSortDirection.Descending)]
        };
        ExcelSdk.SetPivotAxisOptions(session, report.Id, definition.Id, settings);
        pivot = ExcelSdk.GetPivotTables(session, report.Id).Single();
        var preview = ExcelSdk.PreviewPivot(session, report.Id, pivot.Definition);
        Assert.Equal(95, preview.Rows[^1][^1].Number);
        Assert.Equal(12, preview.Rows[1][1].Number);
        Assert.Equal(83, preview.Rows[2][1].Number);
        foreach (var format in new[] { Format.Xlsx, Format.Works })
        {
            var saved = await Reopen(session, report.Id, format);
            await using var reopened = saved.Session;
            Assert.Equal(system, saved.Pivot.Cache.DateSystem);
            Assert.Equal(settings.DateFilters[0], saved.Pivot.Definition.AxisOptions!.DateFilters.Single());
            Assert.Equal(preview.Rows.SelectMany(row => row), ExcelSdk.PreviewPivot(reopened, report.Id, saved.Pivot.Definition).Rows.SelectMany(row => row));
        }
    }

    [Fact]
    public async Task EmptyResultsKeepTheOriginalCacheAndAnUndoableFilter()
    {
        var (book, _, report, definition) = Fixture();
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetPivot(session, report.Id, definition);
        ExcelSdk.SetPivotValueDisplay(session, report.Id, definition.Id, 0, WorkbookPivotValueDisplay.PercentOfGrandTotal);
        var pivot = ExcelSdk.GetPivotTables(session, report.Id).Single();
        long revision = session.GetSnapshot().Revision;
        var settings = new WorkbookPivotAxisOptions { ValueFilters = [new(0, "Revenue", Op.Greater, 900)] };
        ExcelSdk.SetPivotAxisOptions(session, report.Id, definition.Id, settings, revision);
        var filtered = ExcelSdk.GetPivotTables(session, report.Id).Single();
        var preview = ExcelSdk.PreviewPivot(session, report.Id, filtered.Definition);
        Assert.Same(pivot.Cache, filtered.Cache);
        Assert.Equal(new CellRange(A("A4"), A("B5")), preview.Range);
        Assert.Equal(FormulaValue.Blank, preview.Rows[^1][1]);
        Assert.Empty(ExcelSdk.DrillDownPivot(session, report.Id, definition.Id, preview.Range.End).Records);
        var invalid = settings with { ValueFilters = [new(0, "Revenue", Op.TopCount, 1.5)] };
        Assert.Throws<WorksSdkException>(() => ExcelSdk.SetPivotAxisOptions(session, report.Id, definition.Id, invalid));
        Assert.Same(filtered, ExcelSdk.GetPivotTables(session, report.Id).Single());
        Assert.Throws<WorksSdkException>(() => ExcelSdk.SetPivotAxisOptions(session, report.Id, definition.Id, null, revision));
        var saved = await Reopen(session, report.Id, Format.Xlsx);
        await using var reopened = saved.Session;
        Assert.Equal(FormulaValue.Blank, ExcelSdk.PreviewPivot(reopened, report.Id, saved.Pivot.Definition).Rows[^1][1]);
        Assert.True(session.Undo());
        Assert.Null(ExcelSdk.GetPivotTables(session, report.Id).Single().Definition.AxisOptions);
        Assert.True(session.Redo());
        Assert.Single(ExcelSdk.GetPivotTables(session, report.Id).Single().Definition.AxisOptions!.ValueFilters);
        ExcelSdk.SetPivotAxisOptions(session, report.Id, definition.Id, null);
        Assert.Null(ExcelSdk.GetPivotTables(session, report.Id).Single().Definition.AxisOptions);
    }

    [Fact]
    public async Task SortingCarriesValueFormattingWithItsMember()
    {
        var (book, _, report, definition) = Fixture();
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetPivot(session, report.Id, definition);
        var previous = ExcelSdk.PreviewPivot(session, report.Id, definition);
        int index = previous.Rows.Select((row, position) => (row, position)).Single(item => item.row[0].Text == "East").position;
        var address = new CellAddress(definition.Anchor.Row + index, definition.Anchor.Column + 1);
        var stored = ExcelSdk.GetDocument(session).Sheets[1].Cells[address];
        Write(session, report.Id, address.ToString(), stored with { Style = new(Fill: "#E1EEDA", NumberFormat: CellNumberFormat.Decimal) });
        ExcelSdk.SetPivotAxisOptions(session, report.Id, definition.Id, new()
        {
            Sorts = [new(0, WorkbookPivotSortDirection.Ascending) { Measure = "Revenue" }]
        });
        var updated = ExcelSdk.GetDocument(session).Sheets[1];
        Assert.Equal("East", updated.Cells[A("A5")].Input);
        Assert.Equal("#E1EEDA", updated.Cells[A("B5")].Style!.Fill);
        Assert.Equal(CellNumberFormat.Decimal, updated.Cells[A("B5")].Style!.NumberFormat);
        Assert.Null(updated.Cells[address].Style?.Fill);
    }

    [Fact]
    public async Task GroupedDateCaptionsAndHiddenItemsCoexistWithValueFilters()
    {
        var (book, _, report, definition) = Fixture();
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetPivot(session, report.Id, definition with { ColumnFields = [5] });
        ExcelSdk.SetPivotDateGrouping(session, report.Id, definition.Id, 5, new([WorkbookPivotDateUnit.Months]));
        var pivot = ExcelSdk.GetPivotTables(session, report.Id).Single();
        int month = pivot.Definition.ColumnFields.Single();
        var options = new WorkbookPivotAxisOptions
        {
            LabelFilters = [new(month, Op.Equal, "2月")],
            HiddenMembers = [new(0, Text("Central"))],
            ValueFilters = [new(0, "Revenue", Op.Greater, 10)]
        };
        ExcelSdk.SetPivotAxisOptions(session, report.Id, definition.Id, options);
        pivot = ExcelSdk.GetPivotTables(session, report.Id).Single();
        var preview = ExcelSdk.PreviewPivot(session, report.Id, pivot.Definition);
        Assert.Equal(144, preview.Rows[^1][^1].Number);
        var saved = await Reopen(session, report.Id, Format.Xlsx);
        await using var opened = saved.Session;
        Assert.Equal(preview.Rows.SelectMany(row => row), ExcelSdk.PreviewPivot(opened, report.Id, saved.Pivot.Definition).Rows.SelectMany(row => row));
        ExcelSdk.SetPivotDateGrouping(session, report.Id, definition.Id, 5, null);
        var remaining = ExcelSdk.GetPivotTables(session, report.Id).Single().Definition.AxisOptions!;
        Assert.Empty(remaining.LabelFilters);
        Assert.Single(remaining.HiddenMembers);
        Assert.Single(remaining.ValueFilters);
    }

    private static string?[] RowNames(WorksSession session, Guid report, WorkbookPivotDefinition definition)
    {
        var rows = ExcelSdk.PreviewPivot(session, report, definition).Rows;
        return rows.Where(row => row[0].Text is "North" or "Northeast" or "East" or "West" or "Central" or "South").Select(row => row[0].Text).ToArray();
    }

    private static async Task<(WorksSession Session, WorkbookPivotTable Pivot)> Reopen(WorksSession session, Guid report, Format format)
    {
        using var file = new MemoryStream();
        await session.SaveCopyAsync(file, format);
        if (format == Format.Xlsx)
        {
            using var xml = SpreadsheetDocument.Open(new MemoryStream(file.ToArray()), false);
            Assert.Empty(new OpenXmlValidator(DocumentFormat.OpenXml.FileFormatVersions.Microsoft365).Validate(xml));
        }
        file.Position = 0;
        var reopened = await ExcelSdk.OpenAsync(file, new WorksOpenOptions("Pivot rules" + DocumentStore.Extension(format)));
        return (reopened, ExcelSdk.GetPivotTables(reopened, report).Single());
    }

    private static (WorkbookDocument Book, Worksheet Source, Worksheet Report, WorkbookPivotDefinition Definition)
        Fixture(WorkbookDateSystem system = WorkbookDateSystem.Excel1900)
    {
        var orders = new (string Area, string? Product, string Channel, int Sales, int Cost, string Date)[]
        {
            ("South", "Shared", "Web", 13, 2, "2023-12-31"),
            ("North", "Shared", "Store", 80, 25, "2024-02-29"),
            ("North", "Birch", "Web", 22, 10, "2024-04-01"),
            ("South", "Aster", "Store", 70, 20, "2024-12-31"),
            ("East", "Shared", "Store", 15, 4, "2024-01-05"),
            ("West", "Maple", "Web", 60, 20, "2025-01-01"),
            ("Central", "Aster", "Web", 30, 4, "2024-06-30"),
            ("North", "Zebra", "Store", 12, 3, "2024-02-29T12:00:00"),
            ("West", "Shared", "Store", 10, 3, "2023-11-01"),
            ("South", "Birch", "Web", 42, 4, "2024-01-02"),
            ("East", "Birch", "Web", 5, 1, "2024-01-31"),
            ("Central", "Shared", "Store", 35, 10, "2024-06-05"),
            ("Northeast", "Maple", "Web", 40, 10, "2025-02-01"),
            ("Northeast", "Birch", "Store", 32, 5, "2024-12-30"),
            ("East", "Maple", "Store", 10, 3, "2024-10-07"),
            ("South", "Zebra", "Store", 0, 2, "2024-09-01"),
            ("West", "Pine", "Store", 12, 3, "2024-02-18"),
            ("Central", null, "Store", 3, 1, "2024-02-29")
        };
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        string[] headers = ["Area", "Product", "Channel", "Sales", "Cost", "Occurred"];
        for (int column = 0; column < headers.Length; column++) cells[new(0, column)] = new(headers[column]);
        for (int index = 0; index < orders.Length; index++)
        {
            var order = orders[index];
            int row = index + 1;
            cells[new(row, 0)] = new(order.Area);
            if (order.Product is { } product) cells[new(row, 1)] = new(product);
            cells[new(row, 2)] = new(order.Channel);
            cells[new(row, 3)] = new(order.Sales.ToString(CultureInfo.InvariantCulture));
            cells[new(row, 4)] = new(order.Cost.ToString(CultureInfo.InvariantCulture));
            DateTime stamp = DateTime.Parse(order.Date, CultureInfo.InvariantCulture);
            Assert.True(WorkbookCalendar.TryGetSerial(DateOnly.FromDateTime(stamp), TimeOnly.FromDateTime(stamp), system, out double serial));
            cells[new(row, 5)] = new(serial.ToString("R", CultureInfo.InvariantCulture), Style: new(NumberFormat: CellNumberFormat.DateTime));
        }
        var source = Worksheet.Create("Orders") with { Cells = cells.ToImmutable() };
        var report = Worksheet.Create("Report");
        var definition = new WorkbookPivotDefinition(Guid.NewGuid(), "OrderSummary", new(source.Id, new(A("A1"), A("F19"))),
            A("A4"), [0], [], [new(3, WorkbookPivotAggregate.Sum, "Revenue")]);
        return (new WorkbookDocument(Guid.NewGuid(), [source, report]) { DateSystem = system }, source, report, definition);
    }

    private static FormulaValue Text(string input) => FormulaValue.String(input);
    private static CellAddress A(string input) => CellAddress.TryParse(input, out var address) ? address : throw new ArgumentException(input);
    private static void Write(WorksSession session, Guid sheet, string address, Cell cell) =>
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "test.pivot.rules",
            [new SetCells(sheet, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(A(address), cell))]));
}
