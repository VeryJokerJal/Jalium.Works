using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string ControlPropertiesMime = "application/vnd.ms-excel.controlproperties+xml";
    private static readonly XNamespace FormX14 = "http://schemas.microsoft.com/office/spreadsheetml/2009/9/main";

    private sealed class EmbeddedBudget
    {
        internal int Count;
        internal long Bytes;
    }

    private static ImmutableArray<WorksheetEmbeddedObject> ReadEmbeddedObjects(PackageReader package, XElement sheet,
        string part, Guid sheetId, string sheetName, EmbeddedBudget budget, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var result = ImmutableArray.CreateBuilder<WorksheetEmbeddedObject>();
        var used = new HashSet<uint>();
        var native = EmbeddedDeclarations(sheet).Take(WorksheetEmbeddedObjects.MaxPerSheet * 3 + 1).ToArray();
        var legacy = RelationshipId(Child(sheet, "legacyDrawing"));
        string? vmlPath = legacy is null ? null : package.Related(part, "vmlDrawing", legacy);
        var vml = OptionalNoteXml(package, vmlPath);
        if (native.Length == 0 && vml is null) return [];
        var shapes = new Dictionary<uint, XElement>();
        var duplicates = new HashSet<uint>();
        bool truncated = native.Length > WorksheetEmbeddedObjects.MaxPerSheet * 3;
        bool limited = truncated;
        foreach (var shape in vml?.Elements(NoteVml + "shape") ?? [])
        {
            package.CheckCancellation();
            string? objectType = Attr(shape.Element(NoteExcel + "ClientData"), "ObjectType");
            if (objectType is null or "Note") continue;
            if (!TryEmbeddedShapeId(shape, out uint number)) { limited = true; continue; }
            if (shapes.Count >= WorksheetEmbeddedObjects.MaxPerSheet * 2) { truncated = limited = true; break; }
            if (!shapes.TryAdd(number, shape)) duplicates.Add(number);
        }

        foreach (var declaration in native)
        {
            package.CheckCancellation();
            if (!uint.TryParse(Attr(declaration, "shapeId"), NumberStyles.None, CultureInfo.InvariantCulture, out uint shape) ||
                shape == 0) { limited = true; continue; }
            if (!used.Add(shape)) continue;
            if (!Add(declaration, shape, shapes.GetValueOrDefault(shape))) break;
        }
        foreach (var (shape, source) in shapes)
        {
            if (!used.Add(shape) || FormKind(Attr(source.Element(NoteExcel + "ClientData"), "ObjectType")) is WorksheetFormKind.Other)
                continue;
            if (!Add(null, shape, source)) break;
        }
        if (limited)
            notices.Add(Loss("XLS-OBJECT-LIMIT", part, "部分嵌入对象的标识、部件或预览超出支持范围，需要保留源工作簿。"));
        if (result.Count != 0)
            notices.Add(new("XLS-OBJECT-PREVIEW", part, CompatibilityImpact.Limited,
                "仅显示本地预览。控件只允许显式确认的本表单元格更新，不会执行 OLE、ActiveX、宏或外部链接。")
                { Targets = [.. result.Select(item => new CompatibilityTarget(sheetId, item.Id))] });
        return result.ToImmutable();

        bool Add(XElement? declaration, uint shapeId, XElement? vmlShape)
        {
            if (result.Count >= WorksheetEmbeddedObjects.MaxPerSheet || budget.Count >= WorksheetEmbeddedObjects.MaxPerWorkbook)
            { limited = true; return false; }
            var client = vmlShape?.Element(NoteExcel + "ClientData");
            bool ole = declaration?.Name.LocalName == "oleObject";
            var properties = declaration?.Element(sheet.Name.Namespace + (ole ? "objectPr" : "controlPr"));
            string? relation = RelationshipId(declaration);
            WorksheetEmbeddedKind kind;
            XElement? form = null;
            string? formPart = null;
            if (ole)
            {
                kind = Attr(declaration, "link") is { Length: > 0 } || relation is not null &&
                    package.ExternalRelationship(part, relation, "oleObject") is not null
                    ? WorksheetEmbeddedKind.LinkedOle : WorksheetEmbeddedKind.Ole;
            }
            else if (declaration is null) kind = WorksheetEmbeddedKind.FormControl;
            else if (relation is not null && package.Related(part, "control", relation) is not null)
                kind = WorksheetEmbeddedKind.ActiveX;
            else if (relation is not null && package.Related(part, "ctrlProp", relation) is { } control &&
                package.ContentTypeOf(control) == ControlPropertiesMime &&
                OptionalNoteXml(package, control) is { } xml && xml.Name == FormX14 + "formControlPr")
            {
                kind = WorksheetEmbeddedKind.FormControl;
                formPart = control;
                form = xml;
            }
            else kind = WorksheetEmbeddedKind.Unknown;

            bool isForm = kind == WorksheetEmbeddedKind.FormControl;
            string? legacyType = Attr(client, "ObjectType");
            var controlKind = isForm ? FormKind(Attr(form, "objectType") ?? legacyType) : WorksheetFormKind.None;
            bool action = HasAction(declaration) || HasAction(form) || HasAction(vmlShape) ||
                client?.Elements(NoteExcel + "FmlaMacro").Any(node => node.Value.Length > 0) == true;
            var links = new[] { (string?)form?.Attribute("fmlaLink"), (string?)properties?.Attribute("linkedCell"), client?.Element(NoteExcel + "FmlaLink")?.Value }
                .Where(value => !string.IsNullOrWhiteSpace(value)).ToArray();
            CellAddress? linked = null;
            if (isForm && links.Length > 0 && LocalControlLink(links[0]!, sheetName, out var candidate) &&
                links.All(value => LocalControlLink(value!, sheetName, out var address) && candidate == address))
                linked = candidate;
            var anchor = ReadEmbeddedAnchor(Child(properties, "anchor")) ?? LegacyControlAnchor(client);
            bool hidden = Attr(properties, "visible") is "0" or "false" ||
                (Attr(vmlShape, "style")?.Replace(" ", "")?.Contains("visibility:hidden", StringComparison.OrdinalIgnoreCase) ?? false);
            bool disabled = Attr(properties, "disabled") is "true" or "1" || EnabledVmlFlag(client, "Disabled");
            bool printable = Attr(properties, "print") is not ("0" or "false") &&
                client?.Element(NoteExcel + "PrintObject")?.Value is not ("0" or "False" or "false");
            bool isCheck = controlKind is WorksheetFormKind.CheckBox or WorksheetFormKind.Radio;
            int min = isCheck ? 0 : ControlNumber(form, "min", client, "Min", 0);
            int max = isCheck ? 1 : ControlNumber(form, "max", client, "Max", 100);
            int inc = isCheck ? 1 : ControlNumber(form, "inc", client, "Inc", 1);
            bool validBounds = min >= 0 && max >= min && max <= 30_000 && inc is >= 1 and <= 30_000;
            if (!validBounds) { min = 0; max = 100; inc = 1; }
            int? value = isCheck ? (Attr(form, "checked") ?? client?.Element(NoteExcel + "Checked")?.Value) switch
            {
                "Checked" or "1" or "True" or "true" => 1, null or "Unchecked" or "0" or "False" or "false" => 0, _ => null
            } : ControlNumber(form, "val", client, "Val", -1);
            if (value < min || value > max) value = null;
            string program = ClipObjectText(Attr(declaration, "progId"), 128);
            string caption = ClipObjectText(vmlShape?.Element(NoteVml + "textbox")?.Value, 512);
            if (caption.Length == 0) caption = ClipObjectText(Attr(properties, "altText") ?? Attr(declaration, "name") ?? program, 512);
            string? imageId = RelationshipId(properties);
            RasterAsset? picture = Preview(part, imageId);
            if (picture is null && vmlPath is not null &&
                vmlShape?.Element(NoteVml + "imagedata") is { } fallback)
                picture = Preview(vmlPath, RelationshipId(fallback) ?? (string?)fallback.Attribute(NoteOffice + "relid"));
            // Keep ambiguous compatibility branches, duplicate identifiers and shared parts passive.
            bool consistent = !truncated && native.All(node =>
            {
                bool sameId = uint.TryParse((string?)node.Attribute("shapeId"), NumberStyles.None,
                    CultureInfo.InvariantCulture, out uint number) && number == shapeId;
                if (!sameId) return relation is null || RelationshipId(node) != relation;
                return node.Name == declaration?.Name && RelationshipId(node) == relation && !HasAction(node) &&
                    node.Elements().All(child => child.Name == sheet.Name.Namespace + "controlPr") &&
                    node.Elements().Take(2).Count() <= 1 &&
                    !node.DescendantsAndSelf().Attributes().Any(attribute => attribute.Name.LocalName == "disabled" && attribute.Value is not ("0" or "false") ||
                        attribute.Name.LocalName == "linkedCell" && (!LocalControlLink(attribute.Value, sheetName, out var other) || other != linked));
            });
            bool verified = consistent && linked is not null && !disabled && !action && !duplicates.Contains(shapeId) && anchor is not null &&
                validBounds && (legacyType is null || FormKind(legacyType) == controlKind) &&
                (client is null || vmlShape!.Elements(NoteExcel + "ClientData").Count() == 1 &&
                    client.Elements(NoteExcel + "FmlaLink").Take(2).Count() < 2 && !client.Elements(NoteExcel + "FmlaRange").Any()) &&
                (formPart is null || package.IsExclusivelyRelated(formPart)) &&
                (legacy is null || vmlPath is not null && vml is not null && package.IsExclusivelyRelated(vmlPath)) &&
                (form is null || !form.HasElements && form.Attributes().All(attribute => attribute.IsNamespaceDeclaration || attribute.Name.Namespace == XNamespace.None));
            if (kind == WorksheetEmbeddedKind.Unknown || anchor is null) limited = true;
            var id = StableIds.From("worksheet-object", $"{sheetId:N}/{shapeId}");
            var item = new WorksheetEmbeddedObject(id, shapeId, kind, caption, anchor)
            {
                Program = program, Picture = picture, PrintWithSheet = printable, Visible = !hidden,
                Control = controlKind, LinkedCell = linked, VerifiedLink = verified, HasAction = action, CachedValue = value,
                Minimum = min, Maximum = max, Increment = inc,
                DrawingOrder = Math.Clamp(Integer(Attr(Child(properties, "anchor"), "z-order"), result.Count + 256), 0, 1_000_000)
            };
            result.Add(caption.Length == 0 ? item with { Caption = item.TypeName } : item);
            budget.Count++;
            return true;
        }

        static bool HasAction(XElement? node) => node?.DescendantsAndSelf().Attributes().Any(attribute =>
            attribute.Name.LocalName is "macro" or "href" or "onAction" && attribute.Value.Length > 0 ||
            attribute.Name.LocalName == "dde" && attribute.Value is not ("0" or "false")) == true;

        RasterAsset? Preview(string owner, string? id)
        {
            if (id is null || package.Related(owner, "image", id) is not { } path ||
                package.ContentTypeOf(path) is not ("image/png" or "image/jpeg")) return null;
            if (budget.Bytes >= WorksheetEmbeddedObjects.MaxPreviewBytes) { limited = true; return null; }
            try
            {
                var image = package.ReadRaster(path);
                if (budget.Bytes + image.Bytes.Length > WorksheetEmbeddedObjects.MaxPreviewBytes)
                { limited = true; return null; }
                budget.Bytes += image.Bytes.Length;
                return image;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or NotSupportedException)
            {
                limited = true;
                return null;
            }
        }
    }

    private static IEnumerable<XElement> EmbeddedDeclarations(XElement sheet)
    {
        XNamespace mc = "http://schemas.openxmlformats.org/markup-compatibility/2006";
        var ns = sheet.Name.Namespace;
        IEnumerable<XElement> Children(XElement parent)
        {
            foreach (var node in parent.Elements())
            {
                if (node.Name == mc + "AlternateContent")
                {
                    foreach (var branch in node.Elements(mc + "Choice").Concat(node.Elements(mc + "Fallback")))
                    foreach (var child in branch.Elements())
                        if (child.Name.Namespace == ns) yield return child;
                }
                else if (node.Name.Namespace == ns) yield return node;
            }
        }
        foreach (var container in Children(sheet))
        {
            if (container.Name.LocalName is not ("controls" or "oleObjects")) continue;
            var name = ns + (container.Name.LocalName == "controls" ? "control" : "oleObject");
            foreach (var entry in Children(container))
                if (entry.Name == name) yield return entry;
        }
    }

    private static bool TryEmbeddedShapeId(XElement shape, out uint number)
    {
        string id = (string?)shape.Attribute(NoteOffice + "spid") ?? (string?)shape.Attribute("id") ?? "";
        if (id.StartsWith("_x0000_s", StringComparison.OrdinalIgnoreCase)) id = id[8..];
        return uint.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number != 0;
    }

    private static bool EnabledVmlFlag(XElement? client, string name) =>
        client?.Element(NoteExcel + name) is { Value: not ("0" or "False" or "false" or "f") };

    private static int ControlNumber(XElement? form, string field, XElement? client, string legacy, int fallback)
    {
        string? raw = (string?)form?.Attribute(field) ?? client?.Element(NoteExcel + legacy)?.Value;
        return raw is null ? fallback : Integer(raw, int.MinValue);
    }

    private static WorksheetFormKind FormKind(string? type) => type switch
    {
        "Checkbox" or "CheckBox" => WorksheetFormKind.CheckBox,
        "Scroll" => WorksheetFormKind.Scroll,
        "Spin" => WorksheetFormKind.Spin,
        "Radio" => WorksheetFormKind.Radio,
        "Drop" => WorksheetFormKind.Drop,
        "List" => WorksheetFormKind.List,
        "Button" => WorksheetFormKind.Button,
        "GBox" => WorksheetFormKind.Group,
        "Label" => WorksheetFormKind.Label,
        "Edit" or "EditBox" => WorksheetFormKind.Edit,
        _ => WorksheetFormKind.Other
    };

    private static string ClipObjectText(string? raw, int maximum)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string value = raw.Trim().Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        if (value.Length <= maximum) return value;
        return value[..(char.IsHighSurrogate(value[maximum - 1]) ? maximum - 1 : maximum)];
    }

    private static bool LocalControlLink(string input, string sheetName, out CellAddress address)
    {
        address = default;
        if (input.Length > 260 || input.IndexOfAny(['[', ']', ':', '#', '\n', '\r']) >= 0) return false;
        string text = input.Trim();
        if (text.StartsWith('=')) text = text[1..].Trim();
        int separator = text.LastIndexOf('!');
        if (separator >= 0)
        {
            string owner = text[..separator];
            string quoted = "'" + sheetName.Replace("'", "''", StringComparison.Ordinal) + "'";
            if (!owner.Equals(sheetName, StringComparison.OrdinalIgnoreCase) && !owner.Equals(quoted, StringComparison.OrdinalIgnoreCase))
                return false;
            text = text[(separator + 1)..];
        }
        return CellAddress.TryParse(text.AsSpan(), out address);
    }

    private static WorksheetChartAnchor? ReadEmbeddedAnchor(XElement? anchor)
    {
        if (anchor is null || !Read(Child(anchor, "from"), out var from) || !Read(Child(anchor, "to"), out var to)) return null;
        var behavior = Flag(anchor, "sizeWithCells") ? WorksheetChartAnchorBehavior.MoveAndResize :
            Flag(anchor, "moveWithCells") ? WorksheetChartAnchorBehavior.MoveOnly : WorksheetChartAnchorBehavior.Fixed;
        var result = new WorksheetChartAnchor(from, to, Behavior: behavior);
        return WorkbookCharts.ValidAnchor(result) ? result : null;

        static bool Read(XElement? marker, out WorksheetChartMarker value)
        {
            value = default;
            var cell = new CellAddress(Integer(Child(marker, "row")?.Value, -1), Integer(Child(marker, "col")?.Value, -1));
            if (!cell.IsValid || !TryLong(Child(marker, "colOff")?.Value ?? "0", out long x) ||
                !TryLong(Child(marker, "rowOff")?.Value ?? "0", out long y)) return false;
            value = new(cell, x, y);
            return true;
        }
    }

    private static WorksheetChartAnchor? LegacyControlAnchor(XElement? client)
    {
        if (client?.Element(NoteExcel + "Anchor")?.Value is not { Length: <= 256 } text) return null;
        var values = text.Split(',').Select(value => Integer(value.Trim(), -1)).ToArray();
        if (values.Length != 8 || values.Any(value => value < 0)) return null;
        var behavior = EnabledVmlFlag(client, "SizeWithCells") ? WorksheetChartAnchorBehavior.MoveAndResize :
            EnabledVmlFlag(client, "MoveWithCells") ? WorksheetChartAnchorBehavior.MoveOnly : WorksheetChartAnchorBehavior.Fixed;
        var result = new WorksheetChartAnchor(Marker(0), Marker(4), Behavior: behavior);
        return WorkbookCharts.ValidAnchor(result) ? result : null;

        WorksheetChartMarker Marker(int offset) => new(new(values[offset + 2], values[offset]),
            WorksheetGridLayout.Emus(values[offset + 1]), WorksheetGridLayout.Emus(values[offset + 3]));
    }
}
