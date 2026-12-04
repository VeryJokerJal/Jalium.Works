using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetPageBreakTests
{
    private const string SheetPart = "xl/worksheets/sheet1.xml";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreviewAndFixedPagesApplyTheSameManualBoundaries(bool anchored)
    {
        var print = Settings() with { RepeatRows = new(0, 0), RepeatColumns = new(0, 0) };
        var sheet = Sheet(print) with { DefaultRowHeight = anchored ? 16 : null };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var region = Assert.Single(ExcelSdk.GetPagination(session, sheet.Id));
        Assert.Equal(4, region.PageCount);
        Assert.Equal(new WorksheetPageBoundary(12, 11), Assert.Single(region.Rows));
        Assert.Equal(new WorksheetPageBoundary(3, 3), Assert.Single(region.Columns));

        var pdf = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Break audit");
        Assert.Equal(region.PageCount, pdf.PageCount);
        string[] expected = ["LEFT BEFORE", "LEFT AFTER", "RIGHT BEFORE", "RIGHT AFTER"];
        for (int page = 1; page <= pdf.PageCount; page++)
        {
            string text = await DocumentOutput.ReadPdfTextAsync([.. pdf.Bytes], page);
            Assert.Contains(expected[page - 1], text);
            Assert.Contains("LEFT TITLE", text);
            Assert.DoesNotContain("HIDDEN MARKER", text);
            foreach (string other in expected.Where(value => value != expected[page - 1]))
                Assert.DoesNotContain(other, text);
        }
        using var png = new MemoryStream();
        var image = await DocumentOutput.RenderPagePngAsync(session.GetSnapshot(), png, new(4, 72));
        Assert.Equal(4, image.PageNumber);

        long revision = session.GetSnapshot().Revision;
        Apply(session, new SetWorksheetPrintSettings(sheet.Id, print with { FitToPages = true }));
        var scaled = Assert.Single(ExcelSdk.GetPagination(session, sheet.Id));
        Assert.Equal(1, scaled.PageCount);
        Assert.Equal(4, Assert.Single(ExcelSdk.GetPagination(session, sheet.Id, revision)).PageCount);
        Assert.Equal(print.ManualRowBreaks.ToArray(), ExcelSdk.GetDocument(session).Sheets[0].PrintSettings!.ManualRowBreaks.ToArray());
    }

    [Fact]
    public async Task OrderedAreasApplyBreaksIndependently()
    {
        var print = Settings() with { PrintAreas = [new(new(13, 1), new(26, 2)), new(new(0, 0), new(27, 5))] };
        var sheet = Sheet(print);
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var regions = ExcelSdk.GetPagination(session, sheet.Id);
        Assert.Equal([1, 2], regions.Select(region => region.FirstPage));
        Assert.Equal([1, 4], regions.Select(region => region.PageCount));
        Assert.Empty(regions[0].Rows);
        Assert.Empty(regions[0].Columns);
        var pdf = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Ordered areas");
        Assert.Equal(5, pdf.PageCount);
    }

    [Theory]
    [InlineData(Format.Xlsx)]
    [InlineData(Format.Xls)]
    [InlineData(Format.Ods)]
    [InlineData(Format.Works)]
    public async Task EditableFormatsReopenBothAxes(Format format)
    {
        var print = Settings() with { ManualRowBreaks = [11, 36], ManualColumnBreaks = [3, 8] };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [Sheet(print)]));
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, format);
        if (format == Format.Xlsx)
        {
            using var package = SpreadsheetDocument.Open(new MemoryStream(output.ToArray()), false);
            Assert.Empty(new OpenXmlValidator().Validate(package));
        }
        output.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(output, new("breaks" + DocumentStore.Extension(format)));
        var actual = Assert.Single(ExcelSdk.GetDocument(reopened).Sheets).PrintSettings!;
        Assert.Equal(new[] { 11, 36 }, actual.ManualRowBreaks.ToArray());
        Assert.Equal(new[] { 3, 8 }, actual.ManualColumnBreaks.ToArray());
    }

    [Fact]
    public async Task SourceUpdatesOnlyTheEditedGroupAndStructuralMovesRebaseTheBreaks()
    {
        using var source = new MemoryStream();
        await using (var authored = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [Sheet(Settings())])))
            await authored.SaveCopyAsync(source, Format.Xlsx);
        using (var zip = new ZipArchive(source, ZipArchiveMode.Update, leaveOpen: true))
        {
            var initial = SheetXml(zip);
            var ns = initial.Root!.Name.Namespace;
            var rows = initial.Root.Element(ns + "rowBreaks")!;
            rows.SetAttributeValue("count", 2);
            rows.Add(new XElement(ns + "brk", new XAttribute("id", 19), new XAttribute("max", 5), new XAttribute("man", 0)));
            zip.GetEntry(SheetPart)!.Delete();
            using var part = zip.CreateEntry(SheetPart).Open();
            initial.Save(part);
        }
        source.Position = 0;
        await using var session = await ExcelSdk.OpenAsync(source, new("native.xlsx"));
        var sheet = Assert.Single(ExcelSdk.GetDocument(session).Sheets);
        Assert.Equal(new[] { 11 }, sheet.PrintSettings!.ManualRowBreaks.ToArray());
        Apply(session, new SetWorksheetPrintSettings(sheet.Id, sheet.PrintSettings with { ManualRowBreaks = [14] }));
        Assert.Contains(session.PreviewSave(Format.Xlsx).Notices, notice => notice.Code == "XLS-PACKAGE-PRESERVED");
        using var updated = new MemoryStream();
        await session.SaveCopyAsync(updated, Format.Xlsx);
        using (var before = new ZipArchive(new MemoryStream(source.ToArray())))
        using (var after = new ZipArchive(new MemoryStream(updated.ToArray())))
        {
            var original = SheetXml(before).Root!;
            var patched = SheetXml(after).Root!;
            var ns = original.Name.Namespace;
            var saved = patched.Element(ns + "rowBreaks")!;
            Assert.Equal([14, 19], saved.Elements().Select(item => (int)item.Attribute("id")!));
            Assert.Equal(1, (int)saved.Attribute("manualBreakCount")!);
            original.Element(ns + "rowBreaks")!.Remove();
            patched.Element(ns + "rowBreaks")!.Remove();
            Assert.True(XNode.DeepEquals(original, patched));
        }
        updated.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(updated, new("edited.xlsx"));
        var openSheet = Assert.Single(ExcelSdk.GetDocument(reopened).Sheets);
        Apply(reopened, new InsertWorksheetAxis(openSheet.Id, WorksheetAxis.Row, 4, 2));
        Assert.Equal(new[] { 16 }, ExcelSdk.GetDocument(reopened).Sheets[0].PrintSettings!.ManualRowBreaks.ToArray());
        using var relocated = new MemoryStream();
        Assert.Contains(reopened.PreviewSave(Format.Xlsx).Notices, notice => notice.Code == "XLS-PACKAGE-STRUCTURE-PRESERVED");
        await reopened.SaveCopyAsync(relocated, Format.Xlsx);
        using var native = new ZipArchive(new MemoryStream(relocated.ToArray()));
        var root = SheetXml(native).Root!;
        Assert.Equal([16, 21], root.Element(root.Name.Namespace + "rowBreaks")!.Elements().Select(item => (int)item.Attribute("id")!));
    }

    private static XDocument SheetXml(ZipArchive zip)
    {
        using var stream = zip.GetEntry(SheetPart)!.Open();
        return XDocument.Load(stream);
    }

    private static void Apply(WorksSession session, DocumentEdit edit) =>
        Assert.True(session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "page-breaks", [edit])).Changed);

    private static WorksheetPrintSettings Settings() => new()
    {
        Paper = WorksheetPaperSize.A3,
        PrintArea = new(new(0, 0), new(27, 5)),
        ManualRowBreaks = [11],
        ManualColumnBreaks = [3]
    };

    private static Worksheet Sheet(WorksheetPrintSettings print) => Worksheet.Create("Break audit") with
    {
        PrintSettings = print,
        ManuallyHiddenRows = [10, 11],
        Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(new(0, 0), new("LEFT TITLE"))
            .Add(new(2, 1), new("LEFT BEFORE")).Add(new(13, 1), new("LEFT AFTER"))
            .Add(new(2, 4), new("RIGHT BEFORE")).Add(new(13, 4), new("RIGHT AFTER"))
            .Add(new(10, 1), new("HIDDEN MARKER"))
    };
}
