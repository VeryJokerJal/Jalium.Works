using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;

internal static class ExcelEmbeddedObjectExample
{
    internal static async Task RunAsync(CancellationToken token)
    {
        using var source = new MemoryStream();
        var sheet = Worksheet.Create("盘点");
        await using (var seed = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet])))
            await seed.SaveCopyAsync(source, DocumentFormat.Xlsx, cancellationToken: token);
        AddLocalCheckBox(source);
        source.Position = 0;
        await using var session = await ExcelSdk.OpenAsync(source, new("盘点.xlsx"), token);
        var id = ExcelSdk.GetDocument(session).Sheets[0].Id;
        var check = ExcelSdk.GetEmbeddedObjects(session, id).Single();
        if (!check.CanUpdateCell || check.Object.CanExecute || check.Value != 0)
            throw new InvalidDataException("Unexpected permissions or value.");
        var change = ExcelSdk.PrepareControlChange(session, id, check.Object.Id, 1);
        // A host can show the destination and value for review before applying the change.
        if (change.Target != new CellAddress(1, 1) || change.CellText != "TRUE")
            throw new InvalidDataException("Invalid preview.");
        ExcelSdk.ApplyControlChange(session, change);
        if (!session.Undo() || !session.Redo()) throw new InvalidDataException("Missing history.");
        using var saved = new MemoryStream();
        await session.SaveCopyAsync(saved, DocumentFormat.Xlsx, cancellationToken: token);
        saved.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(saved, new("核对.xlsx"), token);
        var current = ExcelSdk.GetDocument(reopened).Sheets[0];
        var result = ExcelSdk.GetEmbeddedObjects(reopened, current.Id).Single();
        if (result.Object.CachedValue != 1 || current.Cells[change.Target].Input != "TRUE" || result.Object.CanExecute)
            throw new InvalidDataException("Cell or legacy preview was not preserved.");
        using var png = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(reopened.GetSnapshot(), png, new(1, 72), token);
        if (png.Length < 1024) throw new InvalidDataException("Missing worksheet preview.");
        Console.WriteLine("WORKS_EXCEL_EMBEDDED_OBJECTS_OK");
    }

    // Minimal legacy form fixture with one local link, no runtime, actions or external parts.
    private static void AddLocalCheckBox(MemoryStream source)
    {
        using var archive = new ZipArchive(source, ZipArchiveMode.Update, leaveOpen: true);
        const string sheetPath = "xl/worksheets/sheet1.xml";
        const string relsPath = "xl/worksheets/_rels/sheet1.xml.rels";
        const string legacyPath = "xl/drawings/check.vml";
        const string typesPath = "[Content_Types].xml";
        XNamespace r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        XNamespace rel = "http://schemas.openxmlformats.org/package/2006/relationships";
        XNamespace v = "urn:schemas-microsoft-com:vml";
        XNamespace x = "urn:schemas-microsoft-com:office:excel";
        var types = Read(typesPath);
        types.Add(new XElement(types.Name.Namespace + "Override", new XAttribute("PartName", "/" + legacyPath),
            new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.vmlDrawing")));
        var sheet = Read(sheetPath);
        sheet.Add(new XElement(sheet.Name.Namespace + "legacyDrawing", new XAttribute(r + "id", "form")));
        var relations = archive.GetEntry(relsPath) is null ? new XElement(rel + "Relationships") : Read(relsPath);
        relations.Add(new XElement(rel + "Relationship", new XAttribute("Id", "form"),
            new XAttribute("Type", r.NamespaceName + "/vmlDrawing"), new XAttribute("Target", "../drawings/check.vml")));
        Write(typesPath, types);
        Write(sheetPath, sheet);
        Write(relsPath, relations);
        Write(legacyPath, new XElement("xml",
            new XElement(v + "shape", new XAttribute("id", "_x0000_s1025"), new XElement(v + "textbox", "库存已核对"),
                new XElement(x + "ClientData", new XAttribute("ObjectType", "Checkbox"),
                    new XElement(x + "Anchor", "1,0,3,0,4,0,5,0"), new XElement(x + "FmlaLink", "$B$2"),
                    new XElement(x + "Checked", 0)))));

        XElement Read(string path)
        {
            using var input = archive.GetEntry(path)!.Open();
            return XElement.Load(input);
        }

        void Write(string path, XElement xml)
        {
            archive.GetEntry(path)?.Delete();
            using var output = archive.CreateEntry(path).Open();
            xml.Save(output);
        }
    }
}
