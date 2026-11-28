using System.Collections.Immutable;
using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;
using Spreadsheet = DocumentFormat.OpenXml.Spreadsheet;

namespace Jalium.Works.Tests;

public sealed class WorksheetVisualFilterTests
{
    private static readonly XNamespace S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    [Fact]
    public async Task FiltersUseDirectAndConditionalColorAndIgnoreTableStripes()
    {
        var (workbook, table) = Example();
        var sheet = workbook.Sheets[0];
        await using var session = ExcelSdk.FromDocument(workbook);
        var green = new WorksheetColorFilter(WorksheetFilterVisualKind.FillColor, "#DAEBD4");
        var noFill = new WorksheetColorFilter(WorksheetFilterVisualKind.FillColor, null);
        var fills = await ExcelSdk.GetFilterVisualsAsync(session, sheet.Id, table.FilterRange, 1, WorksheetFilterVisualKind.FillColor);
        Assert.True(fills.IsComplete);
        Assert.Equal(new WorksheetFilterCriteria[] { green, new WorksheetColorFilter(WorksheetFilterVisualKind.FillColor, "#F4B084"), noFill }, fills.Choices);

        ExcelSdk.SetTableFilter(session, sheet.Id, table.Id, [new(1, green)]);
        var calculation = new WorkbookCalculation(ExcelSdk.GetDocument(session));
        Assert.Equal([1, 3], Visible(calculation, sheet.Id));
        Assert.Equal(180, calculation.Value(sheet.Id, new(9, 3)).Number);
        var changed = sheet.ConditionalFormats[0] with { Format = new ConditionalCellFormat(Fill: "#F4B084") };
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "change-fill",
            [new SetWorksheetConditionalFormats(sheet.Id, sheet.ConditionalFormats.SetItem(0, changed))]));
        var refreshed = calculation.WithDocument(ExcelSdk.GetDocument(session));
        Assert.Equal([1], Visible(refreshed, sheet.Id));
        Assert.Equal(95, refreshed.Value(sheet.Id, new(9, 3)).Number);
        Assert.True(session.Undo());

        ExcelSdk.SetTableFilter(session, sheet.Id, table.Id, [new(1, noFill)]);
        Assert.Equal([2, 4, 5, 6, 7], Visible(NewCalculation(), sheet.Id));
        ExcelSdk.SetTableFilter(session, sheet.Id, table.Id, [new(1, new WorksheetColorFilter(WorksheetFilterVisualKind.FontColor, "#c32932"))]);
        Assert.Equal([2, 7], Visible(NewCalculation(), sheet.Id));
        ExcelSdk.SetTableFilter(session, sheet.Id, table.Id, [new(3, new WorksheetIconFilter(WorksheetIconSet.Arrows, null))]);
        Assert.Equal([8], Visible(NewCalculation(), sheet.Id));

        WorkbookCalculation NewCalculation() => new(ExcelSdk.GetDocument(session));
    }

    [Fact]
    public async Task TableWritesNativeVisualAndDynamicRulesWithDistinctDifferentialFormats()
    {
        var (source, table) = Example();
        var sheet = source.Sheets[0];
        await using var session = ExcelSdk.FromDocument(source);
        var green = new WorksheetColorFilter(WorksheetFilterVisualKind.FillColor, "#DAEBD4");
        var icon = new WorksheetIconFilter(WorksheetIconSet.Arrows, 2);
        var dynamic = new WorksheetDynamicFilter(WorksheetDynamicFilterKind.November);
        ExcelSdk.SetTableFilter(session, sheet.Id, table.Id, [new(1, green), new(2, dynamic), new(3, icon)]);
        foreach (var format in new[] { Format.Xlsx, Format.Works })
        {
            using var data = new MemoryStream();
            await session.SaveCopyAsync(data, format);
            data.Position = 0;
            if (format == Format.Xlsx)
            {
                using var copy = new MemoryStream(data.ToArray());
                using var file = SpreadsheetDocument.Open(copy, false);
                Assert.Empty(new OpenXmlValidator().Validate(file));
                var workbook = file.WorkbookPart!;
                var xml = workbook.WorksheetParts.Single().TableDefinitionParts.Single().Table!;
                var filters = Assert.Single(xml.Elements<Spreadsheet.AutoFilter>())!;
                Assert.Equal(1U, Assert.Single(filters.Descendants<Spreadsheet.ColorFilter>())!.FormatId!.Value);
                Assert.Equal(2U, Assert.Single(filters.Descendants<Spreadsheet.IconFilter>())!.IconId!.Value);
                Assert.Equal("M11", Assert.Single(filters.Descendants<Spreadsheet.DynamicFilter>())!.GetAttribute("type", "").Value);
                var styles = workbook.WorkbookStylesPart!.Stylesheet!;
                Assert.Equal(2, styles.DifferentialFormats!.ChildElements.Count);
            }
            await using var reopened = await ExcelSdk.OpenAsync(data, new WorksOpenOptions("filters" + DocumentStore.Extension(format)));
            var imported = ExcelSdk.GetDocument(reopened);
            Assert.Equal(new WorksheetFilterCriteria[] { green, dynamic, icon },
                imported.Sheets[0].Tables[0].FilterColumns.Select(column => column.Criteria));
            var calculation = new WorkbookCalculation(imported);
            Assert.Equal([1, 3], Visible(calculation, sheet.Id));
            Assert.Equal(180, calculation.Value(sheet.Id, new(9, 3)).Number);
        }
    }

    [Fact]
    public async Task DynamicDateRulesRespectFormatAndWeekAndAveragesUseTheEntireColumn()
    {
        var (book, table) = Example();
        var sheet = book.Sheets[0];
        await using var session = ExcelSdk.FromDocument(book);
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 28, 14, 0, 0, TimeSpan.Zero));
        Check(WorksheetDynamicFilterKind.Today, [1]);
        Check(WorksheetDynamicFilterKind.ThisWeek, [1, 2, 3]);
        Check(WorksheetDynamicFilterKind.ThisMonth, [1, 2, 3, 4, 5]);
        Check(WorksheetDynamicFilterKind.YearToDate, [1, 2, 3, 4]);
        Check(WorksheetDynamicFilterKind.November, [1, 2, 3, 4, 5, 8]);
        Check(WorksheetDynamicFilterKind.Today, [1]);
        clock.Instant = clock.Instant.AddDays(1);
        Assert.Equal([5], Visible(new WorkbookCalculation(ExcelSdk.GetDocument(session), clock), sheet.Id));

        ExcelSdk.SetTableFilter(session, sheet.Id, table.Id,
            [new(1, new WorksheetValueFilter(["Field"])), new(3, new WorksheetDynamicFilter(WorksheetDynamicFilterKind.AboveAverage))]);
        var byAverage = new WorkbookCalculation(ExcelSdk.GetDocument(session), clock);
        Assert.Equal([6], Visible(byAverage, sheet.Id));
        Assert.Equal(70, byAverage.Value(sheet.Id, new(9, 3)).Number);

        void Check(WorksheetDynamicFilterKind kind, int[] rows)
        {
            ExcelSdk.SetTableFilter(session, sheet.Id, table.Id, [new(2, new WorksheetDynamicFilter(kind))]);
            Assert.Equal(rows, Visible(new WorkbookCalculation(ExcelSdk.GetDocument(session), clock), sheet.Id));
        }
    }

    [Fact]
    public async Task ImportUsesPreviousDateBoundsToSeparateNativeHiddenRows()
    {
        var today = DateOnly.FromDateTime(TimeProvider.System.GetLocalNow().DateTime);
        var earlier = today.AddDays(-7);
        var input = Worksheet.Create("Schedule") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(new(0, 0), new Cell("Due"))
                .Add(new(1, 0), DateCell(earlier)).Add(new(2, 0), DateCell(today)).Add(new(3, 0), DateCell(today.AddDays(1))),
            AutoFilter = new WorksheetFilter(new(new(0, 0), new(3, 0)), [new(0, new WorksheetDynamicFilter(WorksheetDynamicFilterKind.Today))])
        };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [input]) { DateSystem = WorkbookDateSystem.Excel1904 });
        using var book = new MemoryStream();
        await session.SaveCopyAsync(book, Format.Xlsx);
        RewritePart(book, "xl/worksheets/sheet1.xml", root =>
        {
            var filter = Assert.Single(root.Descendants(S + "dynamicFilter"));
            Assert.True(WorkbookCalendar.TryGetSerial(earlier, TimeOnly.MinValue, WorkbookDateSystem.Excel1904, out double serial));
            filter!.SetAttributeValue("val", serial);
            filter.SetAttributeValue("maxVal", serial + 1);
            foreach (var row in root.Descendants(S + "row"))
                row.SetAttributeValue("hidden", (string?)row.Attribute("r") is "3" or "4" ? 1 : null);
        });
        book.Position = 0;
        await using var parsed = await ExcelSdk.OpenAsync(book, new WorksOpenOptions("saved-last-week.xlsx"));
        var workbook = ExcelSdk.GetDocument(parsed);
        Assert.Empty(workbook.Sheets[0].ManuallyHiddenRows);
        var visible = new WorkbookCalculation(workbook).GetRowVisibility(input.Id);
        Assert.Equal([1, 3], visible.FilteredRows.ToArray());
    }

    [Fact]
    public async Task FilterMatchesTintedWorkbookThemeColorAgainstNativeRgbSwatch()
    {
        var (source, table) = Example();
        var sheetId = source.Sheets[0].Id;
        await using var session = ExcelSdk.FromDocument(source);
        var chosen = new WorksheetColorFilter(WorksheetFilterVisualKind.FillColor, "#F4B084");
        ExcelSdk.SetTableFilter(session, sheetId, table.Id, [new(1, chosen)]);
        using var book = new MemoryStream();
        await session.SaveCopyAsync(book, Format.Xlsx);
        RewritePart(book, "xl/styles.xml", root =>
        {
            var foreground = Assert.Single(root.Root!.Element(S + "fills")!.Descendants(S + "fgColor"),
                color => (string?)color.Attribute("rgb") == "FFF4B084");
            foreground!.RemoveAttributes();
            foreground.SetAttributeValue("theme", 5);
            foreground.SetAttributeValue("tint", "0.39997558519241921");
        });
        book.Position = 0;
        await using var parsed = await ExcelSdk.OpenAsync(book, new WorksOpenOptions("theme-color.xlsx"));
        var workbook = ExcelSdk.GetDocument(parsed);
        Assert.Equal("#F4B084", workbook.Sheets[0].Cells[new(8, 1)].Style?.Fill);
        Assert.Equal([8], Visible(new WorkbookCalculation(workbook), sheetId));
    }

    private static void RewritePart(MemoryStream book, string path, Action<XDocument> edit)
    {
        book.Position = 0;
        using var zip = new ZipArchive(book, ZipArchiveMode.Update, leaveOpen: true);
        using var xml = zip.GetEntry(path)!.Open();
        var root = XDocument.Load(xml);
        edit(root);
        xml.SetLength(0);
        xml.Position = 0;
        root.Save(xml);
    }

    private static (WorkbookDocument Workbook, WorkbookTable Table) Example()
    {
        var range = new CellRange(new(0, 0), new(9, 3));
        var table = new WorkbookTable(Guid.NewGuid(), "TicketRegister", range,
            [new("Ticket"), new("Team"), new("Due"), new("Score", TotalsFunction: WorkbookTableTotalsFunction.Sum)], HasTotalsRow: true);
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        for (int column = 0; column < table.Columns.Length; column++)
            cells.Add(new(0, column), new(table.Columns[column].Title));
        string[] scores = ["95", "20", "85", "50", "10", "70", "30", "pending"];
        string[] teams = ["Desk", "Field", "Remote", "Desk", "Desk", "Field", "Desk", "Remote"];
        DateOnly[] dates = [new(2026, 11, 28), new(2026, 11, 27), new(2026, 11, 22), new(2026, 11, 21),
            new(2026, 11, 29), new(2026, 12, 28), new(2026, 11, 28), new(2025, 11, 28)];
        for (int index = 0; index < dates.Length; index++)
        {
            int row = index + 1;
            cells.Add(new(row, 0), new($"T-{row:D2}"));
            var style = index switch
            {
                0 => new CellStyle(Fill: "#DAEBD4"), 1 or 6 => new CellStyle(Color: "#C32932"), 7 => new CellStyle(Fill: "#F4B084"),
                _ => null
            };
            cells.Add(new(row, 1), new(teams[index], Style: style));
            cells.Add(new(row, 2), DateCell(dates[index]) with { Style = index == 6 ? null : new CellStyle(NumberFormat: CellNumberFormat.DateTime) });
            cells.Add(new(row, 3), new(scores[index]));
        }
        cells.Add(new(9, 3), new("=SUBTOTAL(109,[Score])"));
        var sheet = Worksheet.Create("Service Desk") with
        {
            Cells = cells.ToImmutable(), Tables = [table],
            ConditionalFormats =
            [
                new(Guid.NewGuid(), [new(new(1, 1), new(8, 1))], new FormulaCondition("=$A2=\"T-03\""), new(Fill: "#DAEBD4")),
                new(Guid.NewGuid(), [new(new(1, 3), new(8, 3))],
                    new IconSetCondition(WorksheetIconSet.Arrows,
                        [new(WorksheetThresholdKind.Percent, 0), new(WorksheetThresholdKind.Percent, 33), new(WorksheetThresholdKind.Percent, 67)]), new())
            ]
        };
        return (new WorkbookDocument(Guid.NewGuid(), [sheet]) { DateSystem = WorkbookDateSystem.Excel1904 }, table);
    }

    private static Cell DateCell(DateOnly date)
    {
        Assert.True(WorkbookCalendar.TryGetSerial(date, new TimeOnly(11, 30), WorkbookDateSystem.Excel1904, out double serial));
        return new Cell(serial.ToString("R", CultureInfo.InvariantCulture), Style: new CellStyle(NumberFormat: CellNumberFormat.DateTime));
    }

    private static int[] Visible(WorkbookCalculation calculation, Guid sheetId)
        => Enumerable.Range(1, 8).Where(calculation.GetRowVisibility(sheetId).IsVisible).ToArray();

    private sealed class FixedTimeProvider(DateTimeOffset time) : TimeProvider
    {
        public DateTimeOffset Instant { get; set; } = time;
        public override DateTimeOffset GetUtcNow() => Instant;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }
}
