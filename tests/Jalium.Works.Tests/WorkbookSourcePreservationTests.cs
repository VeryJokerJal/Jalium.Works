using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorkbookSourcePreservationTests
{
    private const string ExtensionPart = "customXml/retained.bin";
    private const string Chain = "xl/calcChain.xml";
    private const string RootRelationships = "_rels/.rels";
    private const string WorkbookRelationships = "xl/_rels/workbook.xml.rels";
    private const string Inputs = "xl/worksheets/sheet1.xml";
    private const string Totals = "xl/worksheets/sheet2.xml";
    private static readonly XNamespace Sheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Relationships = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace Extension = "urn:example:retained-workbook-data";
    private static readonly byte[] OpaqueBytes = [0, 7, 255, 116, 31, 22];

    [Fact]
    public async Task UpdatesNativeCellsViewsAndCachesAndKeepsUntouchedPartsAndIdentities()
    {
        byte[] original = await Source();
        await using var work = await Open(original);
        var book = ExcelSdk.GetDocument(work);
        Guid inputs = book.Sheets[0].Id;
        const string text = "  中文 < & _x0041_\r\n🚀\u0001  ";
        Set(work, new SetCells(inputs, ImmutableDictionary<CellAddress, Cell?>.Empty
            .Add(At("A1"), new("10", CellValueKind.Number, book.Sheets[0].Cells[At("A1")].Style))
            .Add(At("A2"), null)
            .Add(At("D10"), new(text, CellValueKind.Text))
            .Add(At("F10"), new("=B1+2"))
            .Add(At("B2"), new("TRUE", CellValueKind.Boolean))));
        Set(work, new SetFrozenPane(inputs, new(1, 0)));

        var preview = work.PreviewSave(WorksFormat.Xlsx);
        Assert.False(preview.RequiresConfirmation);
        Assert.Contains(preview.Notices, notice => notice.Code == "XLS-PACKAGE-PRESERVED");
        byte[] result = await Save(work);
        var before = Entries(original);
        var after = Entries(result);
        Assert.Equal(before[ExtensionPart], after[ExtensionPart]);
        Assert.Equal(before["xl/worksheets/_rels/sheet2.xml.rels"], after["xl/worksheets/_rels/sheet2.xml.rels"]);
        Assert.Equal("third-party rule", Xml(after[Inputs]).Descendants(Extension + "payload").Single().Value);
        Assert.DoesNotContain(Chain, after.Keys);
        Assert.DoesNotContain(Xml(after[WorkbookRelationships]).Elements(),
            relation => ((string?)relation.Attribute("Type"))?.EndsWith("/calcChain") == true);
        Assert.Equal("30", StoredCell(after, Inputs, "B1").Element(Sheet + "v")!.Value);
        Assert.Equal("32", StoredCell(after, Inputs, "F10").Element(Sheet + "v")!.Value);
        Assert.Equal("31", StoredCell(after, Totals, "A1").Element(Sheet + "v")!.Value);
        Assert.Equal(before["xl/styles.xml"], after["xl/styles.xml"]);

        await using var reopened = await Open(result);
        var saved = ExcelSdk.GetDocument(reopened);
        Assert.Equal(book.Id, saved.Id);
        Assert.Equal(book.Sheets.Select(item => item.Id), saved.Sheets.Select(item => item.Id));
        Assert.Equal(text, saved.Sheets[0].Cells[At("D10")].Input);
        Assert.Equal(CellValueKind.Boolean, saved.Sheets[0].Cells[At("B2")].ValueKind);
        Assert.False(saved.Sheets[0].Cells.ContainsKey(At("A2")));
        Assert.Equal(new FrozenWorksheetPane(1, 0), saved.Sheets[0].FrozenPane);
        Assert.Equal(result, await Save(reopened));
    }

    [Fact]
    public async Task ValueEditKeepsCalculationChainAndManualCalculationSettings()
    {
        byte[] original = await Source(manual: true);
        await using var work = await Open(original);
        var sheet = ExcelSdk.GetDocument(work).Sheets[0];
        Set(work, new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty
            .Add(At("A1"), new("14", CellValueKind.Number, sheet.Cells[At("A1")].Style))));
        var preview = work.PreviewSave(WorksFormat.Xlsx);
        Assert.Contains(preview.Notices, notice => notice.Code == "XLS-PACKAGE-RECALC" && notice.Impact == CompatibilityImpact.Limited);
        Assert.False(preview.RequiresConfirmation);
        var before = Entries(original);
        var after = Entries(await Save(work));
        Assert.Equal(before[Chain], after[Chain]);
        Assert.Equal(before["xl/workbook.xml"], after["xl/workbook.xml"]);
        Assert.Equal(before[Totals], after[Totals]);
        Assert.Equal("12", StoredCell(after, Inputs, "B1").Element(Sheet + "v")!.Value);
    }

    [Fact]
    public async Task UnrelatedEditKeepsNativeSharedFormulaAndTargetedEditReportsItsLocation()
    {
        byte[] source = await Source(shared: true);
        await using var work = await Open(source);
        var sheet = ExcelSdk.GetDocument(work).Sheets[0];
        var before = Entries(source);
        Set(work, new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(At("D1"), new("Independent"))));
        Assert.False(work.PreviewSave(WorksFormat.Xlsx).RequiresConfirmation);
        var after = Entries(await Save(work));
        Assert.True(XNode.DeepEquals(StoredCell(before, Inputs, "B1"), StoredCell(after, Inputs, "B1")));
        Assert.True(XNode.DeepEquals(StoredCell(before, Inputs, "B2"), StoredCell(after, Inputs, "B2")));

        Set(work, new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty
            .Add(At("B2"), new("5", CellValueKind.Number, sheet.Cells[At("B2")].Style))));
        var preview = work.PreviewSave(WorksFormat.Xlsx);
        Assert.Contains(preview.Notices, notice => notice.Code == "XLS-PACKAGE-CELL-EXTENSION" && notice.Location == "Inputs!B2");
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<WorksSdkException>(() => work.SaveCopyAsync(output, WorksFormat.Xlsx));
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public async Task SignedPackageStillRequiresCompatibilityConfirmationBeforeWriting()
    {
        byte[] source = await Source(signed: true);
        await using var work = await Open(source);
        Assert.Equal(source, await Save(work));
        var sheet = ExcelSdk.GetDocument(work).Sheets[0];
        Set(work, new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty
            .Add(At("A1"), new("6", CellValueKind.Number, sheet.Cells[At("A1")].Style))));
        var preview = work.PreviewSave(WorksFormat.Xlsx);
        Assert.True(preview.RequiresConfirmation);
        Assert.Contains(preview.Notices, notice => notice.Code == "OOXML-SIGNATURE");
        Assert.DoesNotContain(preview.Notices, notice => notice.Code == "XLS-PACKAGE-PRESERVED");
    }

    private static async Task<byte[]> Source(bool manual = false, bool shared = false, bool signed = false)
    {
        var inputs = Worksheet.Create("Inputs") with { Cells = ImmutableDictionary<CellAddress, Cell>.Empty
            .Add(At("A1"), new("4", CellValueKind.Number)).Add(At("A2"), new("Clear this"))
            .Add(At("B1"), new("=A1*3")) };
        var totals = Worksheet.Create("Totals") with { Cells = ImmutableDictionary<CellAddress, Cell>.Empty
            .Add(At("A1"), new("=Inputs!B1+1")) };
        await using var seed = ExcelSdk.FromDocument(new(Guid.NewGuid(), [inputs, totals]));
        using var stream = new MemoryStream();
        await seed.SaveCopyAsync(stream, WorksFormat.Xlsx);
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
        {
            Mutate(archive, RootRelationships, root => root.Elements().Where(edge =>
                ((string?)edge.Attribute("Type"))?.EndsWith("/relationships/identity") == true).Remove());
            archive.GetEntry("jalium/identities.xml")!.Delete();
            Mutate(archive, "[Content_Types].xml", root => root.Add(
                new XElement(root.Name.Namespace + "Override", new XAttribute("PartName", "/" + ExtensionPart),
                    new XAttribute("ContentType", "application/octet-stream")),
                new XElement(root.Name.Namespace + "Override", new XAttribute("PartName", "/" + Chain),
                    new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.calcChain+xml"))));
            using (var bytes = archive.CreateEntry(ExtensionPart).Open()) bytes.Write(OpaqueBytes);
            Add(archive, "xl/worksheets/_rels/sheet2.xml.rels", new XElement(Relationships + "Relationships",
                Relation("rIdExample", "urn:example:retained", "../../" + ExtensionPart)));
            Mutate(archive, WorkbookRelationships, root => root.Add(Relation("rIdCalc",
                "http://schemas.openxmlformats.org/officeDocument/2006/relationships/calcChain", "calcChain.xml")));
            Add(archive, Chain, new XElement(Sheet + "calcChain",
                new XElement(Sheet + "c", new XAttribute("r", "B1"), new XAttribute("i", 1)),
                new XElement(Sheet + "c", new XAttribute("r", "A1"), new XAttribute("i", 2))));
            if (manual) Mutate(archive, "xl/workbook.xml", root =>
            {
                root.Element(Sheet + "calcPr")!.SetAttributeValue("calcMode", "manual");
                root.Element(Sheet + "calcPr")!.SetAttributeValue("fullCalcOnLoad", "0");
            });
            Mutate(archive, Inputs, root =>
            {
                root.Add(new XElement(Sheet + "extLst", new XElement(Sheet + "ext", new XAttribute("uri", "urn:example:retained"),
                    new XElement(Extension + "payload", "third-party rule"))));
                if (!shared) return;
                var f = root.Descendants(Sheet + "f").Single();
                f.Add(new XAttribute("t", "shared"), new XAttribute("si", 0), new XAttribute("ref", "B1:B2"));
                root.Descendants(Sheet + "row").Last().Add(new XElement(Sheet + "c", new XAttribute("r", "B2"),
                    new XElement(Sheet + "f", new XAttribute("t", "shared"), new XAttribute("si", 0)), new XElement(Sheet + "v", 0)));
            });
            if (signed)
            {
                Mutate(archive, RootRelationships, root => root.Add(Relation("rIdPackageSignature",
                    "http://schemas.openxmlformats.org/package/2006/relationships/digital-signature/origin", "other/signature-origin.sigs")));
                using var marker = archive.CreateEntry("other/signature-origin.sigs").Open();
                marker.Write("<signature/>"u8);
            }
        }
        return stream.ToArray();
    }

    private static XElement Relation(string id, string type, string target) => new(Relationships + "Relationship",
        new XAttribute("Id", id), new XAttribute("Type", type), new XAttribute("Target", target));

    private static void Add(ZipArchive archive, string path, XElement tree)
    {
        using var output = archive.CreateEntry(path).Open();
        tree.Save(output);
    }

    private static void Mutate(ZipArchive archive, string path, Action<XElement> edit)
    {
        using var part = archive.GetEntry(path)!.Open();
        var root = XElement.Load(part);
        edit(root);
        part.SetLength(0);
        part.Position = 0;
        root.Save(part);
    }

    private static Dictionary<string, byte[]> Entries(byte[] payload)
    {
        using var zip = new ZipArchive(new MemoryStream(payload), ZipArchiveMode.Read);
        return zip.Entries.ToDictionary(entry => entry.FullName, entry =>
        {
            using var stream = entry.Open();
            using var contents = new MemoryStream();
            stream.CopyTo(contents);
            return contents.ToArray();
        });
    }

    private static XElement Xml(byte[] bytes) => XElement.Load(new MemoryStream(bytes));
    private static XElement StoredCell(Dictionary<string, byte[]> parts, string path, string address) =>
        Xml(parts[path]).Descendants(Sheet + "c").Single(cell => (string?)cell.Attribute("r") == address);
    private static CellAddress At(string location) => CellAddress.TryParse(location, out var result) ? result : throw new ArgumentException(nameof(location));
    private static Task<WorksSession> Open(byte[] package) => ExcelSdk.OpenAsync(new MemoryStream(package), new("Workbook.xlsx"));
    private static async Task<byte[]> Save(WorksSession workbook)
    {
        using var output = new MemoryStream();
        await workbook.SaveCopyAsync(output, WorksFormat.Xlsx);
        return output.ToArray();
    }

    private static void Set(WorksSession session, DocumentEdit command) =>
        Assert.True(session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(),
            "source-package-test", [command])).Changed);
}
