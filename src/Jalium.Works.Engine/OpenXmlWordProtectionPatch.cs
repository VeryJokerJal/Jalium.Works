using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal sealed record WordEditingSettingsSave(bool ProtectionChanged, TextEditingProtection? Protection, bool? TrackRevisions,
    bool CompressionChanged, TextPunctuationCompression? PunctuationCompression)
{
    internal static WordEditingSettingsSave? ForChanges(TextDocument before, TextDocument after)
    {
        bool protectionChanged = before.EditingProtection != after.EditingProtection;
        // Imported tracked-change protection can imply tracking without a separate trackRevisions setting.
        bool updateTracking = before.TrackTextRevisions != after.TrackTextRevisions || protectionChanged &&
            before.EditingProtection is { IsActive: true, Mode: TextEditingMode.TrackedChanges };
        bool compressionChanged = before.PunctuationCompression != after.PunctuationCompression;
        return protectionChanged || updateTracking || compressionChanged
            ? new(protectionChanged, after.EditingProtection, updateTracking ? after.TrackTextRevisions : null,
                compressionChanged, after.PunctuationCompression)
            : null;
    }
}

internal static partial class OpenXmlFormat
{
    private const string WordSettingsMime = WordMime + "settings+xml";

    private static bool CanPatchWordEditingSettings(PackageReader package, string document, XNamespace ns, string? path, XElement? settings)
    {
        if (ns != W && ns.NamespaceName != StrictWordNamespace) return false;
        int relations = package.RelationshipTypes(document).Count(type => type == "settings");
        if (relations == 0) return path is null;
        if (relations != 1 || path is null || settings is null || settings.Name != ns + "settings" ||
            !string.Equals(package.ContentTypeOf(path), WordSettingsMime, StringComparison.OrdinalIgnoreCase))
            return false;

        var protection = settings.Descendants(ns + "documentProtection").Take(2).ToArray();
        var tracking = settings.Descendants(ns + "trackRevisions").Take(2).ToArray();
        return (protection is [] || protection is [var element] && element.Parent == settings) &&
            (tracking is [] || tracking is [var track] && track.Parent == settings && !track.HasElements &&
                string.IsNullOrWhiteSpace(track.Value) &&
                track.Attributes().All(attribute => attribute.IsNamespaceDeclaration ||
                    attribute.Name == ns + "val" && attribute.Value is "0" or "1" or "false" or "true" or "off" or "on"));
    }

    private static void PatchWordEditingSettings(PackageReader package, string document, XNamespace ns,
        Dictionary<string, XElement> parts, WordEditingSettingsSave edit)
    {
        string? path = package.Related(document, "settings");
        var source = path is null ? null : package.TryXml(path);
        if (!CanPatchWordEditingSettings(package, document, ns, path, source))
            throw new InvalidDataException("无法安全更新原生 Word 编辑限制设置。");
        var settings = source ?? new XElement(ns + "settings");
        if (edit.TrackRevisions is { } track)
        {
            var native = settings.Element(ns + "trackRevisions");
            if (track != PageFlag(native))
                ApplyWordSetting(settings, native, track ? new XElement(ns + "trackRevisions") : null, protection: false);
        }
        if (edit.ProtectionChanged)
        {
            var native = settings.Element(ns + "documentProtection");
            var replacement = WriteWordEditingProtection(edit.Protection);
            ApplyWordSetting(settings, native, replacement is null ? null : InWordNamespace(replacement, ns), protection: true);
        }
        if (edit.CompressionChanged)
            PatchWordPunctuationCompression(settings, edit.PunctuationCompression);
        if (path is not null)
            parts.Add(path, settings);
        else if (settings.HasElements)
            AddWordEditingSettingsPart(package, document, ns, parts, settings);
    }

    private static void ApplyWordSetting(XElement settings, XElement? existing, XElement? replacement, bool protection)
    {
        if (existing is not null)
        {
            if (replacement is null) existing.Remove();
            else existing.ReplaceWith(replacement);
        }
        else if (replacement is not null)
        {
            // CT_Settings places tracking after revisionView and protection after doNotTrackFormatting.
            var previous = settings.Elements().LastOrDefault(element => element.Name.Namespace == settings.Name.Namespace &&
                (PrecedesTracking(element.Name.LocalName) ||
                    protection && element.Name.LocalName is ("trackRevisions" or "doNotTrackMoves" or "doNotTrackFormatting")));
            if (previous is not null) previous.AddAfterSelf(replacement);
            else settings.AddFirst(replacement);
        }
    }

    private static bool PrecedesTracking(string name) => name is "writeProtection" or "view" or "zoom" or
        "removePersonalInformation" or "removeDateAndTime" or "doNotDisplayPageBoundaries" or "displayBackgroundShape" or
        "printPostScriptOverText" or "printFractionalCharacterWidth" or "printFormsData" or "embedTrueTypeFonts" or
        "embedSystemFonts" or "saveSubsetFonts" or "saveFormsData" or "mirrorMargins" or "alignBordersAndEdges" or
        "bordersDoNotSurroundHeader" or "bordersDoNotSurroundFooter" or "gutterAtTop" or "hideSpellingErrors" or
        "hideGrammaticalErrors" or "activeWritingStyle" or "proofState" or "formsDesign" or "attachedTemplate" or "linkStyles" or
        "stylePaneFormatFilter" or "stylePaneSortMethod" or "documentType" or "mailMerge" or "revisionView";

    private static void AddWordEditingSettingsPart(PackageReader package, string document, XNamespace ns,
        Dictionary<string, XElement> parts, XElement settings)
    {
        var types = PackageXml(package, parts, "[Content_Types].xml");
        var declared = types.Elements(Types + "Override").Select(item => (string?)item.Attribute("PartName"))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        string path = "word/settings.xml";
        for (int suffix = 1; package.ContainsPart(path) || package.ContainsPart(WorksheetRelationshipPart(path)) ||
            parts.ContainsKey(path) || declared.Contains("/" + path); suffix++)
            path = $"word/settings-{suffix.ToString(CultureInfo.InvariantCulture)}.xml";

        string relationshipsPart = WorksheetRelationshipPart(document);
        if (!parts.TryGetValue(relationshipsPart, out var relationships))
            parts.Add(relationshipsPart, relationships = package.TryXml(relationshipsPart) ?? new XElement(Relations + "Relationships"));
        var ids = relationships.Elements(Relations + "Relationship").Select(edge => (string?)edge.Attribute("Id"))
            .ToHashSet(StringComparer.Ordinal);
        string id = "rIdWorksSettings";
        for (int suffix = 1; ids.Contains(id); suffix++)
            id = "rIdWorksSettings" + suffix.ToString(CultureInfo.InvariantCulture);
        relationships.Add(new XElement(Relations + "Relationship", new XAttribute("Id", id),
            new XAttribute("Type", (ns == W ? OfficeRelationship : StrictRelationship) + "settings"), new XAttribute("Target", "/" + path)));
        types.Add(new XElement(Types + "Override", new XAttribute("PartName", "/" + path), new XAttribute("ContentType", WordSettingsMime)));
        parts.Add(path, settings);
    }
}
