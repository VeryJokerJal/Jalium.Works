using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetPrintAreaTests
{
    [Theory]
    [InlineData(Format.Xlsx)]
    [InlineData(Format.Xls)]
    [InlineData(Format.Ods)]
    [InlineData(Format.Works)]
    public async Task ExplicitAreasSurviveSaveAndReopenInPrintOrder(Format format)
    {
        var settings = new WorksheetPrintSettings { PrintAreas = Areas("H20:J24, B2:D10\nF12:F15") };
        await using var session = ExcelSdk.FromDocument(Table(settings));
        using var bytes = new MemoryStream();
        await session.SaveCopyAsync(bytes, format);
        bytes.Position = 0;
        await using var restored = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("ordered" + DocumentStore.Extension(format)));
        var sheet = ExcelSdk.GetDocument(restored).Sheets[0];
        Assert.Equal(settings.PrintAreas.ToArray(), sheet.PrintSettings!.PrintAreas.ToArray());
        Assert.Empty(ExcelSdk.GetDocument(restored).DefinedNames);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EachAreaStartsItsOwnPageSequenceWithContinuousSheetNumbers(bool anchored)
    {
        var settings = new WorksheetPrintSettings
        {
            Paper = WorksheetPaperSize.Letter, Margins = new(.5, .5, .5, .5), PrintAreas = Areas("F80:G83,B2:C57"),
            RepeatRows = new(0, 0), FirstPageNumber = 6,
            PageBands = new() { DifferentFirst = true, FirstFooter = new(Center: "Start &P of &N"), Footer = new(Center: "Page &P of &N") }
        };
        var snapshot = new DocumentSnapshot(18, Table(settings, anchored));
        var output = await DocumentOutput.RenderPdfAsync(snapshot, "Print areas");
        Assert.Equal(3, output.PageCount);
        var bytes = output.Bytes.ToImmutableArray();
        string first = await DocumentOutput.ReadPdfTextAsync(bytes, 1);
        string second = await DocumentOutput.ReadPdfTextAsync(bytes, 2);
        string third = await DocumentOutput.ReadPdfTextAsync(bytes, 3);
        Assert.Contains("LATE REGION", first);
        Assert.Contains("Header West", first);
        Assert.Contains("Start 6 of 3", first);
        Assert.Contains("EARLY REGION", second);
        Assert.Contains("Header East", second);
        Assert.Contains("Page 7 of 3", second);
        Assert.Contains("CONTINUATION", third);
        Assert.Contains("Page 8 of 3", third);
        Assert.DoesNotContain("EXCLUDED TEXT", first + second + third);

        using var png = new MemoryStream();
        var receipt = await DocumentOutput.RenderPagePngAsync(snapshot, png, new(3, 72));
        Assert.Equal((3, 612, 792), (receipt.PageNumber, receipt.PixelWidth, receipt.PixelHeight));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            DocumentOutput.RenderPagePngAsync(snapshot, new MemoryStream(), new(4, 72)));

        var fitted = Table(settings with { FitToPages = true, FitWidth = 1, FitHeight = 1 }, anchored);
        var fitOutput = await DocumentOutput.RenderPdfAsync(new(19, fitted), "One page per area");
        Assert.Equal(2, fitOutput.PageCount);
        Assert.Contains("CONTINUATION", await DocumentOutput.ReadPdfTextAsync([.. fitOutput.Bytes], 2));
    }

    [Fact]
    public void AreaListFollowsRowEditsAndAnUnchangedListDoesNotCreateAnUndoStep()
    {
        var settings = new WorksheetPrintSettings { PrintAreas = Areas("F80:G83,B2:C57") };
        var model = Table(settings);
        var session = DocumentSession.FromDocument(model);
        var id = model.Sheets[0].Id;
        Assert.False(session.Execute(new SetWorksheetPrintSettings(id, settings with { PrintAreas = Areas("F80:G83,B2:C57") })).Changed);
        session.Execute(new DeleteWorksheetAxis(id, WorksheetAxis.Row, 79, 4));
        Assert.Equal("B2:C57", ((WorkbookDocument)session.Snapshot.Document).Sheets[0].PrintSettings!.PrintArea.ToString());
        Assert.True(session.Undo());
        Assert.Equal(settings.PrintAreas.ToArray(), ((WorkbookDocument)session.Snapshot.Document).Sheets[0].PrintSettings!.PrintAreas.ToArray());
    }

    [Fact]
    public async Task EditAndClearPrintAreasWithoutRebuildingUnsupportedNativePrintOptions()
    {
        var settings = new WorksheetPrintSettings { PrintAreas = Areas("F80:G83,B2:C57") };
        using var fixture = new MemoryStream();
        var model = Table(settings);
        await using (var original = ExcelSdk.FromDocument(model))
            await original.SaveCopyAsync(fixture, Format.Xlsx);
        using (var zip = new ZipArchive(fixture, ZipArchiveMode.Update, leaveOpen: true))
        {
            var entry = zip.GetEntry("xl/worksheets/sheet1.xml")!;
            XDocument xml;
            using (var input = entry.Open()) xml = XDocument.Load(input);
            var sheet = xml.Root!;
            sheet.Element(sheet.Name.Namespace + "pageSetup")!.SetAttributeValue("horizontalDpi", 600);
            entry.Delete();
            using var output = zip.CreateEntry("xl/worksheets/sheet1.xml").Open();
            xml.Save(output);
        }
        byte[] native = fixture.ToArray();
        var edited = Areas("B2:C57,F82:G83");
        var changed = await SaveWithAreas(native, edited);
        var cleared = await SaveWithAreas(changed, []);
        foreach (byte[] bytes in new[] { changed, cleared })
        {
            using var before = new ZipArchive(new MemoryStream(native));
            using var after = new ZipArchive(new MemoryStream(bytes));
            foreach (var entry in before.Entries.Where(entry => entry.FullName is not ("xl/workbook.xml" or "jalium/identities.xml")))
                Assert.True(Read(entry).AsSpan().SequenceEqual(Read(after.GetEntry(entry.FullName)!)), entry.FullName);
        }
        await using var reopened = await ExcelSdk.OpenAsync(new MemoryStream(cleared), new("cleared.xlsx"));
        Assert.Equal(model.Sheets[0].Id, ExcelSdk.GetDocument(reopened).Sheets[0].Id);
        Assert.Empty(ExcelSdk.GetDocument(reopened).Sheets[0].PrintSettings!.PrintAreas);

        static async Task<byte[]> SaveWithAreas(byte[] input, ImmutableArray<CellRange> areas)
        {
            await using var session = await ExcelSdk.OpenAsync(new MemoryStream(input), new("fixture.xlsx"));
            var sheet = ExcelSdk.GetDocument(session).Sheets[0];
            var edit = new SetWorksheetPrintSettings(sheet.Id, sheet.PrintSettings! with { PrintAreas = areas });
            Assert.True(session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "print-areas", [edit])).Changed);
            Assert.DoesNotContain(session.PreviewSave(Format.Xlsx).Notices, notice => notice.Impact == CompatibilityImpact.PotentialLoss);
            using var output = new MemoryStream();
            await session.SaveCopyAsync(output, Format.Xlsx);
            return output.ToArray();
        }

        static byte[] Read(ZipArchiveEntry entry)
        {
            using var source = entry.Open();
            using var copy = new MemoryStream();
            source.CopyTo(copy);
            return copy.ToArray();
        }
    }

    private static WorkbookDocument Table(WorksheetPrintSettings settings, bool anchored = false)
    {
        var sheet = Worksheet.Create("Quarterly, 'Review") with
        {
            PrintSettings = settings,
            RowHeights = anchored ? ImmutableDictionary<int, double>.Empty.Add(1, 22) : ImmutableDictionary<int, double>.Empty,
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(Address("B1"), new("Header East")).Add(Address("F1"), new("Header West"))
                .Add(Address("F80"), new("LATE REGION")).Add(Address("B2"), new("EARLY REGION"))
                .Add(Address("B55"), new("CONTINUATION")).Add(Address("D66"), new("EXCLUDED TEXT"))
        };
        return new WorkbookDocument(Guid.NewGuid(), [sheet]);
    }

    private static ImmutableArray<CellRange> Areas(string input)
    {
        Assert.True(WorksheetPrintSettings.TryParseAreas(input, out var areas));
        return areas;
    }

    private static CellAddress Address(string input) =>
        CellAddress.TryParse(input, out var address) ? address : throw new ArgumentException(nameof(input));
}
