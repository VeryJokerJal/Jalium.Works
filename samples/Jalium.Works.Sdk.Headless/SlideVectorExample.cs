using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using SkiaSharp;

internal static class SlideVectorExample
{
    internal const string Verified = "Reopened native SVG and verified vector slide output and the preserved 3D poster.";

    internal static async Task VerifyAsync(CancellationToken token)
    {
        var first = DocumentFactory.CreateSlide();
        var second = DocumentFactory.CreateSlide();
        var svg = SlideVisualAsset.ReadSvg("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 80 40"><g transform="translate(3 2)"><rect x="5" y="4" width="54" height="30" rx="6" fill="#1F6577"/><path d="M22 20L31 27 45 12" fill="none" stroke="white" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"/></g></svg>"""u8);
        var model = SlideVisualAsset.ReadGlb(MakeSampleModel());
        using var bitmap = new SKBitmap(24, 24);
        bitmap.Erase(new SKColor(96, 58, 141));
        using var snapshot = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        var preview = RasterAsset.Read(snapshot.AsSpan());
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [first, second], 220, 140));
        PowerPointSdk.InsertVisual(session, first.Id, svg, bounds: new LogicalBounds(20, 20, 160, 80), alternateText: "Vector approval check");
        PowerPointSdk.InsertVisual(session, second.Id, model, preview, new LogicalBounds(20, 20, 80, 80), "Preserved model preview");

        foreach (var format in new[] { DocumentFormat.Pptx, DocumentFormat.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format, cancellationToken: token);
            stream.Position = 0;
            if (format == DocumentFormat.Pptx)
            {
                using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
                if (zip.GetEntry($"ppt/media/{svg.Id:N}.svg") is null || zip.GetEntry($"ppt/media/{model.Id:N}.glb") is null ||
                    zip.Entries.Count(part => part.FullName.StartsWith("ppt/media/", StringComparison.Ordinal) && part.FullName.EndsWith(".png", StringComparison.Ordinal)) != 2)
                    throw new InvalidDataException("Native SVG, GLB, or compatibility preview parts were missing.");
            }
            stream.Position = 0;
            await using var reopened = await PowerPointSdk.OpenAsync(stream, new WorksOpenOptions("visuals" + DocumentStore.Extension(format)), token);
            var vector = PowerPointSdk.GetVisuals(reopened, first.Id).Single();
            var glb = PowerPointSdk.GetVisuals(reopened, second.Id).Single();
            var document = PowerPointSdk.GetDocument(reopened);
            if (PowerPointSdk.GetVisualDisplay(reopened, first.Id, vector.Id) != SlideVisualDisplay.Vector ||
                PowerPointSdk.GetVisualDisplay(reopened, second.Id, glb.Id) != SlideVisualDisplay.Poster ||
                !document.VisualAssets[vector.Visual!.AssetId].Bytes.AsSpan().SequenceEqual(svg.Bytes.AsSpan()) ||
                !document.VisualAssets[glb.Visual!.AssetId].Bytes.AsSpan().SequenceEqual(model.Bytes.AsSpan()))
                throw new InvalidDataException("The original vector or model bytes changed on reopen.");
            await using var vectorOnly = PowerPointSdk.FromDocument(document with { Slides = [document.Slides[0]] });
            var fixedPage = await vectorOnly.LayoutAsync(cancellationToken: token);
            if (Encoding.ASCII.GetString(fixedPage.FixedPagePdf.AsSpan()).Contains("/Subtype /Image", StringComparison.Ordinal))
                throw new InvalidDataException("The SVG used raster image data on the fixed vector page.");
            await CheckPng(reopened, 1, new SKColor(31, 101, 119));
            await CheckPng(reopened, 2, new SKColor(96, 58, 141));
        }
        Console.WriteLine(Verified);

        async Task CheckPng(WorksSession reopened, int page, SKColor expected)
        {
            using var png = new MemoryStream();
            await reopened.RenderPagePngAsync(png, new PngPageOptions(PageNumber: page, Dpi: 72), cancellationToken: token);
            using var image = SKBitmap.Decode(png.ToArray());
            if (image.GetPixel(45, 40) != expected) throw new InvalidDataException("The SVG or 3D poster did not appear in fixed PNG output.");
        }
    }

    private static byte[] MakeSampleModel()
    {
        var json = """{"asset":{"version":"2.0"},"scenes":[{}],"scene":0}""";
        var source = Encoding.UTF8.GetBytes(json.PadRight((json.Length + 3) / 4 * 4));
        var file = new byte[20 + source.Length];
        "glTF"u8.CopyTo(file);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(8), file.Length);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(12), source.Length);
        "JSON"u8.CopyTo(file.AsSpan(16));
        source.CopyTo(file, 20);
        return file;
    }
}
