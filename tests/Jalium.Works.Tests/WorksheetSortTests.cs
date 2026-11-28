using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetSortTests
{
    [Fact]
    public async Task MixedTypesCanUseNumericTextWithoutConvertingCellsAndKeepEmptyRecordsLast()
    {
        Cell?[] keys =
        [
            new("zoo"), new("2"), new("11", CellValueKind.Text), new("1", Style: new(NumberFormat: CellNumberFormat.Date)),
            new("=TRUE()"), new("=FALSE()"), new("=1/0"), null, new("2", CellValueKind.Text), new("=NA()"), new("=\"\"")
        ];
        await using var session = Example(keys);
        var sheet = ExcelSdk.GetDocument(session).Sheets[0].Id;
        var area = Area("A1", "D12");
        ExcelSdk.ApplySort(session, new(sheet, area, [new(1, SortDirection.Descending)], FirstRowIsHeader: true));
        AssertRows(session, 7, 10, 5, 6, 1, 9, 3, 11, 2, 4, 8);
        Assert.Equal("=C2*2", ExcelSdk.GetDocument(session).Sheets[0].Cells[Address("D2")].Input);
        session.Undo();
        ExcelSdk.ApplySort(session, new(sheet, area, [new(1) { TreatNumericTextAsNumber = true }], true));
        AssertRows(session, 4, 2, 9, 3, 11, 1, 6, 5, 7, 10, 8);
        Assert.Equal(CellValueKind.Text, ExcelSdk.GetDocument(session).Sheets[0].Cells[Address("B4")].ValueKind);
    }

    [Fact]
    public async Task AppliesColorPrioritiesOnTheSameFieldAndLeavesHiddenRecordsAndNotesInPlace()
    {
        Cell?[] keys =
        [
            new("Plum", Style: new(Fill: "#D88B51")), new("Pine"), new("Coral", Style: new(Fill: "#55A06E")),
            new("Amber"), new("Cherry"), new("Cobalt"), new("Dahlia", Style: new(Fill: "#55A06E")),
            new("Box", Style: new(Fill: "#D88B51"))
        ];
        await using var sample = Example(keys);
        var original = ExcelSdk.GetDocument(sample);
        var sheet = original.Sheets[0];
        var note = new WorksheetNote(Guid.NewGuid(), "Dock", "QA");
        sheet = sheet with
        {
            Cells = sheet.Cells.SetItem(Address("C5"), new("40", Style: new(Color: "#285EAA")))
                .SetItem(Address("C7"), new("60", Style: new(Color: "#285EAA"))),
            Notes = sheet.Notes.Add(Address("A8"), note),
            ManuallyHiddenRows = [2]
        };
        await using var session = ExcelSdk.FromDocument(original with { Sheets = [sheet] });
        var keysToSort = ImmutableArray.Create(
            new SheetSortKey(1) { Appearance = new WorksheetColorFilter(WorksheetFilterVisualKind.FillColor, "#55A06E") },
            new SheetSortKey(1) { Appearance = new WorksheetColorFilter(WorksheetFilterVisualKind.FillColor, "#D88B51") },
            new SheetSortKey(2, SortDirection.Descending) { Appearance = new WorksheetColorFilter(WorksheetFilterVisualKind.FontColor, "#285EAA") },
            new SheetSortKey(2, SortDirection.Descending));
        var sort = new SortRows(sheet.Id, Area("A1", "D9"), keysToSort, true);
        Assert.True(ExcelSdk.ApplySort(session, sort).Changed);
        AssertRows(session, 7, 2, 3, 8, 1, 5, 6, 4);
        var applied = ExcelSdk.GetDocument(session).Sheets[0];
        Assert.Equal(note, applied.Notes[Address("A2")]);
        Assert.Equal([2], applied.ManuallyHiddenRows.ToArray());
        Assert.True(session.Undo());
        Assert.Equal(note, ExcelSdk.GetDocument(session).Sheets[0].Notes[Address("A8")]);
        Assert.True(session.Redo());
        AssertRows(session, 7, 2, 3, 8, 1, 5, 6, 4);
    }

    [Theory]
    [InlineData(WorksheetSortTextOrder.Pinyin, null, "白,曾,丁,李,马,王,周")]
    [InlineData(WorksheetSortTextOrder.Stroke, null, "丁,马,王,白,李,周,曾")]
    [InlineData(WorksheetSortTextOrder.Regional, "sv-SE", "Tall,Zebra,Ål,Älg,Örn")]
    public async Task UsesAnExplicitRegionalCollation(WorksheetSortTextOrder order, string? culture, string expected)
    {
        string[] keys = culture is null ? ["王", "丁", "李", "周", "白", "曾", "马"] : ["Örn", "Älg", "Ål", "Zebra", "Tall"];
        await using var session = Example(keys.Select(text => (Cell?)new Cell(text)).ToArray());
        var sheet = ExcelSdk.GetDocument(session).Sheets[0].Id;
        ExcelSdk.ApplySort(session, new(sheet, Area("A1", $"D{keys.Length + 1}"), [new(1)], true) { Options = new(TextOrder: order, CultureName: culture) });
        Assert.Equal(expected.Split(','), ExcelSdk.GetDocument(session).Sheets[0].Cells.Where(item => item.Key.Column == 1 && item.Key.Row > 0)
            .OrderBy(item => item.Key.Row).Select(item => item.Value.Input));
    }

    [Fact]
    public async Task SortingAFilteredRangeMovesOnlyCompleteVisibleRecords()
    {
        await using var session = Example([new("Oak"), new("Ash"), new("Cedar"), new("Aspen"), new("Beech"), new("Maple"), new("Teak"), new("Pine")]);
        var sheet = ExcelSdk.GetDocument(session).Sheets[0].Id;
        var range = Area("A1", "E9");
        var visibility = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
        visibility[Address("E1")] = new("Status");
        for (int row = 1; row <= 8; row++) visibility[new(row, 4)] = new(row % 2 == 1 ? "Include" : "Other");
        Commit(session, new SetCells(sheet, visibility.ToImmutable()));
        Commit(session, new SetWorksheetFilter(sheet, new(range, [new(4, new WorksheetValueFilter(["Include"]))])));
        Assert.Throws<WorksSdkException>(() => ExcelSdk.ApplySort(session, new(sheet, Area("B2", "B9"), [new(1)])));
        ExcelSdk.ApplySort(session, new(sheet, range, [new(1)], true));
        AssertRows(session, 5, 2, 3, 4, 1, 6, 7, 8);
        var book = ExcelSdk.GetDocument(session);
        Assert.Equal([1, 3, 5, 7], Enumerable.Range(1, 8).Where(new WorkbookCalculation(book).GetRowVisibility(sheet).IsVisible).ToArray());
    }

    [Fact]
    public async Task HorizontalSortPreservesTheHeadingHiddenColumnsAndRelativeFormulas()
    {
        var sheet = Worksheet.Create("Routes");
        sheet = sheet with
        {
            ManuallyHiddenColumns = [2],
            Cells = sheet.Cells.Add(Address("A1"), new("Heading")).Add(Address("B1"), new("West")).Add(Address("C1"), new("East"))
                .Add(Address("D1"), new("South")).Add(Address("E1"), new("North"))
                .Add(Address("B2"), new("=B1")).Add(Address("D2"), new("=D1")).Add(Address("E2"), new("=E1"))
        };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        ExcelSdk.ApplySort(session, new(sheet.Id, Area("A1", "E2"), [new(0)])
        {
            FirstColumnIsHeader = true, Options = new(WorksheetSortOrientation.Columns)
        });
        var updated = ExcelSdk.GetDocument(session).Sheets[0];
        Assert.Equal(new[] { "Heading", "North", "East", "South", "West" },
            Enumerable.Range(0, 5).Select(column => updated.Cells[new(0, column)].Input));
        Assert.Equal("=B1", updated.Cells[Address("B2")].Input);
        Assert.Equal("=E1", updated.Cells[Address("E2")].Input);
        Assert.Equal(Area("B1", "E2"), updated.SortState!.Range);
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, Format.Xlsx);
        output.Position = 0;
        using (var xlsx = SpreadsheetDocument.Open(output, false))
            Assert.Empty(new OpenXmlValidator().Validate(xlsx));
        output.Position = 0;
        await using var restored = await ExcelSdk.OpenAsync(output, new WorksOpenOptions("columns.xlsx"));
        Assert.Equal(WorksheetSortOrientation.Columns, ExcelSdk.GetSortState(restored, sheet.Id)!.Options.Orientation);
    }

    [Fact]
    public async Task SupportsCustomListsAndPreservesNativeTableSortThroughSaveAndReapply()
    {
        await using var session = Example([new("Other2"), new("Low"), new("High"), new("Medium"), new("Other1"), new("High"), null, new("low")]);
        var sheet = ExcelSdk.GetDocument(session).Sheets[0];
        var range = Area("A1", "D9");
        var table = new WorkbookTable(Guid.NewGuid(), "Manifest", range,
            [new("Record"), new("Key"), new("Points"), new("Check")]);
        Commit(session, new SetWorkbookTable(sheet.Id, table));
        var key = new SheetSortKey(1) { CustomList = ["High", "Medium", "Low"] };
        ExcelSdk.ApplySort(session, new(sheet.Id, range, [key], true));
        AssertRows(session, 3, 6, 4, 2, 8, 5, 1, 7);
        Assert.Null(ExcelSdk.GetSortState(session, sheet.Id));
        Assert.Throws<WorksSdkException>(() => ExcelSdk.ApplySort(session, new(sheet.Id, Area("B2", "B9"), [new(1)])));
        foreach (var format in new[] { Format.Xlsx, Format.Works })
        {
            using var bytes = new MemoryStream();
            await session.SaveCopyAsync(bytes, format);
            bytes.Position = 0;
            if (format == Format.Xlsx)
            {
                using var package = new ZipArchive(bytes, ZipArchiveMode.Read, leaveOpen: true);
                using var entry = package.GetEntry("xl/tables/table1.xml")!.Open();
                var node = XDocument.Load(entry).Descendants().Single(element => element.Name.LocalName == "sortCondition");
                Assert.Equal("High,Medium,Low", (string?)node.Attribute("customList"));
            }
            bytes.Position = 0;
            await using var restored = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("table." + (format == Format.Xlsx ? "xlsx" : "jwork")));
            Assert.Equal(key.CustomList.ToArray(), ExcelSdk.GetSortState(restored, sheet.Id, table.Id)!.Keys.Single().CustomList.ToArray());
            Commit(restored, new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(Address("B8"), new Cell("High"))));
            Assert.True(ExcelSdk.ReapplySort(restored, sheet.Id, table.Id).Changed);
            AssertRows(restored, 3, 6, 1, 4, 2, 8, 5, 7);
            Commit(restored, new InsertWorksheetAxis(sheet.Id, WorksheetAxis.Row, 0, 1));
            Assert.Equal(Area("A3", "D10"), ExcelSdk.GetSortState(restored, sheet.Id, table.Id)!.Range);
        }
    }

    [Fact]
    public async Task IconAndDifferentialColorSortChoicesSurviveAnXlsxRoundTrip()
    {
        await using var session = Example([new("West"), new("East"), new("West"), new("West"), new("East"), new("East")]);
        var sheet = ExcelSdk.GetDocument(session).Sheets[0];
        var range = Area("A1", "D7");
        var values = Area("C2", "C7");
        var icon = new WorksheetIconFilter(WorksheetIconSet.TrafficLights, 2);
        var condition = new WorksheetConditionalFormat(Guid.NewGuid(), [values], new IconSetCondition(WorksheetIconSet.TrafficLights,
            [new(WorksheetThresholdKind.Percent, 0), new(WorksheetThresholdKind.Percent, 33), new(WorksheetThresholdKind.Percent, 67)]), new());
        Commit(session, new SetWorksheetConditionalFormats(sheet.Id, [condition]));
        var fill = new WorksheetColorFilter(WorksheetFilterVisualKind.FillColor, "#55A06E");
        Commit(session, new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(Address("B6"), new Cell("East", Style: new(Fill: "#55A06E")))));
        var options = await ExcelSdk.GetSortVisualsAsync(session, sheet.Id, values, 2, WorksheetSortOrientation.Rows, WorksheetFilterVisualKind.Icon);
        Assert.Contains(icon, options.Choices);
        var keys = ImmutableArray.Create(new SheetSortKey(2) { Appearance = icon }, new SheetSortKey(1) { Appearance = fill }, new SheetSortKey(2));
        var sort = new SortRows(sheet.Id, range, keys, true) { Options = new(TextOrder: WorksheetSortTextOrder.Regional, CultureName: "sv-SE", MatchCase: true) };
        ExcelSdk.ApplySort(session, sort);
        AssertRows(session, 5, 6, 1, 2, 3, 4);
        using var bytes = new MemoryStream();
        await session.SaveCopyAsync(bytes, Format.Xlsx);
        bytes.Position = 0;
        using (var xlsx = SpreadsheetDocument.Open(bytes, false))
            Assert.Empty(new OpenXmlValidator().Validate(xlsx));
        bytes.Position = 0;
        await using var restored = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("appearance-sort.xlsx"));
        var result = ExcelSdk.GetSortState(restored, sheet.Id)!;
        Assert.Equal(icon, result.Keys[0].Appearance);
        Assert.Equal(fill, result.Keys[1].Appearance);
        Assert.Equal(sort.Options, result.Options);
        AssertRows(restored, 5, 6, 1, 2, 3, 4);
    }

    private static WorksSession Example(Cell?[] fields)
    {
        var sheet = Worksheet.Create("Records");
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        string[] headings = ["Record", "Key", "Points", "Check"];
        for (int column = 0; column < headings.Length; column++) cells[new(0, column)] = new(headings[column]);
        for (int index = 0; index < fields.Length; index++)
        {
            int row = index + 1;
            cells[new(row, 0)] = new($"R{row}");
            if (fields[index] is { } key) cells[new(row, 1)] = key;
            cells[new(row, 2)] = new($"{10 * row}");
            cells[new(row, 3)] = new($"=C{row + 1}*2");
        }
        return ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet with { Cells = cells.ToImmutable() }]));
    }

    private static void Commit(WorksSession session, DocumentEdit edit) =>
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "sort-tests", [edit]));

    private static void AssertRows(WorksSession session, params int[] expected)
    {
        var cells = ExcelSdk.GetDocument(session).Sheets[0].Cells;
        Assert.Equal(expected.Select(id => $"R{id}"), Enumerable.Range(1, expected.Length).Select(row => cells[new(row, 0)].Input));
        Assert.Equal(expected.Select(id => $"{10 * id}"), Enumerable.Range(1, expected.Length).Select(row => cells[new(row, 2)].Input));
    }

    private static CellRange Area(string first, string last) => new(Address(first), Address(last));
    private static CellAddress Address(string value) => CellAddress.TryParse(value, out var address) ? address : throw new ArgumentException(value);
}
