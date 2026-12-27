using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using SkiaSharp;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetEmbeddedObjectTests
{
    private static readonly XNamespace S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace X14 = "http://schemas.microsoft.com/office/spreadsheetml/2009/9/main";
    private static readonly XNamespace Xdr = "http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing";
    private static readonly XNamespace Excel = "urn:schemas-microsoft-com:office:excel";
    private static readonly XNamespace Vml = "urn:schemas-microsoft-com:vml";
    private const string SheetPath = "xl/worksheets/sheet1.xml";
    private const string Rels = "xl/worksheets/_rels/sheet1.xml.rels";
    private const string Legacy = "xl/drawings/controls.vml";
    private const string Check = "xl/ctrlProps/ctrlProp1.xml";
    private const string Spin = "xl/ctrlProps/ctrlProp2.xml";
    private const string Ole = "xl/embeddings/sample.bin";
    private const string Active = "xl/activeX/sample.xml";
    private const string Image = "xl/media/card.png";

    private static byte[] Read(ZipArchive archive, string path)
    {
        using var stream = archive.GetEntry(path)!.Open();
        using var output = new MemoryStream();
        stream.CopyTo(output);
        return output.ToArray();
    }

    private static XElement Part(ZipArchive archive, string path)
    {
        using var stream = archive.GetEntry(path)!.Open();
        return XElement.Load(stream);
    }

    private static void Write(ZipArchive zip, string path, object value)
    {
        zip.GetEntry(path)?.Delete();
        using var entry = zip.CreateEntry(path).Open();
        if (value is XElement xml) xml.Save(entry);
        else entry.Write((byte[])value);
    }

    // Only opaque marker bytes, empty XML and a reserved example address. No native control or macro payload.
    private static async Task<MemoryStream> Fixture(Action<ZipArchive>? alter = null)
    {
        var source = new MemoryStream();
        var sheet = Worksheet.Create("运营") with { Cells = ImmutableDictionary<CellAddress, Cell>.Empty
            .Add(new(1, 1), new("FALSE", CellValueKind.Boolean, new(Bold: true))).Add(new(2, 1), new("4")) };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        await session.SaveCopyAsync(source, Format.Xlsx);
        source.Position = 0;
        using (var zip = new ZipArchive(source, ZipArchiveMode.Update, true))
        {
            var types = Part(zip, "[Content_Types].xml");
            var rels = zip.GetEntry(Rels) is null ? new XElement(Rel + "Relationships") : Part(zip, Rels);
            void Add(string id, string type, string path, string mime, object data)
            {
                types.Add(new XElement(types.Name.Namespace + "Override", new XAttribute("PartName", "/" + path),
                    new XAttribute("ContentType", mime)));
                rels.Add(new XElement(Rel + "Relationship", new XAttribute("Id", id), new XAttribute("Type", R.NamespaceName + "/" + type),
                    new XAttribute("Target", "../" + path[3..])));
                Write(zip, path, data);
            }

            var root = Part(zip, SheetPath);
            XElement Marker(string tag, int col, int row) => new(S + tag,
                new XElement(Xdr + "col", col), new XElement(Xdr + "colOff", 0),
                new XElement(Xdr + "row", row), new XElement(Xdr + "rowOff", 0));
            XElement Properties(bool ole, int left, int top, bool preview = false) => new(S + (ole ? "objectPr" : "controlPr"),
                preview ? new XAttribute(R + "id", "card") : null, new XElement(S + "anchor",
                    new XAttribute("moveWithCells", 1), Marker("from", left, top), Marker("to", left + 3, top + 3)));
            XElement Control(int shape, string id, string name, int top) => new(S + "control", new XAttribute("shapeId", shape),
                new XAttribute(R + "id", id), new XAttribute("name", name), Properties(false, 1, top));
            var controls = new XElement(S + "controls", Control(1025, "check", "复选框 1", 4),
                Control(1026, "spin", "发货批次", 8), Control(1027, "ax", "入库选项", 12));
            var objects = new XElement(S + "oleObjects",
                new XElement(S + "oleObject", new XAttribute("progId", "Package"), new XAttribute("shapeId", 1028),
                    new XAttribute(R + "id", "embedded"), Properties(true, 5, 4, true)),
                new XElement(S + "oleObject", new XAttribute("progId", "Linked.Document"), new XAttribute("shapeId", 1029),
                    new XAttribute(R + "id", "external"), Properties(true, 5, 8)));
            root.Add(new XElement(S + "legacyDrawing", new XAttribute(R + "id", "vml")), objects, controls);
            const string mime = "application/vnd.ms-excel.controlproperties+xml";
            Add("check", "ctrlProp", Check, mime, new XElement(X14 + "formControlPr", new XAttribute("objectType", "CheckBox"),
                new XAttribute("fmlaLink", "$B$2"), new XAttribute("checked", "Unchecked")));
            Add("spin", "ctrlProp", Spin, mime, new XElement(X14 + "formControlPr", new XAttribute("objectType", "Spin"),
                new XAttribute("fmlaLink", "'运营'!$B$3"), new XAttribute("min", 2), new XAttribute("max", 10),
                new XAttribute("inc", 2), new XAttribute("val", 4)));
            Add("ax", "control", Active, "application/vnd.ms-office.activeX+xml", new XElement("marker", "read-only"));
            Add("embedded", "oleObject", Ole, "application/vnd.openxmlformats-officedocument.oleObject",
                Encoding.UTF8.GetBytes("Jalium opaque preview test"));
            rels.Add(new XElement(Rel + "Relationship", new XAttribute("Id", "external"), new XAttribute("Type", R.NamespaceName + "/oleObject"),
                new XAttribute("Target", "https://example.invalid/linked"), new XAttribute("TargetMode", "External")));
            using var bitmap = new SKBitmap(24, 12);
            bitmap.Erase(new SKColor(205, 43, 112));
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            Add("card", "image", Image, "image/png", png.ToArray());

            XElement Shape(int id, string caption, string kind, string link, string bounds, XElement state) =>
                new(Vml + "shape", new XAttribute("id", $"_x0000_s{id}"), new XElement(Vml + "textbox", new XElement("div", caption)),
                    new XElement(Excel + "ClientData", new XAttribute("ObjectType", kind), new XElement(Excel + "Anchor", bounds),
                        new XElement(Excel + "FmlaLink", link), state));
            Add("vml", "vmlDrawing", Legacy, "application/vnd.openxmlformats-officedocument.vmlDrawing",
                new XElement("xml", Shape(1025, "库存已核对", "Checkbox", "$B$2", "1,0,4,0,4,0,7,0", new(Excel + "Checked", 0)),
                    Shape(1030, "配送进度", "Scroll", "$C$4", "5,3,12,4,8,1,15,2", new(Excel + "Val", 34))));
            Write(zip, SheetPath, root);
            Write(zip, Rels, rels);
            Write(zip, "[Content_Types].xml", types);
            alter?.Invoke(zip);
        }
        source.Position = 0;
        return source;
    }

    private static Worksheet Sheet(WorksSession session) => Assert.Single(ExcelSdk.GetDocument(session).Sheets);
    private static WorksheetEmbeddedView Object(WorksSession session, uint id) =>
        Assert.Single(ExcelSdk.GetEmbeddedObjects(session, Sheet(session).Id), view => view.Object.ShapeId == id);

    [Fact]
    public async Task DisplaysAllKindsWithoutActivationAndLocatesNotices()
    {
        using var input = await Fixture();
        await using var session = await ExcelSdk.OpenAsync(input, new("controls.xlsx"));
        var sheet = Sheet(session);
        Assert.Equal(6, sheet.EmbeddedObjects.Length);
        Assert.Empty(sheet.Drawings);
        Assert.All(sheet.EmbeddedObjects, item => { Assert.False(item.CanExecute); Assert.True(item.CanDisplay); });
        Assert.Equal(WorksheetEmbeddedKind.Ole, Object(session, 1028).Object.Kind);
        Assert.Equal("Package", Object(session, 1028).Object.Program);
        Assert.NotNull(Object(session, 1028).Object.Picture);
        Assert.Equal(WorksheetEmbeddedKind.LinkedOle, Object(session, 1029).Object.Kind);
        Assert.Equal(WorksheetEmbeddedKind.ActiveX, Object(session, 1027).Object.Kind);
        Assert.Equal("库存已核对", Object(session, 1025).Object.Caption);
        Assert.Equal("未选中", Object(session, 1025).ValueText);
        var scroll = Object(session, 1030);
        Assert.Equal(WorksheetFormKind.Scroll, scroll.Object.Control);
        Assert.Equal(34, scroll.Value);
        Assert.Equal(new CellAddress(12, 5), scroll.Object.Anchor!.From.Cell);
        Assert.True(scroll.CanUpdateCell);
        foreach (uint id in new uint[] { 1027, 1028, 1029 })
            Assert.Throws<InvalidOperationException>(() => ExcelSdk.PrepareControlChange(session, sheet.Id, Object(session, id).Object.Id, 1));
        var report = Assert.Single(session.GetCompatibilityReport().Items, item => item.Notice.Code == "XLS-OBJECT-PREVIEW");
        Assert.Equal(6, report.Locations.Length);
        Assert.All(report.Locations, location => Assert.True(location.CanLocate));
    }

    [Fact]
    public async Task GuardedChangesKeepObjectBytesAndWriteOnlyScalarCaches()
    {
        using var input = await Fixture();
        await using var session = await ExcelSdk.OpenAsync(input, new("controls.xlsx"));
        var sheet = Sheet(session);
        var change = ExcelSdk.PrepareControlChange(session, sheet.Id, Object(session, 1025).Object.Id, 1);
        Assert.Equal(new CellAddress(1, 1), change.Target);
        Assert.Equal("TRUE", change.CellText);
        Assert.Equal(0, change.Before);
        Assert.Equal("FALSE", Sheet(session).Cells[change.Target].Input);
        ExcelSdk.ApplyControlChange(session, change);
        Assert.True(Sheet(session).Cells[change.Target].Style!.Bold);
        Assert.Equal("已选中", Object(session, 1025).ValueText);
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.ApplyControlChange(session, change));
        Assert.True(session.Undo());
        Assert.Equal(0, Object(session, 1025).Value);
        Assert.True(session.Redo());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ExcelSdk.PrepareControlChange(session, sheet.Id, Object(session, 1026).Object.Id, 12));
        ExcelSdk.ApplyControlChange(session, ExcelSdk.PrepareControlChange(session, sheet.Id, Object(session, 1026).Object.Id, 6));
        ExcelSdk.ApplyControlChange(session, ExcelSdk.PrepareControlChange(session, sheet.Id, Object(session, 1030).Object.Id, 35));
        Assert.Contains(session.PreflightSave(Format.Xlsx).Notices, n => n.Code == "XLS-PACKAGE-PRESERVED");
        using var copy = new MemoryStream();
        await session.SaveCopyAsync(copy, Format.Xlsx);
        using (var before = new ZipArchive(input, ZipArchiveMode.Read, true))
        using (var after = new ZipArchive(copy, ZipArchiveMode.Read, true))
        {
            foreach (var path in new[] { Ole, Active, Image, Rels }) Assert.Equal(Read(before, path), Read(after, path));
            Assert.Equal("Checked", (string?)Part(after, Check).Attribute("checked"));
            Assert.Equal("6", (string?)Part(after, Spin).Attribute("val"));
            var legacy = Part(after, Legacy);
            Assert.Equal("1", legacy.Descendants(Excel + "Checked").Single().Value);
            Assert.Equal("35", legacy.Descendants(Excel + "Val").Single().Value);
        }
        copy.Position = 0;
        await using var next = await ExcelSdk.OpenAsync(copy, new("saved.xlsx"));
        Assert.Equal("TRUE", Sheet(next).Cells[change.Target].Input);
        Assert.Equal(6, Sheet(next).EmbeddedObjects.Length);
        Assert.Equal(1, Object(next, 1025).Object.CachedValue);
        Assert.Equal(6, Object(next, 1026).Object.CachedValue);
        Assert.Equal(35, Object(next, 1030).Object.CachedValue);
        Assert.Throws<ArgumentException>(() => ExcelSdk.ApplyControlChange(next, change));
    }

    [Theory]
    [InlineData("macro")]
    [InlineData("vml-action")]
    [InlineData("vml-disabled")]
    [InlineData("disabled")]
    [InlineData("shared")]
    [InlineData("external")]
    [InlineData("other-sheet")]
    [InlineData("conflict")]
    [InlineData("duplicate-shape")]
    [InlineData("duplicate-link")]
    [InlineData("conflicting-branch")]
    public async Task AmbiguousOrActiveSourcesRemainPassive(string condition)
    {
        using var source = await Fixture(zip =>
        {
            var sheet = Part(zip, SheetPath);
            var control = sheet.Descendants(S + "control").First();
            var properties = control.Element(S + "controlPr")!;
            var check = Part(zip, Check);
            var vml = Part(zip, Legacy);
            var client = vml.Descendants(Excel + "ClientData").First();
            switch (condition)
            {
                case "disabled": properties.SetAttributeValue("disabled", "1"); break;
                case "macro": properties.SetAttributeValue("macro", "Marker"); break;
                case "vml-action": client.Add(new XElement(Excel + "FmlaMacro", "Marker")); break;
                case "vml-disabled": client.Add(new XElement(Excel + "Disabled")); break;
                case "shared": sheet.Descendants(S + "control").Last().SetAttributeValue(R + "id", "check"); break;
                case "duplicate-shape": vml.Add(new XElement(client.Parent!)); break;
                case "duplicate-link": client.Add(new XElement(Excel + "FmlaLink", "$D$4")); break;
                case "conflicting-branch":
                    XNamespace mc = "http://schemas.openxmlformats.org/markup-compatibility/2006";
                    var copy = new XElement(control);
                    copy.Element(S + "controlPr")!.SetAttributeValue("linkedCell", "B3");
                    control.ReplaceWith(new XElement(mc + "AlternateContent", new XElement(mc + "Choice", new XElement(control)),
                        new XElement(mc + "Fallback", copy)));
                    break;
                default:
                    var link = condition == "external" ? "[Book.xlsx]运营!B2" : condition == "other-sheet" ? "'销量'!B2" : "C3";
                    check.SetAttributeValue("fmlaLink", link);
                    if (condition != "conflict") client.SetElementValue(Excel + "FmlaLink", link);
                    break;
            }
            Write(zip, SheetPath, sheet);
            Write(zip, Legacy, vml);
            Write(zip, Check, check);
        });
        await using var session = await ExcelSdk.OpenAsync(source, new("disabled.xlsx"));
        var item = Object(session, 1025);
        Assert.False(item.CanUpdateCell);
        Assert.False(item.Object.CanExecute);
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.PrepareControlChange(session, Sheet(session).Id, item.Object.Id, 1));
        Assert.False(session.IsDirty);
    }

    [Fact]
    public async Task FormulaProtectionAndValidationBlockUnsafeWrites()
    {
        using var source = await Fixture();
        await using var session = await ExcelSdk.OpenAsync(source, new("controls.xlsx"));
        var sheet = Sheet(session);
        var item = Object(session, 1025).Object;
        var target = item.LinkedCell!.Value;
        void Set(DocumentEdit edit) => session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "test", [edit]));
        Set(new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(target, new("=1+1"))));
        Assert.False(Object(session, 1025).CanUpdateCell);
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.PrepareControlChange(session, sheet.Id, item.Id, 1));
        Assert.True(session.Undo());
        Set(new SetWorksheetProtection(sheet.Id, new()));
        Assert.False(Object(session, 1025).CanUpdateCell);
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.PrepareControlChange(session, sheet.Id, item.Id, 1));
        Assert.False(session.Undo()); // A protection change is a history barrier.
        var spin = Object(session, 1026).Object;
        var cell = spin.LinkedCell!.Value;
        var rule = new WorksheetValidation(Guid.NewGuid(), new(cell, cell), WorksheetValidationKind.Whole, First: 1, Second: 5);
        await using var validated = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet with { Validations = [rule] }]));
        var change = ExcelSdk.PrepareControlChange(validated, sheet.Id, spin.Id, 6);
        var before = validated.GetSnapshot();
        Assert.Equal("CELL_VALIDATION_FAILED", Assert.Throws<WorksSdkException>(() => ExcelSdk.ApplyControlChange(validated, change)).Diagnostic.Code);
        Assert.Same(before, validated.GetSnapshot());
    }

    [Fact]
    public async Task RebuildingWarnsAndNativeCopiesNeverGrantPermission()
    {
        using var source = await Fixture();
        await using var session = await ExcelSdk.OpenAsync(source, new("controls.xlsx"));
        foreach (var format in new[] { Format.Works, Format.Ods, Format.Csv })
            Assert.Contains(session.PreviewSave(format).Notices, notice => notice.Code == "XLS-OBJECT-SOURCE" &&
                notice.Impact == CompatibilityImpact.PotentialLoss);
        using var copy = new MemoryStream();
        await session.SaveCopyAsync(copy, Format.Works, allowLoss: true);
        copy.Position = 0;
        await using var native = await ExcelSdk.OpenAsync(copy, new("safe.jwork"));
        Assert.Equal(6, Sheet(native).EmbeddedObjects.Length);
        Assert.NotNull(Object(native, 1028).Object.Picture);
        Assert.False(Object(native, 1025).CanUpdateCell);
        Assert.Throws<InvalidOperationException>(() =>
            ExcelSdk.PrepareControlChange(native, Sheet(native).Id, Object(native, 1025).Object.Id, 1));
        Assert.Contains(native.PreviewSave(Format.Xlsx).Notices, notice => notice.Code == "XLS-OBJECT-SOURCE");
        Assert.DoesNotContain(native.PreviewSave(Format.Works).Notices, notice => notice.Code == "XLS-OBJECT-SOURCE");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImagePreviewAndPrintOptOutAreConsistentAcrossPngAndPdf(bool printable)
    {
        using var source = await Fixture(zip =>
        {
            var sheet = Part(zip, SheetPath);
            sheet.Descendants(S + "objectPr").First().SetAttributeValue("print", printable ? 1 : 0);
            Write(zip, SheetPath, sheet);
        });
        await using var session = await ExcelSdk.OpenAsync(source, new("print.xlsx"));
        var preview = Object(session, 1028).Object;
        Assert.True(preview.CanDisplay);
        Assert.Equal(printable, preview.PrintWithSheet);
        using var image = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(session.GetSnapshot(), image, new(1, 72));
        using var pixels = SKBitmap.Decode(image.ToArray());
        Assert.Equal(printable, pixels.Pixels.Contains(new SKColor(205, 43, 112)));
        if (OperatingSystem.IsWindows())
        {
            var pdf = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "objects");
            using var read = UglyToad.PdfPig.PdfDocument.Open(pdf.Bytes);
            Assert.Equal(printable, read.GetPage(1).GetImages().Any());
        }
    }

    [Fact]
    public async Task UnrelatedCellEditDoesNotRewriteAnyControlPart()
    {
        using var source = await Fixture();
        await using var session = await ExcelSdk.OpenAsync(source, new("source.xlsx"));
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "unrelated",
            [new SetCells(Sheet(session).Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(4, 8), new("批次")))]));
        using var result = new MemoryStream();
        await session.SaveCopyAsync(result, Format.Xlsx);
        using var original = new ZipArchive(source, ZipArchiveMode.Read, true);
        using var copy = new ZipArchive(result, ZipArchiveMode.Read, true);
        foreach (string path in new[] { Check, Spin, Active, Legacy, Ole, Rels, Image })
            Assert.Equal(Read(original, path), Read(copy, path));
    }

    [Fact]
    public async Task AlternativeContentKeepsBothBranchesButOnlyOneControl()
    {
        using var source = await Fixture(zip =>
        {
            XNamespace mc = "http://schemas.openxmlformats.org/markup-compatibility/2006";
            var sheet = Part(zip, SheetPath);
            var controls = sheet.Element(S + "controls")!;
            var older = new XElement(controls);
            older.Descendants(S + "controlPr").Remove();
            controls.ReplaceWith(new XElement(mc + "AlternateContent", new XAttribute(XNamespace.Xmlns + "x14", X14),
                new XElement(mc + "Choice", new XAttribute("Requires", "x14"), new XElement(controls)),
                new XElement(mc + "Fallback", older)));
            Write(zip, SheetPath, sheet);
        });
        await using var session = await ExcelSdk.OpenAsync(source, new("branches.xlsx"));
        Assert.Equal(6, Sheet(session).EmbeddedObjects.Length);
        var item = Object(session, 1025);
        Assert.True(item.CanUpdateCell);
        ExcelSdk.ApplyControlChange(session, ExcelSdk.PrepareControlChange(session, Sheet(session).Id, item.Object.Id, 1));
        using var result = new MemoryStream();
        await session.SaveCopyAsync(result, Format.Xlsx);
        using var output = new ZipArchive(result, ZipArchiveMode.Read, true);
        Assert.Equal(2, Part(output, SheetPath).Descendants(S + "controls").Count());
        Assert.Equal("Checked", (string?)Part(output, Check).Attribute("checked"));
    }
}
