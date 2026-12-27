using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    // Only update a known scalar display cache. Never follow a link or modify a binary control.
    private static void PatchControlCaches(PackageReader package, Dictionary<string, XElement> parts, string owner,
        XElement sheet, Worksheet before, Worksheet after)
    {
        var changes = new Dictionary<uint, (WorksheetEmbeddedObject Item, int Value)>();
        foreach (var item in after.EmbeddedObjects)
        {
            if (!item.VerifiedLink || item.LinkedCell is not { } target ||
                after.Cells.GetValueOrDefault(target) is not { Input.Length: > 0 } cell ||
                before.Cells.GetValueOrDefault(target)?.Input == cell.Input ||
                WorksheetEmbeddedObjects.Describe(after, item) is not { CanUpdateCell: true, Value: { } value }) continue;
            changes.Add(item.ShapeId, (item, value));
        }
        if (changes.Count == 0) return;
        foreach (var node in EmbeddedDeclarations(sheet))
        {
            package.CheckCancellation();
            if (node.Name.LocalName != "control" ||
                !uint.TryParse((string?)node.Attribute("shapeId"), NumberStyles.None, CultureInfo.InvariantCulture, out var shape) ||
                !changes.TryGetValue(shape, out var change) || RelationshipId(node) is not { } id ||
                package.Related(owner, "ctrlProp", id) is not { } path || !package.IsExclusivelyRelated(path) ||
                package.ContentTypeOf(path) != ControlPropertiesMime) continue;
            var form = PackageXml(package, parts, path);
            if (form.Name != FormX14 + "formControlPr") continue;
            if (change.Item.Control == WorksheetFormKind.CheckBox)
                form.SetAttributeValue("checked", change.Value == 1 ? "Checked" : "Unchecked");
            else form.SetAttributeValue("val", change.Value);
        }

        if (RelationshipId(Child(sheet, "legacyDrawing")) is not { } drawing ||
            package.Related(owner, "vmlDrawing", drawing) is not { } vmlPath || !package.IsExclusivelyRelated(vmlPath)) return;
        var vml = parts.GetValueOrDefault(vmlPath) ?? OptionalNoteXml(package, vmlPath);
        foreach (var shape in vml?.Elements(NoteVml + "shape") ?? [])
        {
            package.CheckCancellation();
            if (!TryEmbeddedShapeId(shape, out uint id) || !changes.TryGetValue(id, out var change) ||
                shape.Element(NoteExcel + "ClientData") is not { } client ||
                FormKind((string?)client.Attribute("ObjectType")) != change.Item.Control) continue;
            client.SetElementValue(NoteExcel + (change.Item.Control == WorksheetFormKind.CheckBox ? "Checked" : "Val"), change.Value);
            parts[vmlPath] = vml!;
        }
    }
}
