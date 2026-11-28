using System.Collections.Immutable;
using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using SkiaSharp;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetDateAndConditionalCopyTests
{
    private const string Green = "#ABE0B4";
    private const string Pink = "#F5C8BC";
    private const string Blue = "#D9E8FA";

    [Theory]
    [InlineData(WorkbookDateSystem.Excel1900)]
    [InlineData(WorkbookDateSystem.Excel1904)]
    public void RelativePeriodsFollowLocalDateAndIncludeTimesAndDateText(WorkbookDateSystem dateSystem)
    {
        var clock = new TestClock(new(2024, 1, 1, 4, 30, 0, TimeSpan.Zero), TimeSpan.FromHours(-5));
        var day = new DateOnly(2023, 12, 31);
        var cases = Enum.GetValues<WorksheetDatePeriod>();
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        var rules = ImmutableArray.CreateBuilder<WorksheetConditionalFormat>();
        const int first = -65, last = 35, count = last - first + 1;
        for (int column = 0; column < cases.Length; column++)
        {
            int field = column;
            for (int delta = first; delta <= last; delta++)
                cells[new(delta - first, field)] = Number(Serial(day.AddDays(delta), dateSystem) + .875);
            cells[new(count, field)] = new(Serial(day, dateSystem).ToString(CultureInfo.InvariantCulture), CellValueKind.Text);
            cells[new(count + 1, field)] = new("2023-12-31", CellValueKind.Text);
            cells[new(count + 2, field)] = new("=NA()");
            cells[new(count + 4, field)] = new("TRUE", CellValueKind.Boolean);
            rules.Add(Rule(new(new(0, field), new(count + 4, field)), new DatePeriodCondition(cases[field]), new(Fill: Green)));
        }

        var sheet = Worksheet.Create("Calendar") with { Cells = cells.ToImmutable(), ConditionalFormats = rules.ToImmutable() };
        var calc = new WorkbookCalculation(new WorkbookDocument(Guid.NewGuid(), [sheet]) { DateSystem = dateSystem }, clock);
        for (int column = 0; column < cases.Length; column++)
        {
            var (start, end) = cases[column] switch
            {
                WorksheetDatePeriod.Yesterday => (-1, -1),
                WorksheetDatePeriod.Today => (0, 0),
                WorksheetDatePeriod.Tomorrow => (1, 1),
                WorksheetDatePeriod.LastSevenDays => (-6, 0),
                WorksheetDatePeriod.LastWeek => (-7, -1),
                WorksheetDatePeriod.ThisWeek => (0, 6),
                WorksheetDatePeriod.NextWeek => (7, 13),
                WorksheetDatePeriod.LastMonth => (-60, -31),
                WorksheetDatePeriod.ThisMonth => (-30, 0),
                _ => (1, 31)
            };
            for (int delta = first; delta <= last; delta++)
                Assert.Equal(delta >= start && delta <= end, IsFilled(delta - first, column));
            Assert.Equal(start <= 0 && end >= 0, IsFilled(count, column));
            Assert.Equal(start <= 0 && end >= 0, IsFilled(count + 1, column));
            for (int row = count + 2; row <= count + 4; row++) Assert.False(IsFilled(row, column));
        }

        bool IsFilled(int row, int column) => calc.DisplayStyle(sheet.Id, new(row, column))?.Fill == Green;
    }

    [Fact]
    public async Task CopyRebasesThreeReferenceKindsAndPreservesRulesOutsideTheDestination()
    {
        var sheet = CopySheet();
        var original = sheet.ConditionalFormats;
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var copy = new CopyWorksheetConditionalFormats(sheet.Id, Area("A3", "A5"), sheet.Id, Address("E3"), Guid.NewGuid());
        var preview = ExcelSdk.PreviewConditionalFormatCopy(session, copy);
        Assert.Equal(new WorksheetConditionalFormatCopyPreview(Area("E3", "E5"), 2, 1), preview);
        var effect = ExcelSdk.CopyConditionalFormats(session, copy, expectedRevision: 0);
        Assert.True(effect.Changed);
        Assert.Equal(effect, ExcelSdk.CopyConditionalFormats(session, copy, expectedRevision: 0));
        var after = ExcelSdk.GetDocument(session);
        var rules = ExcelSdk.GetConditionalFormats(session, sheet.Id);
        Assert.Equal(5, rules.Length);
        Assert.Equal("=AND(E3>$H$1,$B3>0,E$1>0)", Assert.IsType<FormulaCondition>(rules[0].Condition).Formula);
        Assert.Equal("=E3>=40", Assert.IsType<FormulaCondition>(rules[1].Condition).Formula);
        Assert.Equal([Area("E3", "E5")], rules[0].Areas.ToArray());
        Assert.True(rules[0].StopIfTrue);
        Assert.Equal(original.Select(rule => rule.Id), rules.Skip(2).Select(rule => rule.Id));
        Assert.Equal([Area("E6", "E7"), Area("G10", "G10")], rules[4].Areas.ToArray());
        Assert.Equal("=E6>0", Assert.IsType<FormulaCondition>(rules[4].Condition).Formula);
        var calc = new WorkbookCalculation(after);
        Assert.Equal(48, calc.Value(sheet.Id, Address("E4")).Number);
        Assert.Equal(Pink, calc.DisplayStyle(sheet.Id, Address("E4"))?.Fill);
        Assert.Null(calc.DisplayStyle(sheet.Id, Address("E4"))?.Color);
        Assert.Equal(Blue, calc.DisplayStyle(sheet.Id, Address("E6"))?.Fill);
        Assert.Same(sheet.Cells, after.Sheets.Single().Cells);
        Assert.True(session.Undo());
        Assert.Equal(original, ExcelSdk.GetConditionalFormats(session, sheet.Id));
        Assert.True(session.Redo());
        Assert.Equal(rules, ExcelSdk.GetConditionalFormats(session, sheet.Id));
    }

    [Fact]
    public void CopyToOtherWorksheetIncludesOnlyIntersectingAreasAndHonorsProtection()
    {
        var source = CopySheet();
        var target = Worksheet.Create("November") with { Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(Address("D5"), Number(42)) };
        var workbook = new WorkbookDocument(Guid.NewGuid(), [source, target]);
        var command = new CopyWorksheetConditionalFormats(source.Id, Area("A5", "A8"), target.Id, Address("D5"), Guid.NewGuid());
        var session = DocumentSession.FromDocument(workbook);
        Assert.Equal(Area("D5", "D8"), command.Preview(workbook).Destination);
        Assert.True(session.Execute(command).Changed);
        var updated = (WorkbookDocument)session.Snapshot.Document;
        Assert.Same(source, updated.Sheets[0]);
        Assert.Equal(Area("D5", "D6"), Assert.Single(updated.Sheets[1].ConditionalFormats[0].Areas));
        Assert.Equal("=AND(D5>$H$1,$B5>0,D$1>0)", Assert.IsType<FormulaCondition>(updated.Sheets[1].ConditionalFormats[0].Condition).Formula);
        var protectedBook = workbook with { Sheets = [source, target with { Protection = new WorksheetProtection() }] };
        Assert.Throws<SpreadsheetProtectionException>(() => command.Preview(protectedBook));
        Assert.Throws<SpreadsheetProtectionException>(() => DocumentSession.FromDocument(protectedBook).Execute(command));
        Assert.Throws<ArgumentOutOfRangeException>(() => (command with { Destination = new(CellAddress.RowCount - 1, 0) }).Preview(workbook));
    }

    [Fact]
    public async Task DatePresetAndCopyRoundTripThroughNativeExcelAndJwork()
    {
        var sheet = CopySheet();
        var date = Rule(Area("J2", "J8"), new DatePeriodCondition(WorksheetDatePeriod.LastSevenDays), new(Fill: Green, Bold: true), stop: true);
        sheet = sheet with { ConditionalFormats = sheet.ConditionalFormats.Add(date) };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        ExcelSdk.CopyConditionalFormats(session, new(sheet.Id, Area("J4", "J5"), sheet.Id, Address("K4"), Guid.NewGuid()));
        var expected = ExcelSdk.GetConditionalFormats(session, sheet.Id);
        foreach (var format in new[] { WorksFormat.Xlsx, WorksFormat.Works })
        {
            using var output = new MemoryStream();
            await session.SaveCopyAsync(output, format);
            byte[] bytes = output.ToArray();
            if (format == WorksFormat.Xlsx)
            {
                using (var xl = SpreadsheetDocument.Open(new MemoryStream(bytes), false))
                    Assert.Empty(new OpenXmlValidator().Validate(xl));
                using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
                using var stream = archive.GetEntry("xl/worksheets/sheet1.xml")!.Open();
                var xml = XDocument.Load(stream);
                var dates = xml.Descendants(xml.Root!.Name.Namespace + "cfRule").Where(item => (string?)item.Attribute("type") == "timePeriod").ToArray();
                Assert.Equal(2, dates.Length);
                Assert.All(dates, item => Assert.Equal("last7Days", (string?)item.Attribute("timePeriod")));
                Assert.Contains("FLOOR(K4,1)", dates[0].Value, StringComparison.Ordinal);
            }
            await using var reopened = await ExcelSdk.OpenAsync(new MemoryStream(bytes), new WorksOpenOptions("calendar" + DocumentStore.Extension(format)));
            Assert.Empty(reopened.Compatibility);
            var actual = ExcelSdk.GetConditionalFormats(reopened, sheet.Id);
            Assert.Equal(expected.Select(rule => rule.Id), actual.Select(rule => rule.Id));
            Assert.Equal(expected.Select(rule => rule.Condition), actual.Select(rule => rule.Condition));
            Assert.Equal(expected.Select(rule => rule.StopIfTrue), actual.Select(rule => rule.StopIfTrue));
            Assert.Equal(expected.Select(rule => rule.Format), actual.Select(rule => rule.Format));
        }
    }

    [Fact]
    public async Task FixedPageUsesTheSelectedDateAndKeepsTheDocumentText()
    {
        var date = new DateOnly(2025, 2, 1);
        var sheet = Worksheet.Create("Appointments") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(Address("A1"), new("Appointments"))
                .Add(Address("A2"), Number(Serial(date, WorkbookDateSystem.Excel1900)) with { Style = new(NumberFormat: CellNumberFormat.Date) }),
            ConditionalFormats = [Rule(Area("A2", "A2"), new DatePeriodCondition(WorksheetDatePeriod.Today), new(Fill: Green))],
            PrintSettings = new WorksheetPrintSettings()
        };
        var snapshot = new DocumentSnapshot(0, new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var instant = new DateTimeOffset(2025, 2, 1, 11, 30, 0, TimeSpan.FromHours(8));
        Assert.True(await FillOn(instant));
        Assert.False(await FillOn(instant.AddDays(1)));
        var pdf = await DocumentOutput.RenderPdfAsync(snapshot, "Schedule", instant, CancellationToken.None);
        string text = await DocumentOutput.ReadPdfTextAsync(ImmutableArray.Create(pdf.Bytes), 1);
        Assert.Contains("Appointments", text, StringComparison.Ordinal);
        Assert.Contains("2025-02-01", text, StringComparison.Ordinal);

        async Task<bool> FillOn(DateTimeOffset at)
        {
            using var image = new MemoryStream();
            await DocumentOutput.RenderPagePngAsync(snapshot, image, new PngPageOptions(Dpi: 96, CalculationTime: at));
            using var bitmap = SKBitmap.Decode(image.ToArray());
            return bitmap.Pixels.Contains(new SKColor(0xAB, 0xE0, 0xB4));
        }
    }

    [Fact]
    public void IncrementalFormattingTracksFormulaRangesAndCachedStatisticsAcrossSheets()
    {
        var limits = Worksheet.Create("Limits") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(Address("A1"), Number(11))
                .Add(Address("B1"), Number(50)).Add(Address("C1"), Number(0))
        };
        var sheet = Worksheet.Create("Accounts") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(Address("A2"), Number(1)).Add(Address("A3"), Number(1))
                .Add(Address("C2"), new("=Limits!$B$1")).Add(Address("C3"), Number(75))
                .Add(Address("D2"), Number(60)).Add(Address("D3"), Number(40)),
            ConditionalFormats =
            [
                Rule(Area("A2", "A3"), new FormulaCondition("=COUNTIF(Limits!$A$1:$A$3,\">10\")>0"), new(Fill: Green)),
                Rule(Area("C2", "C3"), new AverageValueCondition(), new(Fill: Blue)),
                Rule(Area("D2", "D3"), new DataBarCondition(
                    new(WorksheetThresholdKind.Formula) { Formula = "=Limits!$C$1" }, new(WorksheetThresholdKind.Number, 100),
                    "#3484A3", 0, 100), new())
            ]
        };
        var current = new WorkbookDocument(Guid.NewGuid(), [sheet, limits]);
        var calc = new WorkbookCalculation(current);
        string[] addresses = ["A2", "A3", "C2", "C3", "D2", "D3"];
        foreach (var address in addresses) _ = Appearance(address);
        Assert.Equal(Green, Appearance("A2").Style?.Fill);
        Assert.Equal(Blue, Appearance("C3").Style?.Fill);
        Assert.Equal(.6, Appearance("D2").DataBar!.End, 9);

        Change("H5", 9);
        CheckReuse(6, 0, 2);
        Change("A1", 0);
        CheckReuse(4, 2, 2);
        Assert.Null(Appearance("A2").Style?.Fill);
        Assert.Null(Appearance("A3").Style?.Fill);
        Change("B1", 85);
        CheckReuse(4, 2, 1);
        Assert.Equal(Blue, Appearance("C2").Style?.Fill);
        Assert.Null(Appearance("C3").Style?.Fill);
        Change("C1", -20);
        CheckReuse(4, 2, 1);
        Assert.Equal(2d / 3, Appearance("D2").DataBar!.End, 9);

        void Change(string cell, int number)
        {
            var edited = current.Sheets[1];
            current = current with { Sheets = current.Sheets.SetItem(1, edited with { Cells = edited.Cells.SetItem(Address(cell), Number(number)) }) };
            calc = calc.WithDocument(current);
        }

        WorksheetCellAppearance Appearance(string address) => calc.GetCellAppearance(sheet.Id, Address(address));
        void CheckReuse(int appearances, int invalidated, int metrics)
        {
            var stats = calc.DependencyStatistics;
            Assert.Equal(appearances, stats.ReusedConditionalAppearances);
            Assert.Equal(invalidated, stats.InvalidatedConditionalAppearances);
            Assert.Equal(metrics, stats.ReusedConditionalMetrics);
        }
    }

    [Fact]
    public void CrossingMidnightInvalidatesDateRulesAndKeepsIndependentAppearance()
    {
        var clock = new TestClock(new(2025, 2, 1, 23, 59, 0, TimeSpan.Zero), TimeSpan.Zero);
        var sheet = Worksheet.Create("Daily") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(Address("A1"), Number(Serial(new(2025, 2, 1), WorkbookDateSystem.Excel1900)))
                .Add(Address("B1"), Number(2)),
            ConditionalFormats =
            [
                Rule(Area("A1", "A1"), new DatePeriodCondition(WorksheetDatePeriod.Today), new(Fill: Green)),
                Rule(Area("B1", "B1"), new CellValueCondition(WorksheetValidationOperator.Greater, 1), new(Fill: Blue))
            ]
        };
        var workbook = new WorkbookDocument(Guid.NewGuid(), [sheet]);
        var calc = new WorkbookCalculation(workbook, clock);
        Assert.Equal(Green, calc.DisplayStyle(sheet.Id, Address("A1"))?.Fill);
        Assert.Equal(Blue, calc.DisplayStyle(sheet.Id, Address("B1"))?.Fill);
        clock.Now = clock.Now.AddMinutes(2);
        calc = calc.WithDocument(workbook);
        Assert.Equal(1, calc.DependencyStatistics.ReusedConditionalAppearances);
        Assert.Equal(1, calc.DependencyStatistics.InvalidatedConditionalAppearances);
        Assert.Null(calc.DisplayStyle(sheet.Id, Address("A1"))?.Fill);
        Assert.Equal(Blue, calc.DisplayStyle(sheet.Id, Address("B1"))?.Fill);
    }

    private static Worksheet CopySheet()
    {
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        for (int row = 2; row <= 7; row++)
        {
            cells[Address($"A{row}")] = Number(row * 10);
            cells[Address($"B{row}")] = Number(8);
            cells[Address($"E{row}")] = Number(row * 12);
        }
        cells[Address("E1")] = Number(1);
        cells[Address("H1")] = Number(25);
        return Worksheet.Create("Timeline") with
        {
            Cells = cells.ToImmutable(),
            ConditionalFormats =
            [
                Rule(Area("A2", "A6"), new FormulaCondition("=AND(A2>$H$1,$B2>0,A$1>0)"), new(Fill: Pink), stop: true),
                Rule(Area("A2", "A6"), new FormulaCondition("=A2>=40"), new(Color: "#712C43")),
                Rule(Area("E3", "E7"), new FormulaCondition("=E3>0"), new(Fill: Blue, Bold: true))
                    with { Areas = [Area("E3", "E7"), Area("G10", "G10")] }
            ]
        };
    }

    private static WorksheetConditionalFormat Rule(CellRange area, WorksheetCondition condition,
        ConditionalCellFormat style, bool stop = false) => new(Guid.NewGuid(), [area], condition, style, stop);
    private static double Serial(DateOnly date, WorkbookDateSystem system) =>
        WorkbookCalendar.TryGetSerial(date, default, system, out var serial) ? serial : throw new ArgumentOutOfRangeException(nameof(date));
    private static CellRange Area(string first, string last) => new(Address(first), Address(last));
    private static CellAddress Address(string input) => CellAddress.TryParse(input, out var address) ? address : throw new ArgumentException(input);
    private static Cell Number(double number) => new(number.ToString("R", CultureInfo.InvariantCulture), CellValueKind.Number);

    private sealed class TestClock(DateTimeOffset instant, TimeSpan offset) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = instant;
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone { get; } = TimeZoneInfo.CreateCustomTimeZone("Workbook test", offset, "Workbook test", "Workbook test");
    }
}
