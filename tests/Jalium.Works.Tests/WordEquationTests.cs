using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using SkiaSharp;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;
using PdfDocument = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class WordEquationTests
{
    private const string Formula = @"\frac{x_i^2}{\sqrt[3]{y}}+\bmatrix{a&b\\c&d}+\limits{∑}{i=1}{n}";
    private static readonly XNamespace Omml = "http://schemas.openxmlformats.org/officeDocument/2006/math";

    [Fact]
    public async Task TypedFormulaSurvivesBothNativeFormatsAndRemainsEditableAfterOpening()
    {
        var paragraph = TextParagraph.Create("A value");
        var equation = TextEquation.Create(LinearMath.Parse(Formula));
        Guid displayId = Guid.NewGuid();
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], new PageSetup()));
        Assert.True(WordSdk.SetEquation(session, paragraph.Id, equation, offset: 1).Changed);
        Assert.True(WordSdk.InsertDisplayEquation(session, paragraph.Id, displayId, TextEquation.Create(new MathAtom("Q"))).Changed);
        Assert.Equal("A\uFFFC value", WordSdk.GetDocument(session).Paragraphs[0].Text);
        Assert.True(session.Undo());
        Assert.Single(WordSdk.GetDocument(session).Paragraphs);
        Assert.True(session.Redo());

        foreach (var format in new[] { EngineFormat.Docx, EngineFormat.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format);
            if (format == EngineFormat.Docx)
            {
                using var word = WordprocessingDocument.Open(new MemoryStream(stream.ToArray()), false);
                Assert.Empty(new OpenXmlValidator().Validate(word));
                using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
                using var xml = archive.GetEntry("word/document.xml")!.Open();
                var native = XDocument.Load(xml);
                Assert.Equal(2, native.Descendants(Omml + "oMath").Count());
                Assert.Single(native.Descendants(Omml + "oMathPara"));
                Assert.Single(native.Descendants(Omml + "f"));
                Assert.Single(native.Descendants(Omml + "rad"));
                Assert.Single(native.Descendants(Omml + "sSubSup"));
                Assert.Single(native.Descendants(Omml + "m"));
                var delimiter = Assert.Single(native.Descendants(Omml + "d"));
                Assert.Equal("[", (string?)Assert.Single(delimiter.Descendants(Omml + "begChr")).Attribute(Omml + "val"));
                Assert.Equal("]", (string?)Assert.Single(delimiter.Descendants(Omml + "endChr")).Attribute(Omml + "val"));
                Assert.Single(native.Descendants(Omml + "limLow"));
                Assert.Single(native.Descendants(Omml + "limUpp"));
            }

            stream.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(stream, new WorksOpenOptions("equations" + DocumentStore.Extension(format)));
            Assert.Empty(reopened.Compatibility);
            var actual = WordSdk.GetDocument(reopened);
            var saved = Assert.Single(actual.Paragraphs[0].Runs.Where(run => run.Equation is not null)).Equation!;
            Assert.Equal(equation.Id, saved.Id);
            Assert.Equal(LinearMath.Format(equation.Expression), LinearMath.Format(saved.Expression));
            var bracketed = Assert.Single(Assert.IsType<MathGroup>(saved.Expression).Items.OfType<MathFence>());
            Assert.IsType<MathMatrix>(bracketed.Body);
            Assert.True(Assert.Single(actual.Paragraphs[1].Runs).Equation?.Display);
            long revision = reopened.GetSnapshot().Revision;
            Assert.True(WordSdk.SetEquation(reopened, paragraph.Id, saved with { Expression = new MathAtom("updated") }, expectedRevision: revision).Changed);
            Assert.Equal(new MathAtom("updated"), Assert.Single(WordSdk.GetDocument(reopened).Paragraphs[0].Runs,
                run => run.Equation is not null).Equation?.Expression);
        }
    }

    [Fact]
    public async Task PreservedUnsupportedMathRemainsInNativeXml()
    {
        var structure = new XElement(Omml + "groupChr", new XElement(Omml + "e", new XElement(Omml + "r", new XElement(Omml + "t", "test"))));
        var equation = TextEquation.Create(new MathPreserved(structure.ToString()));
        var paragraph = new TextParagraph(Guid.NewGuid(), [TextRun.FromEquation(equation)]);
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], new PageSetup()));
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, EngineFormat.Docx);
        output.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(output, new WorksOpenOptions("unknown.docx"));
        Assert.Contains(reopened.Compatibility, notice => notice.Code == "DOC-MATH-PRESERVED" && notice.Impact == CompatibilityImpact.Limited);
        var retained = Assert.IsType<MathPreserved>(Assert.Single(WordSdk.GetDocument(reopened).Paragraphs[0].Runs).Equation?.Expression);
        Assert.Equal(Omml + "groupChr", XElement.Parse(retained.OfficeMathXml).Name);
        Assert.Equal("test", XElement.Parse(retained.OfficeMathXml).Value);
        using var again = new MemoryStream();
        await reopened.SaveCopyAsync(again, EngineFormat.Docx);
        using var package = WordprocessingDocument.Open(new MemoryStream(again.ToArray()), false);
        Assert.Empty(new OpenXmlValidator().Validate(package));
    }

    [Fact]
    public async Task FixedPageUsesVectorsAndKeepsTheTextBaselineAroundAnInlineFraction()
    {
        var equation = TextEquation.Create(new MathFraction(new MathAtom("N"), new MathAtom("D")));
        var paragraph = new TextParagraph(Guid.NewGuid(), [new TextRun("L "), TextRun.FromEquation(equation), new TextRun(" R")]);
        var page = new PageSetup(320, 250, 34, 38, 28, 31);
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], page));
        var result = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Formula baseline");
        using var document = PdfDocument.Open(result.Bytes);
        var pdf = document.GetPage(1);
        Assert.Empty(pdf.GetImages());
        var letters = pdf.Letters.Where(letter => !string.IsNullOrWhiteSpace(letter.Value)).ToDictionary(letter => letter.Value);
        Assert.InRange(letters["L"].StartBaseLine.Y - letters["R"].StartBaseLine.Y, -.05, .05);
        Assert.True(letters["N"].StartBaseLine.Y - letters["L"].StartBaseLine.Y > 2);
        Assert.True(letters["D"].StartBaseLine.Y < letters["L"].StartBaseLine.Y - 3);
        Assert.True(letters["L"].StartBaseLine.X < letters["N"].StartBaseLine.X && letters["N"].StartBaseLine.X < letters["R"].StartBaseLine.X);
        using var png = new MemoryStream();
        await session.RenderPagePngAsync(png, new PngPageOptions(PageNumber: 1, Dpi: 144));
        using var bitmap = SKBitmap.Decode(png.ToArray());
        Assert.Equal(640, bitmap.Width);
        Assert.Equal(500, bitmap.Height);
    }

    [Theory]
    [InlineData(@"\frac{x}")]
    [InlineData(@"\matrix{x&y\\a}")]
    [InlineData(@"x^2^3")]
    [InlineData(@"\unrecognized{x}")]
    public void InvalidLinearInputIsRejected(string text) => Assert.Throws<FormatException>(() => LinearMath.Parse(text));
}
