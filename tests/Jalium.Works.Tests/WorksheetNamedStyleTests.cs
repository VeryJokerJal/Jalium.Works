using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetNamedStyleTests
{
    private const string Name = "Review Key";
    private static readonly WorksheetCellColor Accent = new(WorksheetColorSource.Theme, Index: 4, Tint: -.2);
    private static readonly WorksheetNamedStyle Review = new(Name, new(Bold: true, Fill: "#E9F3EE", Italic: true)
    {
        FontFamily = "DengXian Light", PointSize = 15,
        FontDetails = new(WorksheetUnderline.DoubleAccounting, true, WorksheetFontBaseline.Superscript, WorksheetThemeFontRole.Major, Accent)
        {
            ThemeScript = "Hans"
        }
    }, WorksheetStyleParts.Font | WorksheetStyleParts.Fill);
    private static readonly WorkbookFontTheme Theme = new(new("Calibri Light")
    {
        Scripts = ImmutableDictionary<string, string>.Empty.Add("Hans", "DengXian Light")
    }, new("Calibri"));
    private static CellAddress At(int row) => new(row, 0);
    private static CellRange Row(int row) => new(At(row), At(row));

    [Fact]
    public async Task RoundTripKeepsNamedStyleInheritanceAndDeduplicatesNativeFormats()
    {
        var sheet = Worksheet.Create("Review") with { Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(At(0), new("=20+2")) };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]) { FontTheme = Theme });
        Assert.True(ExcelSdk.SetNamedCellStyle(session, Review).Changed);
        Assert.True(ExcelSdk.ApplyNamedCellStyle(session, sheet.Id, new(At(0), At(11)), Name).Changed);
        Assert.True(ExcelSdk.SetCellFont(session, sheet.Id, Row(1), new(Family: "Arial", Bold: false)).Changed);
        var directFill = new WorksheetPatternFill(WorksheetFillPattern.Solid, new(WorksheetColorSource.Rgb, "#B3D5C8"));
        Assert.True(ExcelSdk.SetCellDecoration(session, sheet.Id, Row(2), new(ChangeFill: true, Fill: directFill)).Changed);
        var changedTheme = Theme with { Major = Theme.Major with { Scripts = Theme.Major.Scripts.SetItem("Hans", "Microsoft YaHei") } };
        Assert.True(ExcelSdk.SetFontTheme(session, changedTheme).Changed);

        foreach (var format in new[] { EngineFormat.Works, EngineFormat.Xlsx })
        {
            using var bytes = new MemoryStream();
            await session.SaveCopyAsync(bytes, format);
            if (format == EngineFormat.Xlsx)
            {
                using var native = SpreadsheetDocument.Open(new MemoryStream(bytes.ToArray()), false);
                var errors = new OpenXmlValidator().Validate(native)
                    .Select(issue => $"{issue.Part?.Uri} {issue.Path?.XPath} {issue.Description}").ToArray();
                Assert.True(errors.Length == 0, string.Join(Environment.NewLine, errors));
                using var archive = new ZipArchive(bytes, ZipArchiveMode.Read, leaveOpen: true);
                using var stylePart = archive.GetEntry("xl/styles.xml")!.Open();
                var root = XDocument.Load(stylePart).Root!;
                XNamespace ns = root.Name.Namespace;
                Assert.Equal(3, root.Element(ns + "fonts")!.Elements().Count());
                var formats = root.Element(ns + "cellXfs")!.Elements().ToArray();
                Assert.Equal(4, formats.Length);
                Assert.Equal(3, formats.Count(xf => (int?)xf.Attribute("xfId") == 1));
                Assert.Single(formats, xf => (int?)xf.Attribute("xfId") == 1 && (int?)xf.Attribute("applyFont") == 1);
            }

            bytes.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("Review" + DocumentStore.Extension(format)));
            Assert.DoesNotContain(reopened.Compatibility, notice => notice.Code is "XLS-CELL-STYLES" or "XLS-FORMATTING");
            var book = ExcelSdk.GetDocument(reopened);
            Guid id = book.Sheets[0].Id;
            Assert.Equal(Name, Assert.Single(book.NamedCellStyles).Name);
            CellStyle Appearance(int row) => new WorkbookCalculation(ExcelSdk.GetDocument(reopened)).BaseCellStyle(id, At(row))!;
            Assert.Equal("=20+2", book.Sheets[0].Cells[At(0)].Input);
            Assert.Equal(22, new WorkbookCalculation(book).Value(id, At(0)).Number);
            Assert.Equal(new WorksheetStyleLink(Name, Review.Parts), Appearance(0).NamedStyle);
            Assert.Equal("Microsoft YaHei", Appearance(0).FontFamily);
            Assert.Equal("Hans", Appearance(0).FontDetails!.ThemeScript);
            Assert.Equal(WorksheetUnderline.DoubleAccounting, Appearance(0).FontDetails!.Underline);
            Assert.Equal(WorksheetFontBaseline.Superscript, Appearance(0).FontDetails!.Baseline);
            Assert.True(Appearance(0).FontDetails!.StrikeThrough);
            Assert.Equal(Accent, Appearance(0).FontDetails!.Color);
            Assert.Equal("Arial", Appearance(1).FontFamily);
            Assert.False(Appearance(1).Bold);
            Assert.Equal(WorksheetStyleParts.Fill, Appearance(1).NamedStyle!.Inherited);
            Assert.Equal(WorksheetStyleParts.Font, Appearance(2).NamedStyle!.Inherited);
            Assert.Equal("#B3D5C8", Appearance(2).Fill);

            var updated = Review with { Format = Review.Format with { PointSize = 19, Fill = "#AABBCC" } };
            Assert.True(ExcelSdk.SetNamedCellStyle(reopened, updated).Changed);
            Assert.Equal(19, Appearance(0).PointSize);
            Assert.Equal(15, Appearance(1).PointSize);
            Assert.Equal("#AABBCC", Appearance(1).Fill);
            Assert.Equal("#B3D5C8", Appearance(2).Fill);
            Assert.True(ExcelSdk.ClearCellFormatOverrides(reopened, id, Row(1), WorksheetStyleParts.Font).Changed);
            Assert.Equal("Microsoft YaHei", Appearance(1).FontFamily);
            Assert.Equal(Review.Parts, Appearance(1).NamedStyle!.Inherited);
            Assert.True(reopened.Undo());
            Assert.Equal("Arial", Appearance(1).FontFamily);
            Assert.True(ExcelSdk.RemoveNamedCellStyle(reopened, Name).Changed);
            Assert.Null(Appearance(0).NamedStyle);
            Assert.Equal(19, Appearance(0).PointSize);
            Assert.True(reopened.Undo());
            Assert.Equal(Name, Appearance(0).NamedStyle!.Name);
        }
    }

    [Fact]
    public async Task ClipboardKeepsCurrentLocalStyleAndMaterializesForeignThemeFont()
    {
        var sheet = Worksheet.Create("Source");
        await using var source = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]) { FontTheme = Theme, NamedCellStyles = [Review] });
        ExcelSdk.ApplyNamedCellStyle(source, sheet.Id, new(At(0), At(1)), Name);
        var clipboard = WorksheetCellClipboard.Decode(ExcelSdk.CopyCells(source, sheet.Id, Row(0)).Encode());
        var updated = Review with { Format = Review.Format with { PointSize = 20 } };
        ExcelSdk.SetNamedCellStyle(source, updated);
        var local = ExcelSdk.PreviewPasteCells(source, sheet.Id, At(1), clipboard);
        ExcelSdk.PasteCells(source, local);
        var same = ExcelSdk.GetDocument(source).Sheets[0].Cells[At(1)].Style!;
        Assert.Equal(new WorksheetStyleLink(Name, Review.Parts), same.NamedStyle);
        Assert.Equal(20, same.PointSize);

        var otherSheet = Worksheet.Create("Other");
        var otherStyle = Review with { Format = new(Bold: false, Fill: "#B60000") };
        await using var other = ExcelSdk.FromDocument(new(Guid.NewGuid(), [otherSheet]) { NamedCellStyles = [otherStyle] });
        var foreign = ExcelSdk.PreviewPasteCells(other, otherSheet.Id, At(1), clipboard);
        Assert.True(ExcelSdk.PasteCells(other, foreign).Changed);
        var imported = ExcelSdk.GetDocument(other).Sheets[0].Cells[At(1)].Style!;
        Assert.Null(imported.NamedStyle);
        Assert.Equal("DengXian Light", imported.FontFamily);
        Assert.Equal(15, imported.PointSize);
        Assert.Equal(WorksheetThemeFontRole.None, imported.FontDetails!.Theme);
        Assert.Equal(WorkbookCellPalette.Default.Resolve(Accent), imported.Color);
        Assert.Equal("#E9F3EE", imported.Fill);
    }

    [Fact]
    public void SuperscriptMovesTheBaselineAndAccountingRulesSpanTheCell()
    {
        var style = new CellStyle { PointSize = 20 };
        var script = style with { FontDetails = new(WorksheetUnderline.DoubleAccounting, true, WorksheetFontBaseline.Superscript) };
        var baseline = Place(style);
        var raised = Place(script);
        Assert.Equal(14, raised.Points);
        Assert.True(raised.Origin.Y + raised.Runs[0].Baseline.Y < baseline.Origin.Y + baseline.Runs[0].Baseline.Y);
        var rules = WorksheetCellTextLayout.DecorationRules(raised, script, 100).ToArray();
        Assert.Equal(3, rules.Length);
        Assert.Equal(raised.Runs[0].Width, rules[0].End.X - rules[0].Start.X);
        Assert.Equal(100 - 2 * WorksheetCellTextLayout.HorizontalPadding, rules[1].End.X - rules[1].Start.X);
        Assert.Equal(rules[1].End.X, rules[2].End.X);
        Assert.True(rules[2].Start.Y - rules[1].Start.Y > rules[1].Width);

        static WorksheetTextPlan Place(CellStyle style) => WorksheetCellTextLayout.Arrange(new("Annual"), style,
            FormulaValueKind.Text, 100, 32, (text, _, points, _) => [new(text, text.Length * points / 2, points * .8f, points)]);
    }
}
