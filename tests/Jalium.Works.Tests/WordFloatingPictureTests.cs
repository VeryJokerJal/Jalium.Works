using System.Collections.Immutable;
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

namespace Jalium.Works.Tests;

public sealed class WordFloatingPictureTests
{
    private static readonly PageSetup SmallPage = new(320, 300, 36, 36, 36, 36);
    private static readonly SKColor PictureColor = new(183, 49, 82);
    private static readonly XNamespace Drawing = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";
    private const string Words = "ALPHA BRAVO CHARLIE DELTA ECHO FOXTROT GOLF HOTEL INDIA JULIET KILO LIMA MIKE NOVEMBER OSCAR PAPA";

    [Theory]
    [InlineData(TextPictureWrap.BehindText)]
    [InlineData(TextPictureWrap.InFrontOfText)]
    [InlineData(TextPictureWrap.Square)]
    [InlineData(TextPictureWrap.TopAndBottom)]
    public async Task ManagedAnchoredPictureKeepsWrapLayeringAndSearchableText(TextPictureWrap mode)
    {
        if (!OperatingSystem.IsWindows() && (!LinuxFontIdentity.TryCreate(out var fonts) ||
            fonts.Match("DejaVu Sans", isBold: false, italic: false) is null)) return;
        string font = OperatingSystem.IsWindows() ? "Arial" : "DejaVu Sans";
        var upper = SolidImage([183, 49, 82, 255]);
        var lower = SolidImage([64, 120, 75, 255]);
        var anchor = new TextPictureAnchor(TextPictureHorizontalReference.Page, TextPictureVerticalReference.Page,
            X: 36, Y: 36, Wrap: mode, DistanceRight: 8, DistanceBottom: 8, ZOrder: 4);
        var paragraph = new TextParagraph(Guid.NewGuid(),
        [
            TextRun.FromPicture(MakePicture(upper, anchor)),
            TextRun.FromPicture(MakePicture(lower, anchor with { ZOrder = 2 })),
            new("Hello. hold the line.", new(font, 10.5))
        ]);
        var document = new TextDocument(Guid.NewGuid(), [paragraph], SmallPage)
        {
            Assets = ImmutableDictionary<Guid, RasterAsset>.Empty.Add(upper.Id, upper).Add(lower.Id, lower)
        };
        var snapshot = DocumentSession.FromDocument(document).Snapshot;
        var expected = await DocumentOutput.RenderPdfAsync(snapshot with { Document = document with { PageDecorations = new() } }, "Legacy");
        var rendered = await DocumentOutput.RenderPdfAsync(snapshot, "Managed floating pictures");
        Assert.Equal(DocumentOutput.NativeWordManagedPdfVersion, rendered.RendererVersion);
        Assert.Equal(expected.PageCount, rendered.PageCount);
        Assert.Single(await DocumentOutput.FindPdfAsync([.. rendered.Bytes], "Hello."));
        using var before = UglyToad.PdfPig.PdfDocument.Open(expected.Bytes);
        using var after = UglyToad.PdfPig.PdfDocument.Open(rendered.Bytes);
        var legacy = before.GetPage(1);
        var actual = after.GetPage(1);
        Assert.Equal(2, actual.GetImages().Count());
        var beforeGlyphs = legacy.Letters.Where(letter => !string.IsNullOrWhiteSpace(letter.Value)).ToArray();
        var afterGlyphs = actual.Letters.Where(letter => !string.IsNullOrWhiteSpace(letter.Value)).ToArray();
        Assert.Equal(beforeGlyphs.Select(letter => letter.Value), afterGlyphs.Select(letter => letter.Value));
        for (int index = 0; index < beforeGlyphs.Length; index++)
        {
            Assert.InRange(afterGlyphs[index].StartBaseLine.X - beforeGlyphs[index].StartBaseLine.X, -.05, .05);
            Assert.InRange(afterGlyphs[index].StartBaseLine.Y - beforeGlyphs[index].StartBaseLine.Y, -.05, .05);
        }

        var options = new PngPageOptions(Dpi: 144);
        Assert.NotNull(DocumentOutput.PrepareManagedWordPng(snapshot, document, options, null, default));
        using var stream = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(snapshot, stream, options);
        var image = RasterAssetDecoder.Decode(RasterAsset.Read(stream.ToArray()));
        Assert.Equal(new byte[] { 183, 49, 82, 255 }, Pixel(42, 64));
        int textInPicture = 0;
        for (int y = 38; y < 54; y++)
            for (int x = 38; x < 114; x++)
                if (Pixel(x, y)[0] < 100) textInPicture++;
        if (mode == TextPictureWrap.BehindText) Assert.InRange(textInPicture, 10, int.MaxValue);
        else Assert.Equal(0, textInPicture);

        byte[] Pixel(int x, int y) => image.Pixels.AsSpan(((y * 2) * image.Width + x * 2) * 4, 4).ToArray();
        static RasterAsset SolidImage(byte[] color) =>
            RasterAsset.Read(PngPageWriter.EncodeRgba(2, 2, [.. color, .. color, .. color, .. color]));
    }

    [Fact]
    public async Task NativeAnchorsAndTheirAssetRoundTripInDocxAndWorks()
    {
        var asset = Asset();
        var paragraph = TextParagraph.Create("Before after");
        var picture = MakePicture(asset, new(TextPictureHorizontalReference.Character, TextPictureVerticalReference.Line,
            X: -4.25, Y: 8.5, WrapSide: TextPictureWrapSide.Right, DistanceLeft: 5.25, DistanceTop: 2,
            DistanceRight: 4, DistanceBottom: 3, Locked: true, AllowOverlap: false, LayoutInCell: false, ZOrder: 65_533));
        var aligned = MakePicture(asset, new(TextPictureHorizontalReference.Page, TextPictureVerticalReference.Margin,
            HorizontalAlignment: TextPictureAlignment.Center, VerticalAlignment: TextPictureAlignment.End,
            Wrap: TextPictureWrap.TopAndBottom));
        var behind = MakePicture(asset, new(Wrap: TextPictureWrap.BehindText));
        var session = DocumentSession.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], SmallPage));
        session.Execute(new EditBatch([new SetParagraphPicture(paragraph.Id, picture, 7, asset),
            new SetParagraphPicture(paragraph.Id, aligned, 12), new SetParagraphPicture(paragraph.Id, behind, 12)]));

        foreach (var format in new[] { EngineFormat.Docx, EngineFormat.Works })
        {
            using var stream = new MemoryStream();
            await DocumentStore.WriteCopyAsync(session, stream, format);
            if (format == EngineFormat.Docx)
            {
                stream.Position = 0;
                using (var word = WordprocessingDocument.Open(new MemoryStream(stream.ToArray()), false))
                {
                    Assert.Empty(new OpenXmlValidator().Validate(word));
                    Assert.Single(word.MainDocumentPart!.ImageParts);
                }

                stream.Position = 0;
                using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
                using var xml = archive.GetEntry("word/document.xml")!.Open();
                var anchors = XDocument.Load(xml).Descendants(Drawing + "anchor").ToArray();
                Assert.Equal(3, anchors.Length);
                Assert.Equal("1", (string?)anchors[0].Attribute("locked"));
                Assert.Equal("0", (string?)anchors[0].Attribute("allowOverlap"));
                Assert.Equal("character", (string?)anchors[0].Element(Drawing + "positionH")!.Attribute("relativeFrom"));
                Assert.Equal("-53975", anchors[0].Element(Drawing + "positionH")!.Element(Drawing + "posOffset")!.Value);
                Assert.Equal("center", anchors[1].Element(Drawing + "positionH")!.Element(Drawing + "align")!.Value);
                Assert.NotNull(anchors[1].Element(Drawing + "wrapTopAndBottom"));
                Assert.Equal("1", (string?)anchors[2].Attribute("behindDoc"));
            }

            stream.Position = 0;
            await using var restored = await WordSdk.OpenAsync(stream, new WorksOpenOptions("anchors" + DocumentStore.Extension(format)));
            Assert.Empty(restored.Compatibility);
            var document = WordSdk.GetDocument(restored);
            Assert.Equal(asset.Bytes.ToArray(), Assert.Single(document.Assets).Value.Bytes.ToArray());
            var actual = Assert.Single(document.Paragraphs);
            Assert.Equal(paragraph.Id, actual.Id);
            Assert.Equal(picture, actual.Runs[1].Picture);
            Assert.Equal(new[] { aligned, behind }, actual.Runs[3..].Select(run => Assert.IsType<TextPicture>(run.Picture)));
        }
    }

    [Theory]
    [InlineData(TextPictureWrap.Square)]
    [InlineData(TextPictureWrap.TopAndBottom)]
    public async Task FixedPageTextAndImageReflowWhenTheAnchorParagraphMoves(TextPictureWrap mode)
    {
        var asset = Asset();
        var first = TextParagraph.Create("Introduction");
        var anchored = TextParagraph.Create(Words);
        var picture = MakePicture(asset, new(Wrap: mode, DistanceRight: 9, DistanceBottom: 8, Locked: true));
        var session = DocumentSession.FromDocument(new TextDocument(Guid.NewGuid(), [first, anchored], SmallPage));
        session.Execute(new SetParagraphPicture(anchored.Id, picture, 0, asset));
        var preceding = session.Snapshot;
        var document = Assert.IsType<TextDocument>(preceding.Document);
        session.Execute(new ReplaceParagraphs([document.Paragraphs[1], document.Paragraphs[0]]));
        var moved = session.Snapshot;
        Assert.Equal(picture, Assert.IsType<TextDocument>(moved.Document).Paragraphs[0].Runs[0].Picture);

        var originalPdf = await DocumentOutput.RenderPdfAsync(preceding, "Before reorder");
        var movedPdf = await DocumentOutput.RenderPdfAsync(moved, "After reorder");
        using var original = UglyToad.PdfPig.PdfDocument.Open(originalPdf.Bytes);
        using var rendered = UglyToad.PdfPig.PdfDocument.Open(movedPdf.Bytes);
        var page = rendered.GetPage(1);
        var beforeBounds = Assert.Single(original.GetPage(1).GetImages()).BoundingBox;
        var afterBounds = Assert.Single(page.GetImages()).BoundingBox;
        Assert.True(afterBounds.Top > beforeBounds.Top + 10);
        Assert.InRange(afterBounds.Left, 35.5, 36.5);
        Assert.InRange(afterBounds.Top, 263.5, 264.5);
        var word = Assert.Single(page.GetWords(), candidate => candidate.Text == "ALPHA");
        if (mode == TextPictureWrap.Square)
        {
            Assert.True(word.BoundingBox.Left >= afterBounds.Right + 8);
            Assert.True(word.BoundingBox.Top > afterBounds.Bottom);
        }
        else
        {
            Assert.InRange(word.BoundingBox.Left, 34, 38);
            Assert.True(word.BoundingBox.Top <= afterBounds.Bottom - 7);
        }

        using var image = await Render(moved);
        Assert.Equal(PictureColor, image.GetPixel(42, 43));
        Assert.Equal(SKColors.White, image.GetPixel(24, 43));
        Assert.True(session.Undo());
        Assert.Equal(document.Paragraphs, Assert.IsType<TextDocument>(session.Snapshot.Document).Paragraphs);
    }

    [Fact]
    public async Task ForegroundAndBackgroundPlacementShareTheSameCoordinatesWithDifferentLayering()
    {
        var asset = Asset();
        var paragraph = TextParagraph.Create("OVERLAY TEXT");
        var background = MakePicture(asset, new(TextPictureHorizontalReference.Page, TextPictureVerticalReference.Page,
            X: 36, Y: 36, Wrap: TextPictureWrap.BehindText));
        var session = DocumentSession.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], SmallPage));
        session.Execute(new SetParagraphPicture(paragraph.Id, background, 0, asset));
        using var behind = await Render(session.Snapshot);
        session.Execute(new SetParagraphPicture(paragraph.Id, background with
        {
            Anchor = background.Anchor! with { Wrap = TextPictureWrap.InFrontOfText }
        }));
        using var front = await Render(session.Snapshot);
        Assert.Equal(PictureColor, behind.GetPixel(40, 64));
        Assert.Equal(PictureColor, front.GetPixel(40, 64));
        Assert.True(CountNonPicturePixels(behind) > 50);
        Assert.Equal(0, CountNonPicturePixels(front));

        var before = session.Snapshot;
        Assert.Throws<InvalidDataException>(() => session.Execute(new SetParagraphPicture(paragraph.Id, background with
        {
            Anchor = background.Anchor! with { X = double.NaN }
        })));
        Assert.Same(before, session.Snapshot);

        static int CountNonPicturePixels(SKBitmap bitmap)
        {
            int count = 0;
            for (int y = 37; y < 55; y++)
            for (int x = 37; x < 112; x++)
                if (bitmap.GetPixel(x, y) != PictureColor) count++;
            return count;
        }
    }

    [Theory]
    [InlineData(TextPictureWrapSide.Both, true)]
    [InlineData(TextPictureWrapSide.Largest, false)]
    public async Task CenteredPictureCanWrapTwoFragmentsOfTheSameBaseline(TextPictureWrapSide side, bool expectRight)
    {
        var asset = Asset();
        var paragraph = TextParagraph.Create(Words);
        var anchor = new TextPictureAnchor(HorizontalAlignment: TextPictureAlignment.Center, WrapSide: side,
            DistanceLeft: 5, DistanceRight: 5);
        var session = DocumentSession.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], SmallPage));
        session.Execute(new SetParagraphPicture(paragraph.Id, MakePicture(asset, anchor), 0, asset));
        var pdf = await DocumentOutput.RenderPdfAsync(session.Snapshot, "Split wrapping");
        using var file = UglyToad.PdfPig.PdfDocument.Open(pdf.Bytes);
        var page = file.GetPage(1);
        var bounds = Assert.Single(page.GetImages()).BoundingBox;
        var first = Assert.Single(page.GetWords(), word => word.Text == "ALPHA");
        Assert.True(first.BoundingBox.Right <= bounds.Left - 4);
        Assert.Equal(expectRight, page.GetWords().Any(word => word.BoundingBox.Left > bounds.Right + 4 &&
            Math.Abs(word.BoundingBox.Bottom - first.BoundingBox.Bottom) < 1));
    }

    [Fact]
    public async Task MovingTheOwningParagraphAcrossASectionMovesItsPictureToTheNewPage()
    {
        var asset = Asset();
        var first = TextParagraph.Create("Section boundary");
        var second = TextParagraph.Create("Anchoring paragraph");
        var document = new TextDocument(Guid.NewGuid(), [first, second], SmallPage)
        {
            SectionBreaks = [new TextSectionBreak(first.Id)]
        };
        var session = DocumentSession.FromDocument(document);
        var picture = MakePicture(asset, new(Wrap: TextPictureWrap.Square, Locked: true));
        session.Execute(new SetParagraphPicture(second.Id, picture, 0, asset));
        var initial = await DocumentOutput.RenderPdfAsync(session.Snapshot, "Before moving between sections");
        using (var pdf = UglyToad.PdfPig.PdfDocument.Open(initial.Bytes))
        {
            Assert.Equal(2, pdf.NumberOfPages);
            Assert.Empty(pdf.GetPage(1).GetImages());
            Assert.Single(pdf.GetPage(2).GetImages());
        }

        var paragraphs = Assert.IsType<TextDocument>(session.Snapshot.Document).Paragraphs;
        session.Execute(new ReplaceParagraphs([paragraphs[1], paragraphs[0]]));
        var moved = await DocumentOutput.RenderPdfAsync(session.Snapshot, "After moving between sections");
        using var result = UglyToad.PdfPig.PdfDocument.Open(moved.Bytes);
        Assert.Single(result.GetPage(1).GetImages());
        Assert.Empty(result.GetPage(2).GetImages());
    }

    [Fact]
    public async Task UnsupportedNativeCoordinatesKeepTheImageAndReportTheApproximation()
    {
        var asset = Asset();
        var paragraph = TextParagraph.Create(Words);
        var session = DocumentSession.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], SmallPage));
        session.Execute(new SetParagraphPicture(paragraph.Id, MakePicture(asset, new()), 0, asset));
        using var stream = new MemoryStream();
        await DocumentStore.WriteCopyAsync(session, stream, EngineFormat.Docx);
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
        {
            var entry = archive.GetEntry("word/document.xml")!;
            XDocument xml;
            using (var input = entry.Open()) xml = XDocument.Load(input);
            xml.Descendants(Drawing + "positionH").Single().SetAttributeValue("relativeFrom", "leftMargin");
            entry.Delete();
            using var output = archive.CreateEntry("word/document.xml").Open();
            xml.Save(output);
        }
        stream.Position = 0;
        var opened = await DocumentStore.OpenAsync(stream, "external.docx");
        Assert.Contains(opened.Notices, notice => notice.Code == "DOC-PICTURE-ANCHOR");
        var restored = Assert.IsType<TextDocument>(opened.Snapshot.Document);
        Assert.Null(Assert.IsType<TextPicture>(restored.Paragraphs[0].Runs[0].Picture).Anchor);
        Assert.Single(restored.Assets);
    }

    [Theory]
    [InlineData(EngineFormat.Docx)]
    [InlineData(EngineFormat.Odt)]
    public async Task CharacterPictureFollowsAnEditedLongParagraphAcrossPages(EngineFormat format)
    {
        var asset = Asset();
        var paragraph = TextParagraph.Create("ANCHORLINE and its caption") with
        {
            Alignment = ParagraphAlignment.Right,
            ExplicitAlignment = true,
            Layout = new(LeftIndent: 28, RightIndent: 17)
        };
        var picture = MakePicture(asset, new(TextPictureHorizontalReference.Character, TextPictureVerticalReference.Line,
            X: -13, Y: 2, Wrap: TextPictureWrap.InFrontOfText, Locked: true)) with { Width = 30, Height = 24 };
        var session = DocumentSession.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], SmallPage));
        session.Execute(new SetParagraphPicture(paragraph.Id, picture, 0, asset));

        var original = await DocumentOutput.RenderPdfAsync(session.Snapshot, "First page anchor");
        using (var pdf = UglyToad.PdfPig.PdfDocument.Open(original.Bytes))
            Assert.Single(pdf.GetPage(1).GetImages());

        var current = Assert.IsType<TextDocument>(session.Snapshot.Document).Paragraphs.Single();
        string prefix = string.Concat(Enumerable.Repeat(Words + " ", 11));
        session.Execute(new ReplaceParagraphs([current with { Runs = [new TextRun(prefix), .. current.Runs] }]));
        using var written = new MemoryStream();
        await DocumentStore.WriteCopyAsync(session, written, format);
        written.Position = 0;
        var reopened = await DocumentStore.OpenAsync(written, "page-anchor" + DocumentStore.Extension(format));
        var document = Assert.IsType<TextDocument>(reopened.Snapshot.Document);
        var actual = Assert.Single(document.Paragraphs[0].Runs.Select(run => run.Picture).OfType<TextPicture>());
        Assert.Equal(paragraph.Id, document.Paragraphs[0].Id);
        Assert.Equal(picture.Anchor, actual.Anchor);
        Assert.Equal(asset.Bytes.ToArray(), document.Assets[actual.AssetId].Bytes.ToArray());

        var output = await DocumentOutput.RenderPdfAsync(reopened.Snapshot, "Anchor after preceding text");
        using var result = UglyToad.PdfPig.PdfDocument.Open(output.Bytes);
        var page = Assert.Single(result.GetPages(), page => page.GetWords().Any(word => word.Text == "ANCHORLINE"));
        Assert.True(page.Number > 1);
        Assert.All(result.GetPages().Where(item => item.Number != page.Number), item => Assert.Empty(item.GetImages()));
        var marker = Assert.Single(page.GetWords(), word => word.Text == "ANCHORLINE");
        var bounds = Assert.Single(page.GetImages()).BoundingBox;
        Assert.InRange(bounds.Left, marker.BoundingBox.Left - 16, marker.BoundingBox.Left - 11);
        Assert.InRange(bounds.Top, marker.BoundingBox.Top - 8, marker.BoundingBox.Top + 8);

        using var png = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(reopened.Snapshot, png, new(PageNumber: page.Number, Dpi: 72));
        using var bitmap = SKBitmap.Decode(png.ToArray());
        Assert.Equal(PictureColor, bitmap.GetPixel((int)bounds.Left + 4, bitmap.Height - (int)bounds.Top + 4));
    }

    [Fact]
    public async Task LaterCharacterPictureUsesTheNextColumnsLineAndWrapRegion()
    {
        string prefix = string.Concat(Enumerable.Repeat("Before\n", 12));
        var paragraph = TextParagraph.Create(prefix + "MARK after") with
        {
            Layout = new(LineSpacing: new(TextLineSpacingRule.Exact, 20))
        };
        var asset = Asset();
        var picture = MakePicture(asset, new(TextPictureHorizontalReference.Character, TextPictureVerticalReference.Line,
            X: 14, WrapSide: TextPictureWrapSide.Right, DistanceRight: 7)) with { Width = 36, Height = 40 };
        var session = DocumentSession.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], SmallPage)
        {
            Columns = new(2, 24)
        });
        session.Execute(new SetParagraphPicture(paragraph.Id, picture, prefix.Length, asset));

        var output = await DocumentOutput.RenderPdfAsync(session.Snapshot, "Automatic column change");
        using var rendered = UglyToad.PdfPig.PdfDocument.Open(output.Bytes);
        Assert.Equal(1, rendered.NumberOfPages);
        var page = rendered.GetPage(1);
        var image = Assert.Single(page.GetImages()).BoundingBox;
        var marker = Assert.Single(page.GetWords(), word => word.Text == "MARK");
        Assert.InRange(image.Left, 185, 187);
        Assert.InRange(image.Top, 243, 245);
        Assert.True(marker.BoundingBox.Left >= image.Right + 6.5);
        Assert.InRange(marker.BoundingBox.Top, image.Bottom, image.Top);

        using var png = await Render(session.Snapshot);
        Assert.Equal(PictureColor, png.GetPixel(190, 62));
        Assert.Equal(SKColors.White, png.GetPixel(45, 62));
    }

    [Fact]
    public async Task EarlierPictureWrapCanMoveALaterCharacterAnchorToTheNextColumn()
    {
        string prefix = string.Concat(Enumerable.Repeat("Before\n", 9));
        const string firstLine = "BLOCK\n";
        var paragraph = TextParagraph.Create(prefix + firstLine + "LATER") with
        {
            Layout = new(LineSpacing: new(TextLineSpacingRule.Exact, 20))
        };
        var asset = Asset();
        var block = MakePicture(asset, new(Vertical: TextPictureVerticalReference.Line,
            Wrap: TextPictureWrap.TopAndBottom, DistanceBottom: 8)) with { Width = 58, Height = 32 };
        var later = MakePicture(asset, new(TextPictureHorizontalReference.Character, TextPictureVerticalReference.Line,
            X: 4, Wrap: TextPictureWrap.InFrontOfText)) with { Width = 24, Height = 20 };
        var session = DocumentSession.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], SmallPage)
        {
            Columns = new(2, 24)
        });
        session.Execute(new EditBatch([
            new SetParagraphPicture(paragraph.Id, block, prefix.Length, asset),
            new SetParagraphPicture(paragraph.Id, later, prefix.Length + firstLine.Length)
        ]));

        var output = await DocumentOutput.RenderPdfAsync(session.Snapshot, "Wrapped character order");
        using var rendered = UglyToad.PdfPig.PdfDocument.Open(output.Bytes);
        Assert.Equal(1, rendered.NumberOfPages);
        var page = rendered.GetPage(1);
        var pictures = page.GetImages().Select(image => image.BoundingBox).OrderBy(bounds => bounds.Left).ToArray();
        Assert.Equal(2, pictures.Length);
        Assert.InRange(pictures[0].Left, 35.5, 36.5);
        Assert.InRange(pictures[0].Top, 83.5, 84.5);
        var word = Assert.Single(page.GetWords(), candidate => candidate.Text == "LATER");
        Assert.InRange(pictures[1].Left, 175, 177);
        Assert.InRange(pictures[1].Top, 243, 245);
        Assert.InRange(word.BoundingBox.Left, 170, 179);
    }

    [Fact]
    public async Task OdtReadsAndWritesTheNativePageFrameOutsideParagraphs()
    {
        var asset = Asset();
        var paragraph = TextParagraph.Create("Page picture body");
        var anchor = new TextPictureAnchor(TextPictureHorizontalReference.Page, TextPictureVerticalReference.Margin,
            X: 62, Y: 18, Wrap: TextPictureWrap.BehindText, DistanceLeft: 3, Locked: true, ZOrder: 7);
        var picture = MakePicture(asset, anchor);
        var original = DocumentSession.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], SmallPage));
        original.Execute(new SetParagraphPicture(paragraph.Id, picture, 0, asset));
        using var native = new MemoryStream();
        await DocumentStore.WriteCopyAsync(original, native, EngineFormat.Odt);

        XNamespace office = "urn:oasis:names:tc:opendocument:xmlns:office:1.0";
        XNamespace draw = "urn:oasis:names:tc:opendocument:xmlns:drawing:1.0";
        XNamespace text = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";
        native.Position = 0;
        using (var archive = new ZipArchive(native, ZipArchiveMode.Update, leaveOpen: true))
        {
            var entry = archive.GetEntry("content.xml");
            Assert.NotNull(entry);
            XDocument content;
            using (var xml = entry.Open()) content = XDocument.Load(xml);
            var body = Assert.Single(content.Descendants(office + "text"));
            var frame = Assert.Single(body.Descendants(draw + "frame"));
            frame.Remove();
            frame.SetAttributeValue(text + "anchor-type", "page");
            frame.SetAttributeValue(text + "anchor-page-number", 3);
            body.AddFirst(frame);
            entry.Delete();
            using var updated = archive.CreateEntry("content.xml").Open();
            content.Save(updated);
        }

        native.Position = 0;
        var imported = await DocumentStore.OpenAsync(native, "native-page-frame.odt");
        Check(imported);
        Assert.Contains(DocumentStore.PreviewSave(imported, EngineFormat.Docx).Notices,
            notice => notice.Code == "EXPORT-FIXED-PAGE-PICTURE" && notice.Impact == CompatibilityImpact.PotentialLoss);

        foreach (var format in new[] { EngineFormat.Odt, EngineFormat.Works })
        {
            using var written = new MemoryStream();
            await DocumentStore.WriteCopyAsync(imported, written, format);
            written.Position = 0;
            if (format == EngineFormat.Odt)
            {
                using var archive = new ZipArchive(written, ZipArchiveMode.Read, leaveOpen: true);
                var entry = archive.GetEntry("content.xml");
                Assert.NotNull(entry);
                using var xml = entry.Open();
                var body = Assert.Single(XDocument.Load(xml).Descendants(office + "text"));
                var frame = Assert.Single(body.Elements(draw + "frame"));
                Assert.Same(frame, body.Elements().First());
                Assert.Equal("page", (string?)frame.Attribute(text + "anchor-type"));
                Assert.Equal(3, (int?)frame.Attribute(text + "anchor-page-number"));
            }
            written.Position = 0;
            Check(await DocumentStore.OpenAsync(written, "fixed-page" + DocumentStore.Extension(format)));
        }

        void Check(DocumentSession reopened)
        {
            var document = Assert.IsType<TextDocument>(reopened.Snapshot.Document);
            var body = Assert.Single(document.Paragraphs);
            Assert.Equal("Page picture body", body.Text);
            Assert.DoesNotContain(body.Runs, run => run.Picture is not null);
            Assert.Equal(new TextPagePicture(3, picture), Assert.Single(document.PagePictures));
            Assert.Equal(asset.Bytes.ToArray(), document.Assets[picture.AssetId].Bytes.ToArray());
        }
    }

    [Fact]
    public async Task PagePictureWrapsTheTargetPageAndSurvivesReplacingEveryParagraph()
    {
        var asset = Asset();
        var first = TextParagraph.Create("FIRST");
        var second = TextParagraph.Create("WRAP elsewhere") with { Pagination = new(PageBreakBefore: true) };
        var anchor = new TextPictureAnchor(TextPictureHorizontalReference.Page, TextPictureVerticalReference.Page,
            X: 36, Y: 36, WrapSide: TextPictureWrapSide.Right, DistanceRight: 8, Locked: true);
        var picture = MakePicture(asset, anchor) with { Width = 70, Height = 42 };
        var session = DocumentSession.FromDocument(new TextDocument(Guid.NewGuid(), [first, second], SmallPage)
        {
            FirstPageNumber = 80
        });
        session.Execute(new SetPagePicture(2, picture, asset));

        var before = await DocumentOutput.RenderPdfAsync(session.Snapshot, "Wrap on physical page two");
        using (var pdf = UglyToad.PdfPig.PdfDocument.Open(before.Bytes))
        {
            Assert.Equal(2, pdf.NumberOfPages);
            Assert.Empty(pdf.GetPage(1).GetImages());
            var onPage = pdf.GetPage(2);
            var image = Assert.Single(onPage.GetImages()).BoundingBox;
            var word = Assert.Single(onPage.GetWords(), item => item.Text == "WRAP");
            Assert.InRange(image.Left, 35.5, 36.5);
            Assert.InRange(image.Top, 263.5, 264.5);
            Assert.InRange(word.BoundingBox.Left, image.Right + 7.5, image.Right + 9);
        }

        session.Execute(new ReplaceParagraphs([TextParagraph.Create("Replacement body")]));
        var edited = Assert.IsType<TextDocument>(session.Snapshot.Document);
        Assert.Equal(new TextPagePicture(2, picture), Assert.Single(edited.PagePictures));
        Assert.Equal(asset.Bytes.ToArray(), edited.Assets[asset.Id].Bytes.ToArray());
        var after = await DocumentOutput.RenderPdfAsync(session.Snapshot, "Independent physical page");
        using (var pdf = UglyToad.PdfPig.PdfDocument.Open(after.Bytes))
        {
            Assert.Equal(2, pdf.NumberOfPages);
            Assert.Empty(pdf.GetPage(1).GetImages());
            Assert.Single(pdf.GetPage(2).GetImages());
        }

        using var png = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(session.Snapshot, png, new(PageNumber: 2, Dpi: 72));
        using var bitmap = SKBitmap.Decode(png.ToArray());
        Assert.Equal(PictureColor, bitmap.GetPixel(42, 42));

        session.Execute(new DeletePagePicture(picture.Id));
        Assert.Empty(Assert.IsType<TextDocument>(session.Snapshot.Document).Assets);
        Assert.True(session.Undo());
        Assert.Equal(new TextPagePicture(2, picture), Assert.Single(Assert.IsType<TextDocument>(session.Snapshot.Document).PagePictures));
    }

    [Theory]
    [InlineData(TextPictureWrap.Tight)]
    [InlineData(TextPictureWrap.Through)]
    public async Task NativeWordContourAffectsTheFirstRowAndSurvivesBothPackageFormats(TextPictureWrap wrap)
    {
        var asset = Asset();
        const string sentence = "ONE TWO THREE FOUR FIVE SIX SEVEN EIGHT NINE TEN ELEVEN TWELVE";
        var paragraph = TextParagraph.Create(sentence);
        var anchor = new TextPictureAnchor(TextPictureHorizontalReference.Page, TextPictureVerticalReference.Page,
            X: 111, Y: 35, DistanceLeft: 3, DistanceRight: 3, Locked: true);
        var picture = MakePicture(asset, anchor) with { Width = 112, Height = 95 };
        var session = DocumentSession.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], SmallPage));
        session.Execute(new SetParagraphPicture(paragraph.Id, picture, 0, asset));
        using var native = new MemoryStream();
        await DocumentStore.WriteCopyAsync(session, native, EngineFormat.Docx);
        EditPart(native, "word/document.xml", xml =>
        {
            var shape = Assert.Single(xml.Descendants(Drawing + "wrapSquare"));
            shape.Name = Drawing + (wrap == TextPictureWrap.Tight ? "wrapTight" : "wrapThrough");
            var coordinates = new (int X, int Y)[]
            {
                (0, 0), (3000, 0), (3000, 15840), (18600, 15840),
                (18600, 0), (21600, 0), (21600, 21600), (0, 21600), (0, 0)
            };
            shape.Add(new XElement(Drawing + "wrapPolygon", new XAttribute("edited", "1"),
                coordinates.Select((point, index) => new XElement(Drawing + (index == 0 ? "start" : "lineTo"),
                    new XAttribute("x", point.X), new XAttribute("y", point.Y)))));
        });

        var imported = await DocumentStore.OpenAsync(native, "native-contour.docx");
        var word = Assert.IsType<TextDocument>(imported.Snapshot.Document);
        var source = Assert.Single(word.Paragraphs[0].Runs.Select(run => run.Picture).OfType<TextPicture>());
        Assert.Equal(wrap, source.Anchor?.Wrap);
        var path = source.Anchor!.Contour;
        Assert.NotNull(path);
        Assert.True(path.Edited);
        Assert.Contains("L 3000 15840", path.PathData);

        foreach (var format in new[] { EngineFormat.Docx, EngineFormat.Odt, EngineFormat.Works })
        {
            using var output = new MemoryStream();
            await DocumentStore.WriteCopyAsync(DocumentSession.FromDocument(word), output, format);
            output.Position = 0;
            var reopened = await DocumentStore.OpenAsync(output, "contour" + DocumentStore.Extension(format));
            var document = Assert.IsType<TextDocument>(reopened.Snapshot.Document);
            var image = Assert.Single(document.Paragraphs[0].Runs.Select(run => run.Picture).OfType<TextPicture>());
            Assert.Equal(source.Anchor, image.Anchor);
            Assert.Equal(asset.Bytes.AsSpan().ToArray(), document.Assets[image.AssetId].Bytes.AsSpan().ToArray());

            var pdf = await DocumentOutput.RenderPdfAsync(reopened.Snapshot, "Contour wrap test");
            using var rendered = UglyToad.PdfPig.PdfDocument.Open(pdf.Bytes);
            var words = rendered.GetPage(1).GetWords().ToArray();
            double firstLine = words.Max(word => word.BoundingBox.Top);
            bool usesOpening = words.Any(word => word.BoundingBox.Top >= firstLine - 2 &&
                word.BoundingBox.Left > 129 && word.BoundingBox.Right < 205);
            Assert.Equal(wrap == TextPictureWrap.Through, usesOpening);
            Assert.Contains(words, word => word.BoundingBox.Left > 222 && word.BoundingBox.Top >= firstLine - 2);
        }
    }

    [Fact]
    public async Task OdtCurveAndHoleRemainNativeAfterEditingPictureProperties()
    {
        XNamespace drawing = "urn:oasis:names:tc:opendocument:xmlns:drawing:1.0";
        XNamespace style = "urn:oasis:names:tc:opendocument:xmlns:style:1.0";
        XNamespace svg = "urn:oasis:names:tc:opendocument:xmlns:svg-compatible:1.0";
        var asset = Asset();
        var paragraph = TextParagraph.Create("This page contains a curved picture contour.");
        var picture = MakePicture(asset, new(TextPictureHorizontalReference.Page, TextPictureVerticalReference.Page, X: 80, Y: 40));
        var session = DocumentSession.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], SmallPage));
        session.Execute(new SetParagraphPicture(paragraph.Id, picture, 0, asset));
        using var native = new MemoryStream();
        await DocumentStore.WriteCopyAsync(session, native, EngineFormat.Odt);
        EditPart(native, "content.xml", xml =>
        {
            var properties = Assert.Single(xml.Descendants(style + "graphic-properties"));
            properties.SetAttributeValue(style + "wrap-contour", "true");
            properties.SetAttributeValue(style + "wrap-contour-mode", "full");
            var frame = Assert.Single(xml.Descendants(drawing + "frame"));
            frame.Add(new XElement(drawing + "contour-path", new XAttribute(svg + "viewBox", "10 20 100 100"),
                new XAttribute(svg + "width", "82pt"), new XAttribute(svg + "height", "58pt"),
                new XAttribute(svg + "d", "M 10 20 C 60 20 110 50 110 70 L 110 120 L 10 120 Z M 35 65 L 85 65 L 85 100 L 35 100 Z")));
        });

        var imported = await DocumentStore.OpenAsync(native, "curved-contour.odt");
        var document = Assert.IsType<TextDocument>(imported.Snapshot.Document);
        var existing = Assert.Single(document.Paragraphs[0].Runs.Select(run => run.Picture).OfType<TextPicture>());
        var contour = existing.Anchor?.Contour;
        Assert.NotNull(contour);
        Assert.Equal(TextPictureWrap.Through, existing.Anchor?.Wrap);
        Assert.Contains("C 10800 0 21600 6480 21600 10800", contour.PathData);
        Assert.Contains("M 5400 9720", contour.PathData);
        imported.Execute(new SetParagraphPicture(document.Paragraphs[0].Id, existing with { Rotation = 24, AlternateText = "Edited" }));

        using var output = new MemoryStream();
        await DocumentStore.WriteCopyAsync(imported, output, EngineFormat.Odt);
        output.Position = 0;
        using (var archive = new ZipArchive(output, ZipArchiveMode.Read, leaveOpen: true))
        using (var xml = archive.GetEntry("content.xml")!.Open())
        {
            var path = Assert.Single(XDocument.Load(xml).Descendants(drawing + "contour-path"));
            Assert.Equal(contour.PathData, (string?)path.Attribute(svg + "d"));
        }
        output.Position = 0;
        var restored = await DocumentStore.OpenAsync(output, "edited-contour.odt");
        var changed = Assert.IsType<TextDocument>(restored.Snapshot.Document).Paragraphs[0].Runs
            .Select(run => run.Picture).OfType<TextPicture>().Single();
        Assert.Equal("Edited", changed.AlternateText);
        Assert.InRange(changed.Rotation, 23.999, 24.001);
        Assert.Equal(contour, changed.Anchor?.Contour);
    }

    [Fact]
    public void TransparentPictureCanGenerateACroppedOuterContourAndHole()
    {
        using var surface = SKSurface.Create(new SKImageInfo(64, 64));
        surface.Canvas.Clear(SKColors.Transparent);
        using var paint = new SKPaint { Color = PictureColor };
        surface.Canvas.DrawRect(new SKRect(12, 4, 60, 59), paint);
        paint.BlendMode = SKBlendMode.Clear;
        surface.Canvas.DrawRect(new SKRect(24, 20, 42, 46), paint);
        using var image = surface.Snapshot();
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        var asset = RasterAsset.Read(png.ToArray());
        var picture = MakePicture(asset, new(Wrap: TextPictureWrap.Through)) with { Crop = new(1d / 8, 0, 0, 0) };
        var contour = DocumentOutput.CreateWordPictureContour(picture, asset);
        Assert.NotNull(contour);
        Assert.False(contour.Edited);
        var loops = contour.Flatten(System.Numerics.Matrix3x2.Identity);
        Assert.Equal(2, loops.Count);
        Assert.All(loops, loop => Assert.True(loop.Closed));
        Assert.InRange(loops[0].Points.Min(point => point.X), 1330, 1710);
        Assert.InRange(loops[1].Points.Min(point => point.X), 6000, 6375);
    }

    private static void EditPart(MemoryStream stream, string name, Action<XDocument> edit)
    {
        stream.Position = 0;
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
        {
            var entry = archive.GetEntry(name);
            Assert.NotNull(entry);
            XDocument xml;
            using (var part = entry.Open()) xml = XDocument.Load(part);
            edit(xml);
            entry.Delete();
            using var result = archive.CreateEntry(name).Open();
            xml.Save(result);
        }
        stream.Position = 0;
    }

    private static TextPicture MakePicture(RasterAsset asset, TextPictureAnchor anchor) =>
        new(Guid.NewGuid(), asset.Id, 82, 58, AlternateText: "Floating review image") { Anchor = anchor };

    private static RasterAsset Asset()
    {
        using var surface = SKSurface.Create(new SKImageInfo(24, 16));
        surface.Canvas.Clear(PictureColor);
        using var image = surface.Snapshot();
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        return RasterAsset.Read(png.ToArray());
    }

    private static async Task<SKBitmap> Render(DocumentSnapshot snapshot)
    {
        using var output = new MemoryStream();
        var receipt = await DocumentOutput.RenderPagePngAsync(snapshot, output, new(Dpi: 72));
        Assert.Equal(320, receipt.PixelWidth);
        Assert.Equal(300, receipt.PixelHeight);
        return SKBitmap.Decode(output.ToArray());
    }
}
