using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Pdf;
using SkiaSharp;
using PdfFileReader = PdfSharp.Pdf.IO.PdfReader;

namespace Jalium.Works.Tests;

public sealed class PdfTextSearchTests
{
    [Fact]
    public async Task FindsIndividualMatchesAndAContinuedPhraseWithSeparateLineBounds()
    {
        await using var session = PdfSdk.FromDocument(Fixture());
        var report = await PdfSdk.SearchTextAsync(session, "audit");
        Assert.Equal(2, report.PageCount);
        Assert.Equal(1, report.PagesWithText);
        Assert.Equal(2, Assert.Single(report.PagesWithoutText));
        var hit = Assert.Single(report.Hits);
        Assert.Equal(2, hit.Count);
        Assert.Equal(new[] { 1, 2 }, hit.Occurrences.Select(item => item.Number));
        var first = Assert.Single(hit.Occurrences[0].Bounds);
        var second = Assert.Single(hit.Occurrences[1].Bounds);
        Assert.InRange(first.X, .13, .17);
        Assert.InRange(first.Y, .23, .29);
        Assert.InRange(second.Y, .52, .63);

        var phrase = Assert.Single((await PdfSdk.SearchTextAsync(session, "AUDIT    trail")).Hits);
        Assert.Equal(1, phrase.Count);
        var segments = Assert.Single(phrase.Occurrences).Bounds;
        Assert.Equal(2, segments.Length);
        Assert.True(segments[0].Y + segments[0].Height < segments[1].Y);
        Assert.Empty((await PdfSdk.SearchTextAsync(session, "no such text")).Hits);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public async Task KeepsHitRectanglesInTheRotatedVisibleCrop(int rotation)
    {
        var box = await FirstMatch(Cropped(0));
        var rotated = await FirstMatch(Cropped(rotation));
        var expected = rotation switch
        {
            90 => new LogicalBounds(1 - box.Y - box.Height, box.X, box.Height, box.Width),
            180 => new LogicalBounds(1 - box.X - box.Width, 1 - box.Y - box.Height, box.Width, box.Height),
            270 => new LogicalBounds(box.Y, 1 - box.X - box.Width, box.Height, box.Width),
            _ => box
        };
        Assert.InRange(Math.Abs(expected.X - rotated.X), 0, .007);
        Assert.InRange(Math.Abs(expected.Y - rotated.Y), 0, .007);
        Assert.InRange(Math.Abs(expected.Width - rotated.Width), 0, .007);
        Assert.InRange(Math.Abs(expected.Height - rotated.Height), 0, .007);

        static async Task<LogicalBounds> FirstMatch(PdfDocument input)
        {
            var report = await DocumentOutput.SearchPdfTextAsync(input.Bytes, "audit");
            var hit = Assert.Single(report.Hits);
            Assert.Equal(2, hit.Count);
            return Assert.Single(hit.Occurrences[0].Bounds);
        }
    }

    [Fact]
    public async Task DistinguishesMissingTextLayerAndHonorsPdfAuthorization()
    {
        await using var input = PdfSdk.FromDocument(Fixture());
        var scan = await PdfSdk.ComposePagesAsync([PdfSdk.GetDocument(input)], [new(0, 2)], "Image only");
        var blank = await DocumentOutput.SearchPdfTextAsync(scan.Document.Bytes, "audit");
        Assert.Equal(0, blank.PagesWithText);
        Assert.Empty(blank.Hits);
        var encrypted = await PdfSdk.ProtectCopyAsync(input, "word-read".AsMemory(), "word-owner".AsMemory(),
            new(PdfEncryptionAlgorithm.Aes128, AllowExtraction: false));
        await using var secure = PdfSdk.FromDocument(encrypted);
        Assert.Equal(PdfAccessError.PasswordRequired,
            (await Assert.ThrowsAsync<PdfAccessException>(() => PdfSdk.SearchTextAsync(secure, "audit"))).Error);
        using var reader = await PdfSdk.AuthorizeAsync(secure, "word-read".AsMemory());
        Assert.Equal(PdfAccessError.PermissionDenied,
            (await Assert.ThrowsAsync<PdfAccessException>(() => reader.SearchTextAsync("audit"))).Error);
        using var owner = await PdfSdk.AuthorizeAsync(secure, "word-owner".AsMemory());
        Assert.Equal(2, Assert.Single((await owner.SearchTextAsync("audit")).Hits).Count);
    }

    [Fact]
    public async Task ReportsAllOccurrencesWhenOnlyTheFirstSixHundredCanBeVisitedIndividually()
    {
        using var stream = new MemoryStream();
        using (var output = SKDocument.CreatePdf(stream))
        {
            using var face = SKTypeface.FromFamilyName("sans-serif");
            using var font = new SKFont(face, 10);
            using var paint = new SKPaint { Color = SKColors.Black };
            var text = string.Join(' ', Enumerable.Repeat("audit", 31));
            var page = output.BeginPage(Math.Max(880, 60 + font.MeasureText(text)), 580);
            for (int row = 0; row < 20; row++) page.DrawText(text, 30, 30 + row * 22, SKTextAlign.Left, font, paint);
            output.EndPage();
            output.BeginPage(880, 580).DrawText("audit", 30, 30, SKTextAlign.Left, font, paint);
            output.EndPage();
            output.Close();
        }
        var report = await DocumentOutput.SearchPdfTextAsync(ImmutableArray.Create(stream.ToArray()), "audit");
        Assert.True(report.OccurrencesLimited);
        Assert.Equal(621, report.Hits.Sum(page => page.Count));
        Assert.Equal(600, report.Hits[0].Occurrences.Length);
        Assert.Single(report.Hits[1].Occurrences);
    }

    private static PdfDocument Cropped(int rotation)
    {
        using var input = new MemoryStream(Fixture().Bytes.ToArray());
        using var file = PdfFileReader.Open(input, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Modify);
        file.Pages[0].CropBox = new PdfSharp.Pdf.PdfRectangle(new PdfSharp.Drawing.XPoint(20, 20), new PdfSharp.Drawing.XPoint(380, 244));
        file.Pages[0].Rotate = rotation;
        using var output = new MemoryStream();
        file.Save(output, closeStream: false);
        return new(Guid.NewGuid(), ImmutableArray.Create(output.ToArray()));
    }

    private static PdfDocument Fixture()
    {
        using var stream = new MemoryStream();
        using var output = SKDocument.CreatePdf(stream);
        using var face = SKTypeface.FromFamilyName("sans-serif");
        using var font = new SKFont(face, 14);
        using var paint = new SKPaint { Color = SKColors.Black };
        var page = output.BeginPage(420, 265);
        page.DrawText("audit", 60, 75, SKTextAlign.Left, font, paint);
        page.DrawText("trail continues on this line.", 60, 96, SKTextAlign.Left, font, paint);
        page.DrawText("Second AUDIT entry", 60, 158, SKTextAlign.Left, font, paint);
        output.EndPage();
        using var image = new SKBitmap(6, 6);
        image.Erase(SKColors.Blue);
        output.BeginPage(420, 265).DrawBitmap(image, SKRect.Create(90, 70, 150, 120));
        output.EndPage();
        output.Close();
        return new(Guid.NewGuid(), ImmutableArray.Create(stream.ToArray()));
    }
}
