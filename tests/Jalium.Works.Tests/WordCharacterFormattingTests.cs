using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using DocFormat = Jalium.Works.Engine.DocumentFormat;
using PdfFile = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class WordCharacterFormattingTests
{
    [Fact]
    public async Task FormatsDisjointBodyAndTableTextWithoutFlatteningDirectProperties()
    {
        var first = new TextFormat("Consolas", 13, "#246C50", Bold: true)
        { Highlight = TextHighlightColor.Yellow, Baseline = TextBaseline.Superscript };
        var second = new TextFormat("Georgia", 17, "#795637", Italic: true)
        { CharacterSpacing = -.35, Hidden = false };
        var paragraph = new TextParagraph(Guid.NewGuid(), [new("A😀B", first), new("CDE", second)]);
        var cellParagraph = new TextParagraph(Guid.NewGuid(), [new("cell body", second)]);
        var table = new TextTable(Guid.NewGuid(), paragraph.Id, [160], [new(Guid.NewGuid(), [new(Guid.NewGuid(), [cellParagraph])])]);
        var document = new TextDocument(Guid.NewGuid(), [paragraph], new()) { Tables = [table] };
        await using var word = WordSdk.FromDocument(document);
        var layout = await WordSdk.GetPageTextLayoutAsync(word, 1);
        var selection = layout.SelectText([Range(paragraph, 1, 5), Range(cellParagraph, 0, 4)]);
        var common = Assert.IsType<WordCharacterFormatChange>(WordSdk.InspectCharacterFormat(selection));
        Assert.Null(common.Font);
        Assert.Null(common.PointSize);
        Assert.Null(common.Bold);
        Assert.False(common.Underline);

        var changed = WordSdk.ApplyCharacterFormat(word, selection, new(Underline: true));
        Assert.True(changed.Changed);
        var result = WordSdk.GetDocument(word);
        var runs = result.Paragraphs[0].Runs;
        Assert.Equal(4, runs.Length);
        Assert.Equal(new TextRun("A", first), runs[0]);
        Assert.Equal(new TextRun("😀B", first with { Underline = true }), runs[1]);
        Assert.Equal(new TextRun("C", second with { Underline = true }), runs[2]);
        Assert.Equal(new TextRun("DE", second), runs[3]);
        Assert.Equal(new TextRun("cell", second with { Underline = true }), result.Tables[0].Rows[0].Cells[0].Paragraphs[0].Runs[0]);
        Assert.Throws<EditConflictException>(() => WordSdk.ApplyCharacterFormat(word, selection, new(Bold: true)));
        Assert.True(word.Undo());
        Assert.Equal<TextRun>(paragraph.Runs, WordSdk.GetDocument(word).Paragraphs[0].Runs);
        Assert.False(word.Undo());
    }

    [Theory]
    [InlineData(DocFormat.Docx)]
    [InlineData(DocFormat.Works)]
    public async Task WritesNativeRunAndInheritedCharacterProperties(DocFormat format)
    {
        var style = new TextCharacterStyle("Marked", "Marked", Properties: new TextStyleProperties(PointSize: 13.5, Bold: true)
        { Baseline = TextBaseline.Subscript, CharacterSpacing = 1.25, Highlight = TextHighlightColor.Cyan, Hidden = true });
        var explicitRun = new TextFormat("Arial", 12.5, "#234922", Bold: false, Italic: true)
        {
            CharacterStyleId = style.Id, ExplicitOverrides = TextFormatOverride.Bold, Baseline = TextBaseline.Superscript,
            CharacterSpacing = -.75, Highlight = TextHighlightColor.Yellow, Hidden = false
        };
        var paragraph = new TextParagraph(Guid.NewGuid(), [new("Native", explicitRun), new(" inherited", new TextFormat() { CharacterStyleId = style.Id })]);
        var styles = TextStyleResolver.BuiltIn with { CharacterStyles = [style] };
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()) { Styles = styles });
        await using var stream = new MemoryStream();
        await word.SaveCopyAsync(stream, format);
        if (format == DocFormat.Docx)
        {
            using var zip = new ZipArchive(new MemoryStream(stream.ToArray()), ZipArchiveMode.Read);
            using var xml = zip.GetEntry("word/document.xml")!.Open();
            XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
            var properties = XDocument.Load(xml).Descendants(w + "rPr").First(element => element.Element(w + "highlight") is not null);
            Assert.Equal("superscript", (string?)properties.Element(w + "vertAlign")?.Attribute(w + "val"));
            Assert.Equal("-15", (string?)properties.Element(w + "spacing")?.Attribute(w + "val"));
            Assert.Equal("yellow", (string?)properties.Element(w + "highlight")?.Attribute(w + "val"));
            Assert.Equal("0", (string?)properties.Element(w + "vanish")?.Attribute(w + "val"));
        }

        stream.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(stream, new WorksOpenOptions(format == DocFormat.Docx ? "format.docx" : "format.jwork"));
        var restored = Assert.Single(WordSdk.GetDocument(reopened).Paragraphs);
        var direct = restored.Runs[0].Format;
        Assert.Equal(explicitRun.Hidden, direct.Hidden);
        Assert.Equal(explicitRun.Baseline, direct.Baseline);
        Assert.Equal(explicitRun.Highlight, direct.Highlight);
        Assert.Equal(explicitRun.CharacterSpacing, direct.CharacterSpacing);
        Assert.True(direct.ExplicitOverrides.HasFlag(TextFormatOverride.Bold));
        var effective = WordSdk.GetEffectiveRunFormat(reopened, restored.Id, 1);
        Assert.Equal(style.Properties!.Baseline, effective.Baseline);
        Assert.Equal(style.Properties.CharacterSpacing, effective.CharacterSpacing);
        Assert.Equal(style.Properties.Highlight, effective.Highlight);
        Assert.True(effective.Hidden);
    }

    [Fact]
    public async Task HiddenTextCanBeRevealedInEditingAndIsExcludedFromStandardOutput()
    {
        var paragraph = new TextParagraph(Guid.NewGuid(),
            [new("Before "), new("SECRET", new TextFormat() { Hidden = true }), new(" after")]);
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new(420, 250, 30, 30, 30, 30)));
        var regular = await WordSdk.OpenPagePreviewAsync(word);
        var normal = await regular.RenderPageAsync(1);
        Assert.Empty(normal.TextLayout.GetSelectionBounds(new(paragraph.Id, 7), new(paragraph.Id, 13)));
        var reveal = await WordSdk.BuildPagePreviewAsync(word.GetSnapshot(), default, showHiddenText: true);
        var shown = await reveal.RenderPageAsync(1);
        Assert.Single(shown.TextLayout.GetSelectionBounds(new(paragraph.Id, 7), new(paragraph.Id, 13)));

        var exported = await regular.RenderPdfAsync("Hidden characters");
        using var pdf = PdfFile.Open(exported.Bytes);
        Assert.Contains("Before", pdf.GetPage(1).Text);
        Assert.DoesNotContain("SECRET", pdf.GetPage(1).Text);
        var print = reveal.CreatePrintJob();
        Assert.Equal(regular.PageCount, print.SourcePageCount);
    }

    [Fact]
    public async Task CharacterSpacingHighlightAndSuperscriptReachFixedGeometryAndOutput()
    {
        var plain = TextParagraph.Create("METRIC");
        var wide = new TextParagraph(Guid.NewGuid(), [new("METRIC", new TextFormat() { CharacterSpacing = 2.5, Highlight = TextHighlightColor.Cyan })]);
        var script = new TextParagraph(Guid.NewGuid(), [new("Ordinary "), new("Raised", new TextFormat(PointSize: 16) { Baseline = TextBaseline.Superscript })]);
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [plain, wide, script], new(420, 250, 30, 30, 30, 30)));
        var preview = await WordSdk.OpenPagePreviewAsync(word);
        var page = await preview.RenderPageAsync(1);
        var source = page.TextLayout.GetSelectionBounds(new(plain.Id, 0), new(plain.Id, 6)).Single();
        var tracked = page.TextLayout.GetSelectionBounds(new(wide.Id, 0), new(wide.Id, 6)).Single();
        Assert.True(tracked.Width >= source.Width + 12);
        Assert.True(ContainsCyan(page.RgbaPixels.Span));

        var artifact = await preview.RenderPdfAsync("Script alignment");
        using var pdf = PdfFile.Open(artifact.Bytes);
        var letters = pdf.GetPage(1).Letters;
        var normal = letters.First(letter => letter.Value == "O");
        var raised = letters.Last(letter => letter.Value == "R");
        Assert.True(raised.StartBaseLine.Y > normal.StartBaseLine.Y + 3);
    }

    [Fact]
    public async Task TracksTheOriginalRunAndRespectsFormattingProtection()
    {
        var paragraph = TextParagraph.Create("Revision target");
        var document = new TextDocument(Guid.NewGuid(), [paragraph], new()) { TrackTextRevisions = true };
        await using var word = WordSdk.FromDocument(document);
        var page = await WordSdk.GetPageTextLayoutAsync(word, 1);
        var changed = WordSdk.ApplyCharacterFormat(word, page.SelectText([Range(paragraph, 0, 8)]),
            new(Highlight: TextHighlightColor.Green, Baseline: TextBaseline.Subscript), "Editor");
        Assert.True(changed.Changed);
        var revision = Assert.Single(WordSdk.GetDocument(word).Revisions);
        Assert.Equal(TextRevisionKind.Formatting, revision.Kind);
        Assert.Equal(new TextRun("Revision", paragraph.Runs[0].Format), Assert.Single(revision.PreviousRuns));

        await using var protectedWord = WordSdk.FromDocument(document with
        { EditingProtection = new(TextEditingMode.None, RestrictFormatting: true) });
        var fixedPage = await WordSdk.GetPageTextLayoutAsync(protectedWord, 1);
        var selection = fixedPage.SelectText([Range(paragraph, 0, 8)]);
        var before = protectedWord.GetSnapshot();
        var denied = Assert.Throws<WorksSdkException>(() => WordSdk.ApplyCharacterFormat(protectedWord, selection, new(Bold: true)));
        Assert.IsType<UnauthorizedAccessException>(denied.InnerException);
        Assert.Same(before, protectedWord.GetSnapshot());
    }

    private static WordTextRange Range(TextParagraph paragraph, int start, int end) => new(new(paragraph.Id, start), new(paragraph.Id, end));

    private static bool ContainsCyan(ReadOnlySpan<byte> pixels)
    {
        for (int index = 0; index < pixels.Length; index += 4)
            if (pixels[index] == 0 && pixels[index + 1] == 255 && pixels[index + 2] == 255 && pixels[index + 3] == 255)
                return true;
        return false;
    }
}
