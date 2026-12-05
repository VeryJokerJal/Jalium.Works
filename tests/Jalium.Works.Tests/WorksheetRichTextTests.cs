using System.Collections.Immutable;
using System.IO.Compression;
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

public sealed class WorksheetRichTextTests
{
    private static readonly XNamespace Sheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly CellAddress A1 = new(0, 0);

    [Fact]
    public void CharacterFormattingAndEditsKeepCompleteGraphemesAndUnaffectedRuns()
    {
        var source = WorksheetRichText.FromPlainText("a e\u0301💡 z");
        var formatted = source.Format(3, 2, style => style with { Bold = true });
        Assert.Equal(["a ", "e\u0301💡", " z"], formatted.Runs.Select(run => run.Text));
        var edited = formatted.EditText("prefix e\u0301💡 z");
        Assert.Equal(formatted.Runs[1], edited.Runs[1]);
        Assert.Equal(formatted.Runs[2], edited.Runs[2]);
        Assert.Equal("prefix e\u0301💡 z", edited.PlainText);
    }

    [Theory]
    [InlineData(WorksFormat.Xlsx)]
    [InlineData(WorksFormat.Ods)]
    [InlineData(WorksFormat.Works)]
    public async Task StyledLiteralRetainsItsValueAndFormattingThroughStructureEditsAndOutput(WorksFormat format)
    {
        var sheet = Worksheet.Create("Review") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(A1, new("Before", CellValueKind.Text, new CellStyle { WrapText = true }))
                .Add(new(0, 1), new("=LEN(A1)")),
            ColumnWidths = ImmutableDictionary<int, double>.Empty.Add(0, 36)
        };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var rich = Sample();
        var edit = ExcelSdk.SetCellRichText(session, sheet.Id, A1, rich, expectedRevision: 0);
        Assert.Equal(1, edit.Revision);
        Assert.True(session.Undo());
        Assert.Equal("Before", ExcelSdk.GetCellRichText(session, sheet.Id, A1)!.PlainText);
        Assert.True(session.Redo());

        await using var imported = await RoundTrip(session, format);
        var first = ExcelSdk.GetDocument(imported).Sheets[0];
        CheckStyles(ExcelSdk.GetCellRichText(imported, first.Id, A1)!, "001 ");
        var address = new CellAddress(1, 0);
        var previous = first.Cells[A1];
        var updated = previous.WithRichText(previous.RichText!.EditText("002 Critical\nbase 2"));
        Assert.Equal(CellValueKind.Text, updated.ValueKind);
        imported.ApplyCommands(new(imported.DocumentId, imported.GetSnapshot().Revision, Guid.NewGuid(), "worksheet.rich-test",
            [new InsertWorksheetAxis(first.Id, WorksheetAxis.Row, 0, 1),
                new SetCells(first.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(address, updated))]));

        await using var reopened = await RoundTrip(imported, format);
        var result = ExcelSdk.GetDocument(reopened);
        var grid = result.Sheets[0];
        var cell = grid.Cells[address];
        Assert.Equal("002 Critical\nbase 2", cell.Input);
        var values = new WorkbookCalculation(result);
        Assert.Equal(FormulaValueKind.Text, values.Value(grid.Id, address).Kind);
        Assert.Equal(cell.Input.Length, values.Value(grid.Id, new(1, 1)).Number);
        CheckStyles(ExcelSdk.GetCellRichText(reopened, grid.Id, address)!, "002 ");

        var pdf = await DocumentOutput.RenderPdfAsync(reopened.GetSnapshot(), "Character formatting");
        Assert.Single(await DocumentOutput.FindPdfAsync([.. pdf.Bytes], "Critical"));
        using var png = new MemoryStream();
        await reopened.RenderPagePngAsync(png, new PngPageOptions(Dpi: 96));
        using var raster = SKBitmap.Decode(png.ToArray());
        Assert.Contains(raster.Pixels, pixel => pixel.Red >= 145 && pixel.Green < 90 && pixel.Blue < 120);
        Assert.Contains(raster.Pixels, pixel => pixel.Blue >= 100 && pixel.Red < 80 && pixel.Green < 145);
    }

    [Fact]
    public async Task FormattingASharedStringCellDoesNotModifyItsOtherUsesOrPlainValue()
    {
        var sheet = Worksheet.Create("Review") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(A1, new Cell("").WithRichText(Sample()))
                .Add(new(1, 0), new("Duplicate", CellValueKind.Text))
        };
        await using var original = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        using var stream = new MemoryStream();
        await original.SaveCopyAsync(stream, WorksFormat.Xlsx);
        stream.Position = 0;
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
        {
            const string worksheet = "xl/worksheets/sheet1.xml";
            var root = Read(zip, worksheet);
            var first = root.Descendants(Sheet + "c").First().Element(Sheet + "is")!;
            Write(zip, "xl/sharedStrings.xml", new XElement(Sheet + "sst", new XAttribute("count", 2), new XAttribute("uniqueCount", 1),
                new XElement(Sheet + "si", first.Elements())));
            foreach (var value in root.Descendants(Sheet + "c"))
            {
                value.SetAttributeValue("t", "s");
                value.ReplaceNodes(new XElement(Sheet + "v", "0"));
            }
            Write(zip, worksheet, root);
            const string relationships = "xl/_rels/workbook.xml.rels";
            var links = Read(zip, relationships);
            links.Add(new XElement(links.Name.Namespace + "Relationship", new XAttribute("Id", "rIdStyledStrings"),
                new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/sharedStrings"),
                new XAttribute("Target", "sharedStrings.xml")));
            Write(zip, relationships, links);
            var types = Read(zip, "[Content_Types].xml");
            types.Add(new XElement(types.Name.Namespace + "Override", new XAttribute("PartName", "/xl/sharedStrings.xml"),
                new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.sharedStrings+xml")));
            Write(zip, "[Content_Types].xml", types);
        }
        stream.Position = 0;
        await using var session = await ExcelSdk.OpenAsync(stream, new("shared-runs.xlsx"));
        var id = ExcelSdk.GetDocument(session).Sheets[0].Id;
        var text = ExcelSdk.GetCellRichText(session, id, A1)!;
        var formatted = text.Format(4, "Critical".Length,
            style => style with { Color = new(WorksheetColorSource.Rgb, "#37528E"), Underline = WorksheetUnderline.None });
        ExcelSdk.SetCellRichText(session, id, A1, formatted);
        Assert.False(session.PreviewSave(WorksFormat.Xlsx).RequiresConfirmation);
        await using var output = await RoundTrip(session, WorksFormat.Xlsx);
        Assert.Equal(text.PlainText, ExcelSdk.GetCellRichText(output, id, A1)!.PlainText);
        Assert.Equal("#37528E", ExcelSdk.GetCellRichText(output, id, A1)!.Runs[1].Style!.Color!.Rgb);
        Assert.Equal("#B32038", ExcelSdk.GetCellRichText(output, id, new(1, 0))!.Runs[1].Style!.Color!.Rgb);
    }

    private static WorksheetRichText Sample() => new([
        new("001 "), new("Critical", new("Arial", 24, Bold: true, Underline: WorksheetUnderline.Double,
            Color: new(WorksheetColorSource.Rgb, "#B32038"))),
        new("\nbase "), new("2", new("Arial", 19, Baseline: WorksheetFontBaseline.Superscript,
            Color: new(WorksheetColorSource.Rgb, "#174D90")))
    ]);

    private static void CheckStyles(WorksheetRichText text, string first)
    {
        Assert.StartsWith(first, text.PlainText);
        var accent = Assert.Single(text.Runs, run => run.Text == "Critical").Style!;
        Assert.Equal("#B32038", accent.Color!.Rgb);
        Assert.Equal("Arial", accent.FontFamily);
        Assert.Equal(24, accent.PointSize);
        Assert.True(accent.Bold);
        Assert.Equal(WorksheetUnderline.Double, accent.Underline);
        var number = Assert.Single(text.Runs, run => run.Text == "2").Style!;
        Assert.Equal(WorksheetFontBaseline.Superscript, number.Baseline);
    }

    private static async Task<WorksSession> RoundTrip(WorksSession session, WorksFormat format)
    {
        using var stream = new MemoryStream();
        var preview = session.PreviewSave(format);
        Assert.False(preview.RequiresConfirmation, string.Join("\n", preview.Notices.Select(notice => $"{notice.Code} {notice.Message}")));
        await session.SaveCopyAsync(stream, format);
        stream.Position = 0;
        if (format == WorksFormat.Xlsx)
        {
            using var native = SpreadsheetDocument.Open(stream, false);
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(native).Select(issue => issue.Description));
        }
        stream.Position = 0;
        return await ExcelSdk.OpenAsync(stream, new("rich-cells" + DocumentStore.Extension(format)));
    }

    private static XElement Read(ZipArchive zip, string part)
    {
        using var input = zip.GetEntry(part)!.Open();
        return XElement.Load(input);
    }

    private static void Write(ZipArchive zip, string part, XElement contents)
    {
        zip.GetEntry(part)?.Delete();
        using var output = zip.CreateEntry(part).Open();
        contents.Save(output, System.Xml.Linq.SaveOptions.DisableFormatting);
    }
}
