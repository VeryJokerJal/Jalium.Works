using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using SkiaSharp;
using UglyToad.PdfPig.Content;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;
using PdfDocument = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class WordTypographyTests
{
    private const float Points = 20, Margin = 24;

    [Theory]
    [InlineData("甲乙（丙丁", "甲乙（", "甲乙", "（丙丁")]
    [InlineData("甲乙丙）丁", "甲乙丙", "甲乙", "丙）丁")]
    [InlineData("甲乙丙……丁", "甲乙丙…", "甲乙", "丙……丁")]
    [InlineData("甲乙丙——丁", "甲乙丙—", "甲乙", "丙——丁")]
    public async Task ChineseMarksStayWithTheAdjacentText(string source, string nominalPrefix, string first, string second)
    {
        using var face = ChineseFont();
        using var font = new SKFont(face, Points);
        float width = Math.Max(font.MeasureText(nominalPrefix), font.MeasureText(second)) + 1;
        var snapshot = Snapshot(width, ParagraphAlignment.Left, new TextRun(source, new(face.FamilyName, Points)));
        var artifact = await DocumentOutput.RenderPdfAsync(snapshot, "Chinese line breaking");
        using var pdf = OpenLogicalText(artifact);
        Assert.Equal(new[] { first, second }, LineText(pdf));

        float nextWidth = width + Math.Max(font.MeasureText("）"), font.MeasureText("（"));
        var wider = Snapshot(nextWidth, ParagraphAlignment.Left, new TextRun(source, new(face.FamilyName, Points)));
        var widerResult = await DocumentOutput.RenderPdfAsync(wider, "Chinese line breaking at a wider measure");
        using var widerPdf = OpenLogicalText(widerResult);
        var widerLines = LineText(widerPdf);
        Assert.Equal(source, string.Concat(widerLines));
        Assert.True(widerLines[0].Length > first.Length);
        Assert.DoesNotContain(widerLines, line => "）…—".Contains(line[0]) || line.EndsWith('（'));
    }

    [Fact]
    public async Task PunctuationCompressionChangesTheFitWithoutOverlappingInk()
    {
        using var face = ChineseFont();
        using var font = new SKFont(face, Points);
        float leftAdvance = font.MeasureText("。", out var leftInk);
        font.MeasureText("）", out var rightInk);
        float compression = Math.Clamp(leftAdvance - leftInk.Right + rightInk.Left - Points * .06f, 0, Points / 2);
        Assert.True(compression > 2);
        const string source = "甲乙。）丙";
        var run = new TextRun(source, new(face.FamilyName, Points));
        float nominal = font.MeasureText(source);
        var compact = await DocumentOutput.RenderPdfAsync(Snapshot(nominal - compression / 2, ParagraphAlignment.Left, run), "Compressed punctuation");
        using var compactPdf = OpenLogicalText(compact);
        Assert.Equal([source], LineText(compactPdf));
        var marks = compactPdf.GetPage(1).Letters.Where(letter => letter.Value is "。" or "）").ToArray();
        Assert.InRange(marks[1].StartBaseLine.X - marks[0].StartBaseLine.X, leftAdvance - compression - .25, leftAdvance - compression + .25);
        Assert.True(marks[0].StartBaseLine.X + leftInk.Right < marks[1].StartBaseLine.X + rightInk.Left);

        var tight = await DocumentOutput.RenderPdfAsync(Snapshot(nominal - compression - 1, ParagraphAlignment.Left, run), "Narrow compressed punctuation");
        using var tightPdf = OpenLogicalText(tight);
        Assert.Equal(new[] { "甲乙。）", "丙" }, LineText(tightPdf));
    }

    [Fact]
    public async Task MixedScriptUsesQuarterEmSpacingAndKeepsWordsIntact()
    {
        using var face = ChineseFont();
        using var font = new SKFont(face, Points);
        var style = new TextFormat(face.FamilyName, Points);
        var mixed = Snapshot(250, ParagraphAlignment.Left, new TextRun("甲", style), new TextRun("AB乙14丙 甲 AB", style));
        var result = await DocumentOutput.RenderPdfAsync(mixed, "Mixed-script spacing");
        using var pdf = OpenLogicalText(result);
        var letters = pdf.GetPage(1).Letters.Where(letter => letter.Value != " ").ToArray();
        Assert.Equal("甲AB乙14丙甲AB", string.Concat(letters.Select(letter => letter.Value)));
        CheckGap(0, "甲", Points / 4);
        CheckGap(1, "A", 0);
        CheckGap(2, "B", Points / 4);
        CheckGap(3, "乙", Points / 4);
        CheckGap(4, "1", 0);
        CheckGap(5, "4", Points / 4);
        CheckGap(7, "甲", font.MeasureText(" "));

        float limit = font.MeasureText("甲AB") + Points / 4 + 1;
        var narrow = Snapshot(limit, ParagraphAlignment.Left, new TextRun("甲ABC乙", style));
        var narrower = await DocumentOutput.RenderPdfAsync(narrow, "Mixed-script word wrapping");
        using var narrowPdf = OpenLogicalText(narrower);
        Assert.Equal(new[] { "甲", "ABC", "乙" }, LineText(narrowPdf));

        void CheckGap(int index, string glyph, float gap)
        {
            double advance = letters[index + 1].StartBaseLine.X - letters[index].StartBaseLine.X;
            double expected = font.MeasureText(glyph) + gap;
            Assert.InRange(advance, expected - .25, expected + .25);
        }
    }

    [Fact]
    public async Task ChineseJustificationExpandsSoftLinesAndMatchesPngPositions()
    {
        using var face = ChineseFont();
        using var font = new SKFont(face, Points);
        var regular = new TextFormat(face.FamilyName, Points);
        float width = font.MeasureText("甲乙丙") + 8;
        var snapshot = Snapshot(width, ParagraphAlignment.Justify, new TextRun("甲乙", regular),
            new TextRun("丙", regular with { Color = "#CC2233" }), new TextRun("丁戊", regular));
        var result = await DocumentOutput.RenderPdfAsync(snapshot, "Chinese justification");
        using var pdf = OpenLogicalText(result);
        var lines = Lines(pdf);
        Assert.Equal(new[] { "甲乙丙", "丁戊" }, LineText(pdf));
        double x = lines[0][2].StartBaseLine.X;
        double right = Margin + width;
        Assert.InRange(x + font.MeasureText("丙"), right - .25, right + .25);
        double lastLineAdvance = lines[1][1].StartBaseLine.X - lines[1][0].StartBaseLine.X;
        Assert.InRange(lastLineAdvance, font.MeasureText("丁") - .25, font.MeasureText("丁") + .25);

        using var stream = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(snapshot, stream, new PngPageOptions(Dpi: 144));
        using var bitmap = SKBitmap.Decode(stream.ToArray());
        int left = bitmap.Width, end = -1;
        for (int row = 0; row < bitmap.Height; row++)
        for (int column = 0; column < bitmap.Width; column++)
        {
            var pixel = bitmap.GetPixel(column, row);
            if (pixel.Red < pixel.Green + 90) continue;
            left = Math.Min(left, column);
            end = Math.Max(end, column);
        }
        font.MeasureText("丙", out var ink);
        Assert.InRange(left / 2.0, x + ink.Left - 2, x + ink.Left + 2);
        Assert.InRange(end / 2.0, x + ink.Right - 2, x + ink.Right + 2);
    }

    [Theory]
    [InlineData(EngineFormat.Docx)]
    [InlineData(EngineFormat.Works)]
    public async Task NativeTypographyOptionsRoundTripAndApplyIndependently(EngineFormat format)
    {
        using var face = ChineseFont();
        using var font = new SKFont(face, Points);
        var regular = new TextFormat(face.FamilyName, Points);
        float width = font.MeasureText("甲乙丙") + 2;
        TextTypography options = new(UseKinsoku: false, SpaceLatin: false, SpaceDigits: true);
        var document = new TextDocument(Guid.NewGuid(),
            [new TextParagraph(Guid.NewGuid(), [new TextRun("甲乙丙）丁", regular)]),
                new TextParagraph(Guid.NewGuid(), [new TextRun("甲A\n乙2", regular)]),
                new TextParagraph(Guid.NewGuid(), [new TextRun("甲。）", regular)])],
            new PageSetup(width + Margin * 2, 245, Margin, Margin, Margin, Margin))
        {
            HeaderFooter = new PageHeaderFooter(EvenHeader: new RunningPageText("Even"), DifferentEvenPages: true)
        };
        await using var session = WordSdk.FromDocument(document);
        var baseline = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Document default CJK typography");
        using var defaultPdf = OpenLogicalText(baseline);
        Assert.Equal("甲乙", LineText(defaultPdf)[0]);

        Assert.True(WordSdk.SetEastAsianTypography(session, [document.Paragraphs[0].Id, document.Paragraphs[1].Id],
            useKinsoku: TextTypographyChange.Disabled, spaceLatin: TextTypographyChange.Disabled,
            spaceDigits: TextTypographyChange.Enabled, punctuationCompression: TextPunctuationCompressionChange.None).Changed);
        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, format);
        if (format == EngineFormat.Docx)
        {
            using var native = WordprocessingDocument.Open(new MemoryStream(stream.ToArray()), false);
            Assert.Empty(new OpenXmlValidator().Validate(native));
            Assert.Equal("doNotCompress", native.MainDocumentPart!.DocumentSettingsPart!.Settings!
                .GetFirstChild<DocumentFormat.OpenXml.Wordprocessing.CharacterSpacingControl>()?.Val?.InnerText);
        }
        stream.Position = 0;
        await using var restored = await WordSdk.OpenAsync(stream, new WorksOpenOptions("typography" + DocumentStore.Extension(format)));
        Assert.Empty(restored.Compatibility);
        var restoredDocument = WordSdk.GetDocument(restored);
        Assert.Equal(TextPunctuationCompression.None, restoredDocument.PunctuationCompression);
        Assert.True(restoredDocument.HeaderFooter!.DifferentEvenPages);
        Assert.Equal(options, restoredDocument.Paragraphs[0].Typography);
        Assert.Equal(options, restoredDocument.Paragraphs[1].Typography);
        Assert.Null(restoredDocument.Paragraphs[2].Typography);

        var result = await DocumentOutput.RenderPdfAsync(restored.GetSnapshot(), "Native compatibility options");
        using var pdf = OpenLogicalText(result);
        Assert.Equal(new[] { "甲乙丙", "）丁", "甲A", "乙2", "甲。）" }, LineText(pdf));
        var lines = Lines(pdf);
        AssertAdvance(lines[2], 0, font.MeasureText("甲"));
        AssertAdvance(lines[3], 0, font.MeasureText("乙") + Points / 4);
        AssertAdvance(lines[4], 1, font.MeasureText("。"));

        static void AssertAdvance(Letter[] letters, int index, float width)
        {
            double advance = letters[index + 1].StartBaseLine.X - letters[index].StartBaseLine.X;
            Assert.InRange(advance, width - .25, width + .25);
        }
    }

    [Fact]
    public async Task EastAsianTypographyAppliesSelectedOverridesAndDocumentCompressionInOneUndo()
    {
        var first = TextParagraph.Create("甲A1") with
        {
            Typography = new(UseKinsoku: true, SpaceLatin: true) { SnapToGrid = false }
        };
        var second = TextParagraph.Create("乙B2") with
        {
            Typography = new(UseKinsoku: false, SpaceLatin: false, SpaceDigits: false) { SnapToGrid = true }
        };
        var other = TextParagraph.Create("丙C3") with { Typography = new(UseKinsoku: false, SpaceDigits: false) };
        var document = new TextDocument(Guid.NewGuid(), [first, second, other], new())
        {
            PunctuationCompression = TextPunctuationCompression.PunctuationAndKana
        };
        await using var session = WordSdk.FromDocument(document);
        var revision = session.GetSnapshot().Revision;
        var edit = WordSdk.SetEastAsianTypography(session, [first.Id, second.Id],
            useKinsoku: TextTypographyChange.Default, spaceDigits: TextTypographyChange.Enabled,
            punctuationCompression: TextPunctuationCompressionChange.None, expectedRevision: revision);
        Assert.True(edit.Changed);
        Assert.Equal(revision + 1, edit.Revision);

        var updated = WordSdk.GetDocument(session);
        Assert.Equal(new TextTypography(SpaceLatin: true, SpaceDigits: true) { SnapToGrid = false }, updated.Paragraphs[0].Typography);
        Assert.Equal(new TextTypography(SpaceLatin: false, SpaceDigits: true) { SnapToGrid = true }, updated.Paragraphs[1].Typography);
        Assert.Equal(other, updated.Paragraphs[2]);
        Assert.Equal(TextPunctuationCompression.None, updated.PunctuationCompression);

        Assert.True(session.Undo());
        Assert.Equal(document, WordSdk.GetDocument(session));
        Assert.False(session.Undo());
        Assert.True(session.Redo());
        Assert.Equal(updated, WordSdk.GetDocument(session));

        var conflict = Assert.Throws<WorksSdkException>(() => WordSdk.SetEastAsianTypography(session, [first.Id],
            spaceLatin: TextTypographyChange.Disabled, expectedRevision: revision));
        Assert.Equal("REVISION_CONFLICT", conflict.Diagnostic.Code);
        Assert.Equal(updated, WordSdk.GetDocument(session));

        Assert.True(WordSdk.SetEastAsianTypography(session, [],
            punctuationCompression: TextPunctuationCompressionChange.Default).Changed);
        Assert.Null(WordSdk.GetDocument(session).PunctuationCompression);
        Assert.Equal(updated.Paragraphs, WordSdk.GetDocument(session).Paragraphs);
    }

    [Fact]
    public async Task ProtectedWordDocumentRejectsEastAsianTypographyChangesWithoutMutating()
    {
        var paragraph = TextParagraph.Create("甲A1");
        var document = new TextDocument(Guid.NewGuid(), [paragraph], new())
        {
            EditingProtection = new(TextEditingMode.ReadOnly)
        };
        await using var session = WordSdk.FromDocument(document);
        var initial = session.GetSnapshot();
        var denied = Assert.Throws<WorksSdkException>(() => WordSdk.SetEastAsianTypography(session, [paragraph.Id],
            spaceLatin: TextTypographyChange.Disabled, punctuationCompression: TextPunctuationCompressionChange.None));
        Assert.Equal("PERMISSION_DENIED", denied.Diagnostic.Code);
        Assert.Same(initial, session.GetSnapshot());
        Assert.False(session.Undo());
    }

    [Fact]
    public async Task AnIdeographAndItsRadicalKeepDistinctLogicalPdfText()
    {
        using var face = ChineseFont();
        using var font = new SKFont(face, Points);
        const string text = "甲乙丙⼄丁";
        var paragraph = new TextParagraph(Guid.NewGuid(), [new TextRun(text, new TextFormat(face.FamilyName, Points))]);
        var document = new TextDocument(Guid.NewGuid(), [paragraph], new PageSetup(360, 240, Margin, Margin, Margin, Margin))
        {
            PageDecorations = new TextPageDecorations()
        };
        var artifact = await DocumentOutput.RenderPdfAsync(new(0, document), "Logical CJK text");
        Assert.Null(artifact.RendererVersion);
        Assert.Equal(text, await DocumentOutput.ReadPdfTextAsync([.. artifact.Bytes], 1));
        using var pdf = OpenLogicalText(artifact);
        var letters = Assert.Single(Lines(pdf));
        Assert.Equal(text, string.Concat(letters.Select(letter => letter.Value)));
        Assert.Equal(text.Length, letters.Length);
        Assert.InRange(letters[2].StartBaseLine.X - letters[1].StartBaseLine.X, font.MeasureText("乙") - .25, font.MeasureText("乙") + .25);
        Assert.InRange(letters[4].StartBaseLine.X - letters[3].StartBaseLine.X, font.MeasureText("⼄") - .25, font.MeasureText("⼄") + .25);
    }

    private static PdfDocument OpenLogicalText(PdfArtifact artifact) =>
        PdfDocument.Open(artifact.Bytes, new UglyToad.PdfPig.ParsingOptions { UseActualText = true });

    private static SKTypeface ChineseFont() => SKFontManager.Default.MatchCharacter("Microsoft YaHei", SKFontStyle.Normal, ["zh-CN"], '甲')
        ?? throw new InvalidOperationException("Chinese layout fixtures require a Simplified Chinese system font.");

    private static DocumentSnapshot Snapshot(float contentWidth, ParagraphAlignment alignment, params TextRun[] runs)
    {
        var paragraph = new TextParagraph(Guid.NewGuid(), [.. runs], Alignment: alignment);
        return DocumentSession.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph],
            new PageSetup(contentWidth + Margin * 2, 180, Margin, Margin, Margin, Margin))).Snapshot;
    }

    private static Letter[][] Lines(PdfDocument pdf) => pdf.GetPage(1).Letters
        .GroupBy(letter => Math.Round(letter.StartBaseLine.Y, 2)).OrderByDescending(line => line.Key)
        .Select(line => line.OrderBy(letter => letter.StartBaseLine.X).ToArray()).ToArray();

    private static string[] LineText(PdfDocument pdf) => Lines(pdf)
        .Select(line => string.Concat(line.Select(letter => letter.Value))).ToArray();
}
