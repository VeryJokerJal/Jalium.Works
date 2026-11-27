using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Jalium.Works.Output;

namespace Jalium.Works.Tests;

public sealed class InstalledOpenTypeFontCatalogTests : IDisposable
{
    private const string Family = "Jalium Fixture Sans";
    private const string Legacy = "Jalium Fixture Legacy";
    private const string Localized = "字形示例";
    private readonly string _directory = Directory.CreateTempSubdirectory("jalium-font-catalog-").FullName;

    [Fact]
    public void MatchesExactFamilyAliasesAndRequestedStyle()
    {
        Write("regular.ttf", MakeFace());
        Write("narrow.ttf", MakeFace(width: 3));
        Write("bold-italic.ttf", MakeFace(weight: 700, italic: true));
        var catalog = InstalledOpenTypeFontCatalog.Discover([_directory], "Another Family", Family);
        Assert.True(catalog.IsComplete);
        Assert.Null(catalog.Match("Jalium Fixture", bold: false, italic: false));
        var defaultFace = Assert.IsType<InstalledOpenTypeFontMatch>(catalog.Match(null, bold: false, italic: false));
        Assert.False(defaultFace.IsExactFamily);
        Assert.True(defaultFace.IsExactStyle);
        foreach (string family in new[] { Family.ToUpperInvariant(), Legacy, Localized })
        {
            var match = Assert.IsType<InstalledOpenTypeFontMatch>(catalog.Match(family, bold: true, italic: true));
            Assert.True(match.IsExactFamily);
            Assert.True(match.IsExactStyle);
            Assert.False(match.IsAmbiguous);
            Assert.Equal(Family, match.Font.FamilyName);
            Assert.Equal(Legacy, match.Font.LegacyFamilyName);
            Assert.Equal(700, match.Font.Weight);
            Assert.True(match.Font.Italic);
        }
        Assert.Equal(3, catalog.Match(Family, bold: false, italic: false, width: 3)!.Font.Width);
        Assert.False(catalog.Match(Family, bold: false, italic: true)!.IsExactStyle);
    }

    [Fact]
    public void TiedFilesAreAmbiguousAndTheSelectedBytesAreFingerprinted()
    {
        byte[] first = MakeFace(postScript: "JaliumFixture-A");
        string path = Write("a.ttf", first);
        Write("z.ttf", MakeFace(postScript: "JaliumFixture-Z"));
        var catalog = InstalledOpenTypeFontCatalog.Discover([_directory]);
        var match = Assert.IsType<InstalledOpenTypeFontMatch>(catalog.Match(Family, bold: false, italic: false));
        Assert.True(match.IsAmbiguous);
        Assert.Equal("JaliumFixture-A", match.Font.PostScriptName);
        Assert.True(match.Font.TryOpen(out var face, out var fingerprint));
        Assert.Equal((ushort)1, face!.FindGlyph('A'));
        Assert.Equal(new FixedPageFontFingerprint(Convert.ToHexString(SHA256.HashData(first)), 0,
            FixedPageFontFingerprintKind.FontFile), fingerprint);

        using (var updated = File.Open(path, FileMode.Append))
            updated.WriteByte(0);
        Assert.False(match.Font.TryOpen(out _));
    }

    [Fact]
    public void KeepsCollectionIndexAndSurfacesUnsupportedNativeFaceTraits()
    {
        byte[] collection = MakeCollection();
        Write("fixtures.ttc", collection);
        var catalog = InstalledOpenTypeFontCatalog.Discover([_directory]);
        Assert.True(catalog.IsComplete);
        var normal = catalog.Match(Family, bold: false, italic: false)!.Font;
        var bold = catalog.Match(Family, bold: true, italic: false)!.Font;
        Assert.True(normal.CanReadOutlines);
        Assert.True(normal.HasEmbeddingFlags);
        Assert.Equal(0, normal.EmbeddingFlags);
        Assert.Equal(0, normal.CollectionIndex);
        Assert.Equal(1, bold.CollectionIndex);
        Assert.True(bold.IsVariable);
        Assert.Equal(0x0102, bold.EmbeddingFlags);
        Assert.True(bold.TryOpen(out var face, out var fingerprint));
        Assert.True(face!.IsVariable);
        Assert.Equal(1, fingerprint!.CollectionIndex);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(collection)), fingerprint.Sha256);
    }

    [Fact]
    public void MalformedSfntMarksCoverageIncompleteAndDoesNotRemoveKnownMatches()
    {
        Write("legitimate.ttf", MakeFace());
        Write("unsupported.woff2", [0, 1, 2, 3]);
        Assert.True(InstalledOpenTypeFontCatalog.Discover([_directory, Path.Combine(_directory, "absent")]).IsComplete);
        Write("malformed.otf", new byte[64]);
        var catalog = InstalledOpenTypeFontCatalog.Discover([_directory]);
        Assert.False(catalog.IsComplete);
        Assert.NotNull(catalog.Match(Family, bold: false, italic: false));
    }

    [Fact]
    public void LinuxDirectoryAndFileLinksDoNotDuplicateFacesOrRecurse()
    {
        if (!OperatingSystem.IsLinux()) return;
        string real = Directory.CreateDirectory(Path.Combine(_directory, "fonts")).FullName;
        string path = Write(Path.Combine(real, "regular.ttf"), MakeFace());
        Directory.CreateSymbolicLink(Path.Combine(real, "cycle"), _directory);
        Directory.CreateSymbolicLink(Path.Combine(_directory, "mirror"), real);
        File.CreateSymbolicLink(Path.Combine(_directory, "alias.ttf"), path);

        var catalog = InstalledOpenTypeFontCatalog.Discover([_directory, real]);
        Assert.True(catalog.IsComplete);
        Assert.False(catalog.Match(Family, bold: false, italic: false)!.IsAmbiguous);
    }

    [Fact]
    public void LinuxRuleFreeProfileMatchesItsExactInstalledFamilyAndWeight()
    {
        if (!OperatingSystem.IsLinux()) return;
        string fonts = Directory.CreateDirectory(Path.Combine(_directory, "fonts")).FullName;
        string regular = Write(Path.Combine(fonts, "regular.ttf"), MakeFace(withAliases: false));
        string bold = Write(Path.Combine(fonts, "bold.ttf"), MakeFace(weight: 700, withAliases: false));
        string config = WriteLinuxConfig(fonts);

        Assert.True(LinuxFontIdentity.TryRead(config, out var identity));
        Assert.Equal(regular, identity.Match(Family, isBold: false, italic: false)!.SourcePath);
        Assert.Equal(bold, identity.Match(Family, isBold: true, italic: false)!.SourcePath);
        Assert.Null(identity.Match(Family, isBold: false, italic: true));
        Assert.Null(identity.Match("sans-serif", isBold: false, italic: false));

        File.Delete(bold);
        Assert.True(LinuxFontIdentity.TryRead(config, out identity));
        Assert.Null(identity.Match(Family, isBold: true, italic: false));
    }

    [Fact]
    public void LinuxRuleFreeProfileResolvesDifferentFamiliesFromEachDirectory()
    {
        if (!OperatingSystem.IsLinux()) return;
        const string secondFamily = "Jalium Fixture Serif";
        string first = Directory.CreateDirectory(Path.Combine(_directory, "sans")).FullName;
        string second = Directory.CreateDirectory(Path.Combine(_directory, "serif")).FullName;
        string regular = Write(Path.Combine(first, "regular.ttf"), MakeFace(withAliases: false));
        string bold = Write(Path.Combine(second, "bold.ttf"), MakeFace(weight: 700, withAliases: false));
        string italic = Write(Path.Combine(second, "italic.ttf"), MakeFace(italic: true, withAliases: false, familyName: secondFamily));
        string config = WriteLinuxConfig(first, new XElement("dir", second));

        Assert.True(LinuxFontIdentity.TryRead(config, out var identity));
        Assert.Equal(regular, identity.Match(Family, isBold: false, italic: false)!.SourcePath);
        Assert.Equal(bold, identity.Match(Family, isBold: true, italic: false)!.SourcePath);
        Assert.Equal(italic, identity.Match(secondFamily, isBold: false, italic: true)!.SourcePath);
        Assert.Null(identity.Match(secondFamily, isBold: true, italic: true));
        Assert.Null(identity.MatchSingleFamilyFallback("Unavailable", isBold: false));
    }

    [Fact]
    public void LinuxProfileDeclinesAliasesAlternateFilesAndConfigurationRules()
    {
        if (!OperatingSystem.IsLinux()) return;
        string fonts = Directory.CreateDirectory(Path.Combine(_directory, "fonts")).FullName;
        string path = Write(Path.Combine(fonts, "regular.ttf"), MakeFace());
        string config = WriteLinuxConfig(fonts);
        Assert.False(LinuxFontIdentity.TryRead(config, out _));

        File.WriteAllBytes(path, MakeFace(withAliases: false));
        string duplicate = Write(Path.Combine(fonts, "duplicate.ttf"), MakeFace(withAliases: false));
        Assert.False(LinuxFontIdentity.TryRead(config, out _));
        File.Delete(duplicate);

        string unknown = Write(Path.Combine(fonts, "other.woff2"), [0, 1, 2, 3]);
        Assert.False(LinuxFontIdentity.TryRead(config, out _));
        File.Delete(unknown);

        foreach (var rule in new[] { new XElement("include", "local.conf"), new XElement("match"), new XElement("selectfont") })
            Assert.False(LinuxFontIdentity.TryRead(WriteLinuxConfig(fonts, rule), out _));
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string WriteLinuxConfig(string fonts, XElement? extra = null)
    {
        string cache = Directory.CreateDirectory(Path.Combine(_directory, "cache")).FullName;
        string config = Path.Combine(_directory, "fonts.conf");
        new XElement("fontconfig", new XElement("dir", fonts), new XElement("cachedir", cache), extra).Save(config);
        return config;
    }

    private string Write(string name, byte[] bytes)
    {
        string path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static byte[] MakeCollection()
    {
        const int firstOffset = 20;
        byte[] first = MakeFace(fileOffset: firstOffset);
        int secondOffset = firstOffset + first.Length;
        byte[] second = MakeFace(weight: 700, flags: 0x0102, variable: true, fileOffset: secondOffset);
        var collection = new byte[secondOffset + second.Length];
        "ttcf"u8.CopyTo(collection);
        Set32(collection, 4, 0x10000);
        Set32(collection, 8, 2);
        Set32(collection, 12, firstOffset);
        Set32(collection, 16, secondOffset);
        first.CopyTo(collection, firstOffset);
        second.CopyTo(collection, secondOffset);
        return collection;
    }

    private static byte[] MakeFace(int weight = 400, bool italic = false, int width = 5, int flags = 0,
        bool variable = false, int fileOffset = 0, string postScript = "JaliumFixture", bool withAliases = true, string familyName = Family)
    {
        var head = new byte[54];
        Set32(head, 12, 0x5F0F3CF5);
        Set16(head, 18, 1000);
        var hhea = new byte[36];
        Set16(hhea, 34, 1);
        var os2 = new byte[64];
        Set16(os2, 4, weight);
        Set16(os2, 6, width);
        Set16(os2, 8, flags);
        Set16(os2, 62, italic ? 1 : 0);
        var cmap = new byte[24];
        Set16(cmap, 2, 1);
        Set16(cmap, 4, 3);
        Set16(cmap, 6, 1);
        Set32(cmap, 8, 12);
        Set16(cmap, 12, 6);
        Set16(cmap, 14, 12);
        Set16(cmap, 18, 'A');
        Set16(cmap, 20, 1);
        Set16(cmap, 22, 1);
        var names = withAliases
            ? MakeNames((1, 0x0409, Legacy), (1, 0x0804, Localized), (16, 0x0409, familyName), (6, 0x0409, postScript))
            : MakeNames((1, 0x0409, familyName), (6, 0x0409, postScript));
        var tables = new List<(string Tag, byte[] Data)>
        {
            ("head", head), ("hhea", hhea), ("hmtx", new byte[6]), ("maxp", [0, 0, 0, 0, 0, 2]), ("cmap", cmap),
            ("OS/2", os2), ("name", names), ("loca", new byte[6]), ("glyf", [])
        };
        if (variable) tables.Add(("fvar", new byte[16]));
        int dataOffset = 12 + tables.Count * 16;
        var source = new byte[dataOffset + tables.Sum(table => (table.Data.Length + 3) & ~3)];
        Set32(source, 0, 0x10000);
        Set16(source, 4, tables.Count);
        int record = 12;
        foreach (var table in tables)
        {
            Encoding.ASCII.GetBytes(table.Tag, source.AsSpan(record, 4));
            Set32(source, record + 8, dataOffset + fileOffset);
            Set32(source, record + 12, table.Data.Length);
            table.Data.CopyTo(source, dataOffset);
            dataOffset += (table.Data.Length + 3) & ~3;
            record += 16;
        }
        return source;
    }

    private static byte[] MakeNames(params (int Id, int Language, string Text)[] entries)
    {
        int storage = 6 + entries.Length * 12;
        var data = new byte[storage + entries.Sum(entry => Encoding.BigEndianUnicode.GetByteCount(entry.Text))];
        Set16(data, 2, entries.Length);
        Set16(data, 4, storage);
        int record = 6, offset = 0;
        foreach (var entry in entries)
        {
            int length = Encoding.BigEndianUnicode.GetBytes(entry.Text, data.AsSpan(storage + offset));
            Set16(data, record, 3);
            Set16(data, record + 2, 1);
            Set16(data, record + 4, entry.Language);
            Set16(data, record + 6, entry.Id);
            Set16(data, record + 8, length);
            Set16(data, record + 10, offset);
            offset += length;
            record += 12;
        }
        return data;
    }

    private static void Set16(Span<byte> bytes, int offset, int value) =>
        BinaryPrimitives.WriteUInt16BigEndian(bytes[offset..], (ushort)value);

    private static void Set32(Span<byte> bytes, int offset, int value) =>
        BinaryPrimitives.WriteUInt32BigEndian(bytes[offset..], (uint)value);
}
