using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorkbookExtendedCalendarTests
{
    [Theory]
    [InlineData("=WORKDAY(DATE(2024,5,24),1,DATE(2024,5,27))", 45440)]
    [InlineData("=WORKDAY(DATE(2024,5,27),-1)", 45436)]
    [InlineData("=WORKDAY(DATE(2024,5,25),0,NA())", 45437)]
    [InlineData("=WORKDAY.INTL(DATE(2024,5,24),4.9,7)", 45441)]
    [InlineData("=WORKDAY.INTL(0,1,\"0000011\")", 2)]
    [InlineData("=NETWORKDAYS(45446,45436,{45439,45439.75,45444})", -6)]
    [InlineData("=NETWORKDAYS.INTL(45436,45446,\"1111111\")", 0)]
    [InlineData("=NETWORKDAYS.INTL(45436,45446,\"0100001\")", 8)]
    [InlineData("=DAYS(61,59)", 2)]
    [InlineData("=DAYS(59.9,60.1)", -1)]
    [InlineData("=EDATE(DATE(2024,1,31)+0.5,1)", 45351)]
    [InlineData("=EDATE(60,0)", 59)]
    [InlineData("=EOMONTH(DATE(2024,3,15),-1.9)", 45351)]
    [InlineData("=EOMONTH(60,0)", 59)]
    [InlineData("=DATEDIF(DATE(2024,2,29),DATE(2025,2,28),\"YM\")", 11)]
    [InlineData("=DATEDIF(DATE(2024,2,29),DATE(2025,2,28),\"YD\")", 365)]
    [InlineData("=DATEDIF(DATE(2024,1,31),DATE(2024,2,29),\"MD\")", 29)]
    [InlineData("=DAYS360(DATE(2024,2,29),DATE(2024,3,31))", 30)]
    [InlineData("=DAYS360(DATE(2024,2,29),DATE(2024,3,31),TRUE)", 31)]
    [InlineData("=YEARFRAC(DATE(2024,2,29),DATE(2024,3,31),0)", 0.0861111111111111)]
    [InlineData("=YEARFRAC(DATE(2024,2,29),DATE(2025,2,28),1)", 0.997267759562842)]
    [InlineData("=YEARFRAC(DATE(2019,1,1),DATE(2024,7,1),1)", 5.4963503649635)]
    [InlineData("=YEARFRAC(59,61,2)", 0.00555555555555556)]
    [InlineData("=YEARFRAC(59,61,3)", 0.00547945205479452)]
    [InlineData("=YEARFRAC(61,59,4)", 0.00833333333333333)]
    [InlineData("=INDEX(WORKDAY(45436,{1;2;3}),2)", 45440)]
    [InlineData("=DATEDIF(DATE(2019,1,1),DATE(2024,7,1),\"YD\")", 181)]
    [InlineData("=DATEDIF(DATE(2020,2,29),DATE(2021,3,1),\"YD\")", 0)]
    [InlineData("=YEARFRAC(59,60,0)", -0.00277777777777778)]
    public void Excel1900ResultsMatchTheReference(string formula, double expected)
    {
        var value = Value(formula);
        Assert.Equal(FormulaValueKind.Number, value.Kind);
        Assert.Equal(expected, value.Number, 10);
    }

    [Theory]
    [InlineData("=WORKDAY.INTL(0,1)", 3)]
    [InlineData("=WORKDAY.INTL(1,-1)", 0)]
    [InlineData("=EDATE(1,-1)", -30)]
    [InlineData("=EOMONTH(1,-1)", -1)]
    [InlineData("=EOMONTH(59,0)", 59)]
    [InlineData("=DATEVALUE(\"1904-01-01\")", 0)]
    [InlineData("=EDATE(\"5\",1)", -1426)]
    [InlineData("=WORKDAY(\"45436\",4)", 43980)]
    [InlineData("=NETWORKDAYS(DATE(2024,5,24),DATE(2024,6,3),\"2024-05-27\")", 7)]
    public void Excel1904UsesItsOwnSerials(string formula, double expected)
        => Assert.Equal(FormulaValue.Numeric(expected), Value(formula, WorkbookDateSystem.Excel1904));

    [Theory]
    [InlineData("=WORKDAY.INTL(10,1,\"1111111\")", "#VALUE!")]
    [InlineData("=WORKDAY.INTL(10,1,\"000011A\")", "#VALUE!")]
    [InlineData("=WORKDAY.INTL(10,1,8)", "#NUM!")]
    [InlineData("=WORKDAY(1,-1)", "#NUM!")]
    [InlineData("=WORKDAY(15,999999999)", "#NUM!")]
    [InlineData("=NETWORKDAYS(10,20,NA())", "#N/A")]
    [InlineData("=NETWORKDAYS(10,20,\"unknown\")", "#VALUE!")]
    [InlineData("=NETWORKDAYS(10,20,-0.5)", "#NUM!")]
    [InlineData("=DATEVALUE(45436)", "#VALUE!")]
    [InlineData("=DATEVALUE(\"2023-02-29\")", "#VALUE!")]
    [InlineData("=EDATE(2958465,1)", "#NUM!")]
    [InlineData("=YEARFRAC(10,20,-1)", "#NUM!")]
    [InlineData("=DATEDIF(20,10,\"Y\")", "#NUM!")]
    public void ErrorsPreserveTheMeaningOfTheArgument(string formula, string expected)
        => Assert.Equal(FormulaValue.Error(expected), Value(formula));

    [Fact]
    public void DateTextUsesTheRegionAndTheCalculationClock()
    {
        using var culture = new CultureScope("en-GB");
        Assert.Equal(FormulaValue.Numeric(WorkbookCalendar.DateSerial(new(2032, 7, 5), WorkbookDateSystem.Excel1900)),
            Value("=DATEVALUE(\"05/07\")"));
        Assert.Equal(FormulaValue.Numeric(WorkbookCalendar.DateSerial(new(2024, 7, 5), WorkbookDateSystem.Excel1900)),
            Value("=DATEVALUE(\"05/07/2024 09:00\")"));
        Assert.Equal(FormulaValue.Numeric(60), Value("=DATEVALUE(\"1900-02-29\")"));
        Assert.Equal(0.0520833333333333, Value("=TIMEVALUE(\"25:15\")").Number, 13);

        using var chinese = new CultureScope("zh-CN");
        Assert.Equal(FormulaValue.Numeric(37375), Value("=DATEVALUE(\"2/4/29\")"));
        Assert.Equal(FormulaValue.Numeric(45351), Value("=DATEVALUE(\"2024年2月29日\")"));
    }

    [Fact]
    public async Task DateFormulasSpillAndReactToHolidayChangesThroughNormalEditing()
    {
        var holidays = Worksheet.Create("Bank Holidays") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(new(0, 0), new("45439", CellValueKind.Number))
                .Add(new(1, 0), new("45439.75", CellValueKind.Number))
                .Add(new(2, 0), new("45444", CellValueKind.Number))
        };
        var calendar = Worksheet.Create("Schedule");
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [calendar, holidays]));
        var inputs = ImmutableDictionary<CellAddress, WorksheetCellInput>.Empty
            .Add(new(0, 0), new("=WORKDAY(45436,{1;2;3},'Bank Holidays'!A1:A3)"))
            .Add(new(0, 1), new("=NETWORKDAYS.INTL(45436,45446,, 'Bank Holidays'!A1:A3)"));
        ExcelSdk.ApplyWorksheetGroupEdit(session, ExcelSdk.PreviewWorksheetGroupInput(session, [calendar.Id], inputs));
        Assert.Equal(CellNumberFormat.Date, Current().Sheets[0].Cells[new(0, 0)].Style?.NumberFormat);
        Assert.Null(Current().Sheets[0].Cells[new(0, 1)].Style);
        Check(45440, 45441, 45442, 6);

        var edits = ImmutableDictionary<CellAddress, WorksheetCellInput>.Empty
            .Add(new(0, 0), new("45440"))
            .Add(new(1, 0), new("45440.75"));
        ExcelSdk.ApplyWorksheetGroupEdit(session, ExcelSdk.PreviewWorksheetGroupInput(session, [holidays.Id], edits));
        Check(45439, 45441, 45442, 6);
        Assert.True(session.Undo());
        Check(45440, 45441, 45442, 6);

        WorkbookDocument Current() => Assert.IsType<WorkbookDocument>(session.GetSnapshot().Document);

        void Check(double first, double second, double third, double count)
        {
            var result = new WorkbookCalculation(Current());
            Assert.Equal(FormulaValue.Numeric(first), result.Value(calendar.Id, new(0, 0)));
            Assert.Equal(FormulaValue.Numeric(second), result.Value(calendar.Id, new(1, 0)));
            Assert.Equal(FormulaValue.Numeric(third), result.Value(calendar.Id, new(2, 0)));
            Assert.Equal(FormulaValue.Numeric(count), result.Value(calendar.Id, new(0, 1)));
        }
    }

    [Theory]
    [InlineData(EngineFormat.Xlsx)]
    [InlineData(EngineFormat.Ods)]
    [InlineData(EngineFormat.Works)]
    public async Task NativeEditableFormatsKeepCalendarFormulasAndTheDateSystem(EngineFormat format)
    {
        const string localized = "=ARBEITSTAG.INTL(43974;1;\"0000011\";43977)";
        Assert.True(WorkbookCalculation.TryCanonicalFormula(localized, WorksheetFormulaLocale.DeDe, out string canonical));
        Assert.Equal("=WORKDAY.INTL(43974,1,\"0000011\",43977)", canonical);
        Assert.Equal(localized, WorkbookCalculation.LocalizeFormula(canonical, WorksheetFormulaLocale.DeDe));
        var sheet = Worksheet.Create("Calendar") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(new(0, 0), new(canonical, Style: new CellStyle(NumberFormat: CellNumberFormat.Date)))
                .Add(new(0, 1), new("=DAYS(A1,43974)"))
                .Add(new(0, 2), new("=YEARFRAC(0,60,4)"))
                .Add(new(0, 3), new("=DATEDIF(0,60,\"D\")"))
                .Add(new(0, 4), new("=DAYS360(59,60,TRUE())"))
        };
        var book = new WorkbookDocument(Guid.NewGuid(), [sheet]) { DateSystem = WorkbookDateSystem.Excel1904 };
        await using var session = ExcelSdk.FromDocument(book);
        using var content = new MemoryStream();
        await session.SaveCopyAsync(content, format);
        content.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(content, new WorksOpenOptions("calendar" + DocumentStore.Extension(format)));
        var model = Assert.IsType<WorkbookDocument>(reopened.GetSnapshot().Document);
        var grid = Assert.Single(model.Sheets);
        Assert.Equal(book.DateSystem, model.DateSystem);
        var calculation = new WorkbookCalculation(model);
        var original = new WorkbookCalculation(book);
        foreach (var (address, formula) in sheet.Cells)
        {
            Assert.Equal(formula.Input, grid.Cells[address].Input);
            Assert.Equal(original.Value(sheet.Id, address), calculation.Value(grid.Id, address));
        }
    }

    private static FormulaValue Value(string formula, WorkbookDateSystem system = WorkbookDateSystem.Excel1900)
    {
        var address = new CellAddress(0, 0);
        var sheet = Worksheet.Create("Calendar") with { Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(address, new(formula)) };
        var book = new WorkbookDocument(Guid.NewGuid(), [sheet]) { DateSystem = system };
        return new WorkbookCalculation(book, new FixedClock()).Value(sheet.Id, address);
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2032, 7, 1, 0, 0, 0, TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class CultureScope : IDisposable
    {
        private readonly CultureInfo _previous = CultureInfo.CurrentCulture;
        internal CultureScope(string name) => CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);
        public void Dispose() => CultureInfo.CurrentCulture = _previous;
    }
}
