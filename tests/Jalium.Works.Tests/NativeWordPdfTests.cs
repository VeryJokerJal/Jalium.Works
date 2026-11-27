using System.Collections.Immutable;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using PdfReader = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class NativeWordPdfTests
{
    [Theory]
    [InlineData("Nirmala UI", "Noto Sans Gurmukhi", "ਪੰਜਾਬੀ ਭਾਸ਼ਾ")]
    [InlineData("Nirmala UI", "Noto Sans Gujarati", "ગુજરાતી ભાષા")]
    [InlineData("Nirmala UI", "Noto Sans Tamil", "தமிழ் மொழி கொடி")]
    [InlineData("Myanmar Text", null, "မြန်မာစာ")]
    public async Task FixedWordExportKeepsShapedTextAndSelection(string windowsFamily, string? linuxFamily, string text)
    {
        bool windows = OperatingSystem.IsWindows();
        if (!windows && (linuxFamily is null || !LinuxFontIdentity.TryCreate(out var fonts) ||
            fonts.Match(linuxFamily, false, false) is null)) return;
        string family = windows ? windowsFamily : linuxFamily!;
        var snapshot = new DocumentSnapshot(5, new TextDocument(Guid.NewGuid(),
            [new(Guid.NewGuid(), [new(text, new(family, 21))])], new PageSetup(420, 180, 30, 30, 30, 30)));
        var rendered = await DocumentOutput.RenderPdfWithEnvironmentAsync(snapshot, "Shaped text");
        Assert.Equal(DocumentOutput.NativeWordManagedPdfVersion, rendered.RendererVersion);
        Assert.Contains(rendered.Environment!.Fonts, font => font.ResolvedFamily == family);
        Assert.Contains(text, await DocumentOutput.ReadPdfTextAsync([.. rendered.Bytes], 1));
        Assert.True(NativePdfStructure.TryReadSearchPages(rendered.Bytes, 1, out _, default));
        Assert.NotEmpty(Assert.Single(Assert.Single((await DocumentOutput.SearchPdfTextAsync([.. rendered.Bytes], text)).Hits).Occurrences).Bounds);

        var options = new PngPageOptions(Dpi: 144, Clip: new(25, 25, 280, 65), Background: PngBackground.Transparent);
        Assert.NotNull(DocumentOutput.PrepareManagedWordPng(snapshot, (TextDocument)snapshot.Document, options, null, default));
        using var png = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(snapshot, png, options);
        var pixels = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray())).Pixels;
        Assert.True(pixels.Where((value, index) => index % 4 == 3 && value > 100).Count() > 100);
    }

    [Fact]
    public async Task ManagedWordListPreservesNumberedAndBulletMarkersInPdfAndPng()
    {
        bool linux = LinuxFontIdentity.TryCreate(out var fonts) && fonts.Match("DejaVu Sans", false, false) is not null;
        if (!OperatingSystem.IsWindows() && !linux) return;
        string family = linux ? "DejaVu Sans" : "Arial";
        var decimalStyle = new TextListStyle(Guid.NewGuid(), [new(0, TextListFormat.Decimal, "%1.", Start: 4, MarkerFont: family)]);
        var bulletStyle = new TextListStyle(Guid.NewGuid(), [new(0, TextListFormat.Bullet, "•", MarkerFont: family)]);
        var numbered = new TextListInstance(Guid.NewGuid(), decimalStyle.Id, []);
        var bullets = new TextListInstance(Guid.NewGuid(), bulletStyle.Id, []);
        var document = new TextDocument(Guid.NewGuid(), [Item("First decision", numbered), Item("Second decision", numbered),
            Item("Supporting detail", bullets)], new PageSetup(360, 300, 32, 32, 32, 32))
        {
            ListStyles = [decimalStyle, bulletStyle], Lists = [numbered, bullets]
        };
        var snapshot = new DocumentSnapshot(2, document);
        var pdf = await Render(document);
        Assert.Equal(DocumentOutput.NativeWordManagedPdfVersion, pdf.RendererVersion);
        var old = await Render(document with { PageDecorations = new TextPageDecorations() });
        AssertSameGlyphBaselines(old, pdf);
        string copied = await DocumentOutput.ReadPdfTextAsync([.. pdf.Bytes], 1);
        Assert.Contains("4. First decision", copied);
        Assert.Contains("5. Second decision", copied);
        Assert.Contains("• Supporting detail", copied);

        var options = new PngPageOptions(Dpi: 144, Clip: new(45, 30, 19, 80), Background: PngBackground.Transparent);
        Assert.NotNull(DocumentOutput.PrepareManagedWordPng(snapshot, document, options, null, default));
        using var png = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(snapshot, png, options);
        var raster = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray()));
        Assert.True(raster.Pixels.Where((value, index) => index % 4 == 3 && value > 100).Count() > 30);

        TextParagraph Item(string text, TextListInstance list) =>
            new(Guid.NewGuid(), [new(text, new(family, 12))]) { Numbering = new(list.Id, 0) };
    }

    [Fact]
    public async Task ManagedTablePdfPreservesMergedHeaderAndSplitRowPagination()
    {
        if (!CanUseManagedTableFonts()) return;
        var document = WordTableFixture(wide: false);
        var native = await Render(document);
        var legacy = await Render(document with { PageDecorations = new TextPageDecorations() });
        Assert.Equal(DocumentOutput.NativeWordManagedPdfVersion, native.RendererVersion);
        Assert.Null(legacy.RendererVersion);
        Assert.True(native.PageCount > 1);
        AssertSameGlyphBaselines(legacy, native);

        var found = Assert.Single(await DocumentOutput.FindPdfAsync([.. native.Bytes], "Bold line. clean print"));
        Assert.Equal(1, found.PageNumber);
        for (int page = 1; page <= native.PageCount; page++)
            Assert.Contains("Hello.", await DocumentOutput.ReadPdfTextAsync([.. native.Bytes], page));
    }

    [Fact]
    public async Task ManagedWordInlinePicturesKeepSearchableCaptionsPaginationAndSoftMask()
    {
        if (!OperatingSystem.IsWindows() && (!LinuxFontIdentity.TryCreate(out var fonts) ||
            fonts.Match("DejaVu Sans", isBold: false, italic: false) is null)) return;
        string family = OperatingSystem.IsWindows() ? "Arial" : "DejaVu Sans";
        byte[] colors = Enumerable.Range(0, 16).SelectMany(index => index % 4 == 0 ? new byte[] { 223, 31, 45, 255 } :
            index < 8 ? new byte[] { 38, 150, 75, 255 } : new byte[] { 40, 100, 220, 160 }).ToArray();
        var asset = RasterAsset.Read(PngPageWriter.EncodeRgba(4, 4, colors));
        var jpeg = RasterAsset.Read(Convert.FromBase64String(NativeRasterDecoderTests.ProgressiveRgb));
        var firstPicture = new TextPicture(Guid.NewGuid(), asset.Id, 64, 52, new(.25, 0, 0, 0), Rotation: 90);
        var secondPicture = new TextPicture(Guid.NewGuid(), jpeg.Id, 30, 42);
        const string firstCaption = "Delivery photo";
        const string secondCaption = "Repeat photo";
        var first = Paragraph(firstPicture, secondPicture, firstCaption);
        var second = Paragraph(firstPicture with { Id = Guid.NewGuid(), Rotation = 0 },
            secondPicture with { Id = Guid.NewGuid(), Crop = new(2d / 9, 2.5 / 11, 1d / 9, 1.25 / 11) }, secondCaption);
        var doc = new TextDocument(Guid.NewGuid(), [first, second], new(260, 170, 22, 22, 22, 22))
        {
            Assets = ImmutableDictionary<Guid, RasterAsset>.Empty.Add(asset.Id, asset).Add(jpeg.Id, jpeg),
            SectionBreaks = [new(first.Id)]
        };

        var native = await Render(doc);
        Assert.Equal(DocumentOutput.NativeWordManagedPdfVersion, native.RendererVersion);
        Assert.Equal(2, native.PageCount);
        using var reader = PdfReader.Open(native.Bytes);
        var firstImages = reader.GetPage(1).GetImages().ToArray();
        var secondImages = reader.GetPage(2).GetImages().ToArray();
        Assert.Equal(2, firstImages.Length);
        Assert.Equal(2, secondImages.Length);
        var one = Assert.Single(firstImages, image => image.WidthInSamples == 3 && image.HeightInSamples == 4);
        var two = Assert.Single(secondImages, image => image.WidthInSamples == 3 && image.HeightInSamples == 4);
        Assert.Equal(one.RawBytes.ToArray(), two.RawBytes.ToArray());
        var encoded = Assert.Single(firstImages, image => image.WidthInSamples == 9 && image.HeightInSamples == 11);
        Assert.Equal(jpeg.Bytes.ToArray(), encoded.RawBytes.ToArray());
        Assert.Single(secondImages, image => image.WidthInSamples == 6 && image.HeightInSamples == 8);
        Assert.Contains("/SMask", Encoding.Latin1.GetString(native.Bytes));

        var legacy = await Render(doc with { PageDecorations = new TextPageDecorations() });
        Assert.Null(legacy.RendererVersion);
        AssertSameGlyphBaselines(legacy, native);
        Assert.Contains(firstCaption, await DocumentOutput.ReadPdfTextAsync([.. native.Bytes], 1));
        var match = Assert.Single(await DocumentOutput.FindPdfAsync([.. native.Bytes], secondCaption));
        Assert.Equal(2, match.PageNumber);

        TextParagraph Paragraph(TextPicture firstImage, TextPicture secondImage, string caption) =>
            new(Guid.NewGuid(), [TextRun.FromPicture(firstImage), TextRun.FromPicture(secondImage), new TextRun(caption, new(family, 10.5))]);
    }

    [Fact]
    public async Task BodyPdfUsesNativeWriterAndKeepsTheExistingLinePositions()
    {
        string family = OperatingSystem.IsWindows() ? "Arial" : "DejaVu Sans";
        var plain = new TextFormat(family, 12, "#224934");
        var heading = new TextFormat(family, 17, "#243F78", Bold: true, Underline: true);
        var title = new TextParagraph(Guid.NewGuid(), [new("Quarterly review", heading)], Alignment: ParagraphAlignment.Center);
        var body = new TextParagraph(Guid.NewGuid(), [new(
            "The delivery forecast remains within plan. Updated estimates now include approved work, and the reporting period ends this Friday.", plain)],
            Alignment: ParagraphAlignment.Justify);
        var paragraphs = new[] { title }.Concat(Enumerable.Range(0, 14).Select(index => body with
        {
            Id = Guid.NewGuid(),
            Runs = [.. body.Runs, new TextRun($" Reference {index + 1}.", plain)]
        }));
        var document = new TextDocument(Guid.NewGuid(), [.. paragraphs], new(260, 205, 24, 26, 24, 26))
        {
            PageBackgroundColor = "#FBFBF3"
        };
        var native = await Render(document);
        Assert.Contains(native.RendererVersion, new[] { DocumentOutput.NativeWordPdfVersion, DocumentOutput.NativeWordManagedPdfVersion });
        Assert.Null(native.GraphicsPageSize);
        Assert.True(native.PageCount > 1);
        var legacy = await Render(document with { PageDecorations = new TextPageDecorations() });
        Assert.Null(legacy.RendererVersion);
        AssertSameGlyphBaselines(legacy, native);
    }

    [Fact]
    public async Task ManagedExporterRecordsTheEmbeddedFaceAndActualGlyphBaselines()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string family = "Arial";
        const string value = "Delivery 2 — signed.";
        var paragraph = new TextParagraph(Guid.NewGuid(), [new TextRun(value, new TextFormat(family, 12, Bold: true, Italic: true))]);
        var snapshot = new DocumentSnapshot(6, new TextDocument(Guid.NewGuid(), [paragraph], new()));
        var settings = new FixedPageSettings(new(2026, 11, 27, 9, 0, 0, TimeSpan.Zero), "en-US", "UTC");
        var result = await DocumentOutput.RenderPdfWithEnvironmentAsync(snapshot, "Managed font", settings);
        Assert.Equal(DocumentOutput.NativeWordManagedPdfVersion, result.RendererVersion);
        Assert.Equal(6, result.Revision);
        var info = Assert.Single(result.Environment!.Fonts);
        Assert.Equal(family, info.ResolvedFamily);
        Assert.True(info.RequestedBold && info.RequestedItalic);
        Assert.Equal(FixedPageFontIssue.None, info.Issues);
        Assert.Matches("^[0-9A-F]{64}$", info.Fingerprint!.Sha256);

        var recorded = Assert.Single(result.WordGeometry!);
        using var oracle = PdfReader.Open(result.Bytes);
        var parsed = oracle.GetPage(1);
        Assert.Equal((parsed.Width, parsed.Height), (recorded.Width, recorded.Height));
        Assert.Equal(value, string.Concat(recorded.Glyphs.Select(glyph => glyph.Value)));
        var expected = parsed.Letters.Where(letter => !string.IsNullOrWhiteSpace(letter.Value)).ToArray();
        var actual = recorded.Glyphs.Where(glyph => !string.IsNullOrWhiteSpace(glyph.Value)).ToArray();
        Assert.Equal(expected.Select(letter => letter.Value), actual.Select(glyph => glyph.Value));
        for (int index = 0; index < expected.Length; index++)
        {
            Assert.InRange(actual[index].X - expected[index].StartBaseLine.X, -.01, .01);
            Assert.InRange(actual[index].Baseline - expected[index].StartBaseLine.Y, -.01, .01);
        }
        var replay = await DocumentOutput.RenderPdfWithEnvironmentAsync(snapshot, "Second export", settings);
        Assert.True(result.Environment.Matches(replay.Environment!));
    }

    [Fact]
    public async Task ManagedWordPdfSubsetsLargeChineseFacesWithoutChangingPageLayout()
    {
        if (!OperatingSystem.IsWindows()) return;
        string fonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        if (!File.Exists(Path.Combine(fonts, "msyh.ttc")) || !File.Exists(Path.Combine(fonts, "msyhbd.ttc"))) return;
        const string face = "Microsoft YaHei";
        var title = new TextParagraph(Guid.NewGuid(), [new("交付审阅记录", new(face, 18, Bold: true))]);
        const string body = "跨平台办公套件保留分页、字形坐标和中文文本。Résumé";
        var paragraph = new TextParagraph(Guid.NewGuid(), [new(body, new(face, 12))]);
        var document = new TextDocument(Guid.NewGuid(), [title, paragraph], new(420, 270, 20, 24, 20, 24));
        var native = await Render(document);
        Assert.Equal(DocumentOutput.NativeWordManagedPdfVersion, native.RendererVersion);
        Assert.InRange(native.Bytes.Length, 1, 1_000_000);
        Assert.Contains(body, await DocumentOutput.ReadPdfTextAsync([.. native.Bytes], 1));
        Assert.Single(await DocumentOutput.FindPdfAsync([.. native.Bytes], "办公套件"));
        var legacy = await Render(document with { PageDecorations = new TextPageDecorations() });
        AssertSameGlyphBaselines(legacy, native);
    }

    [Fact]
    public async Task RunningBandsKeepPageFieldsBlankSheetsAndGlyphBaselines()
    {
        TextParagraph[] paragraphs =
        [
            TextParagraph.Create("Body alpha"), TextParagraph.Create("Body beta"), TextParagraph.Create("Body gamma"),
            TextParagraph.Create("Body delta"), TextParagraph.Create("Body epsilon")
        ];
        var page = new PageSetup(260, 205, 24, 34, 30, 46);
        var document = new TextDocument(Guid.NewGuid(), [.. paragraphs], page)
        {
            HeaderFooter = new(
                Header: new("Regular {PAGE} of {NUMPAGES}"),
                Footer: new("Bottom {PAGE}/{NUMPAGES}\nSecond footer line", ParagraphAlignment.Right),
                FirstHeader: new("First {PAGE} of {NUMPAGES}\nClipped header line", ParagraphAlignment.Center),
                FirstFooter: new("First footer {PAGE}/{NUMPAGES}", ParagraphAlignment.Center),
                EvenHeader: new("Even {PAGE} of {NUMPAGES}", ParagraphAlignment.Right),
                EvenFooter: new("Even footer {PAGE}/{NUMPAGES}"),
                DifferentFirstPage: true, DifferentEvenPages: true, HeaderDistance: 20, FooterDistance: 18),
            SectionBreaks =
            [
                new(paragraphs[0].Id), new(paragraphs[1].Id),
                new(paragraphs[2].Id, TextSectionStart.OddPage, page with { Width = 301 },
                    new(FirstHeader: new("Restart {PAGE} of {NUMPAGES}", ParagraphAlignment.Center),
                        DifferentFirstPage: true, HeaderDistance: 20, FooterDistance: 18), PageNumberStart: 20),
                new(paragraphs[3].Id)
            ]
        };
        var native = await Render(document);
        Assert.Contains(native.RendererVersion, new[] { DocumentOutput.NativeWordPdfVersion, DocumentOutput.NativeWordManagedPdfVersion });
        Assert.Equal(6, native.PageCount);
        var legacy = await Render(document with { PageDecorations = new TextPageDecorations() });
        Assert.Null(legacy.RendererVersion);
        AssertSameGlyphBaselines(legacy, native);

        var first = await DocumentOutput.ReadPdfTextAsync([.. native.Bytes], 1);
        Assert.Contains("First 1 of 6", first);
        Assert.Contains("First footer 1/6", first);
        Assert.DoesNotContain("Clipped header line", first);
        var even = await DocumentOutput.ReadPdfTextAsync([.. native.Bytes], 2);
        Assert.Contains("Even 2 of 6", even);
        Assert.Contains("Even footer 2/6", even);
        var odd = await DocumentOutput.ReadPdfTextAsync([.. native.Bytes], 3);
        Assert.Contains("Regular 3 of 6", odd);
        Assert.Contains("Bottom 3/6", odd);
        Assert.Contains("Second footer line", odd);
        Assert.True(string.IsNullOrWhiteSpace(await DocumentOutput.ReadPdfTextAsync([.. native.Bytes], 4)));
        var restart = await DocumentOutput.ReadPdfTextAsync([.. native.Bytes], 5);
        Assert.Contains("Restart 20 of 6", restart);
        Assert.Contains("First footer 20/6", restart);
        Assert.Contains("Regular 21 of 6", await DocumentOutput.ReadPdfTextAsync([.. native.Bytes], 6));
        Assert.Single(await DocumentOutput.FindPdfAsync([.. native.Bytes], "Restart 20 of 6"));
    }

    [Fact]
    public async Task BidirectionalRunningBandsRemainSearchable()
    {
        var body = TextParagraph.Create("Release notes");
        var document = new TextDocument(Guid.NewGuid(), [body], new());
        var withBand = document with { HeaderFooter = new(new("Review — العربية — {PAGE}")) };
        var pdf = await Render(withBand);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(DocumentOutput.NativeWordManagedPdfVersion, pdf.RendererVersion);
            Assert.Contains("Review — العربية — 1", await DocumentOutput.ReadPdfTextAsync([.. pdf.Bytes], 1));
        }
        Assert.Single(await DocumentOutput.FindPdfAsync([.. pdf.Bytes], "Review"));
    }

    [Fact]
    public async Task ManagedMixedDirectionPageKeepsLogicalTextAndDrawsRaisedMarks()
    {
        if (!CanUseManagedTableFonts()) return;
        string family = OperatingSystem.IsWindows() ? "Arial" : "DejaVu Sans";
        var format = new TextFormat(family, 24, "#273D56");
        const string arabic = "بِسْمِ", hebrew = "שָׁלוֹם";
        const string value = "ABC " + arabic + " 123 ١٢٣ " + hebrew + " Z";
        var paragraph = new TextParagraph(Guid.NewGuid(), [new(value, format)]);
        var document = new TextDocument(Guid.NewGuid(), [paragraph], new(380, 125, 25, 30, 20, 20));
        var snapshot = DocumentSession.FromDocument(document).Snapshot;
        var pdf = await DocumentOutput.RenderPdfAsync(snapshot, "Mixed direction");
        Assert.Equal(DocumentOutput.NativeWordManagedPdfVersion, pdf.RendererVersion);
        Assert.True(NativePdfStructure.TryReadPageText(pdf.Bytes, 1, out var copied, default));
        Assert.Equal(value, copied.Trim());
        Assert.True(NativePdfStructure.TryReadSearchPages(pdf.Bytes, 1, out var pages, default));
        Assert.Equal(value, string.Concat(pages[0].Glyphs.Select(glyph => glyph.Value)));
        foreach (string query in new[] { arabic, hebrew, "123 ١٢٣" })
        {
            var hit = Assert.Single(await DocumentOutput.FindPdfAsync([.. pdf.Bytes], query));
            Assert.NotEmpty(Assert.Single(hit.Occurrences).Bounds);
        }
        var letters = Assert.Single(pdf.WordGeometry!).Glyphs;
        Assert.Equal(value, string.Concat(letters.Select(glyph => glyph.Value)));
        Assert.True(letters.First(glyph => glyph.Value.StartsWith('ب')).X > letters.First(glyph => glyph.Value.StartsWith('م')).X);
        Assert.Equal([letters[0].Baseline], letters.Select(glyph => glyph.Baseline).Distinct());
        using (var physical = PdfReader.Open(pdf.Bytes))
        {
            Assert.Contains(physical.GetPage(1).Letters, letter =>
                letter.Value == "\uFEFF" && Math.Abs(letter.StartBaseLine.Y - letters[0].Baseline) > .1);
        }

        var png = new PngPageOptions(Dpi: 144, Background: PngBackground.Transparent);
        var cropped = png with { Clip = new(22, 29, 320, 40) };
        Assert.NotNull(DocumentOutput.PrepareManagedWordPng(snapshot, document, png, null, default));
        Assert.NotNull(DocumentOutput.PrepareManagedWordPng(snapshot, document, cropped, null, default));
        var pageImage = await RenderPng(png);
        var crop = await RenderPng(cropped);
        Assert.Contains(crop.Pixels, channel => channel == 255);
        for (int row = 0; row < crop.Height; row++)
        {
            int start = ((row + 58) * pageImage.Width + 44) * 4;
            Assert.True(pageImage.Pixels.AsSpan(start, crop.Width * 4).SequenceEqual(
                crop.Pixels.AsSpan(row * crop.Width * 4, crop.Width * 4)), $"Pixel crop differs at row {row}.");
        }

        async Task<DecodedRaster> RenderPng(PngPageOptions options)
        {
            using var stream = new MemoryStream();
            await DocumentOutput.RenderPagePngAsync(snapshot, stream, options);
            return RasterAssetDecoder.Decode(RasterAsset.Read(stream.ToArray()));
        }
    }

    [Fact]
    public async Task ManagedDevanagariPageReadsAndSearchesTheOriginalSyllables()
    {
        string family = OperatingSystem.IsWindows() ? "Nirmala UI" : "Noto Sans Devanagari";
        if (OperatingSystem.IsWindows()
            ? !File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "Nirmala.ttc"))
            : !LinuxFontIdentity.TryCreate(out var fonts) || fonts.Match(family, false, false) is null ||
                fonts.Match(family, true, false) is null) return;
        var regular = new TextFormat(family, 19, "#22384F");
        const string heading = "दस्तावेज़ की समीक्षा";
        const string text = "हिन्दी कि क्ष ज्ञान र्क दृष्टि क्\u200Dष क्\u200Cष";
        var title = new TextParagraph(Guid.NewGuid(), [new(heading, regular with { PointSize = 25, Bold = true })]);
        var body = new TextParagraph(Guid.NewGuid(), [new(text, regular)]);
        var document = new TextDocument(Guid.NewGuid(), [title, body], new(420, 160, 28, 28, 24, 24));
        var snapshot = DocumentSession.FromDocument(document).Snapshot;
        var pdf = await Render(document);
        Assert.Equal(DocumentOutput.NativeWordManagedPdfVersion, pdf.RendererVersion);
        Assert.True(NativePdfStructure.TryReadPageText(pdf.Bytes, 1, out var plain, default));
        Assert.Equal(new[] { heading, text }, plain.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        Assert.True(NativePdfStructure.TryReadSearchPages(pdf.Bytes, 1, out var pages, default));
        var syllables = Assert.Single(pages).Glyphs;
        var first = Assert.Single(syllables, glyph => glyph.Value == "कि");
        Assert.True(first.Ink is { } ink && ink.Right - ink.Left > regular.PointSize / 2);
        foreach (string query in new[] { "समीक्षा", "कि क्ष ज्ञान", "दृष्टि", "क्\u200Dष", "क्\u200Cष" })
        {
            var hit = Assert.Single(await DocumentOutput.FindPdfAsync([.. pdf.Bytes], query));
            Assert.NotEmpty(Assert.Single(hit.Occurrences).Bounds);
        }
        var png = new PngPageOptions(Dpi: 144);
        Assert.NotNull(DocumentOutput.PrepareManagedWordPng(snapshot, document, png, null, default));
        using var stream = new MemoryStream();
        var receipt = await DocumentOutput.RenderPagePngAsync(snapshot, stream, png);
        Assert.Equal((840, 320), (receipt.PixelWidth, receipt.PixelHeight));
    }

    [Fact]
    public async Task AnInvisibleRunningHeaderIsNotEmittedAsSearchableText()
    {
        var paragraph = TextParagraph.Create("Visible body");
        var document = new TextDocument(Guid.NewGuid(), [paragraph], new(160, 120, 10, 21, 10, 20))
        {
            HeaderFooter = new(Header: new("Clipped header line"), HeaderDistance: 20, FooterDistance: 12)
        };
        var pdf = await Render(document);
        Assert.Contains(pdf.RendererVersion, new[] { DocumentOutput.NativeWordPdfVersion, DocumentOutput.NativeWordManagedPdfVersion });
        Assert.Contains("Visible body", await DocumentOutput.ReadPdfTextAsync([.. pdf.Bytes], 1));
        Assert.Empty(await DocumentOutput.FindPdfAsync([.. pdf.Bytes], "Clipped header"));
        if (pdf.WordGeometry is { } geometry)
            Assert.DoesNotContain("Clipped", string.Concat(geometry[0].Glyphs.Select(glyph => glyph.Value)));
    }

    [Fact]
    public async Task ColorFontDocumentKeepsExistingOutput()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string family = "Segoe UI Emoji";
        if (InstalledOpenTypeFontCatalog.Shared.Match(family, false, false) is not { } installed ||
            !installed.Font.TryOpen(out var font) ||
            font.GetTable(0x434F4C52).IsEmpty) return;
        var paragraph = new TextParagraph(Guid.NewGuid(), [new TextRun("Ready 😀", new TextFormat(family))]);
        var document = new TextDocument(Guid.NewGuid(), [paragraph], new());
        var artifact = await Render(document);
        Assert.Null(artifact.RendererVersion);
        Assert.Single(await DocumentOutput.FindPdfAsync([.. artifact.Bytes], "😀"));
        if (font.ReadColorLayers(font.FindGlyph(0x1F600), FixedPageColor.Black) is null) return;

        using var png = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(new(0, document), png, new PngPageOptions(Dpi: 96));
        var pixels = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray())).Pixels;
        bool hasColor = false;
        for (int offset = 0; offset < pixels.Length; offset += 4)
            if (pixels[offset] != pixels[offset + 1] || pixels[offset] != pixels[offset + 2])
            {
                hasColor = true;
                break;
            }
        Assert.True(hasColor);
    }

    private static void AssertSameGlyphBaselines(PdfArtifact legacy, PdfArtifact native)
    {
        Assert.Equal(legacy.PageCount, native.PageCount);
        using var expected = PdfReader.Open(legacy.Bytes);
        using var actual = PdfReader.Open(native.Bytes);
        for (int page = 1; page <= native.PageCount; page++)
        {
            var expectedPage = expected.GetPage(page);
            var actualPage = actual.GetPage(page);
            Assert.InRange(actualPage.Width - expectedPage.Width, -.01, .01);
            Assert.InRange(actualPage.Height - expectedPage.Height, -.01, .01);
            var before = expectedPage.Letters.Where(letter => !string.IsNullOrWhiteSpace(letter.Value)).ToArray();
            var after = actualPage.Letters.Where(letter => !string.IsNullOrWhiteSpace(letter.Value)).ToArray();
            Assert.Equal(before.Select(letter => letter.Value), after.Select(letter => letter.Value));
            for (int index = 0; index < before.Length; index++)
            {
                Assert.InRange(after[index].StartBaseLine.X - before[index].StartBaseLine.X, -.05, .05);
                Assert.InRange(after[index].StartBaseLine.Y - before[index].StartBaseLine.Y, -.05, .05);
            }
        }
    }

    private static Task<PdfArtifact> Render(TextDocument document) =>
        DocumentOutput.RenderPdfAsync(DocumentSession.FromDocument(document).Snapshot, "Quarterly review");

    internal static bool CanUseManagedTableFonts() => OperatingSystem.IsWindows() ||
        LinuxFontIdentity.TryCreate(out var fonts) && fonts.Match("DejaVu Sans", isBold: false, italic: false) is not null &&
        fonts.Match("DejaVu Sans", isBold: true, italic: false) is not null;

    internal static TextDocument WordTableFixture(bool wide)
    {
        string family = OperatingSystem.IsWindows() ? "Arial" : "DejaVu Sans";
        var text = new TextFormat(family, 10.5, "#273D56");
        var heading = new TextFormat(family, 9.5, "#273D56", Bold: true);
        var before = Paragraph("Hello.", text);
        const string line = "Hello. hold the line.";
        var title = new TextTableRow(Guid.NewGuid(),
            [new(Guid.NewGuid(), [Paragraph("Bold line. clean print", heading)], 2, "#DFF0EC")], Header: true);
        var wrapped = new TextTableRow(Guid.NewGuid(),
        [
            new(Guid.NewGuid(), [Paragraph(string.Join('\n', Enumerable.Repeat(line, 11)), text)], Fill: "#EED9BE"),
            new(Guid.NewGuid(), [Paragraph("Hello.", text)], Fill: "#EDF2F7")
        ]);
        var table = new TextTable(Guid.NewGuid(), before.Id, [125, 80], [title, wrapped]);
        return new TextDocument(Guid.NewGuid(), [before], new(wide ? 1700 : 250, 152, wide ? 1450 : 18, 18, 20, 18))
        {
            Tables = [table]
        };

        static TextParagraph Paragraph(string value, TextFormat format) => new(Guid.NewGuid(), [new(value, format)]);
    }
}
