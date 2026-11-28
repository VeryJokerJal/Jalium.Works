using System.Collections.Immutable;
using System.Globalization;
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

public sealed class WorksheetIconFormatTests
{
    [Fact]
    public async Task AllBuiltInSetsHaveDistinctUsableLevelsAndNumericOnlyIcons()
    {
        var all = WorksheetIconSets.All;
        Assert.Equal(20, all.Length);
        var area = new CellRange(new(0, 0), new(6, all.Length - 1));
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        var rules = ImmutableArray.CreateBuilder<WorksheetConditionalFormat>();
        for (int column = 0; column < all.Length; column++)
        {
            var set = all[column];
            var thresholds = WorksheetIconSets.DefaultThresholds(set);
            Assert.Equal(WorksheetIconSets.LevelCount(set), thresholds.Length);
            for (int index = 0; index < thresholds.Length; index++)
            {
                // With fixed boundaries these values address every displayed level.
                cells[new(index, column)] = Number(index * 10);
            }
            cells[new(6, column)] = new("=NA()");
            rules.Add(Rule(new(new(0, column), new(6, column)), new IconSetCondition(set,
                [.. thresholds.Select((value, index) => new WorksheetConditionalThreshold(WorksheetThresholdKind.Number, index * 10))],
                Reverse: true)));
        }
        var sheet = Worksheet.Create("Symbol inventory") with { Cells = cells.ToImmutable(), ConditionalFormats = rules.ToImmutable() };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var cellsByAddress = (await session.CalculateAsync(sheet.Id, area)).Cells.ToDictionary(cell => cell.Address);
        for (int column = 0; column < all.Length; column++)
        {
            var set = all[column];
            int count = WorksheetIconSets.LevelCount(set);
            for (int row = 0; row < count; row++)
            {
                var icon = cellsByAddress[new(row, column)].Icon;
                Assert.Equal(new WorksheetCellIcon(set, count - 1 - row, true), icon);
                Assert.NotEmpty(icon!.Glyph);
            }
            var error = cellsByAddress[new(6, column)];
            Assert.Equal(FormulaValue.Error("#N/A"), error.Value);
            Assert.Null(error.Icon);
        }
    }

    [Fact]
    public async Task CustomLevelsRespectPercentileBoundariesAndKeepIdsAndRulePriority()
    {
        var sheet = SignalSheet("Forecast", custom: true);
        var book = new WorkbookDocument(Guid.NewGuid(), [sheet]);
        await using var session = ExcelSdk.FromDocument(book);
        AssertCustom(book, sheet.Id);
        foreach (var format in new[] { WorksFormat.Xlsx, WorksFormat.Works })
        {
            using var data = new MemoryStream();
            await session.SaveCopyAsync(data, format);
            data.Position = 0;
            await using var restored = await ExcelSdk.OpenAsync(data, new WorksOpenOptions("forecast" + DocumentStore.Extension(format)));
            Assert.Empty(restored.Compatibility);
            var reopened = ExcelSdk.GetDocument(restored);
            Assert.Equal(sheet.ConditionalFormats.Select(rule => rule.Id), reopened.Sheets[0].ConditionalFormats.Select(rule => rule.Id));
            var custom = Assert.IsType<IconSetCondition>(reopened.Sheets[0].ConditionalFormats[1].Condition);
            Assert.Equal(WorksheetIconSet.FourArrows, custom.Set);
            Assert.Equal(WorksheetThresholdKind.Percentile, custom.Thresholds[2].Kind);
            Assert.False(custom.Thresholds[2].Inclusive);
            Assert.Null(custom.CustomIcons[0]);
            Assert.Equal(new WorksheetIconReference(WorksheetIconSet.Stars, 2), custom.CustomIcons[^1]);
            AssertCustom(reopened, sheet.Id);
        }
    }

    [Fact]
    public async Task X14IconsRoundTripThroughTableFilteringAndWorksheetSort()
    {
        var filtered = SignalSheet("Quality");
        var sorted = SignalSheet("Status");
        var boxes = new IconSetCondition(WorksheetIconSet.Boxes, WorksheetIconSets.DefaultThresholds(WorksheetIconSet.Boxes));
        sorted = sorted with { ConditionalFormats = [Rule(Area("B2", "B12"), boxes)] };
        var book = new WorkbookDocument(Guid.NewGuid(), [filtered, sorted]);
        await using var session = ExcelSdk.FromDocument(book);
        var data = Area("A1", "C12");
        var table = new WorkbookTable(Guid.NewGuid(), "QualityRegister", data, [new("Record"), new("Score"), new("Companion")]);
        Commit(session, new SetWorkbookTable(filtered.Id, table));
        var stars = new WorksheetIconFilter(WorksheetIconSet.Stars, 2);
        ExcelSdk.SetTableFilter(session, filtered.Id, table.Id, [new(1, stars)]);
        var priority = new WorksheetIconFilter(WorksheetIconSet.Boxes, 4);
        var visuals = await ExcelSdk.GetSortVisualsAsync(session, sorted.Id, Area("A2", "C12"), 1,
            WorksheetSortOrientation.Rows, WorksheetFilterVisualKind.Icon);
        Assert.Contains(priority, visuals.Choices);
        ExcelSdk.ApplySort(session, new(sorted.Id, data, [new(1) { Appearance = priority }], true));
        using var bytes = new MemoryStream();
        await session.SaveCopyAsync(bytes, WorksFormat.Xlsx);
        bytes.Position = 0;
        using (var package = new ZipArchive(bytes, ZipArchiveMode.Read, leaveOpen: true))
        {
            var tableXml = ReadPart(package, "xl/tables/table1.xml");
            var sortXml = ReadPart(package, "xl/worksheets/sheet2.xml");
            const string extension = "http://schemas.microsoft.com/office/spreadsheetml/2009/9/main";
            Assert.Equal("{78C0D931-6437-407d-A8EE-F0AAD7539E65}",
                (string?)sortXml.Descendants(XName.Get("conditionalFormattings", extension)).Single().Parent!.Attribute("uri"));
            Assert.Equal("3Stars", (string?)tableXml.Descendants(XName.Get("iconFilter", extension)).Single().Attribute("iconSet"));
            Assert.Equal("4", (string?)sortXml.Descendants(XName.Get("sortCondition", extension)).Single().Attribute("iconId"));
        }
        bytes.Position = 0;
        using (var xlsx = SpreadsheetDocument.Open(bytes, false, new OpenSettings
        {
            MarkupCompatibilityProcessSettings = new(MarkupCompatibilityProcessMode.ProcessAllParts, FileFormatVersions.Office2019)
        }))
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(xlsx));
        bytes.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("status.xlsx"));
        Assert.Empty(reopened.Compatibility);
        Assert.Equal(stars, ExcelSdk.GetTableFilter(reopened, filtered.Id, table.Id)!.Columns.Single().Criteria);
        Assert.Equal(priority, ExcelSdk.GetSortState(reopened, sorted.Id)!.Keys.Single().Appearance);
        var result = ExcelSdk.GetDocument(reopened);
        var calc = new WorkbookCalculation(result);
        var visibility = calc.GetRowVisibility(filtered.Id);
        Assert.Equal([2, 6, 8], Enumerable.Range(1, 11).Where(visibility.IsVisible).ToArray());
        Assert.Equal(270, calc.Value(filtered.Id, Address("E1")).Number);
        Assert.Equal("Q02", result.Sheets[1].Cells[Address("A2")].Input);
        Assert.Equal("=IFERROR(B2*2,0)", result.Sheets[1].Cells[Address("C2")].Input);
        Assert.Equal(180, calc.Value(sorted.Id, Address("C2")).Number);
    }

    [Fact]
    public async Task PageImagesPaintReplacementIconsAndPdfOmitsIconOnlyValues()
    {
        var sheet = Worksheet.Create("Dispatch grid") with
        {
            Cells = new Dictionary<CellAddress, Cell>
            {
                [Address("A1")] = new("Dispatch"),
                [Address("A2")] = new("Cutoff low"), [Address("B2")] = Number(1100011),
                [Address("A3")] = new("Cutoff high"), [Address("B3")] = Number(2600026),
            }.ToImmutableDictionary(),
            ConditionalFormats =
            [
                Rule(Area("B2", "B3"), new IconSetCondition(WorksheetIconSet.Triangles,
                    [new(WorksheetThresholdKind.Percent, 0), new(WorksheetThresholdKind.Number, 1200000),
                     new(WorksheetThresholdKind.Number, 2300000)], ShowValue: false)
                { CustomIcons = [null, new(WorksheetIconSet.Triangles, 1), new(WorksheetIconSet.Stars, 2)] })
            ]
        };
        var snapshot = new DocumentSnapshot(0, new WorkbookDocument(Guid.NewGuid(), [sheet]));
        using var png = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(snapshot, png, new PngPageOptions(Dpi: 144));
        using var pixels = SKBitmap.Decode(png.ToArray());
        Assert.Contains(new SKColor(0xA8, 0x71, 0x1C), pixels.Pixels);
        var pdf = await DocumentOutput.RenderPdfAsync(snapshot, "Dispatch");
        var content = ImmutableArray.Create(pdf.Bytes);
        Assert.Empty(await DocumentOutput.FindPdfAsync(content, "1100011"));
        Assert.Empty(await DocumentOutput.FindPdfAsync(content, "2600026"));
        Assert.Single(await DocumentOutput.FindPdfAsync(content, "Cutoff high"));
    }

    private static void AssertCustom(WorkbookDocument book, Guid sheet)
    {
        var calc = new WorkbookCalculation(book);
        var low = calc.GetCellAppearance(sheet, Address("B2"));
        Assert.Null(low.Icon);
        Assert.False(low.ShowValue);
        var high = calc.GetCellAppearance(sheet, Address("B3"));
        Assert.Equal(new WorksheetCellIcon(WorksheetIconSet.Stars, 2, false), high.Icon);
        Assert.Equal(new WorksheetCellIcon(WorksheetIconSet.Stars, 1, false), calc.GetCellAppearance(sheet, Address("B5")).Icon);
        // Equal to the median of the values, which are also present in a hidden row.
        Assert.Equal(new WorksheetCellIcon(WorksheetIconSet.Triangles, 0, false), calc.GetCellAppearance(sheet, Address("B12")).Icon);
    }

    private static Worksheet SignalSheet(string name, bool custom = false)
    {
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        int[] values = [10, 90, 15, 65, 40, 80, 20, 100, 48, 35, 44];
        cells[Address("A1")] = new("Record"); cells[Address("B1")] = new("Score"); cells[Address("C1")] = new("Companion");
        cells[Address("E1")] = new("=SUBTOTAL(109,B2:B12)");
        for (int index = 0; index < values.Length; index++)
        {
            int row = index + 1;
            cells[new(row, 0)] = new($"Q{row:00}");
            cells[new(row, 1)] = Number(values[index]);
            cells[new(row, 2)] = new($"=IFERROR(B{row + 1}*2,0)");
        }
        var fallback = new IconSetCondition(WorksheetIconSet.Arrows, WorksheetIconSets.DefaultThresholds(WorksheetIconSet.Arrows));
        var range = Area("B2", "B12");
        var primary = new IconSetCondition(WorksheetIconSet.Stars,
            [new(WorksheetThresholdKind.Percent, 0), new(WorksheetThresholdKind.Percent, 33), new(WorksheetThresholdKind.Number, 80)]);
        var replacement = new IconSetCondition(WorksheetIconSet.FourArrows,
            [new(WorksheetThresholdKind.Percent, 0), new(WorksheetThresholdKind.Number, 20),
             new(WorksheetThresholdKind.Percentile, 50, false), new(WorksheetThresholdKind.Number, 80)], Reverse: true, ShowValue: false)
        { CustomIcons = [null, new(WorksheetIconSet.Triangles, 0), new(WorksheetIconSet.Stars, 1), new(WorksheetIconSet.Stars, 2)] };
        return Worksheet.Create(name) with
        {
            Cells = cells.ToImmutable(), ManuallyHiddenRows = custom ? [8] : [],
            ConditionalFormats = custom
                ? [new(Guid.NewGuid(), [range], new CellValueCondition(WorksheetValidationOperator.Equal, 90), new(Color: "#355B45")),
                   Rule(range, replacement), Rule(range, fallback)]
                : [Rule(range, primary)]
        };
    }

    private static WorksheetConditionalFormat Rule(CellRange area, WorksheetCondition condition) => new(Guid.NewGuid(), [area], condition, new());
    private static Cell Number(int value) => new(value.ToString(CultureInfo.InvariantCulture), CellValueKind.Number);
    private static CellRange Area(string first, string last) => new(Address(first), Address(last));
    private static CellAddress Address(string text) => CellAddress.TryParse(text, out var address) ? address : throw new ArgumentException(text);
    private static void Commit(WorksSession session, DocumentEdit edit) =>
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "conditional-icon-tests", [edit]));
    private static XDocument ReadPart(ZipArchive package, string path)
    {
        using var part = package.GetEntry(path)!.Open();
        return XDocument.Load(part);
    }
}
