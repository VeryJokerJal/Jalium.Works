using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly (string Container, string Record)[] WorkbookStyleTables =
    [
        ("numFmts", "numFmt"), ("fonts", "font"), ("fills", "fill"), ("borders", "border"),
        ("cellStyleXfs", "xf"), ("cellXfs", "xf"), ("cellStyles", "cellStyle")
    ];

    private static bool CanExtendWorkbookStyles(XElement stylesheet, XNamespace ns) =>
        stylesheet.Name == ns + "styleSheet" && !stylesheet.Elements().Any(element => element.Name.LocalName == "AlternateContent") &&
        WorkbookStyleTables.All(table =>
        {
            var groups = stylesheet.Elements(ns + table.Container).Take(2).ToArray();
            return groups.Length == 0 || groups.Length == 1 && groups[0].Elements().All(record => record.Name == ns + table.Record);
        });

    private static XElement InStyleNamespace(XElement element, XNamespace ns)
    {
        if (ns == S) return element;
        foreach (var node in element.DescendantsAndSelf()) node.Name = ns + node.Name.LocalName;
        return element;
    }

    private sealed class WorkbookPackageStyleEditor
    {
        private const int MaximumCellFormats = 65_490;
        private static readonly string[] FontOrder =
            ["b", "i", "strike", "condense", "extend", "outline", "shadow", "u", "vertAlign", "sz", "color", "name", "family", "charset", "scheme"];
        private static readonly string[] BorderOrder =
            ["start", "end", "left", "right", "top", "bottom", "diagonal", "vertical", "horizontal"];
        private readonly WorkbookDocument _workbook;
        private readonly XNamespace _ns;
        private readonly bool _addedDefaults;
        private readonly StyleRecords _formats, _fonts, _fills, _borders;
        private readonly XElement[] _bases;
        private readonly Dictionary<string, int> _named = new(WorksheetNamedStyles.NameComparer);
        private readonly Dictionary<(int Native, CellStyle? Before, CellStyle? After), int> _edits = [];
        private readonly Dictionary<string, int> _numberCodes = new(StringComparer.Ordinal);
        private readonly HashSet<int> _numberIds = [];
        private int _nextNumberId = 164, _numberCount;
        private int _normalBase;
        private bool _addedNumbers;

        internal XElement Stylesheet { get; }

        internal bool Changed => _addedDefaults || _addedNumbers || _formats.Changed || _fonts.Changed || _fills.Changed || _borders.Changed;

        internal WorkbookPackageStyleEditor(XElement? source, XNamespace ns, WorkbookDocument workbook)
        {
            _workbook = workbook;
            _ns = ns;
            Stylesheet = source ?? new XElement(ns + "styleSheet");
            if (!CanExtendWorkbookStyles(Stylesheet, ns)) throw new InvalidDataException("无法扩展源工作簿的样式表。");

            XElement? defaults = null;
            foreach (var (container, _) in WorkbookStyleTables.Skip(1))
            {
                var group = Stylesheet.Element(ns + container);
                if (group?.HasElements == true) continue;
                defaults ??= DefaultStyles();
                var seed = defaults.Element(ns + container)!;
                if (group is null) InsertStyleTable(new XElement(seed));
                else
                {
                    group.Add(seed.Elements().Select(record => new XElement(record)));
                    group.SetAttributeValue("count", seed.Elements().Count());
                }
                _addedDefaults = true;
            }

            _formats = new(StyleTable("cellXfs"), ns + "xf", MaximumCellFormats);
            _fonts = new(StyleTable("fonts"), ns + "font");
            _fills = new(StyleTable("fills"), ns + "fill");
            _borders = new(StyleTable("borders"), ns + "border");
            _bases = StyleTable("cellStyleXfs").Elements(ns + "xf").ToArray();
            foreach (var named in StyleTable("cellStyles").Elements(ns + "cellStyle"))
            {
                int index = Integer(Attr(named, "xfId"), -1);
                if (index < 0 || index >= _bases.Length) continue;
                if (Attr(named, "builtinId") == "0") _normalBase = index;
                if (Attr(named, "name") is { } name) _named.TryAdd(name, index);
            }
            foreach (var format in Items(Stylesheet.Element(ns + "numFmts"), "numFmt"))
            {
                _numberCount++;
                int id = Integer(Attr(format, "numFmtId"), -1);
                if (id < 0) continue;
                _numberIds.Add(id);
                if (Attr(format, "formatCode") is { } code) _numberCodes.TryAdd(code, id);
            }

            XElement DefaultStyles()
            {
                var seed = InStyleNamespace(WriteCellStyles([new CellStyle()], workbook, [], [], []), ns);
                if (ns != S)
                    foreach (var border in seed.Element(ns + "borders")!.Elements())
                    {
                        if (border.Element(ns + "left") is { } start) start.Name = ns + "start";
                        if (border.Element(ns + "right") is { } end) end.Name = ns + "end";
                    }
                return seed;
            }
        }

        internal int Apply(int native, CellStyle? before, CellStyle? after)
        {
            if (_edits.TryGetValue((native, before, after), out int existing)) return existing;
            int index = AppendFormat(_formats.Get(native), before ?? new CellStyle(), after ?? new CellStyle());
            _edits.Add((native, before, after), index);
            return index;
        }

        private int AppendFormat(XElement original, CellStyle before, CellStyle after)
        {
            var updated = new XElement(original);
            int oldBase = Integer(Attr(original, "xfId"), -1), newBase = oldBase;
            if (after.NamedStyle is { } link)
            {
                if (!_named.TryGetValue(link.Name, out newBase))
                    throw new InvalidDataException($"源样式表缺少样式「{link.Name}」。");
            }
            else if (before.NamedStyle is not null) newBase = _normalBase;
            bool baseChanged = oldBase != newBase;
            if (baseChanged) updated.SetAttributeValue("xfId", newBase);

            var previousBasis = oldBase >= 0 && oldBase < _bases.Length ? _bases[oldBase] : null;
            var nextBasis = newBase >= 0 && newBase < _bases.Length ? _bases[newBase] : null;
            var different = WorksheetNamedStyles.Differences(before, after);
            var inherited = after.NamedStyle?.Inherited ?? WorksheetStyleParts.None;
            var inheritanceChanged = (before.NamedStyle?.Inherited ?? WorksheetStyleParts.None) ^ inherited;
            foreach (var (facet, apply) in CellStyleFlags)
            {
                bool changed = (different & facet) != 0;
                if (!changed && !baseChanged && (inheritanceChanged & facet) == 0) continue;
                bool followBasis = (inherited & facet) != 0 && nextBasis is not null;
                updated.SetAttributeValue(apply, followBasis ? 0 : 1);
                switch (facet)
                {
                    case WorksheetStyleParts.Font:
                        PatchReference("fontId", index => _fonts.Intern(PatchFont(_fonts.Get(index), before, after)));
                        break;
                    case WorksheetStyleParts.Number:
                        PatchReference("numFmtId", _ => NumberId(after));
                        break;
                    case WorksheetStyleParts.Fill:
                        PatchReference("fillId", _ => _fills.Intern(InStyleNamespace(WriteWorksheetCellFill(
                            WorkbookStyleFill(after) ?? new(WorksheetFillPattern.None)), _ns)));
                        break;
                    case WorksheetStyleParts.Border:
                        PatchReference("borderId", index => _borders.Intern(PatchBorder(_borders.Get(index), before.Borders, after.Borders)));
                        break;
                    case WorksheetStyleParts.Alignment:
                        PatchElement("alignment", value => PatchAlignment(value, before, after));
                        break;
                    case WorksheetStyleParts.Protection:
                        PatchElement("protection", value => PatchProtection(value, before, after));
                        break;
                }

                void PatchReference(string name, Func<int, int> modify)
                {
                    int reference = Integer(Attr(followBasis ? nextBasis : Effective(name), name));
                    updated.SetAttributeValue(name, changed && !followBasis ? modify(reference) : reference);
                }

                void PatchElement(string name, Func<XElement?, XElement?> modify)
                {
                    var prior = (followBasis ? nextBasis : Effective(name))?.Element(_ns + name);
                    var replacement = changed && !followBasis ? modify(prior) : prior is not null ? new XElement(prior) : null;
                    if (!followBasis && replacement is null && nextBasis?.Element(_ns + name) is not null)
                        replacement = new XElement(_ns + name);
                    ReplaceFormatElement(updated, name, replacement);
                }

                XElement Effective(string name) => previousBasis is not null &&
                    (Attr(original, apply) is "0" or "false" || original.Attribute(name) is null &&
                        original.Element(_ns + name) is null && Attr(original, apply) is not ("1" or "true"))
                    ? previousBasis : original;
            }
            return _formats.Intern(updated);
        }

        private XElement PatchFont(XElement original, CellStyle before, CellStyle after)
        {
            var updated = new XElement(original);
            var font = WorkbookStyleFont(after, _workbook);
            var desired = InStyleNamespace(WriteWorksheetFont(font.Bold, font.Italic, font.Family, font.Points, font.Details), _ns);
            var oldDetails = before.FontDetails ?? new WorksheetFontDetails();
            var newDetails = after.FontDetails ?? new WorksheetFontDetails();
            if (before.Bold != after.Bold) Update("b");
            if (before.Italic != after.Italic) Update("i");
            if (before.PointSize != after.PointSize) Update("sz");
            if (before.Color != after.Color || oldDetails.Color != newDetails.Color) Update("color");
            if (oldDetails.Underline != newDetails.Underline) Update("u");
            if (oldDetails.StrikeThrough != newDetails.StrikeThrough) Update("strike");
            if (oldDetails.Baseline != newDetails.Baseline) Update("vertAlign");
            if (before.FontFamily != after.FontFamily || oldDetails.Theme != newDetails.Theme || oldDetails.ThemeScript != newDetails.ThemeScript)
            {
                Update("name");
                Update("scheme");
            }
            return updated;

            void Update(string name)
            {
                var existing = updated.Element(_ns + name);
                var proposed = desired.Element(_ns + name);
                if (existing is null)
                {
                    if (proposed is not null) InsertStyleChild(updated, new XElement(proposed), FontOrder);
                }
                else if (proposed is null) existing.Remove();
                else
                {
                    foreach (var attribute in existing.Attributes().Where(a => a.Name.Namespace == XNamespace.None &&
                        (a.Name.LocalName == "val" || name == "color" && a.Name.LocalName is "rgb" or "indexed" or "theme" or "auto" or "tint")).ToArray())
                        attribute.Remove();
                    foreach (var attribute in proposed.Attributes()) existing.SetAttributeValue(attribute.Name, attribute.Value);
                }
            }
        }

        private XElement PatchBorder(XElement original, WorksheetCellBorders? before, WorksheetCellBorders? after)
        {
            before ??= new();
            after ??= new();
            var updated = new XElement(original);
            var desired = InStyleNamespace(WriteWorksheetCellBorders(after), _ns);
            Apply("left", before.Left, after.Left, "start");
            Apply("right", before.Right, after.Right, "end");
            Apply("top", before.Top, after.Top);
            Apply("bottom", before.Bottom, after.Bottom);
            Apply("diagonal", before.Diagonal, after.Diagonal);
            if (before.DiagonalUp != after.DiagonalUp) updated.SetAttributeValue("diagonalUp", after.DiagonalUp ? 1 : null);
            if (before.DiagonalDown != after.DiagonalDown) updated.SetAttributeValue("diagonalDown", after.DiagonalDown ? 1 : null);
            return updated;

            void Apply(string name, WorksheetCellBorder? previous, WorksheetCellBorder? next, string? strict = null)
            {
                if (previous == next) return;
                var nativeName = strict is not null && _ns != S ? strict : name;
                var edge = new XElement(desired.Element(_ns + name)!) { Name = _ns + nativeName };
                var current = updated.Element(edge.Name);
                if (current is not null)
                {
                    current.SetAttributeValue("style", Attr(edge, "style"));
                    var oldColor = current.Element(_ns + "color");
                    var color = edge.Element(_ns + "color");
                    if (oldColor is null) current.AddFirst(color);
                    else if (color is null) oldColor.Remove();
                    else oldColor.ReplaceWith(color);
                    return;
                }
                InsertStyleChild(updated, edge, BorderOrder);
            }
        }

        private static void InsertStyleChild(XElement parent, XElement child, string[] order)
        {
            int index = Array.IndexOf(order, child.Name.LocalName);
            var next = parent.Elements().FirstOrDefault(element => element.Name.Namespace == child.Name.Namespace &&
                Array.IndexOf(order, element.Name.LocalName) > index);
            if (next is null) parent.Add(child); else next.AddBeforeSelf(child);
        }

        private XElement? PatchAlignment(XElement? original, CellStyle before, CellStyle after)
        {
            var desired = WriteWorkbookAlignment(after);
            var updated = original is null ? new XElement(_ns + "alignment") : new XElement(original);
            Copy("horizontal", before.HorizontalAlignment != after.HorizontalAlignment);
            Copy("vertical", before.VerticalAlignment != after.VerticalAlignment);
            Copy("indent", before.Indent != after.Indent);
            Copy("textRotation", before.TextRotation != after.TextRotation);
            Copy("wrapText", before.WrapText != after.WrapText);
            Copy("shrinkToFit", before.ShrinkToFit != after.ShrinkToFit);
            return updated.HasAttributes || updated.HasElements ? updated : null;

            void Copy(string attribute, bool changed)
            {
                if (changed) updated.SetAttributeValue(attribute, Attr(desired, attribute));
            }
        }

        private XElement PatchProtection(XElement? original, CellStyle before, CellStyle after)
        {
            var desired = WriteCellProtection(after);
            var updated = original is null ? new XElement(_ns + "protection") : new XElement(original);
            if (before.Locked != after.Locked) updated.SetAttributeValue("locked", Attr(desired, "locked"));
            if (before.HiddenFormula != after.HiddenFormula) updated.SetAttributeValue("hidden", Attr(desired, "hidden"));
            return updated;
        }

        private void ReplaceFormatElement(XElement format, string name, XElement? replacement)
        {
            var existing = format.Element(_ns + name);
            if (existing is not null)
            {
                if (replacement is null) existing.Remove(); else existing.ReplaceWith(replacement);
            }
            else if (replacement is not null)
            {
                var next = name == "alignment" ? format.Element(_ns + "protection") ?? format.Element(_ns + "extLst") : format.Element(_ns + "extLst");
                if (next is null) format.Add(replacement); else next.AddBeforeSelf(replacement);
            }
        }

        private int NumberId(CellStyle style)
        {
            var (builtIn, code) = WorkbookStyleNumberFormat(style);
            if (code is null) return builtIn;
            if (_numberCodes.TryGetValue(code, out int existing)) return existing;
            while (_numberIds.Contains(_nextNumberId)) _nextNumberId++;
            if (_nextNumberId > ushort.MaxValue) throw new InvalidDataException("源工作簿已达到自定义数字格式的编号上限。");
            var table = Stylesheet.Element(_ns + "numFmts");
            if (table is null)
            {
                table = new XElement(_ns + "numFmts");
                InsertStyleTable(table);
            }
            int id = _nextNumberId++;
            table.Add(new XElement(_ns + "numFmt", new XAttribute("numFmtId", id), new XAttribute("formatCode", code)));
            table.SetAttributeValue("count", ++_numberCount);
            _numberIds.Add(id);
            _numberCodes.Add(code, id);
            _addedNumbers = true;
            return id;
        }

        private XElement StyleTable(string name) => Stylesheet.Element(_ns + name)!;

        private void InsertStyleTable(XElement table)
        {
            int index = Array.FindIndex(WorkbookStyleTables, entry => entry.Container == table.Name.LocalName);
            var after = Stylesheet.Elements().FirstOrDefault(element =>
                Array.FindIndex(WorkbookStyleTables, entry => entry.Container == element.Name.LocalName) > index ||
                element.Name.LocalName is "dxfs" or "tableStyles" or "colors" or "extLst");
            if (after is null) Stylesheet.Add(table); else after.AddBeforeSelf(table);
        }

        private sealed class StyleRecords
        {
            private readonly XElement _table;
            private readonly int _maximum;
            private readonly List<XElement> _items;
            private readonly Dictionary<XNode, int> _indices = new(XNode.EqualityComparer);
            internal bool Changed { get; private set; }

            internal StyleRecords(XElement table, XName name, int maximum = int.MaxValue)
            {
                _table = table;
                _maximum = maximum;
                _items = [.. table.Elements(name)];
                for (int index = 0; index < _items.Count; index++) _indices.TryAdd(_items[index], index);
            }

            internal XElement Get(int index) => index >= 0 && index < _items.Count ? _items[index] :
                throw new InvalidDataException("源单元格的样式编号无效。");

            internal int Intern(XElement value)
            {
                if (_indices.TryGetValue(value, out int existing)) return existing;
                int index = _items.Count;
                if (index >= _maximum) throw new InvalidDataException("工作簿已达到单元格格式上限。");
                _indices.Add(value, index);
                _items.Add(value);
                _table.Add(value);
                _table.SetAttributeValue("count", _items.Count);
                Changed = true;
                return index;
            }
        }
    }
}
