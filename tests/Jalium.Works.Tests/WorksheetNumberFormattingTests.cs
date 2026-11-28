using System.Collections.Immutable;
using System.Globalization;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;
using Spreadsheet = DocumentFormat.OpenXml.Spreadsheet;

namespace Jalium.Works.Tests;

public sealed class WorksheetNumberFormattingTests
{
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");
    private const string Sections = "[Blue]#,##0.00;[Red](#,##0.00);\"–\";\"Account \"@";
    private const string CompatibilityCode = "[DBNum1]0";

    [Theory]
    [InlineData("0.##", 2.0, "2.")]
    [InlineData("#.##", 0.003, ".")]
    [InlineData("??0.0?", 2.0, "  2.0 ")]
    [InlineData("000-00-0000", 123456789, "123-45-6789")]
    [InlineData("0.0,,\"M\"", 12200000, "12.2M")]
    [InlineData("#,0,.00", 1234567, "1,234.57")]
    [InlineData("0.00%", 0.0583, "5.83%")]
    [InlineData("0.00E+00", 12200000, "1.22E+07")]
    [InlineData("#0.0E+0", 12200000, "12.2E+6")]
    [InlineData("##0.0E-00", 0.001223, "1.2E-03")]
    [InlineData("# ?/?", 2.375, "2 3/8")]
    [InlineData("# ?/8", 2.375, "2 3/8")]
    [InlineData("# ??/??", 2, "2      ")]
    [InlineData("??/??", 2.375, "19/8 ")]
    [InlineData("# ?/8", 2.99, "3    ")]
    [InlineData("# ?/?", 0.001, "0    ")]
    [InlineData("?/?", 0, "0/1")]
    [InlineData("\"X\"0.00", -0.00005, "X0.00")]
    [InlineData("0.00", 1.005, "1.01")]
    [InlineData("[>=100]0;[<0]0", -4.5, "5")]
    [InlineData("[>=100]0;[<0]0", 10, "########")]
    [InlineData("[>100]0", 10, "10")]
    [InlineData("[<=0]0", -4.5, "-5")]
    [InlineData("[$€-407]#,##0.00", 1234.565, "€1,234.57")]
    [InlineData("[$-407]dddd, d. mmmm yyyy", 45594, "Dienstag, 29. Oktober 2024")]
    [InlineData("[$-411]yyyy\"年\"m\"月\"d\"日\"", 60, "1900年2月29日")]
    [InlineData("dddd, yyyy-mm-dd ddd hh:mm:ss.00", 60.52445, "Wednesday, 1900-02-29 Wed 12:35:12.48")]
    [InlineData("dd hh:mm", 60.999999, "01 00:00")]
    [InlineData("mm:ss", 0.524, "34:34")]
    [InlineData("[h]:mm:ss.00", 1.56373, "37:31:46.27")]
    [InlineData("[mm]:ss", 1.56373, "2251:46")]
    [InlineData("h:mm AM/PM", 0.524, "12:34 PM")]
    [InlineData("h:mm AM/PM", -0.524, "########")]
    public void FormatsNativeSpreadsheetCases(string code, double number, string expected)
    {
        Assert.True(WorksheetNumberFormatting.SupportsCode(code));
        var value = FormulaValue.Numeric(number);
        Assert.Equal(expected, value.Present(new() { NumberFormatCode = code }, English, WorkbookDateSystem.Excel1900).Text);
        Assert.Equal(number, value.Number);
    }

    [Fact]
    public void AppliesWorkbookDateSystemAndFitsAccountingFill()
    {
        var calendar = FormulaValue.Numeric(0).Present(new() { NumberFormatCode = "dddd, yyyy-mm-dd" }, English, WorkbookDateSystem.Excel1904);
        Assert.Equal("Friday, 1904-01-01", calendar.Text);
        var accounting = FormulaValue.Numeric(82.5).Present(new() { NumberFormatCode = "\"€\"* #,##0.00" }, English, WorkbookDateSystem.Excel1900);
        Assert.Equal("€82.50", accounting.Text);
        Assert.Equal("€    82.50", accounting.Fit(10, text => text.Length));
        Assert.Equal("€82.50", accounting.Fit(5, text => text.Length));
    }

    [Fact]
    public async Task FormatsASelectionWithoutChangingValuesAndPreservesNativeCodesOnRewrite()
    {
        var cells = ImmutableDictionary<CellAddress, Cell>.Empty
            .Add(new(0, 0), new("1234.565", CellValueKind.Number, new(Bold: true, Color: "#123456")))
            .Add(new(1, 0), new("=-987.625"))
            .Add(new(2, 0), new("0", CellValueKind.Number))
            .Add(new(3, 0), new("Checking", CellValueKind.Text))
            .Add(new(0, 1), new("2.375", CellValueKind.Number, new() { BuiltInNumberFormatId = 13 }))
            .Add(new(0, 2), new("5", CellValueKind.Number, new() { NumberFormatCode = CompatibilityCode }));
        var sheet = new Worksheet(Guid.NewGuid(), "Ledger", cells)
        {
            ColumnWidths = ImmutableDictionary<int, double>.Empty.Add(0, 38.625).Add(2, 20)
        };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var range = new CellRange(new(0, 0), new(3, 0));
        long revision = session.GetSnapshot().Revision;
        Assert.Throws<ArgumentException>(() => ExcelSdk.SetNumberFormat(session, sheet.Id, range, "\"missing quote"));
        Assert.Equal(revision, session.GetSnapshot().Revision);
        ExcelSdk.SetNumberFormat(session, sheet.Id, range, Sections, revision);
        Assert.Equal(revision + 1, session.GetSnapshot().Revision);
        AssertPresentation(session, exactInput: true);
        session.Undo();
        Assert.Null(ExcelSdk.GetDocument(session).Sheets[0].Cells[new(1, 0)].Style);
        session.Redo();
        var pdf = await DocumentOutput.RenderPdfWithEnvironmentAsync(session.GetSnapshot(), "Account balance",
            new(new DateTimeOffset(2026, 1, 2, 12, 0, 0, TimeSpan.Zero), "en-US", "UTC"));
        using (var printed = UglyToad.PdfPig.PdfDocument.Open(pdf.Bytes))
        {
            var page = printed.GetPage(1);
            Assert.Contains("1,234.57", page.Text);
            Assert.Contains("(987.63)", page.Text);
            Assert.Contains("Account Checking", page.Text);
        }

        foreach (var format in new[] { Format.Xlsx, Format.Works })
        {
            using var memory = new MemoryStream();
            await session.SaveCopyAsync(memory, format);
            if (format == Format.Xlsx)
            {
                using var package = SpreadsheetDocument.Open(new MemoryStream(memory.ToArray()), false);
                Assert.Empty(new OpenXmlValidator().Validate(package));
                var styles = package.WorkbookPart!.WorkbookStylesPart!.Stylesheet!;
                Assert.Single(styles.NumberingFormats!.Elements<Spreadsheet.NumberingFormat>(), code => code.FormatCode?.Value == Sections);
                Assert.Contains(styles.CellFormats!.Elements<Spreadsheet.CellFormat>(), style => style.NumberFormatId?.Value == 13);
                var columns = package.WorkbookPart.WorksheetParts.Single().Worksheet!.GetFirstChild<Spreadsheet.Columns>();
                Assert.Contains(columns!.Elements<Spreadsheet.Column>(), column => column.Min?.Value == 1 && column.Width?.Value == 38.625);
            }
            memory.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(memory, new WorksOpenOptions("ledger" + DocumentStore.Extension(format)));
            if (format == Format.Xlsx)
                Assert.Contains(reopened.Compatibility, notice => notice is { Code: "XLS-NUMBER-FORMAT-DISPLAY", Impact: CompatibilityImpact.Limited });
            AssertPresentation(reopened, exactInput: format == Format.Works);
            var savedSheet = ExcelSdk.GetDocument(reopened).Sheets[0];
            Assert.Equal(38.625, savedSheet.ColumnWidths[0]);
            Assert.Equal(270, new WorksheetGridLayout(savedSheet).ColumnPosition(1));
            ExcelSdk.SetNumberFormat(reopened, sheet.Id, range, null);
            Assert.Equal("-987.625", ExcelSdk.GetCellPresentation(reopened, sheet.Id, new(1, 0), English).Text);
        }
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "move width",
            [new InsertWorksheetAxis(sheet.Id, WorksheetAxis.Column, 0, 1)]));
        Assert.Equal(38.625, ExcelSdk.GetDocument(session).Sheets[0].ColumnWidths[1]);
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "resize",
            [new SetWorksheetColumnWidth(sheet.Id, 1, 25)]));
        Assert.Equal(25, ExcelSdk.GetDocument(session).Sheets[0].ColumnWidths[1]);
        session.Undo();
        Assert.Equal(38.625, ExcelSdk.GetDocument(session).Sheets[0].ColumnWidths[1]);

        void AssertPresentation(WorksSession actual, bool exactInput)
        {
            var restored = ExcelSdk.GetDocument(actual).Sheets.Single().Cells;
            for (int row = 0; row < 4; row++)
            {
                var address = new CellAddress(row, 0);
                if (!exactInput && cells[address].ValueKind == CellValueKind.Number)
                    Assert.Equal(double.Parse(cells[address].Input, CultureInfo.InvariantCulture),
                        double.Parse(restored[address].Input, CultureInfo.InvariantCulture));
                else Assert.Equal(cells[address].Input, restored[address].Input);
                Assert.Equal(cells[address].ValueKind, restored[address].ValueKind);
                Assert.Equal(Sections, restored[address].Style?.NumberFormatCode);
            }
            Assert.True(restored[new(0, 0)].Style!.Bold);
            Assert.Equal("#123456", restored[new(0, 0)].Style!.Color);
            Assert.Equal(new WorksheetNumberPresentation("1,234.57", "#0000FF"), ExcelSdk.GetCellPresentation(actual, sheet.Id, new(0, 0), English));
            Assert.Equal(new WorksheetNumberPresentation("(987.63)", "#FF0000"), ExcelSdk.GetCellPresentation(actual, sheet.Id, new(1, 0), English));
            Assert.Equal("–", ExcelSdk.GetCellPresentation(actual, sheet.Id, new(2, 0), English).Text);
            Assert.Equal("Account Checking", ExcelSdk.GetCellPresentation(actual, sheet.Id, new(3, 0), English).Text);
            Assert.Equal(13, restored[new(0, 1)].Style!.BuiltInNumberFormatId);
            Assert.Equal(CompatibilityCode, restored[new(0, 2)].Style!.NumberFormatCode);
        }
    }
}
