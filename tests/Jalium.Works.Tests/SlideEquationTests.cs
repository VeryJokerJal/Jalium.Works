using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;
using Deck = Jalium.Works.Engine.PresentationDocument;

namespace Jalium.Works.Tests;

public sealed class SlideEquationTests
{
    [Fact]
    public void ParagraphEditingKeepsAnchorsWhenBothSidesChange()
    {
        var formula = LinearMath.Parse("x^2");
        var original = SlideRichParagraph.FromPlainText("old text").WithEquation(4, 0, formula);
        var changed = original.EditText($"new {TextEquation.Anchor} copy");
        Assert.Same(formula, changed.Runs[1].Equation);
        Assert.Equal("new  copy", changed.EditText("new  copy").PlainText);
        Assert.All(changed.EditText("new  copy").Runs, run => Assert.Null(run.Equation));
        Assert.Throws<ArgumentException>(() => SlideRichParagraph.FromPlainText("😺").WithEquation(1, 0, formula));
    }

    [Theory]
    [InlineData(Engine.DocumentFormat.Pptx)]
    [InlineData(Engine.DocumentFormat.Works)]
    public async Task PptxAndWorksRetainInlineStructureNativeDisplayAndCharacterStyle(Engine.DocumentFormat format)
    {
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(20, 10, 350, 90), "Before  after", 20);
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [shape]);
        await using var session = PowerPointSdk.FromDocument(new Deck(Guid.NewGuid(), [slide], 430, 280));
        var fraction = LinearMath.Parse(@"\frac{x_i^2}{\sqrt[3]{x+1}}");
        var matrix = LinearMath.Parse(@"\bmatrix{1&2\\3&4}");
        Assert.Equal(1, PowerPointSdk.SetInlineEquation(session, slide.Id, shape.Id, 0, 7, 0, fraction).Revision);
        Assert.True(session.Undo());
        Assert.Empty(PowerPointSdk.GetEquations(session, slide.Id, shape.Id));
        Assert.True(session.Redo());
        var rich = PowerPointSdk.GetRichText(session, slide.Id, shape.Id);
        var styled = rich.Paragraphs[0].Format(7, 1, style => style with { Color = "#B1211A", PointSize = 23 });
        PowerPointSdk.SetRichText(session, slide.Id, shape.Id, new([styled]));
        PowerPointSdk.InsertEquation(session, slide.Id, matrix, new(55, 105, 200, 110));
        var standalone = PowerPointSdk.GetDocument(session).Slides[0].Objects[1];

        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, format);
        if (format == Engine.DocumentFormat.Pptx)
        {
            AssertValidPptx(stream, FileFormatVersions.Office2019);
            AssertValidPptx(stream, FileFormatVersions.Office2007);
            stream.Position = 0;
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            using var part = zip.GetEntry("ppt/slides/slide1.xml")!.Open();
            var document = XDocument.Load(part);
            XNamespace drawing2010 = "http://schemas.microsoft.com/office/drawing/2010/main";
            XNamespace math = "http://schemas.openxmlformats.org/officeDocument/2006/math";
            XNamespace compatibility = "http://schemas.openxmlformats.org/markup-compatibility/2006";
            Assert.Equal(2, document.Descendants(drawing2010 + "m").Count());
            Assert.Single(document.Descendants(math + "f"));
            Assert.Single(document.Descendants(math + "oMathPara"));
            Assert.Single(document.Descendants(math + "m"));
            Assert.Equal(2, document.Descendants(compatibility + "Fallback").Count());
        }

        stream.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(stream, new WorksOpenOptions("equations" + DocumentStore.Extension(format)));
        Assert.Empty(reopened.Compatibility);
        var inline = Assert.Single(PowerPointSdk.GetEquations(reopened, slide.Id, shape.Id));
        Assert.Equal(7, inline.Offset);
        Assert.False(inline.Display);
        Assert.IsType<MathFraction>(inline.Expression);
        Assert.Equal(LinearMath.Format(fraction), LinearMath.Format(inline.Expression));
        Assert.Equal("#B1211A", PowerPointSdk.GetRichText(reopened, slide.Id, shape.Id).Paragraphs[0].Runs[1].Style?.Color);
        var display = Assert.Single(PowerPointSdk.GetEquations(reopened, slide.Id, standalone.Id));
        Assert.True(display.Display);
        Assert.Equal(LinearMath.Format(matrix), LinearMath.Format(display.Expression));
        var layout = await reopened.LayoutAsync();
        Assert.Single(await DocumentOutput.FindPdfAsync(layout.FixedPagePdf, "Before"));
        Assert.Single(await DocumentOutput.FindPdfAsync(layout.FixedPagePdf, "after"));
    }

    [Fact]
    public async Task UnsupportedNativeEquationElementRemainsAvailableInBothWorkingFormats()
    {
        const string raw = "<m:acc xmlns:m=\"http://schemas.openxmlformats.org/officeDocument/2006/math\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\">" +
            "<m:e><m:r><a:rPr lang=\"en-US\"/><m:t>x</m:t></m:r></m:e></m:acc>";
        var slide = DocumentFactory.CreateSlide();
        await using var original = PowerPointSdk.FromDocument(new Deck(Guid.NewGuid(), [slide]));
        PowerPointSdk.InsertEquation(original, slide.Id, new MathPreserved(raw));
        var shapeId = PowerPointSdk.GetDocument(original).Slides[0].Objects[0].Id;
        using var pptx = new MemoryStream();
        await original.SaveCopyAsync(pptx, Engine.DocumentFormat.Pptx);
        AssertValidPptx(pptx, FileFormatVersions.Office2019);
        pptx.Position = 0;
        await using var imported = await PowerPointSdk.OpenAsync(pptx, new WorksOpenOptions("imported.pptx"));
        Assert.Contains(imported.Compatibility, item => item.Code == "PPT-MATH-PRESERVED");
        foreach (var format in new[] { Engine.DocumentFormat.Pptx, Engine.DocumentFormat.Works })
        {
            using var saved = new MemoryStream();
            await imported.SaveCopyAsync(saved, format, allowLoss: true);
            saved.Position = 0;
            await using var reopened = await PowerPointSdk.OpenAsync(saved, new WorksOpenOptions("preserved" + DocumentStore.Extension(format)));
            var kept = Assert.IsType<MathPreserved>(Assert.Single(PowerPointSdk.GetEquations(reopened, slide.Id, shapeId)).Expression);
            Assert.True(XNode.DeepEquals(XElement.Parse(raw), XElement.Parse(kept.OfficeMathXml)));
        }
    }

    private static void AssertValidPptx(Stream stream, FileFormatVersions version)
    {
        stream.Position = 0;
        using var native = Pptx.Open(stream, false, new OpenSettings
        {
            MarkupCompatibilityProcessSettings = new(MarkupCompatibilityProcessMode.ProcessAllParts, version)
        });
        Assert.Empty(new OpenXmlValidator(version).Validate(native).Select(issue => issue.Description));
    }
}
