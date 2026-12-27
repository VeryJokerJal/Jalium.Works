using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    /// <summary>Projects only finite, local records. A malformed or unknown record leaves the stored scalar intact.</summary>
    private sealed class RichValueReader
    {
        private readonly PackageReader _package;
        private readonly WorksheetRichValueBudget _budget = new();
        private readonly Dictionary<int, WorksheetRichValue?> _cards = [];
        private readonly Dictionary<string, RasterAsset?> _pictures = new(StringComparer.OrdinalIgnoreCase);
        private readonly int[] _recordsByVm = [];
        private readonly XElement[] _records = [], _structures = [], _picturesByIndex = [];
        private readonly string? _picturePart;
        private readonly HashSet<int> _used = [];
        private long _imageBytes;
        private bool _limited;
        private const int Limit = WorksheetRichValueBudget.MaximumCells;
        private readonly record struct Key(string Kind, string Value);

        internal RichValueReader(PackageReader package, string part, XElement? metadata)
        {
            _package = package;
            var typeNames = Items(Child(metadata, "metadataTypes"), "metadataType").Select(item => Attr(item, "name")).ToArray();
            int type = Array.IndexOf(typeNames, RichMetadataType) + 1;
            var values = package.Related(part, RichRelationship + "rdRichValue");
            var layouts = package.Related(part, RichRelationship + "rdRichValueStructure");
            var typePart = package.Related(part, RichRelationship + "rdRichValueTypes");
            _picturePart = package.Related(part, RichPictureRelationship);
            if (type == 0 && values is null && layouts is null && typePart is null && _picturePart is null) return;
            if (type == 0 || values is null || layouts is null ||
                package.TryXml(values) is not { } data || data.Name != RichData + "rvData" ||
                package.TryXml(layouts) is not { } structures || structures.Name != RichData + "rvStructures")
            {
                _limited = true;
                return;
            }

            _records = data.Elements(RichData + "rv").Take(3 * Limit + 1).ToArray();
            _structures = structures.Elements(RichData + "s").Take(3 * Limit + 1).ToArray();
            if (_records.Length > 3 * Limit || _structures.Length > 3 * Limit)
                throw new InvalidDataException("丰富数据记录或类型定义超出预算。");
            if (typePart is not null && (package.TryXml(typePart) is not { } types || types.Name != RichTypes + "rvTypesInfo" ||
                types.HasElements)) _limited = true;
            if (_picturePart is not null && package.TryXml(_picturePart) is { } links && links.Name == RichPicture + "richValueRels")
                _picturesByIndex = links.Elements(RichPicture + "rel").Take(Limit).ToArray();
            var future = Items(metadata, "futureMetadata").FirstOrDefault(item => Attr(item, "name") == RichMetadataType);
            var references = Items(future, "bk").Take(Limit).Select(block =>
            {
                var extension = Items(Child(block, "extLst"), "ext").FirstOrDefault(element =>
                    string.Equals(Attr(element, "uri"), RichMetadataExtension, StringComparison.OrdinalIgnoreCase));
                return Integer(Attr(extension?.Element(RichData + "rvb"), "i"), -1);
            }).ToArray();

            _recordsByVm = Items(Child(metadata, "valueMetadata"), "bk").Take(Limit + 1).Select(block =>
            {
                var records = Items(block, "rc").Take(2).ToArray();
                if (records.Length != 1 || Integer(Attr(records[0], "t")) != type) return -1;
                int index = Integer(Attr(records[0], "v"), -1);
                return (uint)index < references.Length ? references[index] : -1;
            }).ToArray();
            if (_recordsByVm.Length > Limit) throw new InvalidDataException("单元格值元数据超出预算。");
            if (_recordsByVm.Length == 0 || _recordsByVm.Contains(-1) || data.Elements().Any(item => item.Name != RichData + "rv") ||
                structures.Elements().Any(item => item.Name != RichData + "s")) _limited = true;
        }

        internal Cell? Read(string vm, Cell? fallback, CellStyle? style, bool eligible)
        {
            int index = Integer(vm, -1) - 1;
            if (eligible && (uint)index < _recordsByVm.Length && _recordsByVm[index] is >= 0 and var record && record < _records.Length)
            {
                if (!_cards.TryGetValue(record, out var value))
                {
                    try
                    {
                        value = Parse(record, fallback?.ValueKind == CellValueKind.Text ? fallback.Input : null);
                        value.Validate();
                    }
                    catch (InvalidDataException) { value = null; }
                    _cards[record] = value;
                }
                if (value is not null)
                {
                    _budget.Include(value);
                    return new Cell(value.DisplayName, CellValueKind.Text, style) { RichValue = value };
                }
            }
            _limited = true;
            return fallback;
        }

        internal bool HasUnsupported => _limited || _used.Count != _records.Length;

        private WorksheetRichValue Parse(int index, string? label)
        {
            _package.CheckCancellation();
            var (type, keys) = Record(index);
            if (type == WorksheetRichValue.ImageType)
            {
                var (asset, text) = Image(keys, false);
                return WorksheetRichValue.Image(asset, text ?? label ?? "嵌入图片");
            }
            string? display = Take(keys, "_DisplayString", "s");
            var fallback = _records[index].Element(RichData + "fb");
            if (Attr(fallback, "t") == "s") display ??= fallback?.Value;
            display ??= label;
            string? version = Take(keys, "%WorksVersion", "s");
            DateTimeOffset? captured = null;
            if (Take(keys, "%WorksCapturedAt", "s") is { } stamp)
                captured = DateTimeOffset.TryParseExact(stamp, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                    ? date : throw InvalidRecord();

            WorksheetValueSource? source = null;
            if (type == "_linkedentity")
            {
                int nested = Before(keys, "%cvi", index);
                var (kind, core) = Record(nested);
                if (kind != "_linkedentitycore") throw InvalidRecord();
                int service = Integer(Take(core, "%EntityServiceId", "i"), -1);
                var provider = Take(core, "%ProviderInfo", "s") ?? $"Office · {service}";
                string entity = Take(core, "%EntityId", "s") ?? throw InvalidRecord();
                string culture = Take(core, "%EntityCulture", "s") ?? throw InvalidRecord();
                if (Take(core, "%IsRefreshable", "b") is "true" or "1" || core.Count != 0) _limited = true;
                source = new(provider, entity, version ?? SnapshotVersion(index), captured, service, culture);
                type = Take(keys, "%WorksType", "s") ?? "链接实体";
                display ??= entity;
            }
            else if (Take(keys, "%WorksProvider", "s") is { } provider)
            {
                source = new(provider, Take(keys, "%WorksEntity", "s") ?? throw InvalidRecord(), version ?? SnapshotVersion(index),
                    captured, Culture: Take(keys, "%WorksCulture", "s"));
            }
            else if (version is not null || captured is not null) _limited = true;

            RasterAsset? picture = null;
            string? alt = null;
            if (keys.ContainsKey("%WorksPicture"))
            {
                var (kind, image) = Record(Before(keys, "%WorksPicture", index));
                if (kind != WorksheetRichValue.ImageType) throw InvalidRecord();
                (picture, alt) = Image(image, true);
            }

            var fields = ImmutableArray.CreateBuilder<WorksheetValueField>();
            foreach (var (name, field) in keys)
            {
                if (name.Length == 0 || name[0] is '%' or '_') { _limited = true; continue; }
                var scalar = field.Kind switch
                {
                    "s" => FormulaValue.String(field.Value),
                    "d" when double.TryParse(field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                        && double.IsFinite(number) => FormulaValue.Numeric(number),
                    "i" when int.TryParse(field.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int integer)
                        => FormulaValue.Numeric(integer),
                    "b" when field.Value is "0" or "1" or "false" or "true" => FormulaValue.Boolean(field.Value is "1" or "true"),
                    _ => FormulaValue.Blank
                };
                if (scalar.Kind == FormulaValueKind.Blank) { _limited = true; continue; }
                fields.Add(new(name, scalar));
            }
            return new(display ?? type, type, fields.ToImmutable(), source, picture, alt);
        }

        private (string Type, Dictionary<string, Key> Fields) Record(int index)
        {
            _used.Add(index);
            var record = _records[index];
            var structure = Integer(Attr(record, "s"), -1);
            if ((uint)structure >= _structures.Length) throw InvalidRecord();
            var layout = _structures[structure];
            if (record.Element(RichData + "extLst") is not null || layout.Element(RichData + "extLst") is not null) _limited = true;
            var keys = new Dictionary<string, Key>(StringComparer.OrdinalIgnoreCase);
            using var values = record.Elements(RichData + "v").GetEnumerator();
            foreach (var key in layout.Elements(RichData + "k"))
            {
                if (keys.Count >= WorksheetRichValue.MaximumFields + 12 || !values.MoveNext() || values.Current.HasElements ||
                    Attr(key, "n") is not { Length: <= 2048 } name || values.Current.Value.Length > 262144 ||
                    !keys.TryAdd(DecodeSpreadsheetString(name), new(Attr(key, "t") ?? "d", DecodeSpreadsheetString(values.Current.Value))))
                    throw InvalidRecord();
            }
            if (values.MoveNext() || keys.Count == 0) throw InvalidRecord();
            return (Attr(layout, "t") ?? throw InvalidRecord(), keys);
        }

        private (RasterAsset Asset, string? Text) Image(Dictionary<string, Key> keys, bool nested)
        {
            int index = Integer(Take(keys, "_rvRel:LocalImageIdentifier", "i"), -1);
            if (_picturePart is null || (uint)index >= _picturesByIndex.Length || RelationshipId(_picturesByIndex[index]) is not { } id ||
                _package.Related(_picturePart, "image", id) is not { } path) throw InvalidRecord();
            if (!_pictures.TryGetValue(path, out var asset))
            {
                _pictures[path] = null;
                if (_imageBytes >= 32L << 20) throw InvalidRecord();
                asset = _package.ReadRaster(path);
                _imageBytes += asset.Bytes.Length;
                if (_imageBytes > 32L << 20) throw InvalidRecord();
                _pictures[path] = asset;
            }
            string? text = Take(keys, "Text", "s");
            if (Take(keys, "CalcOrigin", "i") is { } origin && origin != (nested ? "7" : "5") || keys.Count != 0) _limited = true;
            return (asset ?? throw InvalidRecord(), string.IsNullOrWhiteSpace(text) ? null : text);
        }

        private string SnapshotVersion(int index)
        {
            // A local fingerprint is explicitly labelled and never presented as the provider's release time.
            var record = _records[index];
            string body = _structures[Integer(Attr(record, "s"))].ToString(System.Xml.Linq.SaveOptions.DisableFormatting) +
                record.ToString(System.Xml.Linq.SaveOptions.DisableFormatting);
            return "snapshot-" + DocumentStore.Digest(Encoding.UTF8.GetBytes(body));
        }

        private static int Before(Dictionary<string, Key> keys, string name, int index)
        {
            int nested = Integer(Take(keys, name, "r"), -1);
            return nested >= 0 && nested < index ? nested : throw InvalidRecord();
        }

        private static string? Take(Dictionary<string, Key> keys, string name, string kind) =>
            keys.Remove(name, out var key) ? key.Kind == kind ? key.Value : throw InvalidRecord() : null;

        private static InvalidDataException InvalidRecord() => new("丰富数据记录缺少必要字段，或字段类型、嵌套引用不合法。");
    }
}
