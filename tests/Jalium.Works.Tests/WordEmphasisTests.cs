using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using PdfFile = UglyToad.PdfPig.PdfDocument;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using DocFormat = Jalium.Works.Engine.DocumentFormat;
using OpenXmlValidator = DocumentFormat.OpenXml.Validation.OpenXmlValidator;
using WordPackage = DocumentFormat.OpenXml.Packaging.WordprocessingDocument;

namespace Jalium.Works.Tests;

public sealed class WordEmphasisTests
{
    [Fact]
    public Task PublicSdkExamplePreservesSelectedText() => WordEmphasisExample.RunAsync(default);

    [Theory]
    [InlineData(TextEmphasisMark.Dot)]
    [InlineData(TextEmphasisMark.Comma)]
    [InlineData(TextEmphasisMark.Circle)]
    [InlineData(TextEmphasisMark.UnderDot)]
    public async Task PagePreviewPrintPngAndPdfMarkLettersButNeverWhitespace(TextEmphasisMark mark)
    {
        var paragraph = new TextParagraph(Guid.NewGuid(), [new("M M", new TextFormat(PointSize: 36) { Emphasis = mark })]);
        var paper = new PageSetup(230, 160, 18, 18, 18, 18);
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], paper));
        var preview = await WordSdk.OpenPagePreviewAsync(word);
        var page = await preview.RenderPageAsync(1, 2);
        AssertMarkBand(page.RgbaPixels.Span, page.PixelWidth, mark);
        using var png = new MemoryStream();
        await word.RenderPagePngAsync(png, new(Dpi: 180));
        var raster = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray()));
        AssertMarkBand(raster.Pixels.AsSpan(), raster.Width, mark);
        using var printPng = new MemoryStream();
        var print = preview.CreatePrintJob(new() { Paper = new(paper.Width, paper.Height), Margin = 0 });
        await print.RenderPagePngAsync(printPng, new(Dpi: 180));
        var drawn = RasterAssetDecoder.Decode(RasterAsset.Read(printPng.ToArray()));
        AssertMarkBand(drawn.Pixels.AsSpan(), drawn.Width, mark);

        var artifact = await preview.RenderPdfAsync("Emphasis");
        using var pdf = PdfFile.Open(artifact.Bytes);
        var first = pdf.GetPage(1);
        Assert.True(first.Paths.Count >= 2);
        Assert.Equal("MM", string.Concat(first.Letters.Select(letter => letter.Value)).Replace(" ", ""));
    }

    private static void AssertMarkBand(ReadOnlySpan<byte> rgba, int width, TextEmphasisMark mark)
    {
        var bands = new List<(int Top, int Bottom)>();
        int height = rgba.Length / (4 * width);
        for (int y = 0; y < height; y++)
        {
            bool ink = false;
            for (int x = 0; x < width && !ink; x++) ink = IsInk(rgba, width, x, y);
            if (!ink) continue;
            if (bands.Count == 0 || y > bands[^1].Bottom + 1) bands.Add((y, y));
            else bands[^1] = (bands[^1].Top, y);
        }
        Assert.Equal(2, bands.Count);
        var (top, bottom) = bands[mark == TextEmphasisMark.UnderDot ? 1 : 0];
        var text = bands[mark == TextEmphasisMark.UnderDot ? 0 : 1];
        Assert.True(bottom - top < (text.Bottom - text.Top) / 2);
        var spans = new List<(int Left, int Right)>();
        for (int x = 0; x < width; x++)
        {
            bool ink = false;
            for (int y = top; y <= bottom && !ink; y++) ink = IsInk(rgba, width, x, y);
            if (!ink) continue;
            if (spans.Count == 0 || x > spans[^1].Right + 1) spans.Add((x, x));
            else spans[^1] = (spans[^1].Left, x);
        }
        Assert.Equal(2, spans.Count);
        if (mark != TextEmphasisMark.Comma)
            foreach (var (left, right) in spans)
                Assert.Equal(mark != TextEmphasisMark.Circle, IsInk(rgba, width, (left + right) / 2, (top + bottom) / 2));

        static bool IsInk(ReadOnlySpan<byte> pixels, int width, int x, int y)
        {
            int offset = (y * width + x) * 4;
            return pixels[offset + 3] > 120 && pixels[offset] < 160;
        }
    }

    [Theory]
    [InlineData(DocFormat.Docx)]
    [InlineData(DocFormat.Works)]
    [InlineData(DocFormat.Odt)]
    public async Task NativeMarksRespectStyleInheritanceAndExplicitClear(DocFormat format)
    {
        var style = new TextCharacterStyle("Review", "核对", Properties: new() { Emphasis = TextEmphasisMark.Circle });
        var source = new TextFormat("Arial", 14, "#19513B") { CharacterStyleId = style.Id };
        var paragraph = new TextParagraph(Guid.NewGuid(), [
            new("甲", source), new("乙", source with { Emphasis = TextEmphasisMark.None }),
            new("丙", source with { Emphasis = TextEmphasisMark.Dot }),
            new("丁", source with { Emphasis = TextEmphasisMark.Comma }),
            new("戊", source with { Emphasis = TextEmphasisMark.Circle }),
            new("己", source with { Emphasis = TextEmphasisMark.UnderDot, Baseline = TextBaseline.Superscript })
        ]);
        var styles = TextStyleResolver.BuiltIn with { CharacterStyles = [style] };
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()) { Styles = styles });
        using var data = new MemoryStream();
        await word.SaveCopyAsync(data, format);
        if (format == DocFormat.Docx)
        {
            using var package = WordPackage.Open(new MemoryStream(data.ToArray()), false);
            Assert.Empty(new OpenXmlValidator().Validate(package).Select(issue => issue.Description));
            using var zip = new ZipArchive(new MemoryStream(data.ToArray()), ZipArchiveMode.Read);
            using var body = zip.GetEntry("word/document.xml")!.Open();
            XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
            var marks = XDocument.Load(body).Descendants(w + "em").Select(element => (string?)element.Attribute(w + "val"));
            Assert.Equal(["none", "dot", "comma", "circle", "underDot"], marks);
        }
        else if (format == DocFormat.Odt)
        {
            using var zip = new ZipArchive(new MemoryStream(data.ToArray()), ZipArchiveMode.Read);
            using var body = zip.GetEntry("content.xml")!.Open();
            XNamespace styleNs = "urn:oasis:names:tc:opendocument:xmlns:style:1.0";
            var values = XDocument.Load(body).Descendants(styleNs + "text-properties")
                .Attributes(styleNs + "text-emphasize").Select(item => item.Value).Order(StringComparer.Ordinal);
            Assert.Equal(["accent above", "circle above", "disc above", "disc below", "none"], values);
        }
        data.Position = 0;
        await using var copy = await WordSdk.OpenAsync(data, new WorksOpenOptions("marks" + DocumentStore.Extension(format)));
        var row = Assert.Single(WordSdk.GetDocument(copy).Paragraphs);
        Assert.Equal(paragraph.Text, row.Text);
        Assert.Equal(paragraph.Runs.Select(r => r.Format.Emphasis), row.Runs.Select(r => r.Format.Emphasis));
        Assert.Equal(TextEmphasisMark.Circle, WordSdk.GetEffectiveRunFormat(copy, row.Id, 0).Emphasis);
        Assert.Equal(TextEmphasisMark.None, WordSdk.GetEffectiveRunFormat(copy, row.Id, 1).Emphasis);
    }

    [Fact]
    public async Task SelectionAndUndoKeepTheOriginalTextAndMixedMarks()
    {
        var paragraph = new TextParagraph(Guid.NewGuid(), [new("核对", new() { Emphasis = TextEmphasisMark.Dot }), new("金额")]);
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        var layout = await WordSdk.GetPageTextLayoutAsync(word, 1);
        var selection = layout.SelectText([new(new(paragraph.Id, 1), new(paragraph.Id, 3))]);
        Assert.Null(WordSdk.InspectCharacterFormat(selection)!.Emphasis);
        Assert.Throws<ArgumentException>(() => WordSdk.ApplyCharacterFormat(word, selection, new() { Emphasis = (TextEmphasisMark)99 }));
        Assert.Equal(0, word.GetSnapshot().Revision);
        Assert.True(WordSdk.ApplyCharacterFormat(word, selection, new() { Emphasis = TextEmphasisMark.UnderDot }).Changed);
        var edited = Assert.Single(WordSdk.GetDocument(word).Paragraphs);
        Assert.Equal(paragraph.Text, edited.Text);
        Assert.Equal("对金", string.Concat(edited.Runs.Where(r => r.Format.Emphasis == TextEmphasisMark.UnderDot).Select(r => r.Text)));
        Assert.Throws<EditConflictException>(() => WordSdk.ApplyCharacterFormat(word, selection, new() { Emphasis = TextEmphasisMark.None }));
        Assert.True(word.Undo());
        Assert.Equal<TextRun>(paragraph.Runs, WordSdk.GetDocument(word).Paragraphs[0].Runs);
        Assert.False(word.Undo());
    }

    [Theory]
    [InlineData(TextEmphasisMark.Dot, "filled dot", "over")]
    [InlineData(TextEmphasisMark.Circle, "open circle", "over")]
    [InlineData(TextEmphasisMark.Comma, "filled sesame", "over")]
    [InlineData(TextEmphasisMark.UnderDot, "filled dot", "under")]
    public async Task HtmlKeepsMarksAsCssWithoutAppendingSymbols(TextEmphasisMark mark, string style, string position)
    {
        const string body = "复核 A1";
        var paragraph = new TextParagraph(Guid.NewGuid(), [new(body, new() { Emphasis = mark })]);
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        using var data = new MemoryStream();
        await word.SaveCopyAsync(data, DocFormat.Html);
        string html = System.Text.Encoding.UTF8.GetString(data.ToArray());
        Assert.Contains("text-emphasis-style:" + style, html);
        Assert.Contains("text-emphasis-position:" + position, html);
        data.Position = 0;
        await using var copy = await WordSdk.OpenAsync(data, new WorksOpenOptions("marks.html"));
        var row = Assert.Single(WordSdk.GetDocument(copy).Paragraphs);
        Assert.Equal(body, row.Text);
        Assert.All(row.Runs, r => Assert.Equal(mark, r.Format.Emphasis));
        Assert.DoesNotContain(word.PreviewSave(DocFormat.Odt).Notices, issue => issue.Code == "EXPORT-ODT-EMPHASIS");
        Assert.True(word.PreviewSave(DocFormat.Rtf).RequiresConfirmation);
    }

    [Theory]
    [InlineData("circle below", TextEmphasisMark.Circle)]
    [InlineData("dot below", TextEmphasisMark.UnderDot)]
    [InlineData("accent below", TextEmphasisMark.Comma)]
    public async Task OdtReportsApproximatedMarksAndKeepsTheBaseText(string native, TextEmphasisMark expected)
    {
        var paragraph = new TextParagraph(Guid.NewGuid(), [new("确认", new() { Emphasis = TextEmphasisMark.Dot })]);
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        using var data = new MemoryStream();
        await word.SaveCopyAsync(data, DocFormat.Odt);
        data.Position = 0;
        using (var package = new ZipArchive(data, ZipArchiveMode.Update, leaveOpen: true))
        {
            var entry = package.GetEntry("content.xml")!;
            using var stream = entry.Open();
            var xml = XDocument.Load(stream);
            XNamespace style = "urn:oasis:names:tc:opendocument:xmlns:style:1.0";
            Assert.Single(xml.Descendants(style + "text-properties").Attributes(style + "text-emphasize")).Value = native;
            stream.Position = 0;
            stream.SetLength(0);
            xml.Save(stream, System.Xml.Linq.SaveOptions.DisableFormatting);
        }
        data.Position = 0;
        await using var copy = await WordSdk.OpenAsync(data, new WorksOpenOptions("approximation.odt"));
        Assert.Contains(copy.Compatibility, issue => issue.Code == "ODT-EMPHASIS");
        var row = Assert.Single(WordSdk.GetDocument(copy).Paragraphs);
        Assert.Equal("确认", row.Text);
        Assert.Equal(expected, Assert.Single(row.Runs).Format.Emphasis);
    }
}
