using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorkbookCalendarTests
{
    [Fact]
    public void ExcelCalendarPreservesHistoricDatesAndConvertsRealDatesBetweenSystems()
    {
        var excel = WorkbookDateSystem.Excel1900;
        var alternative = WorkbookDateSystem.Excel1904;
        var style = new CellStyle(NumberFormat: CellNumberFormat.Date);
        var timestamp = style with { NumberFormat = CellNumberFormat.DateTime };
        Assert.Equal("1900-01-00", FormulaValue.Numeric(0).Display(style, null, excel));
        Assert.Equal("1900-02-28", FormulaValue.Numeric(59).Display(style, null, excel));
        Assert.Equal("1900-02-29", FormulaValue.Numeric(60).Display(style, null, excel));
        Assert.Equal("1900-03-01", FormulaValue.Numeric(61).Display(style, null, excel));
        Assert.Equal("1904-02-29", FormulaValue.Numeric(59).Display(style, null, alternative));
        Assert.Equal("########", FormulaValue.Numeric(-1).Display(style, null, excel));
        Assert.Equal("-1904-01-02", FormulaValue.Numeric(-1).Display(style, null, alternative));
        Assert.Equal("1904-01-02 00:00:00", FormulaValue.Numeric(0.9999999).Display(timestamp, null, alternative));

        Assert.True(WorkbookCalendar.TryConvertSerial(40729.5, excel, alternative, out double converted));
        Assert.Equal(39267.5, converted);
        Assert.True(WorkbookCalendar.TryConvertSerial(converted, alternative, excel, out double restored));
        Assert.Equal(40729.5, restored);
        Assert.False(WorkbookCalendar.TryConvertSerial(60, excel, alternative, out _));
        Assert.True(WorkbookCalendar.TryParseInput("1900-02-29 12:00:00", CellNumberFormat.DateTime, excel,
            CultureInfo.InvariantCulture, out double leapDay));
        Assert.Equal(60.5, leapDay);
        Assert.True(WorkbookCalendar.TryParseInput("05/07/2011", CellNumberFormat.Date, alternative,
            CultureInfo.GetCultureInfo("en-GB"), out double localDate));
        Assert.Equal(39267, localDate);
    }

    [Fact]
    public void CalendarFunctionsShareAnExplicitSnapshotClock()
    {
        string[] formulas =
        [
            "=TODAY()", "=NOW()", "=DATE(2011,7,5)", "=DATE(1904,1,1)", "=HOUR(NOW())",
            "=DATE(1900,2,29)", "=MONTH(60)", "=DAY(59)", "=TIME(-1,60,0)", "=TIME(0,0,86400)", "=SECOND(0.9999999)"
        ];
        var sheet = Worksheet.Create("日历") with
        {
            Cells = formulas.Select((formula, row) => KeyValuePair.Create(new CellAddress(row, 0), new Cell(formula))).ToImmutableDictionary()
        };
        var book = new WorkbookDocument(Guid.NewGuid(), [sheet]) { DateSystem = WorkbookDateSystem.Excel1904 };
        var time = new FixedTimeProvider(new DateTimeOffset(2011, 7, 5, 12, 0, 0, TimeSpan.Zero));
        var calculation = new WorkbookCalculation(book, time);
        Assert.Equal(39267, At(0).Number);
        Assert.Equal(39267.5, At(1).Number);
        Assert.Equal(39267, At(2).Number);
        Assert.Equal(0, At(3).Number);
        Assert.Equal(12, At(4).Number);
        Assert.Equal("#NUM!", At(5).Text);
        Assert.Equal(3, At(6).Number);
        Assert.Equal(29, At(7).Number);
        Assert.Equal(0, At(8).Number);
        Assert.Equal("#NUM!", At(9).Text);
        Assert.Equal(0, At(10).Number);

        FormulaValue At(int row) => calculation.Value(sheet.Id, new CellAddress(row, 0));
    }

    [Fact]
    public async Task DateSystemValidationAndFormatsPersistThroughBothEditableFormats()
    {
        var date = new CellAddress(0, 0);
        var clock = new CellAddress(0, 1);
        var dateRule = new WorksheetValidation(Guid.NewGuid(), new(date, date), WorksheetValidationKind.Date, First: 58, Second: 60);
        var timeRule = new WorksheetValidation(Guid.NewGuid(), new(clock, clock), WorksheetValidationKind.Time, First: 0, Second: 86399d / 86400);
        var sheet = Worksheet.Create("日期与时间");
        await using var session = WorksSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var updates = ImmutableDictionary<CellAddress, Cell?>.Empty
            .Add(date, new("=DATE(1904,2,29)", Style: new CellStyle(NumberFormat: CellNumberFormat.Date)))
            .Add(clock, new("=TIME(12,0,0)", Style: new CellStyle(NumberFormat: CellNumberFormat.Time)));
        var version = Apply(new SetWorkbookDateSystem(WorkbookDateSystem.Excel1904),
            new SetWorksheetValidation(sheet.Id, dateRule), new SetWorksheetValidation(sheet.Id, timeRule), new SetCells(sheet.Id, updates));
        Assert.Throws<WorksSdkException>(() => Apply(new SetCells(sheet.Id, updates.SetItem(clock, new Cell("1")))));
        Assert.Equal(version.Revision, session.GetSnapshot().Revision);

        foreach (var format in new[] { EngineFormat.Works, EngineFormat.Xlsx })
        {
            using var stream = new MemoryStream();
            var saved = await session.SaveCopyAsync(stream, format);
            stream.Position = 0;
            await using var reopened = await WorksSdk.OpenAsync(stream, new WorksOpenOptions("calendar" + DocumentStore.Extension(format)));
            var workbook = Assert.IsType<WorkbookDocument>(reopened.GetSnapshot().Document);
            Assert.Equal(WorkbookDateSystem.Excel1904, workbook.DateSystem);
            Assert.Equal(new[] { dateRule, timeRule }, workbook.Sheets[0].Validations);
            Assert.Empty(reopened.Compatibility);
            Assert.False(saved.Preview.RequiresConfirmation);
            var result = await reopened.CalculateAsync(sheet.Id, new CellRange(date, clock));
            Assert.Equal(new[] { 59d, .5 }, result.Cells.Select(cell => cell.Value.Number));
            Assert.Equal(new[] { "1904-02-29", "12:00:00" }, result.Cells.Select(cell => cell.Display));
        }

        EditResult Apply(params DocumentEdit[] edits)
            => session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "test", [.. edits]));
    }

    private sealed class FixedTimeProvider(DateTimeOffset instant) : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => instant;
    }
}
