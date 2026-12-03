using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static class OpenDocumentStyles
{
    private const string NamespacePrefix = "urn:oasis:names:tc:opendocument:xmlns:";
    private static readonly XNamespace Office = NamespacePrefix + "office:1.0", Style = NamespacePrefix + "style:1.0",
        Text = NamespacePrefix + "text:1.0", Table = NamespacePrefix + "table:1.0",
        Svg = NamespacePrefix + "svg-compatible:1.0", Fo = NamespacePrefix + "xsl-fo-compatible:1.0";

    private static string? Value(XElement? element, XName attribute) => (string?)element?.Attribute(attribute);
    private static int Integer(string? value, int fallback) => int.TryParse(value, NumberStyles.Integer,
        CultureInfo.InvariantCulture, out int number) ? number : fallback;

    internal sealed record Properties(ImmutableDictionary<XName, string> Attributes)
    {
        internal static readonly Properties Empty = new(ImmutableDictionary<XName, string>.Empty);
        internal string? this[XName name] => Attributes.GetValueOrDefault(name);
        internal Properties Over(Properties foundation) => Attributes.IsEmpty ? foundation :
            foundation.Attributes.IsEmpty ? this : new(foundation.Attributes.SetItems(Attributes));
    }

    internal sealed class StyleCatalog
    {
        private readonly Dictionary<(string Family, string Name), XElement> _named = [];
        private readonly Dictionary<(string Family, string Name), XElement> _regular = [];
        private readonly Dictionary<string, Properties> _defaults = new(StringComparer.Ordinal);
        private readonly Dictionary<string, XElement> _defaultDefinitions = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Family, string Name), Properties> _resolved = [];
        private readonly Dictionary<string, string> _fonts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, XElement> _lists = new(StringComparer.Ordinal);
        private readonly Dictionary<string, XElement> _tableTemplates = new(StringComparer.Ordinal);

        internal StyleCatalog(XElement? styles, XElement? content)
        {
            Add(styles);
            Add(content);
        }

        private void Add(XElement? document)
        {
            foreach (var face in document?.Element(Office + "font-face-decls")?.Elements(Style + "font-face") ?? [])
                if (Value(face, Style + "name") is { Length: > 0 } id && Value(face, Svg + "font-family") is { Length: > 0 } family)
                    _fonts[id] = family;
            foreach (var container in new[] { document?.Element(Office + "styles"), document?.Element(Office + "automatic-styles") })
            {
                foreach (var item in container?.Elements() ?? [])
                {
                    string? family = Value(item, Style + "family"), name = Value(item, Style + "name");
                    if (item.Name == Style + "default-style" && !string.IsNullOrEmpty(family))
                    {
                        _defaults[family] = Collect(item);
                        _defaultDefinitions[family] = item;
                    }
                    else if (item.Name == Style + "style" && !string.IsNullOrEmpty(family) && !string.IsNullOrEmpty(name))
                    {
                        _named[(family, name)] = item;
                        if (container!.Name == Office + "styles") _regular[(family, name)] = item;
                    }
                    else if (item.Name == Text + "list-style" && !string.IsNullOrEmpty(name)) _lists[name] = item;
                    else if (item.Name == Table + "table-template" && Value(item, Table + "name") is { Length: > 0 } tableName)
                        _tableTemplates[tableName] = item;
                }
            }
        }

        internal XElement? Definition(string family, string? name) => name is null ? null : _named.GetValueOrDefault((family, name));
        internal XElement? DefaultDefinition(string family) => _defaultDefinitions.GetValueOrDefault(family);
        internal IEnumerable<XElement> Inheritance(string family, string? name)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (name is not null && _named.TryGetValue((family, name), out var current))
            {
                if (seen.Count == 64 || !seen.Add(name))
                    throw new InvalidDataException("OpenDocument 的样式继承包含循环或超出层级预算。");
                yield return current;
                name = Value(current, Style + "parent-style-name");
            }
            if (_defaultDefinitions.TryGetValue(family, out var fallback)) yield return fallback;
        }
        internal XElement? ListDefinition(string? name) => name is null ? null : _lists.GetValueOrDefault(name);
        internal IEnumerable<KeyValuePair<(string Family, string Name), XElement>> NamedStyles => _regular;
        internal static Properties OwnProperties(XElement definition) => Collect(definition);

        internal Properties Get(string family, string? name, bool defaults = true)
        {
            var basis = defaults ? _defaults.GetValueOrDefault(family) ?? Properties.Empty : Properties.Empty;
            if (string.IsNullOrEmpty(name)) return basis;
            var key = (family, name);
            if (!_resolved.TryGetValue(key, out var known))
            {
                var ordered = new Stack<XElement>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                string? current = name;
                while (current is not null && _named.TryGetValue((family, current), out var item))
                {
                    if (!seen.Add(current) || ordered.Count == 64)
                        throw new InvalidDataException("OpenDocument 的样式继承包含循环或超出层级预算。");
                    ordered.Push(item);
                    current = Value(item, Style + "parent-style-name");
                }
                known = Properties.Empty;
                foreach (var item in ordered) known = Collect(item).Over(known);
                _resolved[key] = known;
            }
            return known.Over(basis);
        }

        internal XElement? ListLevel(string? name, int level) => name is null ? null : _lists.GetValueOrDefault(name)?.Elements()
            .FirstOrDefault(item => Integer(Value(item, Text + "level"), 1) == level);

        internal XElement? TableTemplate(string? name) => name is null ? null : _tableTemplates.GetValueOrDefault(name);

        internal string? Font(string? name, string? face)
        {
            name ??= face is null ? null : _fonts.GetValueOrDefault(face) ?? face;
            name = name?.Trim().Trim('\'', '"');
            return name is { Length: > 0 and <= 127 } && !name.Any(char.IsControl) ? name : null;
        }

        private static Properties Collect(XElement item)
        {
            var properties = ImmutableDictionary.CreateBuilder<XName, string>();
            foreach (var section in item.Elements().Where(section => section.Name.Namespace == Style &&
                section.Name.LocalName.EndsWith("-properties", StringComparison.Ordinal)))
            {
                foreach (var attribute in section.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration))
                    properties[attribute.Name] = attribute.Value;
                if (section.Element(Style + "columns") is { } columns)
                {
                    if (Value(columns, Fo + "column-count") is { } count) properties[Fo + "column-count"] = count;
                    if (Value(columns, Fo + "column-gap") is { } gap) properties[Fo + "column-gap"] = gap;
                }
            }
            return new(properties.ToImmutable());
        }
    }

}
