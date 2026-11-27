using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using SkiaSharp;
using PdfFile = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class FixedPageFontTests
{
    private const string MissingFamily = "Jalium Fixture Absent Face 7C344E";
    private static readonly FixedPageSettings Settings = new(new DateTimeOffset(2026, 11, 26, 8, 0, 0, TimeSpan.Zero), "en-US", "UTC");

    [Fact]
    public async Task MissingFamiliesAndScalarsReportTheFacesUsedForLayout()
    {
        int firstMissing = 0x3FFF0, secondMissing = 0x10FFFF;
        string value = "Visible fallback " + char.ConvertFromUtf32(secondMissing) + char.ConvertFromUtf32(firstMissing) +
            char.ConvertFromUtf32(secondMissing);
        var snapshot = Snapshot(new TextRun(value, new(MissingFamily, 16)));
        var first = await DocumentOutput.RenderPdfWithEnvironmentAsync(snapshot, "Actual glyph sources", Settings);
        var repeated = await DocumentOutput.RenderPdfWithEnvironmentAsync(snapshot, "Second export", Settings);
        var environment = Assert.IsType<FixedPageEnvironment>(first.Environment);
        Assert.True(environment.Matches(Assert.IsType<FixedPageEnvironment>(repeated.Environment)));
        Assert.True(environment.FontManifestComplete);
        Assert.All(environment.Fonts, font =>
        {
            Assert.Equal(MissingFamily, font.RequestedFamily);
            Assert.NotEqual(MissingFamily, font.ResolvedFamily);
            Assert.True(font.Issues.HasFlag(FixedPageFontIssue.RequestedFamilyMissing));
            Assert.True(font.HasDiagnostic);
            Assert.Matches("^[0-9A-F]{64}$", Assert.IsType<FixedPageFontFingerprint>(font.Fingerprint).Sha256);
        });
        var missing = Assert.Single(environment.Fonts, font => font.Issues.HasFlag(FixedPageFontIssue.MissingGlyph));
        Assert.Equal(new[] { firstMissing, secondMissing }, missing.MissingCodePoints.ToArray());
        using var pdf = PdfFile.Open(first.Bytes);
        Assert.Contains("Visible fallback", pdf.GetPage(1).Text);
    }

    [Fact]
    public async Task RequestedFaceAndFallbackCanProduceDifferentPagination()
    {
        using var mono = InstalledOpenType();
        string value = new('W', 400);
        var fallback = await DocumentOutput.RenderPdfWithEnvironmentAsync(Snapshot(new TextRun(value, new(MissingFamily, 18))),
            "Unavailable face", Settings);
        var requested = await DocumentOutput.RenderPdfWithEnvironmentAsync(Snapshot(new TextRun(value, new(mono.FamilyName, 18))),
            "Installed face", Settings);
        var installed = Assert.Single(requested.Environment!.Fonts);
        var substituted = Assert.Single(fallback.Environment!.Fonts);
        Assert.Equal(mono.FamilyName, installed.ResolvedFamily);
        Assert.Equal(FixedPageFontIssue.None, installed.Issues);
        Assert.Equal(FixedPageFontSource.Installed, installed.Source);
        Assert.True(substituted.Issues.HasFlag(FixedPageFontIssue.RequestedFamilyMissing));
        Assert.NotEqual(substituted.Fingerprint, installed.Fingerprint);
        Assert.NotEqual(fallback.PageCount, requested.PageCount);
        Assert.NotEqual(fallback.Environment.LayoutSha256, requested.Environment.LayoutSha256);
    }

    [Fact]
    public async Task ManifestBoundsMissingScalarsAndDecisionCardinality()
    {
        var text = new StringBuilder();
        for (int scalar = 0x3FF50; scalar >= 0x3FF21; scalar--)
            text.Append(char.ConvertFromUtf32(scalar));
        var scalarPdf = await DocumentOutput.RenderPdfWithEnvironmentAsync(Snapshot(new TextRun(text.ToString(), new(MissingFamily))),
            "Missing scalar sampling", Settings);
        var sampled = Assert.IsType<FixedPageEnvironment>(scalarPdf.Environment);
        Assert.False(sampled.FontManifestComplete);
        Assert.Equal(Enumerable.Range(0x3FF21, 32), Assert.Single(sampled.Fonts).MissingCodePoints);
        Assert.False(sampled.Matches(sampled));

        TextRun[] runs = [.. Enumerable.Range(0, 265).Select(index => new TextRun("M", new TextFormat(MissingFamily + index)))];
        var families = await DocumentOutput.RenderPdfWithEnvironmentAsync(Snapshot(runs), "Font request sampling", Settings);
        Assert.False(families.Environment!.FontManifestComplete);
        Assert.Equal(256, families.Environment.Fonts.Length);
    }

    [Fact]
    public async Task ApprovedOpenTypeAssetIsSelectedAndEmbeddedAsAPdfSubset()
    {
        using var face = InstalledOpenType();
        var (bytes, index) = SourceBytes(face);
        var snapshot = Snapshot(new TextRun("ATLAS 0123", new(face.FamilyName, 18)));
        var configured = Settings with { FontAssets = [new FixedPageFontAsset(bytes, index)] };
        var result = await DocumentOutput.RenderPdfWithEnvironmentAsync(snapshot, "Registered embeddable font", configured);
        var actual = Assert.Single(result.Environment!.Fonts);
        Assert.Equal(FixedPageFontSource.RegisteredAsset, actual.Source);
        Assert.Equal(FixedPageFontIssue.None, actual.Issues);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes.AsSpan())), actual.Fingerprint!.Sha256);
        Assert.Equal(index, actual.Fingerprint.CollectionIndex);
        Assert.True(result.Environment.Settings.FontAssets.IsDefaultOrEmpty);
        Assert.Contains("/FontFile2", Encoding.ASCII.GetString(result.Bytes));
        using var pdf = PdfFile.Open(result.Bytes);
        Assert.Contains("ATLAS 0123", pdf.GetPage(1).Text);
    }

    [Fact]
    public async Task LinuxRegisteredStaticTrueTypeRetainsTheExistingGlyphGeometryAndSubsets()
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("FREETYPE_PROPERTIES") is not null) return;
        using var face = InstalledOpenType();
        var (bytes, index) = SourceBytes(face);
        Assert.True(ManagedOpenTypeFace.TryOpen(bytes.AsMemory(), index, out var font));
        if (!ManagedOpenTypeFace.GridFitMetrics.TryCreate(font, out _)) return;

        string value = string.Join(' ', Enumerable.Repeat("Café quotations HiddenColumnProof T-Y.", 14));
        var snapshot = Snapshot(new TextRun(value, new(face.FamilyName, 9.5)),
            new TextRun(" Intricate punctuation at 10.5 points.", new(face.FamilyName, 10.5)));
        var configured = Settings with { FontAssets = [new FixedPageFontAsset(bytes, index)] };
        var native = await DocumentOutput.RenderPdfWithEnvironmentAsync(snapshot, "Managed registered asset", configured);
        var installed = await DocumentOutput.RenderPdfAsync(snapshot, "Installed-file layout");
        Assert.Equal(DocumentOutput.NativeWordManagedPdfVersion, native.RendererVersion);
        Assert.Contains(installed.RendererVersion, new[] { DocumentOutput.NativeWordPdfVersion, DocumentOutput.NativeWordManagedPdfVersion });
        var usage = Assert.Single(native.Environment!.Fonts);
        Assert.Equal(FixedPageFontSource.RegisteredAsset, usage.Source);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes.AsSpan())), usage.Fingerprint!.Sha256);
        Assert.Equal(index, usage.Fingerprint.CollectionIndex);
        Assert.Matches(@"/BaseFont /[A-Z]{6}\+", Encoding.ASCII.GetString(native.Bytes));

        Assert.True(NativePdfStructure.TryReadLayoutPages(native.Bytes, 20, out var actual, default));
        Assert.True(NativePdfStructure.TryReadLayoutPages(installed.Bytes, 20, out var expected, default));
        Assert.Equal(installed.PageCount, native.PageCount);
        Assert.True(native.PageCount > 1);
        for (int page = 0; page < actual.Length; page++)
        {
            var ours = actual[page].Glyphs.ToArray();
            var previous = expected[page].Glyphs.ToArray();
            Assert.Equal(previous.Select(glyph => glyph.Value), ours.Select(glyph => glyph.Value));
            for (int glyph = 0; glyph < ours.Length; glyph++)
            {
                Assert.InRange(ours[glyph].Start.X - previous[glyph].Start.X, -.05, .05);
                Assert.InRange(ours[glyph].Start.Y - previous[glyph].Start.Y, -.05, .05);
                Assert.InRange(ours[glyph].End.X - previous[glyph].End.X, -.05, .05);
            }
        }
    }

    [Fact]
    public async Task LinuxSystemFontsKeepExplicitStylesAndReportTheDefaultFace()
    {
        if (!LinuxFontIdentity.TryCreate(out var identity) || !identity.UsesSystemDirectories ||
            identity.Match("DejaVu Sans", isBold: true, italic: false) is not { } bold ||
            identity.Match("DejaVu Sans Mono", isBold: false, italic: true) is not { } italic ||
            identity.MatchPlatformDefault() is not { } platform || identity.Contains("Segoe UI")) return;
        var snapshot = Snapshot(new TextRun("Bold sample. ", new("DejaVu Sans", 13, Bold: true)),
            new TextRun("Italic sample. ", new("DejaVu Sans Mono", 13, Italic: true)),
            new TextRun("Default sample. ", new(PointSize: 13)), new TextRun("Substituted sample.", new(MissingFamily, 13)));
        var artifact = await DocumentOutput.RenderPdfWithEnvironmentAsync(snapshot, "Installed mixed styles", Settings);
        Assert.Equal(DocumentOutput.NativeWordManagedPdfVersion, artifact.RendererVersion);
        var environment = Assert.IsType<FixedPageEnvironment>(artifact.Environment);
        Assert.True(environment.FontManifestComplete);
        AssertFace("DejaVu Sans", bold, FixedPageFontSource.Installed, FixedPageFontIssue.None);
        AssertFace("DejaVu Sans Mono", italic, FixedPageFontSource.Installed, FixedPageFontIssue.None);
        AssertFace(null, platform, FixedPageFontSource.PlatformDefault, FixedPageFontIssue.None);
        AssertFace(MissingFamily, platform, FixedPageFontSource.PlatformDefault, FixedPageFontIssue.RequestedFamilyMissing);
        Assert.True(NativePdfStructure.TryReadPageText(artifact.Bytes, 1, out var text, default));
        Assert.Equal("Bold sample. Italic sample. Default sample. Substituted sample.",
            string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));

        void AssertFace(string? family, InstalledOpenTypeFont face, FixedPageFontSource source, FixedPageFontIssue issue)
        {
            var choice = Assert.Single(environment.Fonts, font => font.RequestedFamily == family);
            Assert.Equal(source, choice.Source);
            Assert.Equal(issue, choice.Issues);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(face.SourcePath))), choice.Fingerprint!.Sha256);
        }
    }

    [Fact]
    public async Task FontWithoutSubsetPermissionCannotBeRegisteredForPdfExport()
    {
        using var face = InstalledOpenType();
        var (source, index) = SourceBytes(face);
        Assert.Equal(0, index);
        byte[] bytes = source.ToArray();
        int count = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(4, 2));
        int offset = Enumerable.Range(0, count).Select(table => 12 + table * 16)
            .Single(entry => bytes.AsSpan(entry, 4).SequenceEqual("OS/2"u8));
        int tableOffset = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(offset + 8, 4));
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(tableOffset + 8, 2), 0x0100);
        var configured = Settings with { FontAssets = [new FixedPageFontAsset(ImmutableArray.CreateRange(bytes))] };
        var error = await Assert.ThrowsAsync<ArgumentException>(() => DocumentOutput.RenderPdfWithEnvironmentAsync(
            Snapshot(new TextRun("Embedding permission fixture", new(face.FamilyName))), "Restricted asset", configured));
        Assert.Contains("允许嵌入以及提取子集", error.Message);
    }

    private static SKTypeface InstalledOpenType()
    {
        foreach (string family in new[] { "DejaVu Sans Mono", "Liberation Mono", "Courier New" })
        {
            if (SKFontManager.Default.MatchFamily(family, SKFontStyle.Normal) is not { } face) continue;
            var metrics = face.GetTableData(0x4F532F32);
            using var stream = face.OpenStream(out int index);
            if (face.FamilyName.Equals(family, StringComparison.OrdinalIgnoreCase) && index == 0 &&
                stream is { HasLength: true, Length: > 0 } && face.GetTableSize(0x676C7966) > 0 && face.GetTableSize(0x66766172) == 0 &&
                metrics is { Length: >= 10 } && BinaryPrimitives.ReadUInt16BigEndian(metrics.AsSpan(8, 2)) is 0 or 4 or 8)
                return face;
            if (face != SKTypeface.Default) face.Dispose();
        }
        throw new InvalidOperationException("These font fixtures require an embeddable monospace TrueType system font.");
    }

    private static (ImmutableArray<byte> Bytes, int Index) SourceBytes(SKTypeface face)
    {
        using var stream = face.OpenStream(out int index);
        byte[] bytes = new byte[stream!.Length];
        Assert.Equal(bytes.Length, stream.Read(bytes, bytes.Length));
        return (ImmutableArray.CreateRange(bytes), index);
    }

    private static DocumentSnapshot Snapshot(params TextRun[] runs)
    {
        var document = new TextDocument(Guid.NewGuid(), [new TextParagraph(Guid.NewGuid(), [.. runs])],
            new PageSetup(205, 133, 24, 24, 24, 24));
        return DocumentSession.FromDocument(document).Snapshot;
    }
}
