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
        var toggled = WordSdk.GetEffectiveRunFormat(session, first.Id, 0);
        Assert.False(toggled.Bold || toggled.Italic);
        Assert.True(WordSdk.ApplyParagraphStyle(session, second.Id, switched.Id).Changed);
        Assert.Equal(Assert.Single(second.Runs).Format, Assert.Single(WordSdk.GetDocument(session).Paragraphs[1].Runs).Format);
        Assert.True(session.Undo());
        Assert.Equal("Derived", WordSdk.InspectParagraphStyle(session, second.Id).StyleId);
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
