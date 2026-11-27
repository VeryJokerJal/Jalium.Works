using System.Text;

namespace Jalium.Works.Output;

internal sealed partial class NativePdfStructure
{
    private readonly record struct ExcerptExtension(int Source, NativePdfValueRange Value, string? Url, string? Revision);

    private bool TryCollectExcerptExtensions(int sourceIndex, Dictionary<string, NativePdfValueRange> catalog,
        Dictionary<string, SortedDictionary<(int Version, int Level), ExcerptExtension>> output,
        HashSet<string>? conflictingPdf17Prefixes)
    {
        if (!catalog.TryGetValue("Extensions", out var value)) return true;
        if (!IsSelfContainedExcerptValue(value)) return false;
        var declarations = ReadDictionary(value);
        if (declarations.Remove("Type", out var type) && ReadName(type) != "Extensions") return false;
        if (declarations.Count == 0) return false;
        int fileVersion = ReadEffectiveCompositionVersion(catalog);
        foreach (var (prefix, declaration) in declarations)
        {
            if (prefix.Length == 0) return false;
            if (!output.TryGetValue(prefix, out var merged)) output.Add(prefix, merged = new());
            var cursor = CursorFor(declaration);
            if (cursor.AtDictionary)
            {
                if (!TryAdd(prefix, declaration, merged, declared: null)) return false;
                continue;
            }
            if (fileVersion < 20) return false;
            cursor.OpenArray();
            var declared = new HashSet<(int Version, int Level)>();
            while (!cursor.TryCloseArray())
                if (!TryAdd(prefix, TakeExcerptValue(ref cursor), merged, declared)) return false;
            if (declared.Count == 0 || !cursor.AtEnd) return false;
        }
        return true;

        bool TryAdd(string prefix, NativePdfValueRange declaration, SortedDictionary<(int Version, int Level), ExcerptExtension> merged,
            HashSet<(int Version, int Level)>? declared)
        {
            var fields = ReadDictionary(declaration);
            var identity = ReadDeveloperExtension(fields, fileVersion);
            if (declared is not null && !declared.Add(identity)) return false;
            string? url = fields.TryGetValue("URL", out var address) ? ReadExtensionString(address) : null;
            string? revision = fields.TryGetValue("ExtensionRevision", out var version) ? ReadExtensionString(version) : null;
            if (merged.TryGetValue(identity, out var previous))
            {
                if (previous.Url == url && previous.Revision == revision) return true;
                if (conflictingPdf17Prefixes is null) return false;
                conflictingPdf17Prefixes.Add(prefix);
            }
            else merged.Add(identity, new(sourceIndex, declaration, url, revision));
            return true;
        }
    }

    private (int Version, int Level) ReadDeveloperExtension(Dictionary<string, NativePdfValueRange> fields, int fileVersion)
    {
        if (fields.Keys.Any(key => key is not ("Type" or "BaseVersion" or "ExtensionLevel" or "ExtensionRevision" or "URL")) ||
            fields.TryGetValue("Type", out var type) && ReadName(type) != "DeveloperExtensions") throw Invalid();
        int version = ReadCompositionVersionName(Required(fields, "BaseVersion"));
        int level = ReadInteger(Required(fields, "ExtensionLevel"));
        if (version > fileVersion || level <= 0 || version == 20 && !fields.ContainsKey("URL")) throw Invalid();
        return (version, level);
    }

    private string ReadExtensionString(NativePdfValueRange value)
    {
        VerifyExcerptString(value, allowIndirect: false);
        var token = _input.Span[value.Start..value.End];
        var decoded = new byte[token.Length];
        int count = NativePdfStringBytes.Decode(token, decoded);
        return Encoding.Latin1.GetString(decoded.AsSpan(0, count));
    }
}
