using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using PdfReader = UglyToad.PdfPig.PdfDocument;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class PresentationPrintTests
{
    [Fact]
    public async Task PdfAndHighResolutionPngUseTheSameSelectedRevisionAndPaper()
    {
        var deck = Deck();
        await using var session = PowerPointSdk.FromDocument(deck);
        var environment = new FixedPageSettings(DateTimeOffset.UnixEpoch, "en-US", TimeZoneInfo.Utc.Id);
        var job = PowerPointSdk.PreparePrint(session, Options() with { FirstSlide = 2 }, environment: environment);
        Assert.Equal(new[] { 3, 4 }, job.SlideNumbers);
        Assert.Equal(new LogicalBounds(30, 20, 240, 180), job.PrintableArea);
        var hidden = PowerPointSdk.PreparePrint(session, job.Options with { IncludeHiddenSlides = true });
        Assert.Equal(new[] { 2, 3, 4 }, hidden.SlideNumbers);

        var latest = deck.Slides[2] with { Objects = [Caption("Changed", new(50, 50, 95, 24))] };
        session.ApplyCommands(new ApplyRequest(session.DocumentId, 0, Guid.NewGuid(), "editor",
            [new SetSlides([deck.Slides[0], deck.Slides[1], latest, deck.Slides[3]])]));
        var pdf = await job.RenderPdfAsync("Frozen presentation");
        Assert.Equal(0, pdf.Revision);
        Assert.Equal(2, pdf.PageCount);
        using var parsed = PdfReader.Open(pdf.Bytes);
        foreach (var page in parsed.GetPages())
        {
            Assert.Equal(300, (double)page.Width);
            Assert.Equal(240, (double)page.Height);
        }
        string first = await DocumentOutput.ReadPdfTextAsync([.. pdf.Bytes], 1);
        Assert.Contains("Portrait", first);
        Assert.DoesNotContain("Changed", first);
        Assert.DoesNotContain("Clipped", first);
        Assert.Contains("Last slide", await DocumentOutput.ReadPdfTextAsync([.. pdf.Bytes], 2));
        Assert.All(parsed.GetPage(1).Letters, letter =>
        {
            Assert.InRange(letter.BoundingBox.Left, 30, 270);
            Assert.InRange(letter.BoundingBox.Right, 30, 270);
        });

        var full = await Render(job, new(Dpi: 144));
        var region = new LogicalBounds(28, 48, 42, 45);
        var crop = await Render(job, new(Dpi: 144, Clip: region));
        Assert.Equal((600, 480), (full.Width, full.Height));
        Assert.Equal((84, 90), (crop.Width, crop.Height));
        for (int y = 0; y < crop.Height; y++)
            Assert.True(full.Pixels.AsSpan(((y + 96) * full.Width + 56) * 4, crop.Width * 4)
                .SequenceEqual(crop.Pixels.AsSpan(y * crop.Width * 4, crop.Width * 4)), $"Pixel row {y}");
        Pixel(full, 59, 142, [255, 255, 255, 255]);
        Pixel(full, 80, 128, [223, 73, 29, 255]);
        Pixel(full, 80, 90, [255, 255, 255, 255]);
        Pixel(full, 530, 320, [240, 242, 244, 255]);

        var request = new PngPageOptions(2, 600, new(48, 54, 24, 12), CalculationTime: DateTimeOffset.UnixEpoch.AddDays(1))
        {
            CultureName = "fr-FR",
            WorksheetSource = new("unrelated.xlsx")
        };
        var plan = await job.PreflightPagePngAsync(request);
        Assert.Equal(deck.Id, plan.DocumentId);
        Assert.Equal("works-png-presentation-print-1", plan.RendererVersion);
        Assert.Equal((300d, 240d), (plan.PageWidth, plan.PageHeight));
        Assert.Equal(environment.CalculationTime, plan.Options.CalculationTime);
        Assert.Equal(environment.CultureName, plan.Options.CultureName);
        Assert.Null(plan.Options.WorksheetSource);
        using var sharp = new MemoryStream();
        var highResolution = await job.RenderPagePngAsync(sharp, request);
        Assert.Equal(plan.Image, highResolution);
        Assert.Equal((0L, 2, 200, 100), (highResolution.Revision, highResolution.PageNumber,
            highResolution.PixelWidth, highResolution.PixelHeight));

        var otherJob = PowerPointSdk.PreparePrint(session, job.Options with { Paper = new(330, 240) },
            revision: job.Revision, environment: environment);
        string destination = Path.Combine(Path.GetTempPath(), $"works-print-preflight-{Guid.NewGuid():N}.png");
        byte[] existing = "prior print preview"u8.ToArray();
        await File.WriteAllBytesAsync(destination, existing);
        try
        {
            await Assert.ThrowsAsync<EditConflictException>(() =>
                otherJob.ExportPagePngWithPreflightAsync(destination, plan, true, default));
            Assert.Equal(existing, await File.ReadAllBytesAsync(destination));
            Assert.Equal(plan.Image, await job.ExportPagePngWithPreflightAsync(destination, plan, true, default));
            Assert.Equal(sharp.ToArray(), await File.ReadAllBytesAsync(destination));
        }
        finally { File.Delete(destination); }
    }

    [Theory]
    [InlineData(PresentationPrintScale.Fit, true, true)]
    [InlineData(PresentationPrintScale.Fill, false, false)]
    [InlineData(PresentationPrintScale.ActualSize, true, false)]
    public async Task PaperMarginsClipFitFillAndActualSize(PresentationPrintScale scale, bool topIsWhite, bool hasFullWidth)
    {
        var slide = new Slide(Guid.NewGuid(), "#0059C2", []);
        var job = DocumentOutput.PreparePresentationPrint(
            new(3, new PresentationDocument(Guid.NewGuid(), [slide], 200, 100)), Options() with { Scale = scale });
        var page = await Render(job, new(Dpi: 72));
        byte[] white = [255, 255, 255, 255], blue = [0, 89, 194, 255];
        Pixel(page, 29, 100, white);
        Pixel(page, 270, 100, white);
        Pixel(page, 150, 19, white);
        Pixel(page, 150, 200, white);
        Pixel(page, 150, 23, topIsWhite ? white : blue);
        Pixel(page, 33, 100, hasFullWidth || scale == PresentationPrintScale.Fill ? blue : white);
        Pixel(page, 150, 100, blue);
    }

    [Fact]
    public async Task MonochromeOutputTransformsVectorsImagesAndTextWithoutChangingTheSnapshot()
    {
        byte[] source = [255, 30, 90, 255, 16, 83, 151, 80, 33, 115, 229, 200, 210, 20, 130, 255];
        var image = RasterAsset.Read(PngPageWriter.EncodeRgba(2, 2, source));
        var svg = SlideVisualAsset.ReadSvg("""
            <svg xmlns="http://www.w3.org/2000/svg" width="20" height="20">
              <circle cx="10" cy="10" r="9" fill="#5325AF"/>
            </svg>
            """u8);
        var slide = new Slide(Guid.NewGuid(), "#FAFFDF",
        [
            new(Guid.NewGuid(), SlideObjectKind.Ellipse, new(5, 15, 42, 43), Fill: "#223F7F", Stroke: "#980F33", Rotation: 18),
            new(Guid.NewGuid(), SlideObjectKind.Image, new(66, 15, 36, 36), AssetId: image.Id)
            {
                PictureOpacity = .8, PictureMask = SlidePictureMask.Ellipse
            },
            new SlideObject(Guid.NewGuid(), SlideObjectKind.Image, new(118, 15, 40, 40))
                { Visual = new(SlideVisualKind.Svg, svg.Id) },
            Caption("Readable text", new(44, 61, 140, 29))
        ]);
        var deck = new PresentationDocument(Guid.NewGuid(), [slide], 200, 100)
            { Assets = new[] { image }.ToImmutableDictionary(asset => asset.Id), VisualAssets = new[] { svg }.ToImmutableDictionary(asset => asset.Id) };
        var snapshot = new DocumentSnapshot(4, deck);
        var color = DocumentOutput.PreparePresentationPrint(snapshot);
        var gray = DocumentOutput.PreparePresentationPrint(snapshot, new() { Color = PresentationPrintColor.Grayscale });
        var binary = DocumentOutput.PreparePresentationPrint(snapshot, new() { Color = PresentationPrintColor.BlackAndWhite });
        var grayPng = await Render(gray, new(Dpi: 144));
        var monoPng = await Render(binary, new(Dpi: 144));
        var clearPng = await Render(binary, new(Dpi: 72, Background: PngBackground.Transparent));
        for (int offset = 0; offset < grayPng.Pixels.Length; offset += 4)
        {
            Assert.Equal(grayPng.Pixels[offset], grayPng.Pixels[offset + 1]);
            Assert.Equal(grayPng.Pixels[offset], grayPng.Pixels[offset + 2]);
            byte ink = monoPng.Pixels[offset];
            Assert.True(ink is 0 or 255);
            Assert.Equal(ink, monoPng.Pixels[offset + 1]);
            Assert.Equal(ink, monoPng.Pixels[offset + 2]);
        }
        Pixel(clearPng, 0, 0, [0, 0, 0, 0]);
        Pixel(monoPng, 45, 65, [0, 0, 0, 255]);
        Pixel(monoPng, 276, 70, [0, 0, 0, 255]);
        Pixel(await Render(color, new(Dpi: 72)), 138, 35, [83, 37, 175, 255]);
        foreach (var job in new[] { gray, binary })
        {
            var pdf = await job.RenderPdfAsync("Monochrome");
            Assert.Contains("Readable text", await DocumentOutput.ReadPdfTextAsync([.. pdf.Bytes], 1));
        }
        Assert.Equal("#FAFFDF", deck.Slides[0].Background);
        Assert.Equal(source, RasterAssetDecoder.Decode(image).Pixels);
    }

    [Fact]
    public async Task InvalidAndCanceledPrintsKeepTheDestinationIntact()
    {
        var deck = Deck();
        var snapshot = new DocumentSnapshot(4, deck);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            DocumentOutput.PreparePresentationPrint(snapshot, Options() with { Paper = new(double.NaN, 300) }));
        Assert.Throws<ArgumentException>(() =>
            DocumentOutput.PreparePresentationPrint(snapshot, Options() with { Margins = new(150, 0, 150, 0) }));
        Assert.Throws<ArgumentException>(() =>
            DocumentOutput.PreparePresentationPrint(snapshot, Options() with { SlideCrop = new(0, 5, 100, 120) }));
        Assert.Throws<InvalidOperationException>(() =>
            DocumentOutput.PreparePresentationPrint(snapshot, Options() with { FirstSlide = 2, LastSlide = 2 }));
        var job = DocumentOutput.PreparePresentationPrint(snapshot, Options());
        var path = Path.Combine(Path.GetTempPath(), $"works-print-{Guid.NewGuid():N}.png");
        try
        {
            await File.WriteAllTextAsync(path, "previous version");
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                () => job.ExportPagePngAsync(path, new(4), overwrite: true));
            using var cancellation = new CancellationTokenSource();
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => job.ExportPagePngAsync(path, new(), overwrite: true, cancellation.Token));
            Assert.Equal("previous version", await File.ReadAllTextAsync(path));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(PresentationPrintLayout.Notes, PresentationPrintColor.Color)]
    [InlineData(PresentationPrintLayout.Handouts, PresentationPrintColor.BlackAndWhite)]
    public async Task ManagedPreviewAndPrinterPixelsMatchTheSamePaperPng(PresentationPrintLayout layout, PresentationPrintColor color)
    {
        var deck = Deck();
        deck = deck with { Slides = deck.Slides.SetItem(0, deck.Slides[0] with { Notes = "Print notes for this source." }) };
        var job = DocumentOutput.PreparePresentationPrint(new(12, deck), new()
        {
            Paper = new(350, 470), Layout = layout, Color = color
        });
        var first = await job.RenderPrintPageAsync(1, 350, 470, CancellationToken.None);
        var exported = await Render(job, new(Dpi: 72));
        Assert.Equal((350, 470), (first.Width, first.Height));
        Assert.True(first.Pixels.AsSpan().SequenceEqual(exported.Pixels));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(6)]
    [InlineData(9)]
    public void HandoutGroupsVisibleSourcesIntoPhysicalPages(int slidesPerPage)
    {
        var slides = Enumerable.Range(1, 13).Select(number =>
            new Slide(Guid.NewGuid(), "#FFFFFF", [], Hidden: number is 2 or 10)).ToImmutableArray();
        var snapshot = new DocumentSnapshot(7, new PresentationDocument(Guid.NewGuid(), slides, 200, 100));
        var job = DocumentOutput.PreparePresentationPrint(snapshot, new()
        {
            Layout = PresentationPrintLayout.Handouts, SlidesPerHandout = slidesPerPage, LastSlide = 12
        });
        int[] expected = [1, 3, 4, 5, 6, 7, 8, 9, 11, 12];
        Assert.Equal(expected, job.SlideNumbers);
        Assert.Equal((expected.Length + slidesPerPage - 1) / slidesPerPage, job.PageCount);
        Assert.Equal(expected, job.Pages.SelectMany(page => page.Slides).Select(slide => slide.SlideNumber));
        Assert.Equal(Enumerable.Range(1, job.PageCount), job.Pages.Select(page => page.Number));
        Assert.All(job.Pages, page => Assert.Null(page.NotesPart));
    }

    [Fact]
    public async Task HandoutRespectsPrintOrderAndMasterAndExcludesSpeakerNotes()
    {
        var before = Deck();
        before = before with
        {
            Slides = [.. before.Slides.Select(slide => slide with { Notes = "INTERNAL SPEAKER CONTENT" })],
            HandoutMaster = new()
            {
                Header = new("Planning packet") { Color = "#13805F" },
                Footer = new("Internal distribution"),
                Date = new() { AutomaticDate = true },
                Background = "#E5F6F2",
                PageNumber = new() { Alignment = ParagraphAlignment.Right }
            }
        };
        var time = new FixedPageSettings(new(2026, 12, 4, 19, 0, 0, TimeSpan.Zero), "en-US", "UTC");
        var options = Options() with
        {
            Paper = new(430, 550), Layout = PresentationPrintLayout.Handouts, SlidesPerHandout = 4,
            ShowSlideNumbers = false, IncludeHiddenSlides = true, HandoutOrder = PresentationHandoutOrder.Columns
        };
        var job = DocumentOutput.PreparePresentationPrint(new(12, before), options, time);
        var sheet = Assert.Single(job.Pages);
        Assert.Equal(sheet.Slides[0].Bounds.X, sheet.Slides[1].Bounds.X);
        Assert.True(sheet.Slides[0].Bounds.Y < sheet.Slides[1].Bounds.Y);
        Assert.Equal(sheet.Slides[0].Bounds.Y, sheet.Slides[2].Bounds.Y);

        var pdf = await job.RenderPdfAsync("Handout");
        Assert.Equal((12L, 1), (pdf.Revision, pdf.PageCount));
        string text = await DocumentOutput.ReadPdfTextAsync([.. pdf.Bytes], 1);
        Assert.Contains("Planning packet", text);
        Assert.Contains("Internal distribution", text);
        Assert.Contains("12/4/2026", text);
        Assert.Contains("Hidden", text);
        Assert.DoesNotContain("INTERNAL SPEAKER CONTENT", text);
        Assert.DoesNotContain("Clipped", text);
        using var reader = PdfReader.Open(pdf.Bytes);
        var page = reader.GetPage(1);
        Assert.Contains(page.GetWords(), word => word.Text == "1" && word.BoundingBox.Right > 350 && word.BoundingBox.Top < 85 && word.BoundingBox.Bottom >= 40);

        var picture = await Render(job, new(Dpi: 72));
        Pixel(picture, 34, 23, [229, 246, 242, 255]);
        var paperOnly = DocumentOutput.PreparePresentationPrint(new(12, before), options with { UseMaster = false }, time);
        Pixel(await Render(paperOnly, new(Dpi: 72)), 34, 23, [255, 255, 255, 255]);
    }

    [Fact]
    public async Task NotesContinueWithoutMixingSourcesOrReadingANewerRevision()
    {
        var deck = Deck();
        string notes = string.Join('\n', Enumerable.Range(1, 36).Select(index => $"Speaker cue {index:00}."));
        deck = deck with
        {
            Slides = [
                deck.Slides[0] with { Notes = notes },
                deck.Slides[1] with { Notes = "Omitted speaker notes" },
                deck.Slides[2] with { Notes = "Next source notes" }
            ],
            NotesPaper = new(300, 370),
            NotesMaster = new()
            {
                SlideFrame = new(20, 25, 260, 121),
                NotesBody = new() { Bounds = new(25, 170, 250, 164), PointSize = 12 }
            }
        };
        await using var session = PowerPointSdk.FromDocument(deck);
        var job = PowerPointSdk.PreparePrint(session, new() { Layout = PresentationPrintLayout.Notes, ShowSlideNumbers = false });
        Assert.Equal(new PresentationPrintPaper(300, 370), job.Paper);
        Assert.Equal(new[] { 1, 3 }, job.SlideNumbers);
        Assert.True(job.PageCount > 2);
        Assert.All(job.Pages[..^1], page =>
        {
            Assert.Equal(page.Number, page.NotesPart);
            Assert.Equal(1, Assert.Single(page.Slides).SlideNumber);
        });
        Assert.Equal(3, Assert.Single(job.Pages[^1].Slides).SlideNumber);
        Assert.Equal(1, job.Pages[^1].NotesPart);
        session.ApplyCommands(new(session.DocumentId, 0, Guid.NewGuid(), "editor",
            [new SetSlides(deck.Slides.SetItem(0, deck.Slides[0] with { Notes = "Later revision" }))]));
        var pdf = await job.RenderPdfAsync("Notes");
        Assert.Equal(0, pdf.Revision);
        var excerpts = new List<string>();
        for (int page = 1; page <= job.PageCount; page++)
            excerpts.Add(await DocumentOutput.ReadPdfTextAsync([.. pdf.Bytes], page));
        Assert.DoesNotContain(excerpts, excerpt => excerpt.Contains("Omitted") || excerpt.Contains("Later revision"));
        for (int index = 1; index <= 36; index++)
            Assert.Single(excerpts, excerpt => excerpt.Contains($"Speaker cue {index:00}."));
        Assert.DoesNotContain(excerpts[..^1], excerpt => excerpt.Contains("Next source notes"));
        Assert.Contains("Next source notes", excerpts[^1]);

        using var crop = new MemoryStream();
        var receipt = await job.RenderPagePngAsync(crop, new(job.PageCount, 600, new(25, 168, 27, 12)));
        Assert.Equal((0L, job.PageCount, 225, 100), (receipt.Revision, receipt.PageNumber, receipt.PixelWidth, receipt.PixelHeight));
    }

    [Fact]
    public async Task ThreeUpHandoutLeavesPrintableWritingLines()
    {
        var deck = Deck();
        var job = DocumentOutput.PreparePresentationPrint(new(0, deck), new()
        {
            Paper = new(420, 560), Layout = PresentationPrintLayout.Handouts, SlidesPerHandout = 3, ShowSlideNumbers = false
        });
        var first = Assert.Single(job.Pages).Slides[0].Bounds;
        var picture = await Render(job, new(Dpi: 144));
        int x = (picture.Width * 3) / 4;
        int above = (int)(first.Y * 2);
        int below = (int)((first.Y + first.Height) * 2);
        int inkRows = Enumerable.Range(above, below - above)
            .Count(y => picture.Pixels[(y * picture.Width + x) * 4] < 245);
        Assert.InRange(inkRows, 5, 40);
    }

    [Fact]
    public async Task NativeAndJournalCopiesRetainPrintMasterFieldsAndArtwork()
    {
        var image = RasterAsset.Read(PngPageWriter.EncodeRgba(1, 1, [21, 99, 114, 255]));
        var deck = Deck();
        deck = deck with
        {
            Slides = deck.Slides.SetItem(0, deck.Slides[0] with { Notes = "Read these notes first." }),
            NotesPaper = new(500, 700),
            NotesMaster = new()
            {
                SlideFrame = new(35, 35, 425, 255),
                NotesBody = new() { Bounds = new(40, 315, 420, 295), PointSize = 13 }
            },
            HandoutMaster = new()
            {
                Header = new("Work plan") { Bounds = new(25, 18, 159, 18), Color = "#263640", Bold = true },
                Date = new() { AutomaticDate = true, Bounds = new(340, 18, 140, 20) },
                PageNumber = new(Visible: false),
                Artwork = [new(Guid.NewGuid(), SlideObjectKind.Image, new(27, 660, 20, 20), AssetId: image.Id)]
            },
            Assets = new[] { image }.ToImmutableDictionary(asset => asset.Id)
        };
        await using var session = PowerPointSdk.FromDocument(deck);
        session.ApplyCommands(new(session.DocumentId, 0, Guid.NewGuid(), "test", [new SetSlides(deck.Slides.RemoveAt(1))]));
        foreach (var format in new[] { WorksFormat.Pptx, WorksFormat.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format);
            stream.Position = 0;
            if (format == WorksFormat.Pptx)
            {
                using (var native = global::DocumentFormat.OpenXml.Packaging.PresentationDocument.Open(stream, false))
                    Assert.Empty(new global::DocumentFormat.OpenXml.Validation.OpenXmlValidator().Validate(native)
                        .Select(error => error.Description));
                stream.Position = 0;
            }
            await using var reopened = await PowerPointSdk.OpenAsync(stream, new("master" + DocumentStore.Extension(format)));
            var copy = PowerPointSdk.GetDocument(reopened);
            Assert.Equal(deck.NotesPaper, copy.NotesPaper);
            Assert.Equal(deck.NotesMaster.SlideFrame, copy.NotesMaster!.SlideFrame);
            Assert.Equal(deck.NotesMaster.NotesBody.PointSize, copy.NotesMaster.NotesBody!.PointSize);
            Assert.Equal("Read these notes first.", copy.Slides[0].Notes);
            var master = Assert.IsType<PresentationPrintMaster>(copy.HandoutMaster);
            Assert.Equal(deck.HandoutMaster.Header, master.Header);
            Assert.True(master.Date!.AutomaticDate);
            Assert.False(master.PageNumber!.Visible);
            Assert.Equal(image.Id, Assert.Single(master.Artwork).AssetId);
            Assert.True(copy.Assets.ContainsKey(image.Id));
        }
    }

    private static PresentationPrintOptions Options() => new()
    {
        Paper = new(300, 240), Margins = new(30, 20, 30, 40), SlideCrop = new(40, 20, 120, 60)
    };

    private static PresentationDocument Deck() => new(Guid.NewGuid(),
        [
            new(Guid.NewGuid(), "#FFFFFF", [Caption("First slide", new(60, 50, 96, 28))]),
            new(Guid.NewGuid(), "#FFFFFF", [Caption("Hidden", new(60, 50, 96, 28))], Hidden: true),
            new(Guid.NewGuid(), "#F0F2F4",
            [
                new(Guid.NewGuid(), SlideObjectKind.Rectangle, new(30, 24, 46, 22), Fill: "#DF491D"),
                Caption("Portrait", new(65, 50, 73, 28)),
                Caption("Clipped", new(1, 51, 37, 28))
            ]),
            new(Guid.NewGuid(), "#FFFFFF", [Caption("Last slide", new(60, 50, 96, 28))])
        ], 200, 100);

    private static SlideObject Caption(string text, LogicalBounds bounds) =>
        new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, bounds, text, 11, "#1F335A")
        { TextBox = new(LatinFont: OperatingSystem.IsWindows() ? "Arial" : "DejaVu Sans", Wrap: false, Fit: SlideTextFit.None) };

    private static async Task<DecodedRaster> Render(PresentationPrintJob job, PngPageOptions options)
    {
        using var output = new MemoryStream();
        var receipt = await job.RenderPagePngAsync(output, options);
        var pixels = RasterAssetDecoder.Decode(RasterAsset.Read(output.ToArray()));
        Assert.Equal((receipt.PixelWidth, receipt.PixelHeight), (pixels.Width, pixels.Height));
        return pixels;
    }

    private static void Pixel(DecodedRaster page, int x, int y, byte[] color) =>
        Assert.Equal(color, page.Pixels.AsSpan((y * page.Width + x) * 4, 4).ToArray());
}
