using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace Jalium.Works.Output;

internal sealed record InstalledOpenTypeFontMatch(InstalledOpenTypeFont Font, bool IsExactFamily, bool IsExactStyle, bool IsAmbiguous);

/// <summary>A process snapshot of exact installed OpenType family names on Windows and Linux.</summary>
internal sealed class InstalledOpenTypeFontCatalog
{
    private static readonly Lazy<InstalledOpenTypeFontCatalog> SystemCatalog = new(DiscoverPlatform);
    private readonly Dictionary<string, List<InstalledOpenTypeFont>> _families;
    private readonly Dictionary<string, List<InstalledOpenTypeFont>> _windowsFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly string[] _defaultFamilies;

    private InstalledOpenTypeFontCatalog(Dictionary<string, List<InstalledOpenTypeFont>> families, string[] defaultFamilies, bool isComplete)
    {
        _families = families;
        _defaultFamilies = defaultFamilies;
        IsComplete = isComplete;
        if (OperatingSystem.IsWindows())
            foreach (var face in families.Values.SelectMany(faces => faces).Distinct())
            {
                if (!_windowsFiles.TryGetValue(face.SourcePath, out var file)) _windowsFiles.Add(face.SourcePath, file = []);
                file.Add(face);
            }
    }

    internal static InstalledOpenTypeFontCatalog Shared => SystemCatalog.Value;

    // An inaccessible sfnt, skipped directory link, or scan limit can hide another match.
    internal bool IsComplete { get; }

    internal InstalledOpenTypeFont? FindWindowsFace(string path, uint index) => _windowsFiles.TryGetValue(path, out var entries)
        ? entries.FirstOrDefault(face => face.CollectionIndex == index) : null;

    internal InstalledOpenTypeFontMatch? Match(string? family, bool bold, bool italic, int width = 5)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(width, 9);
        int weight = bold ? 700 : 400;
        if (!string.IsNullOrWhiteSpace(family))
            return MatchFamily(family.Trim(), weight, italic, width, isExactFamily: true);

        foreach (string defaultFamily in _defaultFamilies)
            if (MatchFamily(defaultFamily, weight, italic, width, isExactFamily: false) is { } match) return match;
        return null;
    }

    private InstalledOpenTypeFontMatch? MatchFamily(string family, int weight, bool italic, int width, bool isExactFamily)
    {
        if (!_families.TryGetValue(family, out var fonts)) return null;
        InstalledOpenTypeFont best = fonts[0];
        var bestRank = Rank(best);
        bool isAmbiguous = false;
        for (int index = 1; index < fonts.Count; index++)
        {
            var font = fonts[index];
            var rank = Rank(font);
            int comparison = rank.CompareTo(bestRank);
            if (comparison < 0)
            {
                best = font;
                bestRank = rank;
                isAmbiguous = false;
            }
            else if (comparison == 0)
                isAmbiguous = true;
        }
        return new(best, isExactFamily, bestRank == (0, 0, 0), isAmbiguous);

        // Compare slant, width and weight in order. Equally ranked faces are still reported as ambiguous.
        (int Slant, int Width, int Weight) Rank(InstalledOpenTypeFont font) =>
            (font.Italic == italic ? 0 : 1, Math.Abs(font.Width - width), Math.Abs(font.Weight - weight));
    }

    internal static InstalledOpenTypeFontCatalog Discover(IEnumerable<string> fontDirectories, params string[] defaultFamilies)
    {
        var inventory = new Inventory();
        foreach (string directory in fontDirectories) inventory.AddDirectory(directory);
        return inventory.CreateCatalog([.. defaultFamilies]);
    }

    internal static InstalledOpenTypeFontCatalog FromFaces(IEnumerable<InstalledOpenTypeFont> faces)
    {
        var families = new Dictionary<string, List<InstalledOpenTypeFont>>(StringComparer.OrdinalIgnoreCase);
        foreach (var face in faces) AddFace(families, face);
        return new(families, [], isComplete: true);
    }

    private static void AddFace(Dictionary<string, List<InstalledOpenTypeFont>> families, InstalledOpenTypeFont font)
    {
        foreach (string alias in font.Aliases)
        {
            if (!families.TryGetValue(alias, out var fonts)) families.Add(alias, fonts = []);
            fonts.Add(font);
        }
    }

    private static InstalledOpenTypeFontCatalog DiscoverPlatform()
    {
        if (OperatingSystem.IsWindows()) return DiscoverWindows();
        if (OperatingSystem.IsLinux()) return DiscoverLinux();
        if (OperatingSystem.IsMacOS())
        {
            string user = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Fonts");
            return Discover([user, "/Library/Fonts", "/System/Library/Fonts", "/System/Library/Fonts/Supplemental"],
                "Helvetica", "Arial", "Menlo");
        }
        return new(new(StringComparer.OrdinalIgnoreCase), [], isComplete: false);
    }

    [SupportedOSPlatform("windows")]
    private static InstalledOpenTypeFontCatalog DiscoverWindows()
    {
        string machine = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string user = string.IsNullOrEmpty(localAppData) ? "" : Path.Combine(localAppData, "Microsoft", "Windows", "Fonts");
        var inventory = new Inventory();
        inventory.AddRegistryFonts(Registry.CurrentUser, user);
        inventory.AddDirectory(user);
        inventory.AddRegistryFonts(Registry.LocalMachine, machine);
        inventory.AddDirectory(machine);
        // Stable defaults for unspecified families. This intentionally does not interpret Windows font substitution rules.
        return inventory.CreateCatalog(["Segoe UI", "Arial", "Tahoma"]);
    }

    private static InstalledOpenTypeFontCatalog DiscoverLinux()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string? dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        string? dataDirectories = Environment.GetEnvironmentVariable("XDG_DATA_DIRS");
        if (string.IsNullOrEmpty(dataHome) || !Path.IsPathFullyQualified(dataHome))
            dataHome = Path.IsPathFullyQualified(home) ? Path.Combine(home, ".local", "share") : null;
        var roots = new List<string>();
        if (dataHome is not null) roots.Add(Path.Combine(dataHome, "fonts"));
        if (Path.IsPathFullyQualified(home)) roots.Add(Path.Combine(home, ".fonts"));
        if (!string.IsNullOrEmpty(dataDirectories))
            foreach (string data in dataDirectories.Split(':'))
                if (Path.IsPathFullyQualified(data)) roots.Add(Path.Combine(data, "fonts"));
        roots.Add("/usr/local/share/fonts");
        roots.Add("/usr/share/fonts");
        // Stable sans-serif defaults for unspecified families. Fontconfig rules and glyph-level fallback are separate.
        return Discover(roots, "DejaVu Sans", "Liberation Sans", "Noto Sans");
    }

    private sealed class Inventory
    {
        private const int MaxFiles = 4_096, MaxFaces = 8_192, MaxEntries = 65_536, MaxDirectories = 1_024, MaxDepth = 16;
        private const long MetadataBytes = 64 * 1024 * 1024;
        private readonly Dictionary<string, int> _files = new(PathComparer);
        private readonly HashSet<string> _directories = new(PathComparer);
        private bool _isComplete = true;
        private int _entries, _priority;

        private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        internal void AddDirectory(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try { ScanDirectory(new DirectoryInfo(path), 0, _priority++); }
            catch (Exception error) when (IsFontAccessError(error)) { _isComplete = false; }
        }

        private void ScanDirectory(DirectoryInfo directory, int depth, int priority)
        {
            if (directory.LinkTarget is not null)
            {
                if (OperatingSystem.IsWindows() || directory.ResolveLinkTarget(returnFinalTarget: true) is not DirectoryInfo target)
                {
                    _isComplete = false;
                    return;
                }
                directory = target;
            }
            if (_directories.Contains(directory.FullName)) return;
            if (depth >= MaxDepth || _directories.Count == MaxDirectories)
            {
                _isComplete = false;
                return;
            }
            _directories.Add(directory.FullName);
            try
            {
                foreach (var entry in directory.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
                {
                    if (!TakeEntry()) break;
                    try
                    {
                        if (entry is DirectoryInfo child) ScanDirectory(child, depth + 1, priority);
                        else if (entry is FileInfo file) AddFile(file, priority);
                    }
                    catch (Exception error) when (IsFontAccessError(error)) { _isComplete = false; }
                }
            }
            catch (DirectoryNotFoundException) when (depth == 0) { }
            catch (Exception error) when (IsFontAccessError(error)) { _isComplete = false; }
        }

        [SupportedOSPlatform("windows")]
        internal void AddRegistryFonts(RegistryKey hive, string directory)
        {
            int priority = _priority++;
            try
            {
                using var key = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts");
                if (key is null) return;
                if (key.ValueCount > MaxEntries - _entries)
                {
                    _isComplete = false;
                    return;
                }
                foreach (string name in key.GetValueNames())
                {
                    if (!TakeEntry()) break;
                    if (key.GetValue(name) is not string value || !IsFontExtension(Path.GetExtension(value))) continue;
                    string path = Path.IsPathFullyQualified(value) ? value :
                        !string.IsNullOrEmpty(directory) && value == Path.GetFileName(value) ? Path.Combine(directory, value) : "";
                    string? root = Path.GetPathRoot(path);
                    if (root is not { Length: 3 } || root[1] != ':' || new DriveInfo(root).DriveType != DriveType.Fixed)
                    {
                        _isComplete = false;
                        continue;
                    }
                    try
                    {
                        // Reading Length distinguishes an uninstalled registry entry from an inaccessible file.
                        var file = new FileInfo(path);
                        _ = file.Length;
                        AddFile(file, priority);
                    }
                    catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
                    catch (Exception error) when (IsFontAccessError(error)) { _isComplete = false; }
                }
            }
            catch (Exception error) when (IsFontAccessError(error)) { _isComplete = false; }
        }

        private void AddFile(FileInfo file, int priority)
        {
            if (!IsFontExtension(file.Extension)) return;
            string path = file.FullName;
            if (file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                // Windows links may resolve to a network drive. Linux packaged fonts often link to a shared local file.
                if (OperatingSystem.IsWindows() || file.ResolveLinkTarget(returnFinalTarget: true) is not FileInfo target)
                {
                    _isComplete = false;
                    return;
                }
                path = target.FullName;
            }
            if (_files.ContainsKey(path)) return;
            if (_files.Count == MaxFiles)
            {
                _isComplete = false;
                return;
            }
            _files.Add(path, priority);
        }

        private bool TakeEntry()
        {
            if (_entries < MaxEntries)
            {
                _entries++;
                return true;
            }
            _isComplete = false;
            return false;
        }

        internal InstalledOpenTypeFontCatalog CreateCatalog(string[] defaultFamilies)
        {
            var families = new Dictionary<string, List<InstalledOpenTypeFont>>(StringComparer.OrdinalIgnoreCase);
            long budget = MetadataBytes;
            int faceCount = 0;
            foreach (var item in _files.OrderBy(entry => entry.Value).ThenBy(entry => entry.Key, StringComparer.Ordinal))
            {
                if (faceCount == MaxFaces || budget <= 0)
                    return new(families, defaultFamilies, isComplete: false);
                try
                {
                    var info = new FileInfo(item.Key);
                    long length = info.Length;
                    var modified = info.LastWriteTimeUtc;
                    if (length is < 12 or > ManagedOpenTypeFace.MaxSourceBytes)
                    {
                        _isComplete = false;
                        continue;
                    }
                    using var stream = OpenRead(item.Key, FileOptions.RandomAccess);
                    if (!ManagedOpenTypeFace.TryReadCatalogMetadata(stream, ref budget, out var metadata))
                        _isComplete = false;
                    if (stream.Length != length || File.GetLastWriteTimeUtc(item.Key) != modified)
                    {
                        _isComplete = false;
                        continue;
                    }
                    foreach (var face in metadata)
                    {
                        if (faceCount++ == MaxFaces) return new(families, defaultFamilies, isComplete: false);
                        if (face.Aliases.Length >= ManagedOpenTypeFace.MaxCatalogAliases) _isComplete = false;
                        AddFace(families, new(item.Key, length, modified, face));
                    }
                }
                catch (Exception error) when (IsFontAccessError(error)) { _isComplete = false; }
            }
            return new(families, defaultFamilies, _isComplete);
        }

        private static bool IsFontExtension(string extension) =>
            extension.Equals(".ttf", StringComparison.OrdinalIgnoreCase) || extension.Equals(".ttc", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".otf", StringComparison.OrdinalIgnoreCase) || extension.Equals(".otc", StringComparison.OrdinalIgnoreCase);
    }

    internal static FileStream OpenRead(string path, FileOptions options) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, bufferSize: 1, options);

    internal static bool IsFontAccessError(Exception error) =>
        error is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException;
}

internal sealed class InstalledOpenTypeFont(string path, long length, DateTime modified, OpenTypeFontMetadata metadata)
{
    internal string SourcePath => path;
    internal long SourceLength => length;
    internal int CollectionIndex => metadata.CollectionIndex;
    internal string FamilyName => metadata.FamilyName;
    internal string LegacyFamilyName => metadata.LegacyFamilyName;
    internal IReadOnlyList<string> Aliases => metadata.Aliases;
    internal string? PostScriptName => metadata.PostScriptName;
    internal int Weight => metadata.Style.Weight;
    internal int Width => metadata.Style.Width;
    internal bool Italic => metadata.Style.Italic;
    internal bool HasEmbeddingFlags => metadata.Style.HasEmbeddingFlags;
    internal ushort EmbeddingFlags => metadata.Style.EmbeddingFlags;
    internal bool IsVariable => metadata.IsVariable;
    internal bool CanReadOutlines => metadata.CanReadOutlines;
    internal bool HasScalableOutlines => metadata.CanReadOutlines || metadata.CanReadCffOutlines;

    internal bool MatchesWindowsFace(ReadOnlySpan<char> filePath, uint index) =>
        index == CollectionIndex && filePath.Equals(path, StringComparison.OrdinalIgnoreCase);

    internal bool TryOpen([NotNullWhen(true)] out ManagedOpenTypeFace? face) => TryReadFace(out face, out _);

    internal bool TryOpen([NotNullWhen(true)] out ManagedOpenTypeFace? face, [NotNullWhen(true)] out FixedPageFontFingerprint? fingerprint)
    {
        fingerprint = null;
        if (!TryReadFace(out face, out var bytes)) return false;
        fingerprint = new(Convert.ToHexString(SHA256.HashData(bytes)), CollectionIndex, FixedPageFontFingerprintKind.FontFile);
        return true;
    }

    private bool TryReadFace([NotNullWhen(true)] out ManagedOpenTypeFace? face, [NotNullWhen(true)] out byte[]? bytes)
    {
        face = null;
        bytes = null;
        try
        {
            var info = new FileInfo(path);
            if (info.Length != length || info.LastWriteTimeUtc != modified) return false;
            using var stream = InstalledOpenTypeFontCatalog.OpenRead(path, FileOptions.SequentialScan);
            if (stream.Length != length) return false;
            var data = new byte[(int)length];
            stream.ReadExactly(data);
            if (stream.Length != length || File.GetLastWriteTimeUtc(path) != modified ||
                !ManagedOpenTypeFace.TryOpen(data, CollectionIndex, out var parsed) || !MatchesMetadata(parsed)) return false;
            bytes = data;
            face = parsed;
            return true;
        }
        catch (Exception error) when (InstalledOpenTypeFontCatalog.IsFontAccessError(error)) { return false; }
    }

    private bool MatchesMetadata(ManagedOpenTypeFace face) => face.FamilyName == FamilyName && face.LegacyFamilyName == LegacyFamilyName &&
        face.PostScriptName == PostScriptName && face.Weight == Weight && face.Width == Width && face.Italic == Italic &&
        face.HasEmbeddingFlags == HasEmbeddingFlags && face.EmbeddingFlags == EmbeddingFlags &&
        face.IsVariable == IsVariable && face.CanReadOutlines == CanReadOutlines &&
        face.CanReadCffOutlines == metadata.CanReadCffOutlines;
}
