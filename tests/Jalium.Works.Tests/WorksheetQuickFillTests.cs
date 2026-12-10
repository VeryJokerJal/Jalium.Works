using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetQuickFillTests
{
    private const string TargetPart = "xl/worksheets/sheet1.xml";
    private const string PreservedPart = "customXml/quick-fill-proof.bin";
    private static readonly XNamespace SheetXml = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    [Fact]
    public async Task AdditionalExamplesResolvePatternsThatOnlyDifferBeyondThePreviewSample()
    {
        const int distinguishedRow = 46, followingRow = 47;
        var values = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        for (int row = 0; row <= followingRow; row++)
        {
            var first = row switch { 0 => "甲-一", 1 => "乙-二", distinguishedRow => "丙-三", followingRow => "寅-熊", _ => $"行-{(char)(0x4E00 + row)}" };
            var second = row switch { distinguishedRow => "丁-四", followingRow => "卯-兔", _ => first };
            values.Add(new(row, 0), Text(first));
            values.Add(new(row, 1), Text(second));
            if (row < 2) values.Add(new(row, 2), Text(first));
        }

        var sheet = Worksheet.Create("Patterns") with { Cells = values.ToImmutable() };
        var workbook = new WorkbookDocument(Guid.NewGuid(), [sheet]);
        await using var session = ExcelSdk.FromDocument(workbook);
        var target = new CellRange(new(0, 2), new(followingRow, 2));
        var ambiguous = ExcelSdk.PreviewQuickFill(session, sheet.Id, target, [0, 1]);
        Assert.Equal(WorksheetQuickFillStatus.Ambiguous, ambiguous.Status);
        Assert.Same(workbook, session.GetSnapshot().Document);

        var plans = Enumerable.Range(0, ambiguous.Candidates.Length).Select(ambiguous.CreatePlan).ToArray();
        var differing = new CellAddress(distinguishedRow, 2);
        Assert.All(ambiguous.Candidates, candidate =>
        {
            Assert.InRange(candidate.Rows.Length, 1, 36);
            Assert.Contains(candidate.Rows, row => row.Address == differing && !row.IsExample);
        });
        var left = FindPlan(plans, differing, "丙-三");
        var right = FindPlan(plans, differing, "丁-四");
        for (int row = 2; row < 38; row++) Assert.Equal(left.Values[new(row, 2)], right.Values[new(row, 2)]);

        Set(session, sheet.Id, differing, Text("丙-三"));
        var conflict = Assert.Throws<WorksSdkException>(() => ExcelSdk.ApplyQuickFill(session, ambiguous, 0));
        Assert.Equal("REVISION_CONFLICT", conflict.Diagnostic.Code);
        var baseline = session.GetSnapshot();
        var refined = ExcelSdk.PreviewQuickFill(session, sheet.Id, target, [0, 1], exampleRows: [0, 1, distinguishedRow]);
        Assert.Equal(WorksheetQuickFillStatus.Ready, refined.Status);
        Assert.Single(refined.Candidates);
        var edits = Assert.IsType<SetCells>(refined.CreatePlan(0).Command);
        Assert.DoesNotContain(differing, edits.Values.Keys);
        Assert.Equal(Text("寅-熊"), edits.Values[new(followingRow, 2)]);
        Assert.Equal(baseline.Revision + 1, ExcelSdk.ApplyQuickFill(session, refined, 0).Revision);
        Assert.True(session.Undo());
        Assert.Same(baseline.Document, session.GetSnapshot().Document);
        Assert.True(session.Redo());
        Assert.Equal(Text("寅-熊"), ExcelSdk.GetDocument(session).Sheets[0].Cells[new(followingRow, 2)]);
    }

    [Fact]
    public async Task JoinsLiteralTextWithoutChangingExamplesOrUnresolvedRows()
    {
        var targetStyle = new CellStyle(Bold: true);
        var workbook = Create(
            ("A1", Text("001")), ("B1", Text("東")), ("C1", Text("東 / 001") with { Style = targetStyle }),
            ("A2", Text("0029")), ("B2", Text("西南")), ("C2", Text("西南 / 0029")),
            ("A3", Text("00217")), ("B3", Text("=確認")), ("C3", new Cell("", Style: targetStyle)),
            ("B4", Text("舟")), ("A5", new Cell("#N/A", CellValueKind.Error)), ("B5", Text("北")),
            ("A6", Text("00431")), ("B6", Text("舟")), ("C6", Text("已有内容")));
        await using var session = ExcelSdk.FromDocument(workbook);
        var sheet = Assert.Single(workbook.Sheets);
        var range = Range("C1", "C6");
        var defaultPreview = ExcelSdk.PreviewQuickFill(session, sheet.Id, range, [0, 1]);
        Assert.Equal(1, defaultPreview.SkippedExistingRows);
        Assert.Equal(0, Assert.Single(defaultPreview.Candidates).OverwriteCount);
        var defaultEdits = Assert.IsType<SetCells>(defaultPreview.CreatePlan(0).Command);
        Assert.Equal(At("C3"), Assert.Single(defaultEdits.Values).Key);
        Assert.Same(workbook, session.GetSnapshot().Document);
        Assert.True(ExcelSdk.ApplyQuickFill(session, defaultPreview, 0).Changed);
        var withoutOverwrite = ExcelSdk.GetDocument(session).Sheets[0];
        Assert.Equal(Text("已有内容"), withoutOverwrite.Cells[At("C6")]);
        Assert.Equal(Text("=確認 / 00217") with { Style = targetStyle }, withoutOverwrite.Cells[At("C3")]);
        Assert.True(session.Undo());

        var preview = ExcelSdk.PreviewQuickFill(session, sheet.Id, range, [0, 1], allowOverwrite: true);
        Assert.Equal(WorksheetQuickFillStatus.Ready, preview.Status);
        var candidate = Assert.Single(preview.Candidates);
        Assert.Equal(2, candidate.UnresolvedCount);
        Assert.Equal(1, candidate.OverwriteCount);
        var edits = Assert.IsType<SetCells>(preview.CreatePlan(0).Command);
        Assert.Equal(new[] { At("C3"), At("C6") }, edits.Values.Keys.Order());
        Assert.True(ExcelSdk.ApplyQuickFill(session, preview, 0).Changed);
        var result = ExcelSdk.GetDocument(session).Sheets[0];
        Assert.Equal(Text("=確認 / 00217") with { Style = targetStyle }, result.Cells[At("C3")]);
        Assert.Equal(Text("舟 / 00431"), result.Cells[At("C6")]);
        Assert.Equal(sheet.Cells[At("C1")], result.Cells[At("C1")]);
        Assert.Equal(sheet.Cells[At("C2")], result.Cells[At("C2")]);
        Assert.False(result.Cells.ContainsKey(At("C4")));
        Assert.False(result.Cells.ContainsKey(At("C5")));
        Assert.True(session.Undo());
        Assert.Same(workbook, session.GetSnapshot().Document);
    }

    [Fact]
    public void SharedEmailDomainOffersTheDelimiterRuleWithoutExhaustingTheSearch()
    {
        var workbook = Create(
            ("A1", Text("alice@example.com")), ("B1", Text("example.com")),
            ("A2", Text("bob@example.com")), ("B2", Text("example.com")),
            ("A3", Text("zoe@test.io")));
        var sheet = Assert.Single(workbook.Sheets);
        var preview = WorksheetCleanup.PreviewQuickFill(new(0, workbook), sheet.Id, Range("B1", "B3"), [0]);
        Assert.Equal(WorksheetQuickFillStatus.Ambiguous, preview.Status);
        var plans = Enumerable.Range(0, preview.Candidates.Length).Select(preview.CreatePlan);
        FindPlan(plans, At("B3"), "test.io");
    }

    [Fact]
    public async Task UnrelatedExamplesDoNotProduceAnApplicableGuess()
    {
        var workbook = Create(("A1", Text("東京")), ("B1", Text("猫")), ("A2", Text("大阪")), ("B2", Text("鳥")),
            ("A3", Text("高知")));
        var sheet = Assert.Single(workbook.Sheets);
        await using var session = ExcelSdk.FromDocument(workbook);
        var preview = ExcelSdk.PreviewQuickFill(session, sheet.Id, Range("B1", "B3"), [0]);
        Assert.Equal(WorksheetQuickFillStatus.NoMatch, preview.Status);
        Assert.Empty(preview.Candidates);
        Assert.Throws<ArgumentOutOfRangeException>(() => preview.CreatePlan(0));
        Assert.Same(workbook, session.GetSnapshot().Document);
    }

    [Fact]
    public async Task ProtectedAndValidatedDestinationsCannotBeFilled()
    {
        var workbook = LiteralFixture();
        var sheet = workbook.Sheets[0];
        var target = Range("B1", "B4");
        var locked = workbook with { Sheets = [sheet with { Protection = new WorksheetProtection() }] };
        Assert.Throws<SpreadsheetProtectionException>(() =>
            WorksheetCleanup.PreviewQuickFill(new(0, locked), sheet.Id, target, [0]).CreatePlan(0));

        var rule = new WorksheetValidation(Guid.NewGuid(), Range("B3", "B3"), WorksheetValidationKind.TextLength,
            WorksheetValidationOperator.Less, 4);
        var validated = workbook with { Sheets = [sheet with { Validations = [rule] }] };
        Assert.Throws<WorksheetValidationException>(() =>
            WorksheetCleanup.PreviewQuickFill(new(0, validated), sheet.Id, target, [0]).CreatePlan(0));

        var unlocked = sheet with
        {
            Protection = new WorksheetProtection(),
            Cells = sheet.Cells.Add(At("B3"), new Cell("", Style: new CellStyle { Locked = false }))
                .Add(At("B4"), new Cell("", Style: new CellStyle { Locked = false }))
        };
        await using var session = ExcelSdk.FromDocument(workbook with { Sheets = [unlocked] });
        var preview = ExcelSdk.PreviewQuickFill(session, sheet.Id, target, [0]);
        Assert.True(ExcelSdk.ApplyQuickFill(session, preview, 0).Changed);
        var result = ExcelSdk.GetDocument(session).Sheets[0];
        Assert.Equal("00217", result.Cells[At("B3")].Input);
        Assert.False(result.Cells[At("B3")].Style!.Locked);
    }

    [Fact]
    public async Task HiddenRowsAreNeitherExamplesNorDestinations()
    {
        var workbook = LiteralFixture();
        var sheet = workbook.Sheets[0] with
        {
            ManuallyHiddenRows = [2, 3],
            Cells = workbook.Sheets[0].Cells.Add(At("B3"), Text("不是示例")).Add(At("A5"), Text("京/00439"))
        };
        await using var session = ExcelSdk.FromDocument(workbook with { Sheets = [sheet] });
        var preview = ExcelSdk.PreviewQuickFill(session, sheet.Id, Range("B1", "B5"), [0], allowOverwrite: true);
        Assert.Equal(2, preview.SkippedHiddenRows);
        Assert.Equal(new[] { 0, 1 }, preview.ExampleRows.ToArray());
        var edits = Assert.IsType<SetCells>(preview.CreatePlan(0).Command);
        Assert.Equal(At("B5"), Assert.Single(edits.Values).Key);
        Assert.True(ExcelSdk.ApplyQuickFill(session, preview, 0).Changed);
        var cells = ExcelSdk.GetDocument(session).Sheets[0].Cells;
        Assert.Equal(Text("不是示例"), cells[At("B3")]);
        Assert.False(cells.ContainsKey(At("B4")));
        Assert.Equal(Text("00439"), cells[At("B5")]);
    }

    [Fact]
    public async Task ExtractedZerosAndFormulaLikeTextRemainLiteralInXlsxAndJwork()
    {
        var workbook = LiteralFixture();
        var sheet = Assert.Single(workbook.Sheets);
        await using var session = ExcelSdk.FromDocument(workbook);
        var preview = ExcelSdk.PreviewQuickFill(session, sheet.Id, Range("B1", "B4"), [0]);
        Assert.Equal(WorksheetQuickFillStatus.Ready, preview.Status);
        Assert.Single(preview.Candidates);
        Assert.True(ExcelSdk.ApplyQuickFill(session, preview, 0).Changed);
        AssertLiteralResults(ExcelSdk.GetDocument(session).Sheets[0]);

        foreach (var format in new[] { WorksFormat.Xlsx, WorksFormat.Works })
        {
            using var copy = new MemoryStream();
            await session.SaveCopyAsync(copy, format);
            if (format == WorksFormat.Xlsx)
            {
                using var zip = new ZipArchive(new MemoryStream(copy.ToArray()));
                var xml = ReadPart(zip, TargetPart);
                AssertNativeLiteral(xml, "B3", "00217");
                AssertNativeLiteral(xml, "B4", "=確認");
            }
            copy.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(copy, new("quick-fill" + DocumentStore.Extension(format)));
            AssertLiteralResults(ExcelSdk.GetDocument(reopened).Sheets[0]);
        }
    }

    [Fact]
    public async Task SameSourceSavePatchesOnlyTheChangedWorksheetAndKeepsOpaqueParts()
    {
        var workbook = LiteralFixture();
        var other = Worksheet.Create("Reference") with { Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(At("A1"), Text("keep")) };
        await using var seed = ExcelSdk.FromDocument(workbook with { Sheets = workbook.Sheets.Add(other) });
        using var original = new MemoryStream();
        await seed.SaveCopyAsync(original, WorksFormat.Xlsx);
        using (var zip = new ZipArchive(original, ZipArchiveMode.Update, leaveOpen: true))
        {
            const string root = "_rels/.rels";
            const string types = "[Content_Types].xml";
            var relationships = ReadPart(zip, root);
            var identity = Assert.Single(relationships.Elements(),
                element => ((string?)element.Attribute("Type"))?.EndsWith("/identity", StringComparison.Ordinal) == true);
            var part = ((string)identity.Attribute("Target")!).TrimStart('/');
            identity.Remove();
            zip.GetEntry(part)!.Delete();
            relationships.Add(new XElement(relationships.Name.Namespace + "Relationship", new XAttribute("Id", "rIdQuickFillProof"),
                new XAttribute("Type", "urn:example:quick-fill-proof"), new XAttribute("Target", PreservedPart)));
            WritePart(zip, root, relationships);
            var manifest = ReadPart(zip, types);
            manifest.Elements().Where(node => (string?)node.Attribute("PartName") == "/" + part).Remove();
            manifest.Add(new XElement(manifest.Name.Namespace + "Override", new XAttribute("PartName", "/" + PreservedPart),
                new XAttribute("ContentType", "application/octet-stream")));
            WritePart(zip, types, manifest);
            using var data = zip.CreateEntry(PreservedPart).Open();
            data.Write([36, 41, 3, 0]);
        }

        var directory = Directory.CreateTempSubdirectory("works-quick-fill-");
        try
        {
            string path = Path.Combine(directory.FullName, "source.xlsx");
            await File.WriteAllBytesAsync(path, original.ToArray());
            var before = Parts(path);
            await using var session = await ExcelSdk.OpenAsync(path);
            var sheet = ExcelSdk.GetDocument(session).Sheets[0];
            var preview = ExcelSdk.PreviewQuickFill(session, sheet.Id, Range("B1", "B4"), [0]);
            Assert.True(ExcelSdk.ApplyQuickFill(session, preview, 0).Changed);
            var save = session.PreviewSave(path);
            Assert.False(save.RequiresConfirmation);
            Assert.Contains(save.Notices, notice => notice.Code == "XLS-PACKAGE-PRESERVED");
            Assert.True((await session.SaveAsync(path)).SourceCommitted);

            var after = Parts(path);
            foreach (var (name, bytes) in before)
                if (name is not (TargetPart or "_rels/.rels" or "[Content_Types].xml" or "xl/workbook.xml"))
                    Assert.Equal(bytes, after[name]);
            using (var zip = ZipFile.OpenRead(path))
            {
                var xml = ReadPart(zip, TargetPart);
                AssertNativeLiteral(xml, "B3", "00217");
                AssertNativeLiteral(xml, "B4", "=確認");
            }
            await using var reopened = await ExcelSdk.OpenAsync(path);
            AssertLiteralResults(ExcelSdk.GetDocument(reopened).Sheets[0]);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static WorkbookDocument LiteralFixture() => Create(
        ("A1", Text("甲/001")), ("B1", Text("001")), ("A2", Text("乙部/0029")), ("B2", Text("0029")),
        ("A3", Text("外部/00217")), ("A4", Text("式/=確認")));

    private static void AssertLiteralResults(Worksheet sheet)
    {
        Assert.Equal(Text("001"), sheet.Cells[At("B1")]);
        Assert.Equal(Text("0029"), sheet.Cells[At("B2")]);
        Assert.Equal(Text("00217"), sheet.Cells[At("B3")]);
        Assert.Equal(Text("=確認"), sheet.Cells[At("B4")]);
        Assert.False(sheet.Cells[At("B4")].IsFormula);
    }

    private static void AssertNativeLiteral(XElement worksheet, string address, string value)
    {
        var cell = Assert.Single(worksheet.Descendants(SheetXml + "c"), node => (string?)node.Attribute("r") == address);
        Assert.Equal("inlineStr", (string?)cell.Attribute("t"));
        Assert.Equal(value, cell.Element(SheetXml + "is")!.Element(SheetXml + "t")!.Value);
        Assert.Null(cell.Element(SheetXml + "f"));
    }

    private static SetCells FindPlan(IEnumerable<WorksheetCleanupPreview> plans, CellAddress address, string expected)
    {
        var match = plans.FirstOrDefault(plan => plan.Command?.Values.GetValueOrDefault(address)?.Input == expected);
        return Assert.IsType<SetCells>(match?.Command);
    }

    private static void Set(WorksSession session, Guid sheetId, CellAddress address, Cell value)
        => session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "quick-fill-test",
            [new SetCells(sheetId, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(address, value))]));

    private static WorkbookDocument Create(params (string Address, Cell Cell)[] cells)
        => new(Guid.NewGuid(), [Worksheet.Create("Quick Fill") with { Cells = cells.ToImmutableDictionary(item => At(item.Address), item => item.Cell) }]);

    private static Cell Text(string value) => new(value, CellValueKind.Text);

    private static CellRange Range(string first, string last) => new(At(first), At(last));

    private static CellAddress At(string value)
    {
        Assert.True(CellAddress.TryParse(value, out var result));
        return result;
    }

    private static XElement ReadPart(ZipArchive zip, string path)
    {
        using var part = zip.GetEntry(path)!.Open();
        return XElement.Load(part);
    }

    private static void WritePart(ZipArchive zip, string path, XElement content)
    {
        zip.GetEntry(path)!.Delete();
        using var output = zip.CreateEntry(path).Open();
        content.Save(output);
    }

    private static Dictionary<string, byte[]> Parts(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        return zip.Entries.ToDictionary(entry => entry.FullName, entry =>
        {
            using var part = entry.Open();
            using var bytes = new MemoryStream();
            part.CopyTo(bytes);
            return bytes.ToArray();
        });
    }
}
