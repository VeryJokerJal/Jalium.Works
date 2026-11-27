using System.Collections.Immutable;
using System.Text;
using Jalium.Works.Output;
using Jalium.Works.Pdf;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using SkiaSharp;
using PigFile = UglyToad.PdfPig.PdfDocument;
using ModelPdf = Jalium.Works.Engine.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class PdfRedactionTests
{
    [Fact]
    public async Task RedactedCopyHasOnlyNewPixelsAndOmitsDocumentAndPageObjects()
    {
        var original = CreateSource();
        await using var session = PdfSdk.FromDocument(original);
        Assert.Equal(2, (await DocumentOutput.FindPdfAsync(original.Bytes, "PRIVATE-TEXT-770")).Length);
        var requests = new List<PdfRedactionRenderRequest>();
        var progress = new List<PdfRedactionProgress>();
        var copy = await PdfSdk.CreateRedactedCopyAsync(session,
            [new(1, new(.25, .25, .62, .60)), new(1, new(.56, .51, .75, .72))],
            (source, page, _) =>
            {
                Assert.Same(original, source);
                requests.Add(page);
                return ValueTask.FromResult<ReadOnlyMemory<byte>>(PagePng(page.PixelWidth, page.PixelHeight));
            },
            dpi: 144, progress: new CaptureProgress(progress));

        Assert.NotEqual(original.Id, copy.Id);
        Assert.Equal(original.Bytes, PdfSdk.GetDocument(session).Bytes);
        Assert.Equal(new PdfRedactionRenderRequest(1, 126, 100, 252, 200), requests[0]);
        Assert.Equal(new PdfRedactionRenderRequest(2, 160, 200, 320, 400), requests[1]);
        Assert.Equal(new PdfRedactionProgress[] { new(1, 2), new(2, 2) }, progress);
        Assert.Empty(await DocumentOutput.FindPdfAsync(copy.Bytes, "PRIVATE-TEXT-770"));
        Assert.Contains("PRIVATE-AUTHOR-770", Encoding.ASCII.GetString(original.Bytes.AsSpan()));
        Assert.DoesNotContain("PRIVATE-AUTHOR-770", Encoding.ASCII.GetString(copy.Bytes.AsSpan()));
        Assert.DoesNotContain("PRIVATE-COMMENT-770", Encoding.ASCII.GetString(copy.Bytes.AsSpan()));
        Assert.DoesNotContain("PRIVATE-ATTACHMENT-770", Encoding.ASCII.GetString(copy.Bytes.AsSpan()));

        using var parsed = PdfReader.Open(new MemoryStream(copy.Bytes.ToArray()), PdfDocumentOpenMode.Import);
        Assert.Empty(parsed.Info.Author);
        Assert.Empty(parsed.Info.Title);
        foreach (var key in new[] { "/Metadata", "/AF", "/Names", "/AcroForm", "/Outlines", "/OCProperties", "/Perms" })
            Assert.False(parsed.Internals.Catalog.Elements.ContainsKey(key));
        foreach (PdfPage page in parsed.Pages)
            Assert.False(page.Elements.ContainsKey("/Annots"));

        using var reopened = PigFile.Open(copy.Bytes.ToArray());
        Assert.Equal(2, reopened.NumberOfPages);
        var first = reopened.GetPage(1);
        Assert.Equal(126, first.Width, 2);
        Assert.Equal(100, first.Height, 2);
        Assert.Empty(first.Letters);
        Assert.Empty(reopened.GetPage(2).Letters);
        using var masked = Image(first);
        using var untouched = Image(reopened.GetPage(2));
        Assert.Equal(SKColors.Black, masked.GetPixel(62, 49));
        Assert.Equal(SKColors.Black, masked.GetPixel(177, 134));
        Assert.Equal(SKColors.CornflowerBlue, masked.GetPixel(8, 8));
        Assert.Equal(SKColors.CornflowerBlue, untouched.GetPixel(120, 120));
    }

    [Fact]
    public async Task InvalidInputsFailWithoutPublishingAnyPartialResult()
    {
        var original = CreateSource();
        await using var session = PdfSdk.FromDocument(original);
        int renders = 0;
        ValueTask<ReadOnlyMemory<byte>> BadRenderer(ModelPdf _, PdfRedactionRenderRequest page, CancellationToken token)
        {
            renders++;
            return ValueTask.FromResult<ReadOnlyMemory<byte>>(PagePng(page.PixelWidth - 1, page.PixelHeight));
        }

        await Assert.ThrowsAsync<ArgumentException>(() => PdfSdk.CreateRedactedCopyAsync(session,
            [new(1, new(double.NaN, 0, 1, 1))], BadRenderer));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => PdfSdk.CreateRedactedCopyAsync(session,
            [new(3, new(0, 0, 1, 1))], BadRenderer));
        Assert.Equal(0, renders);
        await Assert.ThrowsAsync<InvalidDataException>(() => PdfSdk.CreateRedactedCopyAsync(session, [], BadRenderer));
        Assert.Equal(1, renders);

        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PdfSdk.CreateRedactedCopyAsync(session, [],
            (_, page, token) =>
            {
                cancellation.Cancel();
                return BadRenderer(original, page, token);
            }, cancellationToken: cancellation.Token));
        Assert.Equal(original.Bytes, PdfSdk.GetDocument(session).Bytes);
    }

    private static SKBitmap Image(UglyToad.PdfPig.Content.Page page)
    {
        var image = Assert.Single(page.GetImages());
        Assert.True(image.TryGetPng(out var png));
        return SKBitmap.Decode(png);
    }

    private static byte[] PagePng(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.CornflowerBlue);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }

    private static ModelPdf CreateSource()
    {
        using var file = new PdfDocument();
        file.Info.Title = "PRIVATE-TITLE-770";
        file.Info.Author = "PRIVATE-AUTHOR-770";
        var attachment = new PdfDictionary(file);
        attachment.Elements.SetName("/Type", "/EmbeddedFile");
        attachment.CreateStream(Encoding.ASCII.GetBytes("PRIVATE-ATTACHMENT-770"));
        file.Internals.AddObject(attachment);
        var specification = new PdfDictionary(file);
        specification.Elements.SetName("/Type", "/Filespec");
        specification.Elements.SetString("/F", "PRIVATE-ATTACHMENT-770.txt");
        var fileStreams = new PdfDictionary(file);
        fileStreams.Elements.SetReference("/F", attachment);
        specification.Elements.SetObject("/EF", fileStreams);
        file.Internals.Catalog.Elements.SetObject("/AF", new PdfArray(file, specification));
        for (int i = 0; i < 2; i++)
        {
            var page = file.AddPage();
            page.Width = XUnit.FromPoint(160);
            page.Height = XUnit.FromPoint(200);
            if (i == 0)
            {
                page.Rotate = 90;
                page.CropBox = new(new XPoint(20, 30), new XPoint(120, 156));
            }
            var font = new PdfDictionary(file);
            font.Elements.SetName("/Type", "/Font");
            font.Elements.SetName("/Subtype", "/Type1");
            font.Elements.SetName("/BaseFont", "/Helvetica");
            var fonts = new PdfDictionary(file);
            fonts.Elements.SetObject("/F1", font);
            var resources = new PdfDictionary(file);
            resources.Elements.SetObject("/Font", fonts);
            page.Elements.SetObject("/Resources", resources);
            page.Contents.AppendContent().CreateStream(Encoding.ASCII.GetBytes("BT /F1 8 Tf 23 90 Td (PRIVATE-TEXT-770) Tj ET"));
            var annotation = new PdfDictionary(file);
            annotation.Elements.SetName("/Type", "/Annot");
            annotation.Elements.SetName("/Subtype", "/Text");
            annotation.Elements.SetRectangle("/Rect", new(new XPoint(30, 48), new XPoint(50, 68)));
            annotation.Elements.SetString("/Contents", "PRIVATE-COMMENT-770");
            file.Internals.AddObject(annotation);
            page.Elements.SetObject("/Annots", new PdfArray(file, annotation.Reference!));
        }
        using var bytes = new MemoryStream();
        file.Save(bytes, closeStream: false);
        return new(Guid.NewGuid(), ImmutableArray.Create(bytes.ToArray()));
    }

    private sealed class CaptureProgress(List<PdfRedactionProgress> values) : IProgress<PdfRedactionProgress>
    {
        public void Report(PdfRedactionProgress value) => values.Add(value);
    }
}
