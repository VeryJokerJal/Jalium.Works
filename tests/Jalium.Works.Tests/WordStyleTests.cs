using System.Text;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using SkiaSharp;
using PdfReader = UglyToad.PdfPig.PdfDocument;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordStyleTests
{
    private static readonly XNamespace Word = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    [Fact]
    public async Task NativeBaseStyleEditsReachDescendantsAndRespectDirectOverrides()
    {
        using var original = CreateNativeDocument();
        await using var session = await WordSdk.OpenAsync(original, new WorksOpenOptions("styles.docx"));
        Assert.Empty(session.Compatibility);
        var document = WordSdk.GetDocument(session);
        var inherited = document.Paragraphs[0];
        var direct = document.Paragraphs[1];
        Assert.Equal("Derived", inherited.StyleId);
        Assert.Equal(ParagraphAlignment.Left, direct.Alignment);
        Assert.True(direct.ExplicitAlignment);
        Assert.Equal(TextFormatOverride.Bold | TextFormatOverride.Italic | TextFormatOverride.Underline,
            Assert.Single(direct.Runs).Format.ExplicitOverrides);

        var style = Assert.Single(WordSdk.GetParagraphStyles(session).ParagraphStyles, item => item.Id == "Base");
        Assert.Equal("Base", WordSdk.GetParagraphStyles(session).DefaultStyleId);
        Assert.Equal("Arial", WordSdk.GetEffectiveRunFormat(session, inherited.Id, 0).Font);
        Assert.Equal(ParagraphAlignment.Right, WordSdk.InspectParagraphStyle(session, inherited.Id).EffectiveAlignment);
        Assert.Equal(16, WordSdk.GetEffectiveRunFormat(session, inherited.Id, 0).PointSize);
        Assert.True(WordSdk.GetEffectiveRunFormat(session, inherited.Id, 0).Bold);
        var before = await RenderLetters(session);

        var changed = style with
        {
            Properties = style.Properties! with { PointSize = 25, Color = "#147A31", Alignment = ParagraphAlignment.Center }
        };
        Assert.True(WordSdk.SetParagraphStyle(session, changed).Changed);
        Assert.True(session.Undo());
        Assert.Equal(16, WordSdk.GetEffectiveRunFormat(session, inherited.Id, 0).PointSize);
        Assert.True(session.Redo());

        var adjustment = WordSdk.GetEffectiveRunFormat(session, inherited.Id, 0);
        Assert.Equal(25, adjustment.PointSize);
        Assert.Equal("#147A31", adjustment.Color);
        Assert.True(adjustment.Bold && adjustment.Italic && adjustment.Underline);
        var exception = WordSdk.GetEffectiveRunFormat(session, direct.Id, 0);
        Assert.Equal(12, exception.PointSize);
        Assert.Equal("#B43724", exception.Color);
        Assert.False(exception.Bold || exception.Italic || exception.Underline);
        Assert.Equal(ParagraphAlignment.Left, WordSdk.InspectParagraphStyle(session, direct.Id).EffectiveAlignment);
        Assert.Equal(2, WordSdk.InspectParagraphStyle(session, inherited.Id).EffectiveOutlineLevel);

        var after = await RenderLetters(session);
        Assert.True(after.Inherited.Size > before.Inherited.Size + 5);
        Assert.True(after.Inherited.X < before.Inherited.X - 30);
        Assert.Equal(before.Direct, after.Direct);
        using var png = new MemoryStream();
        await session.RenderPagePngAsync(png, new PngPageOptions(Dpi: 72));
        using var pixels = SKBitmap.Decode(png.ToArray());
        Assert.Contains(pixels.Pixels, pixel => pixel is { Red: 20, Green: 122, Blue: 49 });
        Assert.Contains(pixels.Pixels, pixel => pixel is { Red: 180, Green: 55, Blue: 36 });

        foreach (var format in new[] { WorksFormat.Docx, WorksFormat.Works })
        {
            using var output = new MemoryStream();
            await session.SaveCopyAsync(output, format);
            output.Position = 0;
            if (format == WorksFormat.Docx)
            {
                using (var package = WordprocessingDocument.Open(output, false))
                {
                    Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(package).Select(item => item.Description));
                    var main = package.MainDocumentPart!;
                    using var stylesStream = main.StyleDefinitionsPart!.GetStream();
                    var styles = XDocument.Load(stylesStream);
                    var descendant = Assert.Single(styles.Descendants(Word + "style"), style => (string?)style.Attribute(Word + "styleId") == "Derived");
                    Assert.Equal("Base", (string?)descendant.Element(Word + "basedOn")?.Attribute(Word + "val"));
                    Assert.Null(descendant.Element(Word + "rPr")?.Element(Word + "sz"));
                    using var mainStream = main.GetStream();
                    var paragraphs = XDocument.Load(mainStream).Descendants(Word + "p").ToArray();
                    Assert.Empty(paragraphs[0].Descendants(Word + "sz"));
                    Assert.Equal("0", (string?)paragraphs[1].Descendants(Word + "b").Single().Attribute(Word + "val"));
                }
                output.Position = 0;
            }
            await using var reopened = await WordSdk.OpenAsync(output,
                new WorksOpenOptions(format == WorksFormat.Docx ? "edited.docx" : "edited.jwork"));
            Assert.Empty(reopened.Compatibility);
            Assert.Equal(adjustment, WordSdk.GetEffectiveRunFormat(reopened, inherited.Id, 0));
            Assert.Equal(exception, WordSdk.GetEffectiveRunFormat(reopened, direct.Id, 0));
        }
    }

    [Fact]
    public async Task RejectsInvalidBasesAtomicallyAndAppliesNamedStylesWithoutReplacingRunFormat()
    {
        using var original = CreateNativeDocument();
        await using var session = await WordSdk.OpenAsync(original, new WorksOpenOptions("styles.docx"));
        var first = WordSdk.GetDocument(session).Paragraphs[0];
        var second = WordSdk.GetDocument(session).Paragraphs[1];
        long revision = session.GetSnapshot().Revision;
        var @base = WordSdk.GetParagraphStyles(session).ParagraphStyles.Single(style => style.Id == "Base");
        var cycle = Assert.Throws<WorksSdkException>(() => WordSdk.SetParagraphStyle(session, @base with { BasedOn = "Derived" }, revision));
        Assert.IsType<InvalidDataException>(cycle.InnerException);
        var missing = Assert.Throws<WorksSdkException>(() => WordSdk.ApplyParagraphStyle(session, first.Id, "Missing", revision));
        Assert.IsType<InvalidDataException>(missing.InnerException);
        Assert.Equal(revision, session.GetSnapshot().Revision);
        var switched = new TextParagraphStyle("Switch", "Swiss body", "Base",
            new TextStyleProperties(Bold: true, Italic: true));
        Assert.True(WordSdk.SetParagraphStyle(session, switched).Changed);
        Assert.True(WordSdk.ApplyParagraphStyle(session, first.Id, switched.Id).Changed);
        var withinParagraphStyle = WordSdk.GetEffectiveRunFormat(session, first.Id, 0);
        Assert.True(withinParagraphStyle.Bold && withinParagraphStyle.Italic);
        var toggle = new TextCharacterStyle("InlineToggle", "Inline toggle", Properties: new(Bold: true, Italic: true));
        Assert.True(WordSdk.SetCharacterStyle(session, toggle).Changed);
        Assert.True(WordSdk.ApplyCharacterStyle(session, first.Id, 0, first.Text.Length, toggle.Id).Changed);
        var acrossStyleLevels = WordSdk.GetEffectiveRunFormat(session, first.Id, 0);
        Assert.False(acrossStyleLevels.Bold || acrossStyleLevels.Italic);
        Assert.True(WordSdk.ApplyParagraphStyle(session, second.Id, switched.Id).Changed);
        Assert.Equal(Assert.Single(second.Runs).Format, Assert.Single(WordSdk.GetDocument(session).Paragraphs[1].Runs).Format);
        Assert.True(session.Undo());
        Assert.Equal("Derived", WordSdk.InspectParagraphStyle(session, second.Id).StyleId);
    }

    [Fact]
    public async Task CharacterStylesAndThemeReachNativeFormatsAndFixedPages()
    {
        var theme = TextTheme.CreateDefault();
        theme = theme with
        {
            Colors = theme.Colors.SetItem("accent1", "#204060").SetItem("accent3", "#A53675").SetItem("hlink", "#2A518E"),
            ColorMapping = theme.ColorMapping.Add("text1", "accent3"),
            MajorFonts = new("Arial") { SupplementalFonts = theme.MajorFonts.SupplementalFonts.Add("Hans", "Microsoft YaHei") },
            EastAsianLanguage = "zh-CN"
        };
        var ink = new TextStyleProperties(PointSize: 22, Bold: true)
        {
            ThemeColor = new("accent1", Shade: 127),
            Fonts = new(new(ThemeRole: TextThemeFontRole.MajorLatin), new(ThemeRole: TextThemeFontRole.MajorEastAsian))
        };
        var emphasis = new TextCharacterStyle("BrandEmphasis", "Brand emphasis", "Brand", new(Italic: true));
        TextParagraph paragraph = new(Guid.NewGuid(),
        [
            new("H", new TextFormat { CharacterStyleId = emphasis.Id }),
            new("X", new TextFormat(PointSize: 13, Color: "#BE5628")
                { CharacterStyleId = emphasis.Id, ExplicitOverrides = TextFormatOverride.Bold }),
            new("Z", new TextFormat { ThemeColor = new("text1") })
        ]);
        var link = TextParagraph.Create("Open handbook") with
        {
            Links = [new(Guid.NewGuid(), 0, "Open handbook".Length, TextLinkKind.External, "https://example.com/handbook")]
        };
        var source = new TextDocument(Guid.NewGuid(), [paragraph, link], new())
        {
            Styles = new TextStyleSheet([new("Normal", "Normal", Properties: new(PointSize: 12)),
                new("Spotlight", "Spotlight", "Normal", new(Italic: true, SpaceAfter: 14)) { LinkedCharacterStyleId = emphasis.Id }], "Normal")
            {
                CharacterStyles = [new("Brand", "Brand", Properties: ink), emphasis,
                    new("LocalLink", "Hyperlink", Properties: new(Underline: true) { ThemeColor = new("hyperlink") })],
                Theme = theme
            }
        };
        await using var session = WordSdk.FromDocument(source);
        var initial = WordSdk.GetEffectiveRunFormat(session, paragraph.Id, 0);
        Assert.Equal("#102030", initial.Color);
        Assert.Equal("Arial", initial.Font);
        Assert.Equal("Microsoft YaHei", initial.Fonts?.EastAsian?.Family);
        Assert.True(initial.Bold && initial.Italic);
        Assert.Equal("#A53675", WordSdk.GetEffectiveRunFormat(session, paragraph.Id, 2).Color);

        var revised = theme with { Colors = theme.Colors.SetItem("accent1", "#408060"), MajorFonts = theme.MajorFonts with { Latin = "Georgia" } };
        Assert.True(WordSdk.SetTheme(session, revised).Changed);
        var root = WordSdk.GetCharacterStyles(session).Single(style => style.Id == "Brand");
        Assert.True(WordSdk.SetCharacterStyle(session, root with { Properties = ink with { PointSize = 28 } }).Changed);
        Assert.Equal(28, WordSdk.GetEffectiveRunFormat(session, paragraph.Id, 0).PointSize);
        Assert.True(session.Undo());
        Assert.Equal(22, WordSdk.GetEffectiveRunFormat(session, paragraph.Id, 0).PointSize);
        Assert.True(session.Redo());
        Assert.True(WordSdk.SetCharacterStyle(session, emphasis with { Properties = new(Italic: true, Underline: true) }).Changed);
        var linked = WordSdk.GetParagraphStyles(session).ParagraphStyles.Single(style => style.Id == "Spotlight");
        Assert.True(linked.Properties?.Underline);
        Assert.Equal(14, linked.Properties?.SpaceAfter);

        foreach (var format in new[] { WorksFormat.Docx, WorksFormat.Works })
        {
            using var artifact = new MemoryStream();
            await session.SaveCopyAsync(artifact, format);
            if (format == WorksFormat.Docx)
            {
                using var package = WordprocessingDocument.Open(new MemoryStream(artifact.ToArray()), false);
                Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(package).Select(item => item.Description));
                var part = package.MainDocumentPart!;
                Assert.NotNull(part.ThemePart);
                var styles = XDocument.Load(part.StyleDefinitionsPart!.GetStream()).Descendants(Word + "style");
                var native = Assert.Single(styles, style => (string?)style.Attribute(Word + "styleId") == emphasis.Id);
                Assert.Equal("Spotlight", (string?)native.Element(Word + "link")?.Attribute(Word + "val"));
                var linkStyle = Assert.Single(styles, style => (string?)style.Element(Word + "name")?.Attribute(Word + "val") == "Hyperlink");
                Assert.Equal("LocalLink", (string?)linkStyle.Attribute(Word + "styleId"));
                var xml = XDocument.Load(part.GetStream());
                Assert.Equal(2, xml.Descendants(Word + "rStyle").Count(item => (string?)item.Attribute(Word + "val") == emphasis.Id));
                Assert.Equal("LocalLink", (string?)Assert.Single(xml.Descendants(Word + "hyperlink")).Descendants(Word + "rStyle").Single().Attribute(Word + "val"));
            }
            artifact.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(artifact, new WorksOpenOptions("brand" + DocumentStore.Extension(format)));
            Assert.Empty(reopened.Compatibility);
            var effective = WordSdk.GetEffectiveRunFormat(reopened, paragraph.Id, 0);
            Assert.Equal("#204030", effective.Color);
            Assert.Equal("Georgia", effective.Font);
            Assert.True(effective.Underline);
            Assert.Equal(28, effective.PointSize);
            var direct = WordSdk.GetEffectiveRunFormat(reopened, paragraph.Id, 1);
            Assert.Equal("#BE5628", direct.Color);
            Assert.Equal(13, direct.PointSize);
            Assert.False(direct.Bold);
            Assert.Equal("#A53675", WordSdk.GetEffectiveRunFormat(reopened, paragraph.Id, 2).Color);
            var linkFormat = WordSdk.GetEffectiveRunFormat(reopened, link.Id, 0);
            Assert.Equal("#2A518E", linkFormat.Color);
            Assert.True(linkFormat.Underline);
            Assert.Equal(emphasis.Id, WordSdk.GetDocument(reopened).Paragraphs[0].Runs[0].Format.CharacterStyleId);
        }

        using var png = new MemoryStream();
        await session.RenderPagePngAsync(png, new PngPageOptions(Dpi: 96));
        using var pixels = SKBitmap.Decode(png.ToArray());
        Assert.Contains(pixels.Pixels, pixel => pixel is { Red: 32, Green: 64, Blue: 48 });
        Assert.Contains(pixels.Pixels, pixel => pixel is { Red: 190, Green: 86, Blue: 40 });
        var pdf = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Brand styles");
        using var pages = PdfReader.Open(pdf.Bytes);
        Assert.Equal(28, Assert.Single(pages.GetPage(1).Letters, letter => letter.Value == "H").FontSize);
        Assert.Equal(13, Assert.Single(pages.GetPage(1).Letters, letter => letter.Value == "X").FontSize);
    }

    [Fact]
    public async Task ApplyingACharacterStyleKeepsDirectFormattingAndTracksTheSelectedGrapheme()
    {
        var raw = new TextFormat(Color: "#783A20") { ExplicitOverrides = TextFormatOverride.Italic };
        var paragraph = new TextParagraph(Guid.NewGuid(), [new("Lead e\u0301 tail", raw)]);
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], new()) { TrackTextRevisions = true });
        var style = new TextCharacterStyle("Mark", "Mark", Properties: new(PointSize: 19, Color: "#405884", Italic: true));
        WordSdk.SetCharacterStyle(session, style);
        long revision = session.GetSnapshot().Revision;
        Assert.Throws<InvalidDataException>(() => WordSdk.ApplyCharacterStyle(session, paragraph.Id, 5, 1, style.Id, revision));
        Assert.Equal(revision, session.GetSnapshot().Revision);
        Assert.True(WordSdk.ApplyCharacterStyle(session, paragraph.Id, 5, 2, style.Id, revision).Changed);
        var edited = WordSdk.GetDocument(session);
        Assert.Equal(new[] { "Lead ", "e\u0301", " tail" }, edited.Paragraphs[0].Runs.Select(run => run.Text));
        Assert.Equal(raw, edited.Paragraphs[0].Runs[0].Format);
        Assert.Equal(raw with { CharacterStyleId = style.Id }, edited.Paragraphs[0].Runs[1].Format);
        Assert.Equal(raw, edited.Paragraphs[0].Runs[2].Format);
        var appearance = WordSdk.GetEffectiveRunFormat(session, paragraph.Id, 1);
        Assert.False(appearance.Italic);
        Assert.Equal("#783A20", appearance.Color);
        Assert.Equal(19, appearance.PointSize);
        var review = Assert.Single(edited.Revisions);
        Assert.Equal(TextRevisionKind.Formatting, review.Kind);
        Assert.Equal(raw, Assert.Single(review.PreviousRuns).Format);
        Assert.True(session.Undo());
        Assert.Equal(paragraph, WordSdk.GetDocument(session).Paragraphs[0]);
        Assert.True(session.Redo());
        Assert.False(WordSdk.ApplyCharacterStyle(session, paragraph.Id, 5, 2, style.Id).Changed);
    }

    private static async Task<((double Size, double X) Inherited, (double Size, double X) Direct)> RenderLetters(WorksSession session)
    {
        var artifact = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Style inheritance");
        using var output = PdfReader.Open(artifact.Bytes);
        var letters = output.GetPage(1).Letters;
        return (Position("A"), Position("B"));

        (double Size, double X) Position(string value)
        {
            var letter = Assert.Single(letters, letter => letter.Value == value);
            return (letter.FontSize, letter.StartBaseLine.X);
        }
    }

    private static MemoryStream CreateNativeDocument()
    {
        var content = new MemoryStream();
        using (var package = WordprocessingDocument.Create(content, WordprocessingDocumentType.Document))
        {
            var main = package.AddMainDocumentPart();
            Feed(main, """
                <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
                  <w:body>
                    <w:p><w:pPr><w:pStyle w:val="Derived"/></w:pPr><w:r><w:t>A</w:t></w:r></w:p>
                    <w:p><w:pPr><w:pStyle w:val="Derived"/><w:jc w:val="left"/></w:pPr>
                      <w:r><w:rPr><w:b w:val="0"/><w:i w:val="0"/><w:color w:val="B43724"/><w:sz w:val="24"/><w:u w:val="none"/></w:rPr><w:t>B</w:t></w:r>
                    </w:p>
                    <w:sectPr/>
                  </w:body>
                </w:document>
                """);
            Feed(main.AddNewPart<StyleDefinitionsPart>(), """
                <w:styles xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
                  <w:docDefaults><w:rPrDefault><w:rPr><w:rFonts w:ascii="Arial" w:hAnsi="Arial"/></w:rPr></w:rPrDefault></w:docDefaults>
                  <w:style w:type="paragraph" w:default="1" w:styleId="Base">
                    <w:name w:val="Project text"/>
                    <w:pPr><w:spacing w:before="20" w:after="40"/><w:jc w:val="right"/><w:outlineLvl w:val="1"/></w:pPr>
                    <w:rPr><w:b/><w:i/><w:color w:val="2453A2"/><w:sz w:val="32"/><w:u w:val="single"/></w:rPr>
                  </w:style>
                  <w:style w:type="paragraph" w:styleId="Derived"><w:name w:val="Project summary"/><w:basedOn w:val="Base"/></w:style>
                </w:styles>
                """);
        }
        content.Position = 0;
        return content;

        static void Feed(OpenXmlPart part, string xml)
        {
            using var payload = new MemoryStream(Encoding.UTF8.GetBytes(xml));
            part.FeedData(payload);
        }
    }
}
