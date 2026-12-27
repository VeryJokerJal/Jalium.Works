using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string RichMetadataType = "XLRICHVALUE";
    private const string RichMetadataExtension = "{3E2802C4-A4D2-4D8B-9148-E3BE6C30E623}";
    private const string RichRelationship = "http://schemas.microsoft.com/office/2017/06/relationships/";
    private const string RichPictureRelationship = "http://schemas.microsoft.com/office/2022/10/relationships/richValueRel";
    private static readonly XNamespace RichData = "http://schemas.microsoft.com/office/spreadsheetml/2017/richdata";
    private static readonly XNamespace RichTypes = "http://schemas.microsoft.com/office/spreadsheetml/2017/richdata2";
    private static readonly XNamespace RichPicture = "http://schemas.microsoft.com/office/spreadsheetml/2022/richvaluerel";

    private sealed class RichValueWriter
    {
        private readonly record struct Key(string Name, string Kind, string Value);
        private readonly Dictionary<WorksheetRichValue, int> _indexes = [];
        private readonly Dictionary<string, int> _layouts = new(StringComparer.Ordinal);
        private readonly List<XElement> _structures = [], _records = [];
        private readonly List<int> _references = [];
        private readonly List<RasterAsset> _images = [];
        private readonly Dictionary<Guid, int> _imageIndexes = [];

        internal bool HasValues => _references.Count > 0;

        internal void WriteCell(XElement cell, WorksheetRichValue value)
        {
            if (!_indexes.TryGetValue(value, out int index))
            {
                int record = value.IsImage ? Image(value, false) : Entity(value);
                _references.Add(record);
                index = _references.Count; // vm is one-based. The records it indirectly references are zero-based.
                _indexes.Add(value, index);
            }
            cell.SetAttributeValue("vm", index);
            cell.SetAttributeValue("t", value.IsImage ? "e" : "str");
            cell.Add(new XElement(S + "v", value.IsImage ? "#VALUE!" : EncodeSpreadsheetString(value.DisplayName)));
        }

        private int Entity(WorksheetRichValue value)
        {
            var keys = new List<Key>();
            string type = value.TypeName;
            if (value.Source is { } source)
            {
                if (source.ServiceId is { } service)
                {
                    // A native core is written only for an entity with a real service identity.
                    var core = Record("_linkedentitycore", null,
                        [new("%EntityCulture", "s", source.Culture!), new("%EntityId", "s", source.EntityId),
                         IntegerKey("%EntityServiceId", service), new("%ProviderInfo", "s", source.Provider),
                         new("%IsRefreshable", "b", "0")]);
                    type = "_linkedentity";
                    keys.Add(Reference("%cvi", core));
                    keys.Add(new("%WorksType", "s", value.TypeName));
                }
                else
                {
                    keys.Add(new("%WorksProvider", "s", source.Provider));
                    keys.Add(new("%WorksEntity", "s", source.EntityId));
                    if (source.Culture is { } culture) keys.Add(new("%WorksCulture", "s", culture));
                }
                keys.Add(new("%WorksVersion", "s", source.Version));
                if (source.CapturedAt is { } captured)
                    keys.Add(new("%WorksCapturedAt", "s", captured.ToString("O", CultureInfo.InvariantCulture)));
            }
            keys.Add(new("_DisplayString", "s", value.DisplayName));
            if (value.Picture is not null) keys.Add(Reference("%WorksPicture", Image(value, true)));
            foreach (var field in value.Fields)
                keys.Add(field.Value.Kind switch
                {
                    FormulaValueKind.Text => new(field.Name, "s", field.Value.Text!),
                    FormulaValueKind.Boolean => new(field.Name, "b", field.Value.Number == 0 ? "0" : "1"),
                    _ => new(field.Name, "d", field.Value.Number.ToString("R", CultureInfo.InvariantCulture))
                });
            return Record(type, value.DisplayName, keys);
        }

        private int Image(WorksheetRichValue value, bool nested)
        {
            var asset = value.Picture!;
            if (!_imageIndexes.TryGetValue(asset.Id, out int index))
            {
                index = _images.Count;
                _imageIndexes.Add(asset.Id, index);
                _images.Add(asset);
            }
            List<Key> keys = [IntegerKey("_rvRel:LocalImageIdentifier", index), IntegerKey("CalcOrigin", nested ? 7 : 5)];
            if (value.AlternateText is { } text) keys.Add(new("Text", "s", text));
            return Record(WorksheetRichValue.ImageType, null, keys);
        }

        private static Key Reference(string key, int index) => new(key, "r", index.ToString(CultureInfo.InvariantCulture));
        private static Key IntegerKey(string key, int index) => new(key, "i", index.ToString(CultureInfo.InvariantCulture));

        private int Record(string type, string? fallback, List<Key> keys)
        {
            string layout = type + "\0" + string.Join('\0', keys.Select(key => key.Kind + key.Name));
            if (!_layouts.TryGetValue(layout, out int index))
            {
                index = _structures.Count;
                _layouts.Add(layout, index);
                _structures.Add(new XElement(RichData + "s", new XAttribute("t", type),
                    keys.Select(key => new XElement(RichData + "k", new XAttribute("n", EncodeSpreadsheetString(key.Name)),
                        new XAttribute("t", key.Kind)))));
            }
            _records.Add(new XElement(RichData + "rv", new XAttribute("s", index),
                fallback is null ? null : new XElement(RichData + "fb", new XAttribute("t", "s"), fallback),
                keys.Select(key => new XElement(RichData + "v", EncodeSpreadsheetString(key.Value)))));
            return _records.Count - 1;
        }

        internal void Write(PackageWriter package, List<(string Id, string Type, string Target)> edges, bool dynamicArrays)
        {
            var metadata = dynamicArrays ? WriteDynamicArrayMetadata() : new XElement(S + "metadata", new XElement(S + "metadataTypes"));
            if (HasValues)
            {
                metadata.SetAttributeValue(XNamespace.Xmlns + "xlrd", RichData.NamespaceName);
                var types = metadata.Element(S + "metadataTypes")!;
                int type = dynamicArrays ? 2 : 1;
                types.SetAttributeValue("count", type);
                types.Add(new XElement(S + "metadataType", new XAttribute("name", RichMetadataType),
                    new XAttribute("minSupportedVersion", 120000), new XAttribute("copy", 1), new XAttribute("pasteAll", 1),
                    new XAttribute("pasteValues", 1), new XAttribute("merge", 1), new XAttribute("splitFirst", 1),
                    new XAttribute("rowColShift", 1), new XAttribute("clearFormats", 1), new XAttribute("clearComments", 1),
                    new XAttribute("assign", 1), new XAttribute("coerce", 1)));
                var future = new XElement(S + "futureMetadata", new XAttribute("name", RichMetadataType),
                    new XAttribute("count", _references.Count), _references.Select(record =>
                        new XElement(S + "bk", new XElement(S + "extLst", new XElement(S + "ext",
                            new XAttribute("uri", RichMetadataExtension), new XElement(RichData + "rvb", new XAttribute("i", record)))))));
                if (metadata.Element(S + "cellMetadata") is { } cells) cells.AddBeforeSelf(future);
                else metadata.Add(future);
                metadata.Add(new XElement(S + "valueMetadata", new XAttribute("count", _references.Count),
                    _references.Select((_, index) => new XElement(S + "bk",
                        new XElement(S + "rc", new XAttribute("t", type), new XAttribute("v", index))))));
                Add("rdrichvalue.xml", "rdRichValue", new XElement(RichData + "rvData", new XAttribute("count", _records.Count), _records));
                Add("rdrichvaluestructure.xml", "rdRichValueStructure",
                    new XElement(RichData + "rvStructures", new XAttribute("count", _structures.Count), _structures));
                Add("rdRichValueTypes.xml", "rdRichValueTypes", new XElement(RichTypes + "rvTypesInfo"));
                if (_images.Count != 0)
                {
                    var local = _images.Select((asset, index) =>
                        (Id: $"rId{index + 1}", Type: "image", Target: "../media/" + package.Raster("xl/media", asset))).ToArray();
                    Add("richValueRel.xml", "richValueRel", new XElement(RichPicture + "richValueRels",
                        new XAttribute(XNamespace.Xmlns + "r", R),
                        local.Select(item => new XElement(RichPicture + "rel", new XAttribute(R + "id", item.Id)))));
                    package.Relationships("xl/richData/richValueRel.xml", local);
                }
            }
            edges.Add(("rIdMetadata", "sheetMetadata", "metadata.xml"));
            package.Add("xl/metadata.xml", metadata, SheetMime + "sheetMetadata+xml");

            void Add(string file, string kind, XElement root)
            {
                string path = "richData/" + file;
                edges.Add(("rId" + kind, kind == "richValueRel" ? RichPictureRelationship : RichRelationship + kind, path));
                package.Add("xl/" + path, root, "application/vnd.ms-excel." + kind.ToLowerInvariant() + "+xml");
            }
        }
    }
}
