using System.Collections.Immutable;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly XNamespace Word14 = TextContentControls.W14;
    private static readonly XNamespace Word15 = TextContentControls.W15;
    private static readonly XNamespace MarkupCompatibility = "http://schemas.openxmlformats.org/markup-compatibility/2006";
    private static readonly XNamespace CustomXmlProperties = "http://schemas.openxmlformats.org/officeDocument/2006/customXml";
    private static readonly Guid RequiredControlMarker = new("987a704f-981e-4b38-8ce2-57f11c1db881");

    private static string SdtIdentity(Guid paragraph, int index) => $"sdt:{paragraph:N}:{index}";
    private static string XmlMarkup(XElement element) => element.ToString(System.Xml.Linq.SaveOptions.DisableFormatting);

    private sealed class WordContentControlReader(PackageReader package, string part, ImmutableArray<CompatibilityNotice>.Builder notices,
        WordPictureReader pictures)
    {
        private XElement? _glossary;
        private int _count;

        internal string? ReadGlossary()
        {
            if (package.Related(part, "glossaryDocument") is not { } name || package.TryXml(name) is not { } element) return null;
            try
            {
                string source = XmlMarkup(element);
                _glossary = TextContentControls.ReadNative(source, "glossaryDocument");
                return source;
            }
            catch (InvalidDataException)
            {
                notices.Add(Loss("DOC-SDT-GLOSSARY", name, "依赖其他部件或超出容量的构建基块需要随源文件保留。"));
                return null;
            }
        }

        internal ImmutableArray<TextCustomXmlItem> ReadItems()
        {
            var items = ImmutableArray.CreateBuilder<TextCustomXmlItem>();
            var ids = new HashSet<Guid>();
            foreach (string name in package.RelatedParts(part, "customXml"))
            {
                package.CheckCancellation();
                try
                {
                    if (items.Count == 64 || package.Related(name, "customXmlProps") is not { } path ||
                        package.TryXml(path) is not { } properties || properties.Name != CustomXmlProperties + "datastoreItem" ||
                        !Guid.TryParse((string?)properties.Attribute(CustomXmlProperties + "itemID"), out Guid id) || id == Guid.Empty || ids.Contains(id) ||
                        package.TryXml(name) is not { } item) throw new InvalidDataException();
                    var parsed = new TextCustomXmlItem(id, XmlMarkup(item), XmlMarkup(properties));
                    TextContentControls.ValidateItem(parsed);
                    ids.Add(id);
                    items.Add(parsed);
                    package.RetainCustomXmlItem(name, path);
                }
                catch (Exception error) when (error is InvalidDataException or XmlException)
                { notices.Add(Loss("DOC-SDT-XML", name, "不能读取标识无效或超出容量的自定义 XML 项。")); }
            }
            return items.ToImmutable();
        }

        internal TextContentControl? Read(XElement node, Guid paragraph, int index, bool block, ref int pictureIndex)
        {
            if (++_count > TextContentControls.Maximum)
            {
                notices.Add(Loss("DOC-SDT-LIMIT", part, "文档内容控件的数量超出支持范围。"));
                return null;
            }
            var key = SdtIdentity(paragraph, index);
            var properties = Child(node, "sdtPr");
            var content = Child(node, "sdtContent");
            if (properties is null || content is null)
            {
                notices.Add(Loss("DOC-STRUCTURE", part, "缺少属性或内容的结构化正文控件以文字显示。"));
                return null;
            }
            string? placeholderPart = Attr(Child(Child(properties, "placeholder"), "docPart"), "val");
            bool showing = PageFlag(Child(properties, "showingPlcHdr"));
            string cached = ControlText(content);
            var type = properties?.Elements().FirstOrDefault(item => item.Name.LocalName is "text" or "richText" or "date" or
                "dropDownList" or "comboBox" or "checkbox" or "picture" or "repeatingSection" or "repeatingSectionItem" or
                "group" or "docPartObj" or "docPartList" or "bibliography" or "citation" or "equation" or "entityPicker");
            var kind = type?.Name.LocalName switch
            {
                "text" => TextControlKind.PlainText, "date" => TextControlKind.Date, "dropDownList" => TextControlKind.DropDown,
                "comboBox" => TextControlKind.ComboBox, "checkbox" => TextControlKind.CheckBox, "picture" => TextControlKind.Picture,
                "repeatingSection" or "repeatingSectionItem" => TextControlKind.RepeatingSection,
                null or "richText" => TextControlKind.RichText, _ => TextControlKind.Native
            };
            var metadata = new TextContentControl(package.Identity(key), kind, Attr(Child(properties, "alias"), "val") ?? "",
                Attr(Child(properties, "tag"), "val") ?? "")
            {
                Required = package.Identity(key + ":required") == RequiredControlMarker,
                Lock = Attr(Child(properties, "lock"), "val") switch
                {
                    "contentLocked" => TextControlLock.Content, "sdtLocked" => TextControlLock.Control,
                    "sdtContentLocked" => TextControlLock.Both, _ => TextControlLock.None
                },
                Binding = ReadBinding(Child(properties, "dataBinding") ?? properties?.Element(Word15 + "dataBinding")),
                Placeholder = showing ? cached : FindPlaceholder(placeholderPart),
                PlaceholderPart = placeholderPart,
                Block = block,
                NativeId = int.TryParse(Attr(Child(properties, "id"), "val"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) ? id : null,
                NativePropertiesXml = properties is null ? null : XmlMarkup(properties)
            };
            var values = block ? Child(content, "p") : content;
            try
            {
                bool complex = block && (values is null || content?.Elements().Count() != 1 || Child(values, "pPr") is not null) ||
                    values?.Elements().Any(item => item.Name.LocalName != "r") == true || Child(node, "sdtEndPr") is not null ||
                    kind != TextControlKind.Picture && values?.Descendants().Any(item => item.Name.LocalName == "drawing" || IsMathObject(item)) == true;
                if (kind is TextControlKind.RepeatingSection or TextControlKind.Native || complex) return Preserve(metadata, node, cached);
                string? value = showing || cached.Length == 0 ? null : cached;
                switch (kind)
                {
                    case TextControlKind.DropDown:
                    case TextControlKind.ComboBox:
                        var choices = Items(type, "listItem").Select(item => new TextControlChoice(Attr(item, "displayText") ?? Attr(item, "value") ?? "",
                            Attr(item, "value") ?? "")).ToImmutableArray();
                        string? lastValue = Attr(type, "lastValue");
                        string? selected = value is null ? null : lastValue is not null && choices.Any(item => item.Value == lastValue) ? lastValue :
                            choices.FirstOrDefault(choice => choice.DisplayName == value || choice.Value == value)?.Value ?? value;
                        if (kind == TextControlKind.DropDown && selected is not null && !choices.Any(item => item.Value == selected)) return Preserve(metadata, node, cached);
                        metadata = metadata with { Choices = choices, Text = selected };
                        break;
                    case TextControlKind.Date:
                        string? raw = Attr(type, "fullDate");
                        DateOnly? date = !showing && raw is { Length: >= 10 } && DateOnly.TryParseExact(raw[..10], "yyyy-MM-dd",
                            CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;
                        if (date is null && value is not null) return Preserve(metadata, node, cached);
                        metadata = metadata with { Date = date, DateFormat = Attr(Child(type, "dateFormat"), "val") };
                        break;
                    case TextControlKind.CheckBox:
                        metadata = metadata with { Checked = showing ? null : (string?)type?.Element(Word14 + "checked")?.Attribute(Word14 + "val") is "1" or "on" or "true" };
                        break;
                    case TextControlKind.Picture:
                        var drawing = values?.Descendants().FirstOrDefault(item => item.Name.LocalName == "drawing");
                        metadata = metadata with { Picture = drawing is null ? null : pictures.Read(drawing, paragraph, pictureIndex++, false) };
                        if (drawing is not null && metadata.Picture is null) return null;
                        break;
                    case TextControlKind.RichText:
                        metadata = metadata with { RichRuns = showing ? [] : Items(values, "r").Select(run =>
                            new TextRun(ControlText(run), ReadWordRunFormat(Child(run, "rPr")))).ToImmutableArray() };
                        break;
                    default:
                        metadata = metadata with { Text = value, Multiline = Attr(type, "multiLine") is "1" or "true" or "on" };
                        break;
                }
                TextContentControls.Validate(metadata);
                return metadata;
            }
            catch (InvalidDataException)
            {
                notices.Add(Loss("DOC-SDT-UNSUPPORTED", part, "超出限制或依赖未保存部件的内容控件以文字显示。"));
                return null;
            }
        }

        private TextContentControl Preserve(TextContentControl metadata, XElement node, string text)
        {
            var preserved = metadata with { Kind = metadata.Kind == TextControlKind.RepeatingSection ? TextControlKind.RepeatingSection : TextControlKind.Native,
                Text = text.Length > 8192 ? text[..8192] : text, PreservedMarkup = XmlMarkup(node) };
            TextContentControls.Validate(preserved);
            notices.Add(new CompatibilityNotice("DOC-SDT-PRESERVED", part, CompatibilityImpact.Limited, "高级内容控件作为原生结构保留。当前可以查看其缓存内容。"));
            return preserved;
        }

        private string? FindPlaceholder(string? name)
        {
            if (_glossary is null || name is null) return null;
            var template = _glossary.Descendants().FirstOrDefault(element => element.Name.LocalName == "docPart" &&
                Attr(Child(Child(element, "docPartPr"), "name"), "val") == name);
            return template is null ? null : ControlText(Child(template, "docPartBody"));
        }

        private static TextControlBinding? ReadBinding(XElement? element)
        {
            string? Attribute(string key) => element?.Attributes().FirstOrDefault(item => item.Name.LocalName == key)?.Value;
            return Guid.TryParse(Attribute("storeItemID"), out Guid id) && id != Guid.Empty && Attribute("xpath") is { Length: > 0 } xpath
                ? new(id, xpath, Attribute("prefixMappings")) : null;
        }
    }

    private sealed class WordContentControlWriter(PackageWriter package, TextDocument document,
        List<(string Id, string Type, string Target)> relationships, WordPictureWriter pictures)
    {
        private readonly HashSet<int> _ids = [];
        private readonly Dictionary<string, string> _placeholders = new(StringComparer.Ordinal);

        internal XElement Write(TextContentControl control, Guid paragraph, int index, ref int pictureIndex, bool block = false)
        {
            string key = SdtIdentity(paragraph, index);
            package.Identity(key, control.Id);
            if (control.Required) package.Identity(key + ":required", RequiredControlMarker);
            if (control.PreservedMarkup is { } markup) return NormalizeWordNamespace(TextContentControls.ReadNative(markup, "sdt"));

            var properties = control.NativePropertiesXml is { } source ? NormalizeWordNamespace(TextContentControls.ReadNative(source, "sdtPr")) : new XElement(W + "sdtPr");
            int nativeId = control.NativeId ?? (control.Id.GetHashCode() & int.MaxValue);
            while (!_ids.Add(nativeId)) nativeId = unchecked(nativeId + 1);
            Set(W + "id", Flag("id", nativeId.ToString(CultureInfo.InvariantCulture)));
            Set(W + "alias", control.Title.Length == 0 ? null : Flag("alias", control.Title));
            Set(W + "tag", control.Tag.Length == 0 ? null : Flag("tag", control.Tag));
            Set(W + "lock", control.Lock == TextControlLock.None ? null : Flag("lock", control.Lock switch
            {
                TextControlLock.Content => "contentLocked", TextControlLock.Control => "sdtLocked", _ => "sdtContentLocked"
            }));
            string? placeholderPart = control.PlaceholderPart;
            if (control.Placeholder is { Length: > 0 } placeholder)
            {
                placeholderPart ??= "Jalium_" + control.Id.ToString("N");
                _placeholders[placeholderPart] = placeholder;
            }
            Set(W + "placeholder", placeholderPart is null ? null : new XElement(W + "placeholder", Flag("docPart", placeholderPart)));
            Set(W + "showingPlcHdr", control.HasValue ? null : new XElement(W + "showingPlcHdr"));
            if (control.Binding is { } binding)
            {
                var ns = properties.Element(Word15 + "dataBinding") is null ? W : Word15;
                Set(ns + "dataBinding", new XElement(ns + "dataBinding", new XAttribute(ns + "storeItemID", binding.StoreItemId.ToString("B").ToUpperInvariant()),
                    new XAttribute(ns + "xpath", binding.XPath), binding.PrefixMappings is { Length: > 0 } prefix ? new XAttribute(ns + "prefixMappings", prefix) : null));
            }
            else { Set(W + "dataBinding", null); Set(Word15 + "dataBinding", null); }
            WriteKind();
            IEnumerable<XElement> runs = control.Picture is { } picture ? [pictures.Write(picture, paragraph, pictureIndex++)] :
                control.Kind == TextControlKind.RichText && !control.RichRuns.IsEmpty && control.HasValue ? control.RichRuns.Select(WriteRun) :
                [WriteRun(new TextRun(control.DisplayText()))];
            return new XElement(W + "sdt", properties, new XElement(W + "sdtContent", block ? [new XElement(W + "p", runs)] : runs));

            void Set(XName name, XElement? value)
            {
                var old = properties.Element(name);
                if (old is null) { if (value is not null) properties.Add(value); }
                else if (value is null) old.Remove(); else old.ReplaceWith(value);
            }

            void WriteKind()
            {
                var type = control.Kind switch
                {
                    TextControlKind.PlainText => W + "text", TextControlKind.Date => W + "date", TextControlKind.DropDown => W + "dropDownList",
                    TextControlKind.ComboBox => W + "comboBox", TextControlKind.CheckBox => Word14 + "checkbox", TextControlKind.Picture => W + "picture",
                    _ => W + "richText"
                };
                var oldType = properties.Element(type);
                var value = oldType is null ? new XElement(type) : new XElement(oldType);
                foreach (var obsolete in properties.Elements().Where(element => element.Name != type && element.Name.LocalName is
                    "text" or "richText" or "date" or "dropDownList" or "comboBox" or "checkbox" or "picture").ToArray()) obsolete.Remove();
                switch (control.Kind)
                {
                    case TextControlKind.PlainText: value.SetAttributeValue(W + "multiLine", control.Multiline ? "1" : null); break;
                    case TextControlKind.DropDown:
                    case TextControlKind.ComboBox:
                        value.SetAttributeValue(W + "lastValue", control.Text);
                        value.Elements(W + "listItem").Remove();
                        value.Add(control.Choices.Select(item => new XElement(W + "listItem", new XAttribute(W + "displayText", item.DisplayName),
                            new XAttribute(W + "value", item.Value))));
                        break;
                    case TextControlKind.CheckBox:
                        value.Element(Word14 + "checked")?.Remove();
                        value.AddFirst(new XElement(Word14 + "checked", new XAttribute(Word14 + "val", control.Checked == true ? "1" : "0")));
                        break;
                    case TextControlKind.Date:
                        string? original = (string?)value.Attribute(W + "fullDate");
                        string? iso = control.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        value.SetAttributeValue(W + "fullDate", iso is null ? null : original?.StartsWith(iso, StringComparison.Ordinal) == true ? original : iso + "T00:00:00Z");
                        value.Element(W + "dateFormat")?.Remove();
                        value.AddFirst(Flag("dateFormat", control.DateFormat ?? "yyyy-MM-dd"));
                        break;
                }
                Set(type, value);
            }
        }

        private int _nextCitationControlId = -1;

        internal void WrapCitations(XElement paragraph) => WrapWordCitations(paragraph, () =>
        {
            while (!_ids.Add(_nextCitationControlId)) _nextCitationControlId--;
            return _nextCitationControlId--;
        });

        internal void WriteParts()
        {
            int index = 0;
            foreach (var item in document.CustomXmlItems)
            {
                string name = $"item{++index}.xml", propsName = $"itemProps{index}.xml";
                var data = TextContentControls.ReadXml(item.Xml, TextContentControls.MaximumItemLength);
                var props = item.PropertiesXml is { } source ? TextContentControls.ReadXml(source, 32_000) : new XElement(CustomXmlProperties + "datastoreItem");
                if (props.Name != CustomXmlProperties + "datastoreItem") props = new XElement(CustomXmlProperties + "datastoreItem");
                props.SetAttributeValue(CustomXmlProperties + "itemID", item.Id.ToString("B").ToUpperInvariant());
                package.Add("customXml/" + name, data, "application/xml");
                package.Add("customXml/" + propsName, props, "application/vnd.openxmlformats-officedocument.customXmlProperties+xml");
                package.Relationships("customXml/" + name, ("rIdProps", "customXmlProps", propsName));
                relationships.Add(($"rIdCustomXml{index}", "customXml", "../customXml/" + name));
            }
            if (document.NativeGlossaryXml is null && _placeholders.Count == 0) return;
            var glossary = document.NativeGlossaryXml is { } saved ? NormalizeWordNamespace(TextContentControls.ReadNative(saved, "glossaryDocument")) :
                new XElement(W + "glossaryDocument", new XAttribute(XNamespace.Xmlns + "w", W));
            var parts = glossary.Element(W + "docParts");
            if (parts is null) { parts = new XElement(W + "docParts"); glossary.Add(parts); }
            foreach (var (name, hint) in _placeholders)
            {
                var previous = parts.Elements(W + "docPart").FirstOrDefault(part => Attr(Child(Child(part, "docPartPr"), "name"), "val") == name);
                if (previous is not null && ControlText(Child(previous, "docPartBody")) == hint) continue;
                var body = new XElement(W + "docPartBody", new XElement(W + "p", WriteRun(new TextRun(hint))));
                if (previous is not null) { previous.Element(W + "docPartBody")?.Remove(); previous.Add(body); }
                else parts.Add(new XElement(W + "docPart", new XElement(W + "docPartPr", Flag("name", name),
                    new XElement(W + "types", Flag("type", "bbPlcHdr"))), body));
            }
            package.Add("word/glossary/document.xml", glossary, "application/vnd.openxmlformats-officedocument.wordprocessingml.document.glossary+xml");
            relationships.Add(("rIdGlossary", "glossaryDocument", "glossary/document.xml"));
        }

        private static XElement Flag(string name, string value) => new(W + name, new XAttribute(W + "val", value));
    }

    private static XElement NormalizeWordNamespace(XElement element)
    {
        foreach (var node in element.DescendantsAndSelf())
        {
            if (node.Name.NamespaceName == TextEquations.StrictWordNamespace) node.Name = W + node.Name.LocalName;
            foreach (var attribute in node.Attributes().Where(attribute => attribute.Name.NamespaceName == TextEquations.StrictWordNamespace).ToArray())
            {
                node.SetAttributeValue(W + attribute.Name.LocalName, attribute.Value);
                attribute.Remove();
            }
        }
        return element;
    }

    private static string ControlText(XElement? element) => element is null ? "" : string.Concat(element.Descendants()
        .Where(node => TextEquations.IsWordNamespace(node.Name.NamespaceName) && node.Name.LocalName is "t" or "tab" or "br" or "cr")
        .Select(node => node.Name.LocalName switch { "tab" => "\t", "br" or "cr" => "\n", _ => node.Value }));
}
