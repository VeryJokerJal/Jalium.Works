using System.Numerics;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using PdfSharp.Pdf.IO;

namespace Jalium.Works.Tests;

public sealed class PdfPressOutputTests
{
    private static readonly SrgbColor Navy = new(36, 72, 130);
    private static readonly SrgbColor Orange = new(224, 104, 32);
    private static readonly CmykInk Recipe = new(.8, .52, .12, .04);
    private static readonly PdfPressOptions Options = new()
    {
        Inks = [new(Navy, Recipe), new(Orange, SpotName: "晴橙 / #42"), new(new(3, 9, 8), SpotName: "Unused")],
        Bleed = new(9, 10, 13, 12)
    };

    private static PresentationDocument Deck(bool addText = false)
    {
        var shapes = new List<SlideObject>
        {
            new(Guid.NewGuid(), SlideObjectKind.Rectangle, new(18, 20, 82, 55), Fill: Navy.Hex),
            new(Guid.NewGuid(), SlideObjectKind.Rectangle, new(130, 20, 82, 55), Fill: Orange.Hex)
        };
        if (addText) shapes.Add(new(Guid.NewGuid(), SlideObjectKind.Text, new(20, 78, 192, 58), "Ink proof", 16, Orange.Hex));
        return new(Guid.NewGuid(), [new Slide(Guid.NewGuid(), "#FFFFFF", [.. shapes])], 238, 146);
    }

    [Fact]
    public void PackedColorsAlphaAndLabMatchTheFixedRaster()
    {
        var red = new SrgbColor(255, 0, 0);
        Assert.Equal(new SrgbColor(76, 76, 76), red.Grayscale());
        Assert.Equal("#80244882", (Navy with { Alpha = 128 }).Hex);
        Assert.True(SrgbColor.TryParse(" #80244882 ", out var translucent));
        Assert.False(SrgbColor.TryParse("#54", out _));
        Assert.False(SrgbColor.TryParse("CC1234", out _));
        Assert.Equal(translucent, SrgbColor.FromArgb(translucent.Argb));
        var paper = new SrgbColor(255, 255, 255);
        Assert.InRange(paper.Compare(new(0, 0, 0)).DeltaE76, 99.999, 100.001);
        Assert.InRange(red.Compare(new(0, 255, 0)).DeltaE76, 170.55, 170.60);
        Assert.Equal(0, red.Compare(red).DeltaE76);
        Assert.Equal(0, (red with { Alpha = 0 }).Compare(paper).MaxChannelError);
        Assert.Throws<ArgumentException>(() => red.Compare(red, translucent));
        Assert.Equal(new SrgbColor(128, 0, 127), (red with { Alpha = 128 }).Over(new(0, 0, 255)));
        var front = new FixedRasterSurface(1, 1);
        var back = new FixedRasterSurface(1, 1);
        foreach (byte alpha in new byte[] { 0, 1, 65, 127, 128, 251, 255 })
        foreach (byte opacity in new byte[] { 0, 20, 201, 255 })
        {
            var one = Orange with { Alpha = alpha };
            var two = Navy with { Alpha = opacity };
            front.Clear(one.Argb);
            back.Clear(two.Argb);
            back.CompositeLayer(front, 1, default);
            var pixel = back.Pixels;
            Assert.Equal(one.Over(two), new SrgbColor(pixel[0], pixel[1], pixel[2], pixel[3]));
        }
    }

    [Fact]
    public async Task ProcessAndSpotSwatchesStayVectorWithAnEmbeddedDefaultProfile()
    {
        await using var session = PowerPointSdk.FromDocument(Deck(true));
        var revision = session.GetSnapshot().Revision;
        var result = await session.PreparePressPdfAsync("Proof", Options, revision: revision);
        var report = result.Report;
        var artifact = result.Pdf;
        Assert.Equal(revision, artifact.Revision);
        Assert.Equal("1.7", report.PdfVersion);
        Assert.Equal(new PdfPressPage(1, 238, 146, 216, 124), Assert.Single(report.Pages));
        Assert.Equal(PdfInkDisposition.ProcessCmyk, report.Inks[0].Disposition);
        Assert.Equal(Recipe.ApproximateSrgb(), report.Inks[0].Preview);
        Assert.Equal(PdfInkDisposition.Separation, report.Inks[1].Disposition);
        Assert.True(report.Inks[1].PaintCount >= 2);
        Assert.Equal(PdfInkDisposition.Unused, report.Inks[2].Disposition);
        Assert.Contains(report.Notices, n => n.Code == "INK-UNUSED");
        Assert.NotEmpty(report.Fonts);
        string ascii = Encoding.ASCII.GetString(artifact.Bytes);
        Assert.Contains("/BleedBox [0 0 238 146]", ascii);
        Assert.Contains("/TrimBox [9 12 225 136]", ascii);
        Assert.Contains("/DefaultRGB [/ICCBased ", ascii);
        Assert.Contains("/JWSpot2 [/Separation /#E6#99#B4#E6#A9#99#20#2F#20#2342 /DeviceRGB", ascii);
        Assert.DoesNotContain("/JWSpot3", ascii);
        Assert.DoesNotContain("/Subtype /Image", ascii);
        var content = PageContents(artifact);
        Assert.Contains("0.8 0.52 0.12 0.04 k", content);
        Assert.Contains("/JWSpot2 cs\n1 scn", content);
        Assert.Contains("Ink proof", await DocumentOutput.ReadPdfTextAsync([.. artifact.Bytes], 1));
        await Assert.ThrowsAsync<WorksSdkException>(() => session.PreparePressPdfAsync("Proof", Options, revision: revision + 1));
    }

    [Fact]
    public async Task UnsupportedSpotsHaveAnExplicitRefusalOrAnExactAlternateAndNoPlate()
    {
        var snapshot = new DocumentSnapshot(9, Deck());
        await Assert.ThrowsAsync<NotSupportedException>(() => DocumentOutput.RenderPressPdfAsync(snapshot, "No spots",
            Options with { SpotPolicy = PdfSpotPolicy.Reject }));
        var proof = await DocumentOutput.RenderPressPdfAsync(snapshot, "Alternate",
            Options with { SpotPolicy = PdfSpotPolicy.ConvertToSrgb });
        var ink = proof.Report.Inks[1];
        Assert.Equal(PdfInkDisposition.ConvertedToSrgb, ink.Disposition);
        Assert.Equal(Orange, ink.Preview);
        Assert.Equal(1, ink.PaintCount);
        Assert.Contains(proof.Report.Notices, n => n.Code == "SPOT-SRGB" && n.Message.Contains(Orange.Hex));
        Assert.DoesNotContain("/Separation", Encoding.ASCII.GetString(proof.Pdf.Bytes));
        Assert.Contains("0.878431 0.407843 0.12549 rg", PageContents(proof.Pdf));
        Assert.Contains("0.8 0.52 0.12 0.04 k", PageContents(proof.Pdf));
        var regular = await DocumentOutput.RenderPdfAsync(snapshot, "Default");
        Assert.DoesNotContain("/TrimBox", Encoding.ASCII.GetString(regular.Bytes));
        Assert.DoesNotContain("/JWSpot", PageContents(regular));
    }

    [Fact]
    public async Task ImageResolutionAndTransparencyAreMeasuredAtPlacement()
    {
        var deck = Deck();
        var encoded = PngPageWriter.EncodeCompactPicture(new(2, 1, [8, 50, 169, 128, 255, 104, 8, 255], true), 10000, default);
        var image = RasterAsset.Read(encoded!);
        var placed = new SlideObject(Guid.NewGuid(), SlideObjectKind.Image, new(50, 90, 72, 36),
            AssetId: image.Id, Rotation: 20);
        var slide = deck.Slides[0];
        deck = deck with { Slides = [slide with { Objects = slide.Objects.Add(placed) }], Assets = deck.Assets.Add(image.Id, image) };
        var output = await DocumentOutput.RenderPressPdfAsync(new(3, deck), "Image proof", Options);
        Assert.Equal(1, output.Report.ImagePlacements);
        Assert.InRange(output.Report.LowestImageDpi!.Value, 1.999, 2.001);
        Assert.True(output.Report.UsesTransparency);
        Assert.Contains(output.Report.Notices, n => n.Code == "IMAGE-DPI" && n.Page == 1);
        Assert.Contains(output.Report.Notices, n => n.Code == "RGB-CONTINUOUS");
        var job = new PdfPressJob(Options);
        job.ObserveImage(2, new(1, 1, [0, 0, 0, 255]), FixedPageRect.Create(0, 0, 1, 1),
            new Matrix3x2(1, 0, 1, 1, 9, -2));
        Assert.InRange(job.Report(new()).LowestImageDpi!.Value, 44.49, 44.51);
    }

    [Fact]
    public async Task GrayAndTrimOptionsAreValidatedBeforePublication()
    {
        var snapshot = new DocumentSnapshot(1, Deck());
        var gray = await DocumentOutput.RenderPressPdfAsync(snapshot, "Gray",
            new() { Grayscale = true, Bleed = PdfBleed.Millimeters(3) });
        Assert.InRange(gray.Report.Pages[0].TrimWidth, 220.99, 221.0);
        Assert.Contains(NativePdfSyntax.Number(Navy.Grayscale().Red / 255d) + " g", PageContents(gray.Pdf));
        Assert.DoesNotContain(" rg\n", PageContents(gray.Pdf));
        foreach (var invalid in new PdfPressOptions[]
        {
            Options with { Grayscale = true }, Options with { Bleed = new(double.NaN, 0, 0, 0) },
            Options with { Bleed = new(0, 121, 0, 25) }, Options with { MinimumImageDpi = 0 },
            new() { Inks = [new(Orange, SpotName: "None")] },
            new() { Inks = [new(Orange, SpotName: "A\nB")] },
            new() { Inks = [new(Orange, Recipe), new(Orange, SpotName: "B")] },
            new() { Inks = [new(Orange, new CmykInk(double.NaN, 0, 0, 0))] },
            new() { Inks = [new(Orange, Recipe, "Both")] }
        })
            await Assert.ThrowsAsync<ArgumentException>(() => DocumentOutput.RenderPressPdfAsync(snapshot, "Invalid", invalid));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DocumentOutput.RenderPressPdfAsync(snapshot, "Stopped",
            Options, cancellationToken: canceled.Token));
    }

    private static string PageContents(PdfArtifact pdf)
    {
        using var bytes = new MemoryStream(pdf.Bytes);
        using var parsed = PdfReader.Open(bytes, PdfDocumentOpenMode.Import);
        return Encoding.ASCII.GetString(parsed.Pages[0].Contents.CreateSingleContent().Stream!.UnfilteredValue);
    }
}
