using System.Collections.Immutable;
using System.Xml;
using System.Xml.Linq;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public enum WordBibliographyStyle { ApaSixthEdition, Ieee }

public sealed record WordBibliographyStyleInfo(WordBibliographyStyle? BuiltIn, string Name, string? NativeStylePath);

public sealed record WordBibliographyAuthor(string FamilyName, string? GivenName = null, string? MiddleName = null);

/// <summary>A document source identified by its native citation tag.</summary>
public sealed record WordBibliographySource(string Tag, string Title)
{
    public Guid Id { get; init; }
    public string SourceType { get; init; } = "Book";
    public ImmutableArray<WordBibliographyAuthor> Authors { get; init; } = [];
    public string? Organization { get; init; }
    public ImmutableDictionary<string, string> Metadata { get; init; } = ImmutableDictionary<string, string>.Empty;
}

internal sealed class WordBibliographyStore(TextCustomXmlItem? item, XElement root)
{
    private static readonly XNamespace B = TextBibliography.Namespace;
    private static readonly XNamespace DS = "http://schemas.openxmlformats.org/officeDocument/2006/customXml";
    private static readonly ImmutableHashSet<string> MetadataNames = ImmutableHashSet.Create(StringComparer.Ordinal,
        "AlbumTitle", "BookTitle", "Broadcaster", "BroadcastTitle", "ChapterNumber", "City", "Comments", "ConferenceName", "CountryRegion",
        "Day", "DayAccessed", "Department", "Distributor", "Edition", "Institution", "InternetSiteTitle", "Issue",
        "JournalName", "LCID", "Medium", "Month", "MonthAccessed", "NumberVolumes", "Pages", "PatentNumber", "PeriodicalTitle",
        "PublicationTitle", "Publisher", "RecordingNumber", "ShortTitle", "StandardNumber", "StateProvince", "Station",
        "Theater", "ThesisType", "Type", "URL", "Version", "Volume", "Year", "YearAccessed");

    internal WordBibliographyStyleInfo Style
    {
        get
        {
            string? path = (string?)root.Attribute("SelectedStyle");
            string? name = (string?)root.Attribute("StyleName");
            string? file = path?.Replace('\\', '/').Split('/')[^1];
            var builtIn = file?.ToUpperInvariant() switch
            {
                "APASIXTHEDITIONOFFICEONLINE.XSL" => WordBibliographyStyle.ApaSixthEdition,
                "IEEE2006OFFICEONLINE.XSL" => WordBibliographyStyle.Ieee,
                null or "" when string.IsNullOrEmpty(name) => WordBibliographyStyle.ApaSixthEdition,
                _ => (WordBibliographyStyle?)null
            };
            return new(builtIn, string.IsNullOrEmpty(name) ? builtIn is { } style ? StyleName(style) :
                string.IsNullOrEmpty(file) ? "自定义" : file : name, path);
        }
    }

    internal static string StyleName(WordBibliographyStyle style) => style switch
    {
        WordBibliographyStyle.ApaSixthEdition => "APA（第 6 版）",
        WordBibliographyStyle.Ieee => "IEEE",
        _ => throw new ArgumentOutOfRangeException(nameof(style))
    };

    internal static WordBibliographyStore Read(TextDocument document)
    {
        foreach (var candidate in document.CustomXmlItems)
        {
            var xml = TextContentControls.ReadXml(candidate.Xml, TextContentControls.MaximumItemLength);
            if (xml.Name == B + "Sources") return new(candidate, xml);
        }
        return new(null, new XElement(B + "Sources", new XAttribute(XNamespace.Xmlns + "b", B), new XAttribute("xmlns", B)));
    }

    internal ImmutableArray<WordBibliographySource> Sources => [.. root.Elements(B + "Source").Select(ReadSource).OfType<WordBibliographySource>()];

    internal TextCustomXmlItem SetStyle(WordBibliographyStyle style)
    {
        string path = style switch
        {
            WordBibliographyStyle.ApaSixthEdition => @"\APASixthEditionOfficeOnline.xsl",
            WordBibliographyStyle.Ieee => @"\IEEE2006OfficeOnline.xsl",
            _ => throw new ArgumentOutOfRangeException(nameof(style))
        };
        root.SetAttributeValue("SelectedStyle", path);
        root.SetAttributeValue("StyleName", style == WordBibliographyStyle.ApaSixthEdition ? "APA" : "IEEE");
        root.SetAttributeValue("Version", style == WordBibliographyStyle.ApaSixthEdition ? "6" : "2006");
        root.SetAttributeValue("URI", null);
        return Save();
    }

    internal TextCustomXmlItem Upsert(WordBibliographySource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!ValidTag(source.Tag) || !ValidText(source.Title, required: true) ||
            string.IsNullOrWhiteSpace(source.SourceType) || source.SourceType.Length > 64 ||
            source.SourceType.Any(ch => !char.IsAsciiLetter(ch)) ||
            source.Authors.IsDefault || source.Authors.Length > 100 ||
            source.Authors.Any(person => person is null || !ValidText(person.FamilyName) ||
                !ValidText(person.GivenName) || !ValidText(person.MiddleName) ||
                string.IsNullOrWhiteSpace(person.FamilyName) && string.IsNullOrWhiteSpace(person.GivenName)) ||
            !ValidText(source.Organization) || !source.Authors.IsEmpty && !string.IsNullOrWhiteSpace(source.Organization) ||
            source.Metadata is null || source.Metadata.Any(pair => !MetadataNames.Contains(pair.Key) || !ValidText(pair.Value)))
            throw new ArgumentException("请检查文献类型、标题、标识、作者和出版资料。", nameof(source));

        var matching = Match(source.Tag);
        var previous = matching is null ? null : ReadSource(matching);
        Guid id = previous is { Id: var existing } && existing != Guid.Empty ? existing :
            source.Id == Guid.Empty ? Guid.NewGuid() : source.Id;
        if (source.Id != Guid.Empty && (previous is { Id: var present } && present != Guid.Empty && present != source.Id ||
            Sources.Any(other => other.Id == source.Id && !other.Tag.Equals(source.Tag, StringComparison.OrdinalIgnoreCase))))
            throw new ArgumentException("文献标识与已有来源冲突。", nameof(source));

        var target = matching ?? new XElement(B + "Source");
        if (matching is null) root.Add(target);
        Assign(target, "Tag", previous?.Tag ?? source.Tag);
        Assign(target, "SourceType", source.SourceType);
        if (previous is null || previous.Id == Guid.Empty) Assign(target, "Guid", id.ToString("B").ToUpperInvariant());
        Assign(target, "Title", source.Title);
        foreach (string key in MetadataNames.Order(StringComparer.Ordinal))
            Assign(target, key, source.Metadata.GetValueOrDefault(key));

        if (previous is null || previous.Organization != source.Organization || !previous.Authors.SequenceEqual(source.Authors))
        {
            var authors = target.Element(B + "Author");
            XElement? primary = !string.IsNullOrWhiteSpace(source.Organization)
                ? new XElement(B + "Author", new XElement(B + "Corporate", source.Organization))
                : source.Authors.IsEmpty ? null : new XElement(B + "Author", new XElement(B + "NameList", source.Authors.Select(person =>
                    new XElement(B + "Person", Node("Last", person.FamilyName), Node("First", person.GivenName), Node("Middle", person.MiddleName)))));
            if (authors is not null)
            {
                authors.Elements(B + "Author").Remove();
                if (primary is not null) authors.AddFirst(primary);
                else if (!authors.HasElements) authors.Remove();
            }
            else if (primary is not null) target.Add(new XElement(B + "Author", primary));
        }
        if (item is null) return SetStyle(WordBibliographyStyle.ApaSixthEdition);
        return Save();
    }

    internal TextCustomXmlItem Remove(string tag)
    {
        var matching = Match(tag) ?? throw new ArgumentException("找不到指定的文献来源。", nameof(tag));
        matching.Remove();
        return Save();
    }

    private XElement? Match(string tag)
    {
        var matches = root.Elements(B + "Source").Where(source =>
            ((string?)source.Element(B + "Tag"))?.Equals(tag, StringComparison.OrdinalIgnoreCase) == true).Take(2).ToArray();
        return matches.Length < 2 ? matches.FirstOrDefault() : throw new InvalidDataException($"来源标识「{tag}」在原文件中重复。");
    }

    private TextCustomXmlItem Save()
    {
        string xml = root.ToString(System.Xml.Linq.SaveOptions.DisableFormatting);
        if (xml.Length > TextContentControls.MaximumItemLength) throw new InvalidDataException("文献来源超出文档的内嵌容量。");
        if (item is not null) return item with { Xml = xml };
        var properties = new XElement(DS + "datastoreItem", new XAttribute(XNamespace.Xmlns + "ds", DS),
            new XElement(DS + "schemaRefs", new XElement(DS + "schemaRef", new XAttribute(DS + "uri", B.NamespaceName))));
        return new(Guid.NewGuid(), xml, properties.ToString(System.Xml.Linq.SaveOptions.DisableFormatting));
    }

    private static WordBibliographySource? ReadSource(XElement source)
    {
        string? tag = (string?)source.Element(B + "Tag");
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var author = source.Element(B + "Author")?.Element(B + "Author");
        return new(tag, (string?)source.Element(B + "Title") ?? "")
        {
            Id = Guid.TryParse((string?)source.Element(B + "Guid"), out var id) ? id : Guid.Empty,
            SourceType = (string?)source.Element(B + "SourceType") ?? "Misc",
            Authors = [.. author?.Element(B + "NameList")?.Elements(B + "Person").Select(person =>
                new WordBibliographyAuthor((string?)person.Element(B + "Last") ?? "", (string?)person.Element(B + "First"),
                    (string?)person.Element(B + "Middle"))) ?? []],
            Organization = (string?)author?.Element(B + "Corporate"),
            Metadata = source.Elements().Where(child => child.Name.Namespace == B && MetadataNames.Contains(child.Name.LocalName) && !child.HasElements)
                .GroupBy(child => child.Name.LocalName, StringComparer.Ordinal)
                .ToImmutableDictionary(group => group.Key, group => group.First().Value, StringComparer.Ordinal)
        };
    }

    internal static bool ValidTag(string? tag) => tag is { Length: > 0 and <= 64 } &&
        tag.All(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.');

    internal static bool ValidText(string? value, bool required = false)
    {
        if (required && string.IsNullOrWhiteSpace(value)) return false;
        if (value is null) return true;
        if (value.Length > 4096 || value.Any(char.IsControl)) return false;
        try { XmlConvert.VerifyXmlChars(value); return true; }
        catch (XmlException) { return false; }
    }

    private static XElement? Node(string key, string? value) => string.IsNullOrWhiteSpace(value) ? null : new XElement(B + key, value);

    private static void Assign(XElement target, string key, string? value)
    {
        var previous = target.Element(B + key);
        var node = Node(key, value);
        if (previous is null) { if (node is not null) target.Add(node); }
        else if (node is null) { if (!previous.HasElements) previous.Remove(); }
        else if (!previous.HasElements && previous.Value != value) previous.Value = value!;
    }
}
