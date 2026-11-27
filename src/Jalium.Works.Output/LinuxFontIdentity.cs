using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Jalium.Works.Output;

/// <summary>Resolves unambiguous static OpenType faces from Linux font directories.</summary>
internal sealed class LinuxFontIdentity(InstalledOpenTypeFontCatalog catalog, bool system, string? singleFamily = null)
{
    private const int MaximumConfigBytes = 16 * 1024, MaximumEnvironmentBytes = 128 * 1024;
    private const int MaximumDirectories = 16, MaximumFaces = 128;
    private const string ConfigFileVariable = "FONTCONFIG_FILE";
    private const string SystemConfigDirectory = "/etc/fonts";
    private static readonly string[] UnsupportedOverrides = ["FONTCONFIG_PATH", "FONTCONFIG_SYSROOT", "FREETYPE_PROPERTIES"];
    private static readonly Lazy<LinuxFontIdentity?> SystemIdentity = new(OpenSystemIdentity);

    internal bool UsesSystemDirectories { get; } = system;
    internal InstalledOpenTypeFontCatalog Catalog => catalog;

    internal bool Contains(string family) => catalog.Match(family, bold: false, italic: false) is not null;

    internal InstalledOpenTypeFont? Match(string family, bool isBold, bool italic) =>
        ExactFace(catalog.Match(family, isBold, italic));

    internal InstalledOpenTypeFont? MatchPlatformDefault(bool bold = false, bool italic = false) => UsesSystemDirectories
        ? ExactFace(catalog.Match(null, bold, italic)) : null;

    internal InstalledOpenTypeFont? MatchSingleFamilyFallback(string unavailableFamily, bool isBold) =>
        singleFamily is not null && !singleFamily.Equals(unavailableFamily, StringComparison.OrdinalIgnoreCase)
            ? Match(singleFamily, isBold, italic: false) : null;

    private static InstalledOpenTypeFont? ExactFace(InstalledOpenTypeFontMatch? match) =>
        match is { IsExactStyle: true, IsAmbiguous: false } ? match.Font : null;

    internal static bool TryCreate([NotNullWhen(true)] out LinuxFontIdentity? identity)
    {
        identity = null;
        if (!OperatingSystem.IsLinux() ||
            UnsupportedOverrides.Any(variable => Environment.GetEnvironmentVariable(variable) is not null)) return false;
        string? config = Environment.GetEnvironmentVariable(ConfigFileVariable);
        try
        {
            // The native font manager can already hold a snapshot of the process-start configuration.
            // Environment variables set later must not select a different font on the managed path.
            if (!LaunchConfigurationMatches(config)) return false;
        }
        catch (Exception error) when (InstalledOpenTypeFontCatalog.IsFontAccessError(error)) { return false; }
        if (config is not null) return TryRead(config, out identity);
        identity = SystemIdentity.Value;
        return identity is not null;
    }

    internal static bool TryRead(string config, [NotNullWhen(true)] out LinuxFontIdentity? identity)
    {
        identity = null;
        try
        {
            if (!IsAbsolute(config) || new FileInfo(config) is not { LinkTarget: null, Length: > 0 and <= MaximumConfigBytes })
                return false;
            var root = ReadConfiguration(config, DtdProcessing.Prohibit);
            if (root is null || root.Name != "fontconfig" || root.HasAttributes ||
                root.Nodes().Any(node => node is XText text && !string.IsNullOrWhiteSpace(text.Value))) return false;

            var directories = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? cache = null;
            foreach (var element in root.Elements())
            {
                if (element.HasAttributes || element.HasElements) return false;
                string value = element.Value.Trim();
                if (element.Name == "dir" && directories.Count < MaximumDirectories && IsAbsolute(value) && seen.Add(value))
                    directories.Add(value);
                else if (element.Name == "cachedir" && cache is null && IsAbsolute(value)) cache = value;
                else if (element.Name != "description") return false;
            }
            if (directories.Count == 0 || cache is null || directories.Any(directory => Inside(cache, directory)) ||
                new DirectoryInfo(cache) is not { Exists: true, LinkTarget: null }) return false;

            var faces = new List<InstalledOpenTypeFont>();
            var styles = new Dictionary<string, HashSet<(int Weight, bool Italic)>>(StringComparer.OrdinalIgnoreCase);
            long metadataBudget = 4 * 1024 * 1024;
            foreach (string directory in directories)
            {
                if (new DirectoryInfo(directory) is not { Exists: true, LinkTarget: null } fonts) return false;
                foreach (var entry in fonts.EnumerateFileSystemInfos())
                {
                    if (faces.Count == MaximumFaces || entry is not FileInfo { LinkTarget: null } file ||
                        !TryReadControlledFace(file, ref metadataBudget, out var font)) return false;
                    if (!styles.TryGetValue(font.FamilyName, out var family)) styles.Add(font.FamilyName, family = []);
                    if (!family.Add((font.Weight, font.Italic))) return false;
                    faces.Add(font);
                }
            }

            if (faces.Count == 0) return false;
            identity = new(InstalledOpenTypeFontCatalog.FromFaces(faces), system: false,
                singleFamily: styles.Count == 1 ? faces[0].FamilyName : null);
            return true;
        }
        catch (Exception error) when (error is XmlException || InstalledOpenTypeFontCatalog.IsFontAccessError(error)) { return false; }
    }

    private static bool TryReadControlledFace(FileInfo file, ref long metadataBudget,
        [NotNullWhen(true)] out InstalledOpenTypeFont? font)
    {
        font = null;
        long length = file.Length;
        if (!file.Extension.Equals(".ttf", StringComparison.OrdinalIgnoreCase) || length is < 12 or > 24 * 1024 * 1024)
            return false;
        var modified = file.LastWriteTimeUtc;
        using var source = InstalledOpenTypeFontCatalog.OpenRead(file.FullName, FileOptions.RandomAccess);
        if (!ManagedOpenTypeFace.TryReadCatalogMetadata(source, ref metadataBudget, out var metadata) || metadata.Count != 1 ||
            source.Length != length || File.GetLastWriteTimeUtc(file.FullName) != modified) return false;
        var face = metadata[0];
        if (face.CollectionIndex != 0 || !face.CanReadOutlines || face.IsVariable ||
            face.Style.Width != 5 || face.Style.Weight is not (400 or 700) || !face.Style.HasEmbeddingFlags ||
            face.Style.EmbeddingFlags is not (0 or 4 or 8) || string.IsNullOrWhiteSpace(face.FamilyName) ||
            face.FamilyName != face.LegacyFamilyName || face.Aliases.Any(name => name != face.FamilyName) ||
            !face.FamilyName.All(value => char.IsAsciiLetterOrDigit(value) || value is ' ' or '-')) return false;
        font = new(file.FullName, length, modified, face);
        return true;
    }

    private static LinuxFontIdentity? OpenSystemIdentity()
    {
        try
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string configHome = XdgHome("XDG_CONFIG_HOME", home, ".config");
            if (Path.Exists(SystemConfigDirectory + "/local.conf") ||
                IsAbsolute(home) && (Path.Exists(Path.Combine(home, ".fonts.conf")) || HasRules(Path.Combine(home, ".fonts.conf.d"))) ||
                IsAbsolute(configHome) && (Path.Exists(Path.Combine(configHome, "fontconfig", "fonts.conf")) ||
                    HasRules(Path.Combine(configHome, "fontconfig", "conf.d")))) return null;

            string config = SystemConfigDirectory + "/fonts.conf";
            if (!File.Exists(config)) return FromSystemCatalog(InstalledOpenTypeFontCatalog.Shared);
            if (new FileInfo(config).Length is < 1 or > MaximumConfigBytes) return null;
            var root = ReadConfiguration(config, DtdProcessing.Ignore);
            if (root?.Name != "fontconfig" || root.Elements("reset-dirs").Any() || !UsesDistributionIncludes(root) ||
                root.Elements("match").Any(rule => !IsGenericAlias(rule)) ||
                root.Elements("selectfont").Any(rule => !IgnoresTemporaryFiles(rule))) return null;

            var directories = new List<string>();
            string dataHome = XdgHome("XDG_DATA_HOME", home, ".local/share");
            foreach (var element in root.Elements("dir"))
            {
                if (directories.Count == MaximumDirectories || element.HasElements) return null;
                string value = element.Value.Trim();
                switch ((string?)element.Attribute("prefix"))
                {
                    case "xdg" when value == "fonts":
                        if (!IsAbsolute(dataHome)) continue;
                        value = Path.Combine(dataHome, value);
                        break;
                    case null:
                        if (value.StartsWith("~/", StringComparison.Ordinal))
                        {
                            if (!IsAbsolute(home)) continue;
                            value = Path.Combine(home, value[2..]);
                        }
                        break;
                    default:
                        return null;
                }
                if (!IsAbsolute(value)) return null;
                directories.Add(value);
            }
            return directories.Count == 0 ? null : FromSystemCatalog(InstalledOpenTypeFontCatalog.Discover(
                directories, "DejaVu Sans", "Liberation Sans", "Noto Sans"));
        }
        catch (Exception error) when (error is XmlException || InstalledOpenTypeFontCatalog.IsFontAccessError(error)) { return null; }

        static LinuxFontIdentity? FromSystemCatalog(InstalledOpenTypeFontCatalog fonts) => fonts.IsComplete ? new(fonts, system: true) : null;

        static bool HasRules(string directory) => Directory.Exists(directory) && Directory.EnumerateFiles(directory, "*.conf").Any();

        static bool IsGenericAlias(XElement rule)
        {
            if ((string?)rule.Attribute("target") != "pattern") return false;
            var elements = rule.Elements().ToArray();
            return elements.Length == 2 && elements[0].Name == "test" && elements[1].Name == "edit" &&
                elements.All(element => (string?)element.Attribute("name") == "family" && element.Elements().Count() == 1) &&
                (string?)elements[0].Element("string") is "mono" or "sans serif" or "sans" or "system ui" &&
                (string?)elements[1].Element("string") is "monospace" or "sans-serif" or "system-ui";
        }

        static bool IgnoresTemporaryFiles(XElement rule) => rule.Elements().Count() == 1 &&
            rule.Element("rejectfont") is { } reject && reject.Elements().Count() == 1 &&
            (string?)reject.Element("glob") is "*.dpkg-new" or "*.dpkg-tmp";
    }

    private static bool UsesDistributionIncludes(XElement root)
    {
        const string includeDirectory = SystemConfigDirectory + "/conf.d";
        foreach (var element in root.Elements("include"))
            if (element.HasElements || element.Value.Trim() is not ("conf.d" or includeDirectory) || element.Attribute("prefix") is not null)
                return false;

        if (!Directory.Exists(includeDirectory)) return true;
        // Distribution profiles may load package rules. Locally authored configuration can
        // change family selection and is handled by the renderer that reads those rules.
        int files = 0;
        foreach (var file in new DirectoryInfo(includeDirectory).EnumerateFiles("*.conf"))
        {
            if (++files > 256 || file.ResolveLinkTarget(returnFinalTarget: true) is not FileInfo target ||
                !(Inside(target.FullName, SystemConfigDirectory + "/conf.avail") ||
                    Inside(target.FullName, "/usr/share/fontconfig/conf.avail"))) return false;
        }
        return true;
    }

    private static string XdgHome(string variable, string home, string userDirectory) =>
        Environment.GetEnvironmentVariable(variable) is { } configured && IsAbsolute(configured) ? configured :
            IsAbsolute(home) ? Path.Combine(home, userDirectory) : string.Empty;

    private static XElement? ReadConfiguration(string config, DtdProcessing dtd)
    {
        using var stream = InstalledOpenTypeFontCatalog.OpenRead(config, FileOptions.SequentialScan);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = dtd, XmlResolver = null, MaxCharactersInDocument = MaximumConfigBytes
        });
        return XDocument.Load(reader).Root;
    }

    private static bool Inside(string path, string directory) => path == directory || path.StartsWith(directory + '/', StringComparison.Ordinal);

    private static bool IsAbsolute(string path) => path.Length is > 1 and <= 4096 && path.StartsWith('/') &&
        path == Path.GetFullPath(path) && !path.EndsWith('/');

    private static bool LaunchConfigurationMatches(string? config)
    {
        using var input = File.OpenRead("/proc/self/environ");
        byte[] bytes = new byte[MaximumEnvironmentBytes + 1];
        int used = input.ReadAtLeast(bytes, bytes.Length, false);
        if (used == bytes.Length) return false;
        byte[]? expected = config is null ? null : Encoding.UTF8.GetBytes(ConfigFileVariable + "=" + config);
        byte[][] unsupported = UnsupportedOverrides.Select(variable => Encoding.ASCII.GetBytes(variable + "=")).ToArray();
        ReadOnlySpan<byte> environment = bytes.AsSpan(0, used);
        bool found = false;
        foreach (var range in environment.Split((byte)0))
        {
            var value = environment[range];
            foreach (var prefix in unsupported)
                if (value.StartsWith(prefix)) return false;
            if (!value.StartsWith("FONTCONFIG_FILE="u8)) continue;
            if (found || expected is null || !value.SequenceEqual(expected)) return false;
            found = true;
        }
        return found == (expected is not null);
    }
}
