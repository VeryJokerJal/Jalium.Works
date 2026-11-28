using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using UglyToad.PdfPig.Content;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;
using PdfDocument = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class WordPageTypographyTests
{
    [Fact]
    public async Task NativeSectionAndDirectParagraphSettingsSurviveDocxAndWorks()
    {
        var first = new TextParagraph(Guid.NewGuid(), [new TextRun("Calibrate", new TextFormat { SnapToGrid = false })]);
        var second = TextParagraph.Create("Continue");
        var source = new TextDocument(Guid.NewGuid(), [first, second], new PageSetup(340, 300, 36, 36, 36, 36))
        {
            Columns = new(2, 24),
            SectionBreaks = [new(first.Id, TextSectionStart.Continuous)]
        };
        var numbers = new TextLineNumbering(5, 5, 12.5, TextLineNumberRestart.Section);
        var grid = new TextDocumentGrid(TextDocumentGridMode.LinesAndCharacters, 24, 1.25);
        await using var session = WordSdk.FromDocument(source);
        Assert.True(WordSdk.SetSectionTypography(session, numbers, grid).Changed);
        Assert.True(WordSdk.SetParagraphGrid(session, first.Id, true, false).Changed);
        long revision = session.GetSnapshot().Revision;
        Assert.Throws<WorksSdkException>(() => WordSdk.SetSectionTypography(session, numbers with { CountBy = 0 }, null));
        Assert.Equal(revision, session.GetSnapshot().Revision);

        foreach (var format in new[] { EngineFormat.Docx, EngineFormat.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format);
            if (format == EngineFormat.Docx)
            {
                using var package = WordprocessingDocument.Open(new MemoryStream(stream.ToArray()), false);
                Assert.Empty(new OpenXmlValidator().Validate(package));
                using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
                using var part = archive.GetEntry("word/document.xml")!.Open();
                var root = XDocument.Load(part).Root!;
                var ns = root.Name.Namespace;
                var nativeNumbers = Assert.Single(root.Descendants(ns + "lnNumType"));
                Assert.Equal("4", (string?)nativeNumbers.Attribute(ns + "start"));
                Assert.Equal("5", (string?)nativeNumbers.Attribute(ns + "countBy"));
                Assert.Equal("250", (string?)nativeNumbers.Attribute(ns + "distance"));
                Assert.Equal("newSection", (string?)nativeNumbers.Attribute(ns + "restart"));
                var nativeGrid = Assert.Single(root.Descendants(ns + "docGrid"));
                Assert.Equal("linesAndChars", (string?)nativeGrid.Attribute(ns + "type"));
                Assert.Equal("480", (string?)nativeGrid.Attribute(ns + "linePitch"));
                Assert.Equal("5120", (string?)nativeGrid.Attribute(ns + "charSpace"));
                Assert.Single(root.Descendants(ns + "suppressLineNumbers"));
                Assert.Equal(2, root.Descendants(ns + "snapToGrid").Count());
            }
            stream.Position = 0;
            await using var loaded = await WordSdk.OpenAsync(stream, new WorksOpenOptions("typography" + DocumentStore.Extension(format)));
            Assert.Empty(loaded.Compatibility);
            var document = WordSdk.GetDocument(loaded);
            Assert.Equal(numbers, document.LineNumbering);
            Assert.Equal(grid, document.DocumentGrid);
            Assert.Null(document.GetSectionLayouts()[1].LineNumbering);
            Assert.Null(document.GetSectionLayouts()[1].DocumentGrid);
            Assert.True(document.Paragraphs[0].SuppressLineNumbering);
            Assert.False(document.Paragraphs[0].Typography?.SnapToGrid);
            Assert.False(Assert.Single(document.Paragraphs[0].Runs).Format.SnapToGrid);
        }
    }

    [Theory]
    [InlineData(TextLineNumberRestart.Page, "11", "21")]
    [InlineData(TextLineNumberRestart.Section, "14", "21")]
    [InlineData(TextLineNumberRestart.Continuous, "14", "15")]
    public async Task VisualLinesRestartAtTheChosenBoundaryAndSkipSuppressedParagraphs(TextLineNumberRestart restart,
        string secondPageFirst, string thirdPageFirst)
    {
        var lines = TextParagraph.Create("ALPHA\nBRAVO\nCHARLIE\nDELTA") with { Pagination = new(WidowControl: false) };
        var suppressed = TextParagraph.Create("EXEMPT") with { SuppressLineNumbering = true };
        var next = TextParagraph.Create("FOLLOWING");
        var source = new TextDocument(Guid.NewGuid(), [lines, suppressed, next], new PageSetup(320, 125, 42, 25, 24, 25))
        {
            LineNumbering = new(11, Distance: 12, Restart: restart),
            DocumentGrid = new(LinePitch: 24),
            SectionBreaks = [new(suppressed.Id) { LineNumbering = new(21, Distance: 12, Restart: restart) }]
        };
        await using var session = WordSdk.FromDocument(source);
        var result = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Line numbering");
        using var pdf = PdfDocument.Open(result.Bytes);
        Assert.Equal(3, pdf.NumberOfPages);
        Assert.Equal(new[] { "11", "12", "13" }, Gutter(pdf.GetPage(1)));
        Assert.Equal(new[] { secondPageFirst }, Gutter(pdf.GetPage(2)));
        Assert.Equal(new[] { thirdPageFirst }, Gutter(pdf.GetPage(3)));
        Assert.Contains(pdf.GetPage(2).GetWords(), word => word.Text == "EXEMPT");
    }

    [Fact]
    public async Task IntervalAndColumnFlowCountTheUnderlyingVisualLines()
    {
        var lines = TextParagraph.Create("LEFT\nBELOW\fRIGHT\nDONE");
        var source = new TextDocument(Guid.NewGuid(), [lines], new PageSetup(320, 170, 42, 25, 24, 25))
        {
            LineNumbering = new(3, 2, 12),
            Columns = new(2, 24)
        };
        await using var session = WordSdk.FromDocument(source);
        var result = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Line intervals");
        using var pdf = PdfDocument.Open(result.Bytes);
        var page = pdf.GetPage(1);
        Assert.Equal(1, pdf.NumberOfPages);
        var marks = page.GetWords().Where(word => word.Text is "3" or "4" or "5" or "6").ToArray();
        Assert.Equal(new[] { "4", "6" }, marks.Select(word => word.Text));
        Assert.InRange(marks[0].BoundingBox.Right, 29, 31);
        Assert.InRange(marks[1].BoundingBox.Right, 167, 172);
    }

    [Fact]
    public async Task BaselinesAndGlyphAdvancesHonorSectionGridAndDirectOptOut()
    {
        var format = new TextFormat("Arial", 12);
        var first = new TextParagraph(Guid.NewGuid(), [new TextRun("AB", format), new TextRun("CD\nEF", format with { SnapToGrid = false })]);
        var second = TextParagraph.Create("GH\nIJ") with { Typography = new TextTypography { SnapToGrid = false } };
        var source = new TextDocument(Guid.NewGuid(), [first, second], new PageSetup(320, 215, 32, 28, 24, 28));
        await using var regular = WordSdk.FromDocument(source);
        await using var aligned = WordSdk.FromDocument(source with { DocumentGrid = new(TextDocumentGridMode.LinesAndCharacters, 28, 4) });
        var baseArtifact = await DocumentOutput.RenderPdfAsync(regular.GetSnapshot(), "Ordinary text");
        var gridArtifact = await DocumentOutput.RenderPdfAsync(aligned.GetSnapshot(), "Grid text");
        using var basePdf = PdfDocument.Open(baseArtifact.Bytes);
        using var gridPdf = PdfDocument.Open(gridArtifact.Bytes);
        var original = basePdf.GetPage(1).Letters.ToDictionary(letter => letter.Value);
        var letters = gridPdf.GetPage(1).Letters.ToDictionary(letter => letter.Value);
        Assert.InRange(letters["A"].StartBaseLine.Y - letters["E"].StartBaseLine.Y, 27.95, 28.05);
        Assert.InRange(DeltaX(letters, "A", "B") - DeltaX(original, "A", "B"), 3.95, 4.05);
        Assert.InRange(DeltaX(letters, "C", "D") - DeltaX(original, "C", "D"), -.05, .05);
        double ordinaryPitch = original["G"].StartBaseLine.Y - original["I"].StartBaseLine.Y;
        Assert.InRange(letters["G"].StartBaseLine.Y - letters["I"].StartBaseLine.Y, ordinaryPitch - .05, ordinaryPitch + .05);

        static double DeltaX(Dictionary<string, Letter> letters, string left, string right) =>
            letters[right].StartBaseLine.X - letters[left].StartBaseLine.X;
    }

    [Fact]
    public async Task CharacterOnlyGridAlignsEastAsianTextAndLeavesLatinAdvanceUntouched()
    {
        var paragraph = TextParagraph.Create("甲乙AB");
        var source = new TextDocument(Guid.NewGuid(), [paragraph], new PageSetup(320, 215, 32, 28, 24, 28));
        await using var regular = WordSdk.FromDocument(source);
        await using var aligned = WordSdk.FromDocument(source with { DocumentGrid = new(TextDocumentGridMode.SnapCharacters, null, 8.5) });
        var normal = await DocumentOutput.RenderPdfAsync(regular.GetSnapshot(), "Ordinary characters");
        var grid = await DocumentOutput.RenderPdfAsync(aligned.GetSnapshot(), "Character grid");
        var logicalText = new UglyToad.PdfPig.ParsingOptions { UseActualText = true };
        using var before = PdfDocument.Open(normal.Bytes, logicalText);
        using var after = PdfDocument.Open(grid.Bytes, logicalText);
        var letters = after.GetPage(1).Letters.ToDictionary(letter => letter.Value);
        var regularLetters = before.GetPage(1).Letters.ToDictionary(letter => letter.Value);
        Assert.InRange(letters["乙"].StartBaseLine.X - letters["甲"].StartBaseLine.X, 19.95, 20.05);
        Assert.InRange((letters["B"].StartBaseLine.X - letters["A"].StartBaseLine.X) -
            (regularLetters["B"].StartBaseLine.X - regularLetters["A"].StartBaseLine.X), -.05, .05);
        Assert.InRange(letters["甲"].StartBaseLine.Y - regularLetters["甲"].StartBaseLine.Y, -.05, .05);
    }

    [Fact]
    public async Task OversizedLinePitchDoesNotHideTheFirstLineOfAColumn()
    {
        var source = new TextDocument(Guid.NewGuid(), [TextParagraph.Create("VISIBLE")], new PageSetup(320, 140, 32, 30, 24, 30))
        {
            DocumentGrid = new(LinePitch: 125)
        };
        await using var session = WordSdk.FromDocument(source);
        var result = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Grid wider than printable height");
        using var document = PdfDocument.Open(result.Bytes);
        var word = Assert.Single(document.GetPage(1).GetWords());
        Assert.Equal("VISIBLE", word.Text);
        Assert.InRange(word.BoundingBox.Bottom, 30, 110);
    }

    private static string[] Gutter(Page page) => page.GetWords().Where(word => word.BoundingBox.Right < 40)
        .OrderByDescending(word => word.BoundingBox.Bottom).Select(word => word.Text).ToArray();
}
