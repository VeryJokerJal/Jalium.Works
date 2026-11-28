using System.Collections.Immutable;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using SkiaSharp;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetDataBarTests
{
    private static readonly WorksheetDataBarOptions Palette = new(false, NegativeFillColor: "#C84E8C",
        BorderColor: "#125B83", NegativeBorderColor: "#761A5B", AxisColor: "#4244A0");

    [Fact]
    public void SignedBarsUseHiddenSamplesAndProjectAxisDirectionAndDecoration()
    {
        var sheet = BuildSheet() with { ManuallyHiddenRows = [6] };
        var calculation = new WorkbookCalculation(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var left = Appearance("A2").DataBar!;
        Assert.Equal(0, left.Start, 9);
        Assert.Equal(.25, left.End, 9);
        Assert.Equal(.25, left.Axis!.Value, 9);
        Assert.Equal("#C84E8C", left.Color);
        Assert.Equal("#761A5B", left.BorderColor);
        Assert.Equal("#4244A0", left.AxisColor);
        Assert.True(left.OriginAtEnd);
        Assert.Equal(.625, Appearance("A6").DataBar!.End, 9);
        Assert.False(Appearance("A6").ShowValue);

        var centered = Appearance("B2").DataBar!;
        Assert.Equal(.5, centered.Start, 9);
        Assert.Equal(2d / 3, centered.End, 9);
        Assert.Equal(.5, centered.Axis!.Value, 9);
        Assert.True(centered.Gradient);
        Assert.False(centered.OriginAtEnd);
        var zero = Appearance("B4").DataBar!;
        Assert.Equal(zero.Start, zero.End);
        Assert.Equal(.5, zero.Axis);

        var unipolar = Appearance("C3").DataBar!;
        Assert.Equal(0, unipolar.Start, 9);
        Assert.Equal(.125, unipolar.End, 9);
        Assert.Equal("#3EA1C5", unipolar.Color);
        Assert.Equal("#125B83", unipolar.BorderColor);
        Assert.Null(unipolar.Axis);
        Assert.Equal(.25, Appearance("C4").DataBar!.End, 9);
        Assert.Null(Appearance("A8").DataBar);
        Assert.Null(Appearance("A9").DataBar);
        Assert.Null(Appearance("A10").DataBar);
        Assert.True(Appearance("A10").ShowValue);

        var rtl = sheet with { RightToLeft = true };
        var rtlCalculation = new WorkbookCalculation(new WorkbookDocument(Guid.NewGuid(), [rtl]));
        var context = rtlCalculation.GetCellAppearance(rtl.Id, Address("A2")).DataBar!;
        Assert.Equal(.75, context.Axis);
        Assert.Equal(1, context.End);
        Assert.False(context.OriginAtEnd);

        WorksheetCellAppearance Appearance(string address) => calculation.GetCellAppearance(sheet.Id, Address(address));
    }

    [Fact]
    public void AutomaticLimitsIncludeValuesInCalculatedCells()
    {
        var sheet = Worksheet.Create("Projected scores") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(Address("A2"), new("=SEQUENCE(4,1,-20,20)")),
            ConditionalFormats = [Rule(0, Palette)]
        };
        var calculation = new WorkbookCalculation(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var projected = calculation.GetCellAppearance(sheet.Id, Address("A4")).DataBar!;
        Assert.Equal(1d / 3, projected.Axis!.Value, 9);
        Assert.Equal(2d / 3, projected.End, 9);
    }

    [Fact]
    public async Task LinkedXlsxRuleAndJworkKeepBoundsColorsAndSheetDirection()
    {
        var sheet = BuildSheet() with { RightToLeft = true, FrozenPane = new(1, 0) };
        var extra = new WorksheetConditionalFormat(Guid.NewGuid(), [new(Address("I2"), Address("I9"))],
            new IconSetCondition(WorksheetIconSet.Stars, WorksheetIconSets.DefaultThresholds(WorksheetIconSet.Stars)), new());
        sheet = sheet with { ConditionalFormats = sheet.ConditionalFormats.Insert(1, extra) };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        foreach (var format in new[] { WorksFormat.Xlsx, WorksFormat.Works })
        {
            using var bytes = new MemoryStream();
            await session.SaveCopyAsync(bytes, format);
            bytes.Position = 0;
            if (format == WorksFormat.Xlsx)
            {
                VerifyXlsx(bytes.ToArray(), sheet.ConditionalFormats[0].Id);
                // Numeric fallback values can be absent in native workbooks that link to an x14 rule.
                RemoveClassicFallbackValue(bytes);
                bytes.Position = 0;
            }
            await using var reopened = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("sales" + DocumentStore.Extension(format)));
            Assert.Empty(reopened.Compatibility);
            var imported = ExcelSdk.GetDocument(reopened).Sheets.Single();
            Assert.True(imported.RightToLeft);
            Assert.Equal(sheet.FrozenPane, imported.FrozenPane);
            Assert.Equal(sheet.ConditionalFormats.Select(rule => rule.Id), imported.ConditionalFormats.Select(rule => rule.Id));
            Assert.Equal(sheet.ConditionalFormats.Select(rule => rule.Condition).OfType<DataBarCondition>(),
                imported.ConditionalFormats.Select(rule => rule.Condition).OfType<DataBarCondition>());
            Assert.IsType<IconSetCondition>(imported.ConditionalFormats[1].Condition);
        }
    }

    [Fact]
    public async Task AbsoluteFormulaThresholdsRecalculateAndMoveWithTheirDependencies()
    {
        var sheet = BuildSheet();
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        Assert.Equal(5d / 7, Bar("D6").End, 9);
        Edit(new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(Address("H2"), Numeric(180))));
        Assert.Equal(5d / 12, Bar("D6").End, 9);
        Edit(new InsertWorksheetAxis(sheet.Id, WorksheetAxis.Row, 0, 1));
        var edited = (DataBarCondition)ExcelSdk.GetDocument(session).Sheets[0].ConditionalFormats[3].Condition;
        Assert.Equal("=$H$2", edited.Minimum.Formula);
        Assert.Equal("=$H$3+20", edited.Maximum.Formula);
        Assert.Equal(5d / 12, Bar("D7").End, 9);
        Edit(new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(Address("H3"), new("=NA()"))));
        Assert.Null(BarOrNull("D7"));

        WorksheetDataBar? BarOrNull(string address) => new WorkbookCalculation(ExcelSdk.GetDocument(session))
            .GetCellAppearance(sheet.Id, Address(address)).DataBar;
        WorksheetDataBar Bar(string address) => Assert.IsType<WorksheetDataBar>(BarOrNull(address));
        void Edit(DocumentEdit edit) => session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "test", [edit]));
    }

    [Fact]
    public async Task PngPaintsBothBordersAndGradientWithPdfTextStillSearchable()
    {
        var sheet = BuildSheet();
        sheet = sheet with
        {
            PrintSettings = new WorksheetPrintSettings(),
            Cells = sheet.Cells.SetItem(Address("D7"), sheet.Cells[Address("D7")] with { Input = "99" })
        };
        var snapshot = new DocumentSnapshot(0, new WorkbookDocument(Guid.NewGuid(), [sheet]));
        using var stream = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(snapshot, stream, new PngPageOptions(Dpi: 216));
        using var pixels = SKBitmap.Decode(stream.ToArray());
        Assert.Contains(new SKColor(0x76, 0x1A, 0x5B), pixels.Pixels);
        Assert.Contains(new SKColor(0x12, 0x5B, 0x83), pixels.Pixels);
        Assert.Contains(new SKColor(0x42, 0x44, 0xA0), pixels.Pixels);
        Assert.True(pixels.Pixels.Where(color => color.Blue > 200 && color.Red is > 80 and < 220 &&
            color.Blue - color.Red > 30 && color.Green > 160).Distinct().Count() > 12);

        var pdf = await DocumentOutput.RenderPdfAsync(snapshot, "Data bars");
        Assert.Contains("/ShadingType 2", Encoding.Latin1.GetString(pdf.Bytes));
        string text = await DocumentOutput.ReadPdfTextAsync(ImmutableArray.CreateRange(pdf.Bytes), 1);
        Assert.Contains(60d.ToString("N2", CultureInfo.CurrentCulture), text, StringComparison.Ordinal);
        Assert.DoesNotContain("120", text, StringComparison.Ordinal);
        Assert.Contains("#N/A", text, StringComparison.Ordinal);
    }

    private static void VerifyXlsx(byte[] data, Guid dataBar)
    {
        using var bytes = new MemoryStream(data);
        using (var xlsx = SpreadsheetDocument.Open(bytes, false))
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(xlsx));
        bytes.Position = 0;
        using var package = new ZipArchive(bytes, ZipArchiveMode.Read);
        using var stream = package.GetEntry("xl/worksheets/sheet1.xml")!.Open();
        var worksheet = XDocument.Load(stream);
        XNamespace extended = "http://schemas.microsoft.com/office/spreadsheetml/2009/9/main";
        XNamespace main = worksheet.Root!.Name.Namespace;
        string id = dataBar.ToString("B").ToUpperInvariant();
        var classic = worksheet.Descendants(main + "cfRule").First();
        Assert.Equal(id, classic.Descendants(extended + "id").Single().Value);
        Assert.Null(classic.Element(main + "dataBar")!.Attribute("minLength"));
        var linked = worksheet.Descendants(extended + "cfRule").Single(rule => (string?)rule.Attribute("id") == id);
        Assert.Null(linked.Attribute("priority"));
        var style = linked.Element(extended + "dataBar")!;
        Assert.Equal("100", (string?)style.Attribute("maxLength"));
        Assert.Equal("autoMin", (string?)style.Element(extended + "cfvo")!.Attribute("type"));
        Assert.Equal("FFC84E8C", (string?)style.Element(extended + "negativeFillColor")!.Attribute("rgb"));
        Assert.Null(style.Element(extended + "fillColor"));
    }

    private static void RemoveClassicFallbackValue(MemoryStream bytes)
    {
        using var archive = new ZipArchive(bytes, ZipArchiveMode.Update, leaveOpen: true);
        var old = archive.GetEntry("xl/worksheets/sheet1.xml")!;
        XDocument xml;
        using (var stream = old.Open()) xml = XDocument.Load(stream);
        XNamespace main = xml.Root!.Name.Namespace;
        xml.Descendants(main + "cfvo").Single(threshold => (string?)threshold.Attribute("type") == "num").Attribute("val")!.Remove();
        old.Delete();
        using var output = archive.CreateEntry("xl/worksheets/sheet1.xml").Open();
        xml.Save(output);
    }

    private static Worksheet BuildSheet()
    {
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        int[] values = [-40, -20, 0, 30, 60, 120];
        for (int column = 0; column < 4; column++)
        {
            cells[new(0, column)] = new(new[] { "Automatic", "Center / RTL", "Axis none", "Formula" }[column]);
            for (int row = 0; row < values.Length; row++)
                cells[new(row + 1, column)] = Numeric(values[row]) with { Style = new(NumberFormat:
                    column == 3 ? CellNumberFormat.Decimal : CellNumberFormat.General) };
            cells[new(8, column)] = new("skip");
            cells[new(9, column)] = new("=NA()");
        }
        cells[Address("H1")] = Numeric(-40);
        cells[Address("H2")] = Numeric(80);
        return Worksheet.Create("Sales") with
        {
            Cells = cells.ToImmutable(),
            ConditionalFormats =
            [
                Rule(0, Palette),
                Rule(1, Palette with { Gradient = true, AxisPosition = WorksheetDataBarAxisPosition.Middle, Direction = WorksheetDataBarDirection.RightToLeft }),
                Rule(2, Palette with { AxisPosition = WorksheetDataBarAxisPosition.None, Direction = WorksheetDataBarDirection.LeftToRight,
                    NegativeFillColor = null, NegativeBorderColor = null, AxisColor = "#000000" }, new(WorksheetThresholdKind.Number, -40)),
                Rule(3, Palette, Formula("=$H$1"), Formula("=$H$2+20"), showValue: true)
            ]
        };
    }

    private static WorksheetConditionalFormat Rule(int column, WorksheetDataBarOptions options,
        WorksheetConditionalThreshold? min = null, WorksheetConditionalThreshold? max = null, bool showValue = false) =>
        new(Guid.NewGuid(), [new(new(1, column), new(9, column))],
            new DataBarCondition(min ?? new(WorksheetThresholdKind.AutomaticMinimum), max ?? new(WorksheetThresholdKind.AutomaticMaximum),
                "#3EA1C5", 0, 100, showValue) { Options = options }, new());

    private static WorksheetConditionalThreshold Formula(string input) => new(WorksheetThresholdKind.Formula) { Formula = input };
    private static Cell Numeric(int number) => new(number.ToString(CultureInfo.InvariantCulture), CellValueKind.Number);
    private static CellAddress Address(string input) => CellAddress.TryParse(input, out var address) ? address : throw new ArgumentException(input);
}
