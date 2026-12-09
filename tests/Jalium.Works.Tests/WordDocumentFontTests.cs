using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;
using OpenXmlDocument = DocumentFormat.OpenXml.Packaging.WordprocessingDocument;
using OpenXmlValidator = DocumentFormat.OpenXml.Validation.OpenXmlValidator;

namespace Jalium.Works.Tests;

public sealed class WordDocumentFontTests
{
    private const string MissingFamily = "Works Font Fixture Absent";
    private static readonly XNamespace Word = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    [Fact]
    public async Task NativePackagesPreserveEditableFontsAndAlternateFamily()
    {
        byte[] fontBytes = EditableFace();
        await using var source = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [TextParagraph.Create("A font resource")], new()));
        Assert.True(WordSdk.EmbedFont(source, fontBytes).Changed);
        string family = Assert.Single(WordSdk.GetDocumentFonts(source)).Family;
        Assert.True(WordSdk.SetFontSubstitution(source, MissingFamily, family).Changed);
        Assert.False(WordSdk.EmbedFont(source, fontBytes).Changed);
        Assert.False(WordSdk.SetFontSubstitution(source, MissingFamily, family).Changed);
        foreach (var target in new[] { Format.Odt, Format.Rtf, Format.Text })
            Assert.Contains(source.PreviewSave(target).Notices, notice => notice.Code == "EXPORT-WORD-FONT-TABLE");

        foreach (var format in new[] { Format.Docx, Format.Works })
        {
            using var stream = new MemoryStream();
            await source.SaveCopyAsync(stream, format);
            stream.Position = 0;
            if (format == Format.Docx)
            {
                using (var native = OpenXmlDocument.Open(stream, false))
                    Assert.Empty(new OpenXmlValidator().Validate(native).Select(error => error.Description));
                stream.Position = 0;
                using var package = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
                using var fontPart = package.GetEntry("word/fonts/font1.odttf")!.Open();
                using var tablePart = package.GetEntry("word/fontTable.xml")!.Open();
                using var settingsPart = package.GetEntry("word/settings.xml")!.Open();
                var fonts = XElement.Load(tablePart);
                var settings = XElement.Load(settingsPart);
                Assert.NotNull(settings.Element(Word + "embedTrueTypeFonts"));
                Assert.NotNull(settings.Element(Word + "embedSystemFonts"));
                var embedded = fonts.Descendants(Word + "embedRegular").Single();
                Assert.True(Guid.TryParse((string?)embedded.Attribute(Word + "fontKey"), out var key));
                var rule = fonts.Elements(Word + "font").Single(font => (string?)font.Attribute(Word + "name") == MissingFamily);
                Assert.Equal(family, (string?)rule.Element(Word + "altName")?.Attribute(Word + "val"));
                byte[] prefix = new byte[32];
                fontPart.ReadExactly(prefix);
                // ECMA-376 repeats the reversed key over the first 32 bytes of the font.
                byte[] mask = Convert.FromHexString(key.ToString("N"));
                Assert.Equal(fontBytes.Take(32), prefix.Select((value, index) => (byte)(value ^ mask[15 - index % 16])));
                Assert.False(fontBytes.AsSpan(0, 32).SequenceEqual(prefix));
            }
            stream.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(stream, new("font-sample" + DocumentStore.Extension(format)));
            Assert.Empty(reopened.Compatibility);
            var stored = WordSdk.GetDocumentFonts(reopened);
            Assert.Equal(family, Assert.Single(stored, font => font.Family == MissingFamily).AlternateName);
            var face = Assert.Single(Assert.Single(stored, font => font.Family == family).Faces);
            Assert.True(fontBytes.AsSpan().SequenceEqual(face.Bytes.AsSpan()));
            Assert.True(WordSdk.RemoveEmbeddedFont(reopened, family, TextFontFaceStyle.Regular).Changed);
            Assert.True(reopened.Undo());
            Assert.Equal(2, WordSdk.GetDocumentFonts(reopened).Length);
            Assert.True(WordSdk.SetFontSubstitution(reopened, MissingFamily, null).Changed);
            Assert.Single(WordSdk.GetDocumentFonts(reopened));
        }
    }

    [Fact]
    public async Task PrivateFontAndRuleAreUsedForPhysicalPaginationAndMissingGlyphDiagnostics()
    {
        const string privateFamily = "Works Font Fixture Private Mono";
        int missingScalar = 0x10FFFF;
        var original = DocumentOutput.ReadWordEmbeddedFont(EditableFace());
        var fonts = new TextFontTable([original with { Family = privateFamily }, new(MissingFamily, privateFamily)]);
        var first = TextParagraph.Create("") with
        {
            Runs = [new(new string('W', 400), new(MissingFamily, 18))]
        };
        var second = TextParagraph.Create("") with
        {
            Runs = [new("Private face " + char.ConvertFromUtf32(missingScalar), new(privateFamily, 18))]
        };
        var doc = new TextDocument(Guid.NewGuid(), [first, second], new(240, 180, 18, 18, 18, 18)) { FontTable = fonts };
        await using var source = WordSdk.FromDocument(doc);
        var comparison = await WordSdk.CompareFontLayoutsAsync(source);
        Assert.True(comparison.DocumentFonts.DiagnosticsComplete);
        Assert.True(comparison.PageComparisonComplete);
        Assert.NotEqual(comparison.SystemFonts.PageCount, comparison.DocumentFonts.PageCount);
        Assert.Contains(comparison.PageChanges, change => change.ParagraphId == second.Id);
        Assert.Contains(comparison.DocumentFonts.Fonts, font => font.RequestedFamily == MissingFamily &&
            font.Source == FixedPageFontSource.EmbeddedDocument && font.Issues.HasFlag(FixedPageFontIssue.ConfiguredSubstitution));
        Assert.Contains(comparison.DocumentFonts.Fonts, font => font.RequestedFamily == privateFamily &&
            font.Issues.HasFlag(FixedPageFontIssue.MissingGlyph) && font.MissingCodePoints.Contains(missingScalar));
        Assert.DoesNotContain(comparison.SystemFonts.Fonts, font => font.Source == FixedPageFontSource.EmbeddedDocument);
        var preview = await WordSdk.OpenPagePreviewAsync(source);
        Assert.Equal(comparison.DocumentFonts.PageCount, preview.PageCount);
        var frame = await preview.RenderPageAsync(preview.PageCount);
        Assert.False(frame.RgbaPixels.IsEmpty);
        var pdf = await DocumentOutput.RenderPdfWithEnvironmentAsync(source.GetSnapshot(), "Private face comparison",
            new(DateTimeOffset.UnixEpoch, "en-US", "UTC"));
        Assert.Equal(preview.PageCount, pdf.PageCount);
        Assert.Contains(pdf.Environment!.Fonts, font => font.Source == FixedPageFontSource.EmbeddedDocument);
        Assert.Contains("/FontFile2", Encoding.ASCII.GetString(pdf.Bytes));
    }

    [Fact]
    public async Task RejectedOrConflictingFontEditLeavesTheDocumentUntouched()
    {
        byte[] font = EditableFace();
        int os2 = Enumerable.Range(0, (font[4] << 8) | font[5]).Select(index => 12 + index * 16)
            .Single(offset => font.AsSpan(offset, 4).SequenceEqual("OS/2"u8));
        int metrics = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(font.AsSpan(os2 + 8));
        // These mutated fixtures only restrict the license further.
        await using var source = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [TextParagraph.Create("Font license")], new()));
        foreach (byte permission in new byte[] { 2, 4 })
        {
            font[metrics + 9] = permission;
            Assert.Throws<InvalidDataException>(() => WordSdk.EmbedFont(source, font));
            Assert.Empty(WordSdk.GetDocumentFonts(source));
        }
        long baseline = source.GetSnapshot().Revision;
        Assert.Throws<ArgumentException>(() => WordSdk.SetFontSubstitution(source, MissingFamily, MissingFamily.ToLowerInvariant()));
        Assert.True(WordSdk.SetFontSubstitution(source, MissingFamily, "Serif").Changed);
        var conflict = Assert.Throws<WorksSdkException>(() => WordSdk.SetFontSubstitution(source, MissingFamily, "Other", baseline));
        Assert.Equal("REVISION_CONFLICT", conflict.Diagnostic.Code);
        Assert.Equal("Serif", Assert.Single(WordSdk.GetDocumentFonts(source)).AlternateName);
    }

    private static byte[] EditableFace()
    {
        string[] paths = OperatingSystem.IsWindows()
            ? [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts", "cour.ttf")]
            : ["/usr/share/fonts/truetype/liberation/LiberationMono-Regular.ttf",
               "/usr/share/fonts/truetype/liberation2/LiberationMono-Regular.ttf",
               "/usr/share/fonts/truetype/dejavu/DejaVuSansMono.ttf"];
        var path = paths.First(File.Exists);
        byte[] font = File.ReadAllBytes(path);
        Assert.True(TextFontTable.CanEmbed(font), path);
        return font;
    }
}
