using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorkbookDisplayPrecisionTests
{
    [Theory]
    [InlineData(10.005, "0.00", 10.01)]
    [InlineData(-1.005, "0.00", -1.01)]
    [InlineData(1234.567, "\"$\"#,##0.00", 1234.57)]
    [InlineData(0.1234567, "0.0%", 0.123)]
    [InlineData(12345.6789, "0.00E+00", 12300)]
    [InlineData(0.009995, "0.00E+00", 0.01)]
    [InlineData(1.23456789, "# ??/??", 1.2345679012345678)]
    [InlineData(1.249, "# ??/16", 1.25)]
    [InlineData(45292.1234567, "yyyy-mm-dd", 45292.1234567)]
    [InlineData(0.1234567, "hh:mm", 0.1234567)]
    [InlineData(1.1234567, "[ss].00", 1.1234567)]
    [InlineData(1.23456789012345, "General", 1.23456789012345)]
    [InlineData(1.23456789, "@", 1.23456789)]
    [InlineData(-1.234567, "0.0;(0.00)", -1.23)]
    [InlineData(0.0123456, "[>=0.1]0.00;0.0000", 0.01)]
    [InlineData(-1.234567, "[>=0]0.0;0.00", -1.23)]
    [InlineData(-1.234567, "0.0;;0.000", -1.235)]
    [InlineData(1234567.891, "#,##0.0,", 1234600)]
    [InlineData(1234567890.12, "0.00,,", 1234570000)]
    [InlineData(3.1234567, "0.##", 3.12)]
    [InlineData(-0.000001234, "0.000", 0)]
    public void SupportedFormatsMatchExcelStoredNumbers(double input, string format, double expected)
    {
        var value = WorksheetNumberFormatting.ApplyDisplayedPrecision(FormulaValue.Numeric(input), Style(format));
        Assert.Equal(expected, value.Number);
        if (expected == 0) Assert.Equal(0L, BitConverter.DoubleToInt64Bits(value.Number));
    }

    [Fact]
    public async Task NewValuesAndFormattingUpdateTheStoredNumberAndTheDependencyGraph()
    {
        var source = Sheet("Source", ("A1", Numeric("10.005")), ("B1", Numeric("10.005")));
        var report = Sheet("Report", ("A1", new("=SUM(Source!A1:B1)", Style: Style("0.00"))), ("B1", new("=A1*100")));
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [source, report]));
        var calculation = new WorkbookCalculation(ExcelSdk.GetDocument(session));
        Assert.Equal(2001, calculation.Value(report.Id, At("B1")).Number, 10);
        long initialRevision = session.GetSnapshot().Revision;
        Assert.True(ExcelSdk.SetPrecisionAsDisplayed(session, true, initialRevision).Changed);
        Assert.False(ExcelSdk.GetPrecisionAsDisplayed(session, initialRevision));
        Assert.Equal("10.01", Input(session, source.Id, "A1"));
        Assert.Equal("10.01", Input(session, source.Id, "B1"));
        calculation = calculation.WithDocument(ExcelSdk.GetDocument(session));
        Assert.Equal(2002, calculation.Value(report.Id, At("B1")).Number, 10);

        Write(session, source.Id, "A1", Numeric("9.87654"));
        Assert.Equal("9.88", Input(session, source.Id, "A1"));
        Write(session, source.Id, "A1", new("9.88", Style: Style("0.0")));
        Assert.Equal("9.9", Input(session, source.Id, "A1"));
        var before = calculation.WithDocument(ExcelSdk.GetDocument(session));
        Assert.Equal(1991, before.Value(report.Id, At("B1")).Number, 10);
        Write(session, report.Id, "A1", new("=SUM(Source!A1:B1)", Style: Style("0.0")));
        var after = before.WithDocument(ExcelSdk.GetDocument(session));
        Assert.Equal(1990, after.Value(report.Id, At("B1")).Number, 10);
        Assert.True(ExcelSdk.SetPrecisionAsDisplayed(session, false).Changed);
        Assert.Equal("9.9", Input(session, source.Id, "A1"));
        Assert.Equal(1991, after.WithDocument(ExcelSdk.GetDocument(session)).Value(report.Id, At("B1")).Number, 10);
        Assert.True(session.Undo());
        Assert.True(ExcelSdk.GetPrecisionAsDisplayed(session));
    }

    [Fact]
    public async Task ManualCachesRoundInPlaceAndSurviveDisablingUntilTheNextCalculation()
    {
        var sheet = Sheet("Manual", ("A1", Numeric("1.23456")), ("B1", new("=1.23456", Style: Style("0.00"))),
            ("C1", new("=A1+B1", Style: Style("0.00"))));
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        await ExcelSdk.SetCalculationModeAsync(session, WorkbookCalculationMode.Manual);
        ExcelSdk.SetPrecisionAsDisplayed(session, true);
        Assert.Equal(1.23, Read(session, sheet.Id, "A1").Number);
        Assert.Equal(1.23, Read(session, sheet.Id, "B1").Number);
        Assert.Equal(2.47, Read(session, sheet.Id, "C1").Number);
        Assert.True(new WorkbookCalculation(ExcelSdk.GetDocument(session)).Inspect(sheet.Id, At("C1")).NeedsRecalculation);
        ExcelSdk.SetPrecisionAsDisplayed(session, false);
        Assert.Equal(1.23, Read(session, sheet.Id, "B1").Number);
        Assert.Equal(2.47, Read(session, sheet.Id, "C1").Number);
        await ExcelSdk.RecalculateAsync(session);
        Assert.Equal(1.23456, Read(session, sheet.Id, "B1").Number);
        Assert.Equal(2.46456, Read(session, sheet.Id, "C1").Number, 12);
    }

    [Theory]
    [InlineData(Format.Xlsx)]
    [InlineData(Format.Works)]
    public async Task PerDestinationSpillPrecisionAndTheSettingSurviveRoundTrip(Format format)
    {
        var sheet = Sheet("Spill", ("B1", new("=SEQUENCE(3,1,1.23456,0.11111)", Style: Style("0.0"))),
            ("B2", new("", Style: Style("0.00"))), ("E1", new("=SUM(B1#)")));
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        ExcelSdk.SetPrecisionAsDisplayed(session, true);
        Check(session);
        using var bytes = new MemoryStream();
        await session.SaveCopyAsync(bytes, format);
        if (format == Format.Xlsx) Assert.Equal("0", (string?)Part(bytes, "xl/workbook.xml").Descendants()
            .Single(element => element.Name.LocalName == "calcPr").Attribute("fullPrecision"));
        bytes.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("Spill" + DocumentStore.Extension(format)));
        Check(reopened);

        static void Check(WorksSession session)
        {
            Assert.True(ExcelSdk.GetPrecisionAsDisplayed(session));
            var id = ExcelSdk.GetDocument(session).Sheets[0].Id;
            Assert.Equal(1.2, Read(session, id, "B1").Number);
            Assert.Equal(1.35, Read(session, id, "B2").Number);
            Assert.Equal(1.45678, Read(session, id, "B3").Number, 12);
            Assert.Equal(4.00678, Read(session, id, "E1").Number, 12);
        }
    }

    [Fact]
    public async Task TogglingAnImportedWorkbookPatchesItsModeValuesAndFormulaCaches()
    {
        var sheet = Sheet("Precision", ("A1", Numeric("1.23456")), ("B1", new("=A1*10", Style: Style("0.00"))));
        await using var author = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        using var source = new MemoryStream();
        await author.SaveCopyAsync(source, Format.Xlsx);
        source.Position = 0;
        await using var edit = await ExcelSdk.OpenAsync(source, new WorksOpenOptions("Source.xlsx"));
        ExcelSdk.SetPrecisionAsDisplayed(edit, true);
        using var saved = new MemoryStream();
        await edit.SaveCopyAsync(saved, Format.Xlsx);
        var calculation = Part(saved, "xl/workbook.xml").Descendants().Single(element => element.Name.LocalName == "calcPr");
        Assert.Equal("0", (string?)calculation.Attribute("fullPrecision"));
        var cells = Part(saved, "xl/worksheets/sheet1.xml").Descendants().Where(element => element.Name.LocalName == "c").ToDictionary(
            element => (string)element.Attribute("r")!);
        Assert.Equal("1.23", cells["A1"].Elements().Single(element => element.Name.LocalName == "v").Value);
        string cached = cells["B1"].Elements().Single(element => element.Name.LocalName == "v").Value;
        Assert.Equal(12.3, double.Parse(cached, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("A1*10", cells["B1"].Elements().Single(element => element.Name.LocalName == "f").Value);
    }

    [Fact]
    public async Task DisplayPrecisionPreservesLockedConstantsAndCanUndoTheDestructiveSetting()
    {
        var sheet = Sheet("Inputs", ("A1", Numeric("1.23456")),
            ("B1", new("2.34567", Style: Style("0.00") with { Locked = false })),
            ("C1", new("=A1+B1"))) with { Protection = new WorksheetProtection() };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        ExcelSdk.SetPrecisionAsDisplayed(session, true);
        Assert.Equal("1.23456", Input(session, sheet.Id, "A1"));
        Assert.Equal("2.35", Input(session, sheet.Id, "B1"));
        Assert.Equal(3.58456, Read(session, sheet.Id, "C1").Number, 12);
        Assert.True(session.Undo());
        Assert.False(ExcelSdk.GetPrecisionAsDisplayed(session));
        Assert.Equal("2.34567", Input(session, sheet.Id, "B1"));

        Assert.True(session.Redo());
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "precision-test",
            [new SetWorksheetProtection(sheet.Id, null)]));
        Assert.Equal("1.23456", Input(session, sheet.Id, "A1"));
        Assert.Equal(3.58456, Read(session, sheet.Id, "C1").Number, 12);
    }

    private static void Write(WorksSession session, Guid sheet, string address, Cell cell) =>
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "precision-test",
            [new SetCells(sheet, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(At(address), cell))]));

    private static FormulaValue Read(WorksSession session, Guid sheet, string address) =>
        new WorkbookCalculation(ExcelSdk.GetDocument(session)).Value(sheet, At(address));

    private static string Input(WorksSession session, Guid sheet, string address) =>
        ExcelSdk.GetDocument(session).Sheets.Single(candidate => candidate.Id == sheet).Cells[At(address)].Input;

    private static Cell Numeric(string input) => new(input, Style: Style("0.00"));
    private static CellStyle Style(string code) => new() { NumberFormatCode = code };

    private static Worksheet Sheet(string name, params (string Address, Cell Cell)[] cells) =>
        Worksheet.Create(name) with { Cells = cells.ToImmutableDictionary(item => At(item.Address), item => item.Cell) };

    private static CellAddress At(string address) => CellAddress.TryParse(address, out var cell) ? cell : throw new ArgumentException(nameof(address));

    private static XElement Part(MemoryStream package, string path)
    {
        package.Position = 0;
        using var archive = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true);
        using var stream = archive.GetEntry(path)!.Open();
        return XElement.Load(stream);
    }
}
