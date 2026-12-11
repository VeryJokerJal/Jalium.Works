using System.Globalization;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Pdf;
using SkiaSharp;

internal static class SourcePdfPngExample
{
    internal static PngPageOptions RegionOptions() => new(PageNumber: 2, Dpi: 216, Clip: new(23, 14, 516, 83),
        Background: PngBackground.Transparent);

    internal static async Task VerifyAsync(CancellationToken token)
    {
        var document = CreateDocument();
        await using var session = PdfSdk.FromDocument(document);
        var request = RegionOptions();
        var full = await PdfSdk.PreflightPagePngAsync(session, request with { Clip = null }, cancellationToken: token);
        var crop = await PdfSdk.PreflightPagePngAsync(session, request, cancellationToken: token);
        var renderer = OperatingSystem.IsWindows() ? "works-png-pdf-winrt-1" : "works-png-pdf-poppler-cairo-1";
        if (full.DocumentId != document.Id || full.RendererVersion != renderer || crop.RendererVersion != renderer ||
            (full.PageWidth, full.PageHeight) != (548d, 232d) || (crop.PageWidth, crop.PageHeight) != (548d, 232d) ||
            full.Image != new PngPageReceipt(0, 2, 216, 1644, 696, new(0, 0, 548, 232), PngBackground.Transparent) ||
            crop.Image != new PngPageReceipt(0, 2, 216, 1548, 249, request.Clip!, PngBackground.Transparent) ||
            crop.Image.ColorSpace != "sRGB")
            throw new InvalidDataException("Source PDF preflight did not preserve the selected rotated crop box and PNG geometry.");

        using var fullPng = new MemoryStream();
        using var croppedPng = new MemoryStream();
        using var repeatedPng = new MemoryStream();
        if (await PdfSdk.RenderPagePngWithPreflightAsync(session, fullPng, full, token) != full.Image ||
            await PdfSdk.RenderPagePngWithPreflightAsync(session, croppedPng, crop, token) != crop.Image ||
            await PdfSdk.RenderPagePngWithPreflightAsync(session, repeatedPng, crop, token) != crop.Image)
            throw new InvalidDataException("Source PDF PNG output changed the approved receipt.");
        byte[] croppedBytes = croppedPng.ToArray();
        if (!croppedBytes.AsSpan().SequenceEqual(repeatedPng.ToArray()))
            throw new InvalidDataException("Repeated source PDF PNG exports did not produce identical encoded bytes.");
        using var page = SKBitmap.Decode(fullPng.ToArray()) ?? throw new InvalidDataException("Full source PDF PNG could not be decoded.");
        using var region = SKBitmap.Decode(croppedBytes) ?? throw new InvalidDataException("Cropped source PDF PNG could not be decoded.");
        if ((page.Width, page.Height) != (1644, 696) || (region.Width, region.Height) != (1548, 249))
            throw new InvalidDataException("Encoded source PDF PNG did not match the approved dimensions.");

        // Both images cross 1536-by-64 tile boundaries at different offsets in their own coordinate systems.
        for (int row = 0; row < region.Height; row++)
            if (!region.GetPixelSpan(0, row)[..(region.Width * 4)].SequenceEqual(
                page.GetPixelSpan(69, 42 + row)[..(region.Width * 4)]))
                throw new InvalidDataException($"Source PDF crop changed pixels at crop row {row}.");

        if (page.GetPixel(150, 60) != SKColors.Red || page.GetPixel(1505, 310) != SKColors.Lime ||
            page.GetPixel(700, 500).Alpha != 0)
            throw new InvalidDataException("Source PDF PNG lost the page rotation, crop origin or blank-pixel transparency.");
        var blue = page.GetPixel(1542, 112);
        if (blue.Red > 3 || blue.Green > 3 || blue.Blue < 250 || blue.Alpha is < 120 or > 136)
            throw new InvalidDataException("Source PDF transparent PNG did not preserve the straight-alpha blue vector.");

        var blank = request with { Clip = new(304, 162, 20, 16), Background = PngBackground.White };
        var white = await PdfSdk.PreflightPagePngAsync(session, blank, cancellationToken: token);
        using var whitePng = new MemoryStream();
        await PdfSdk.RenderPagePngWithPreflightAsync(session, whitePng, white, token);
        using var background = SKBitmap.Decode(whitePng.ToArray()) ?? throw new InvalidDataException("White PDF PNG could not be decoded.");
        if (background.GetPixel(15, 17) != SKColors.White)
            throw new InvalidDataException("White source PDF PNG did not paint the blank paper.");

        Console.WriteLine("WORKS_SOURCE_PDF_PNG_OK");
    }

    internal static PdfDocument CreateDocument(bool oversizedFirstPage = false)
    {
        // Page 2 inherits an off-origin crop from the root and clockwise rotation from its immediate parent.
        // At 216 DPI the blue and green shapes cross the horizontal tile boundary at device x=1536.
        const string second = """
            q
            1 0 1 rg 10 13 20 500 re f
            1 0 0 rg 42 45 24 60 re f
            0 1 0 rg 112 510 52 52 re f
            q /Half gs 0 0 1 rg 50 520 49 38 re f Q
            0 0 0 RG 0.7 w 54.38 90.25 m 93.17 565.66 l S
            Q
            """;
        string large = oversizedFirstPage ? "/MediaBox [0 0 14000 14000] /CropBox [0 0 14000 14000]" : "";
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Count 2 /Kids [3 0 R 4 0 R] /MediaBox [10 13 300 620] /CropBox [34 29 266 577] >>",
            $"<< /Type /Page /Parent 2 0 R /Resources << >> /Contents 8 0 R {large} >>",
            "<< /Type /Pages /Parent 2 0 R /Count 1 /Kids [5 0 R] /Rotate 90 /Resources << /ExtGState << /Half 7 0 R >> >> >>",
            "<< /Type /Page /Parent 4 0 R /Contents 6 0 R >>",
            PdfStream(second),
            "<< /Type /ExtGState /ca 0.5 /CA 0.5 >>",
            PdfStream("1 1 0 rg 38 33 220 532 re f")
        ];

        // This fixture's object bodies contain only ASCII, so character and byte offsets are identical.
        var pdf = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>(objects.Length);
        foreach (string item in objects)
        {
            offsets.Add(pdf.Length);
            pdf.Append(CultureInfo.InvariantCulture, $"{offsets.Count} 0 obj\n{item}\nendobj\n");
        }
        int xref = pdf.Length;
        pdf.Append(CultureInfo.InvariantCulture, $"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (int offset in offsets)
            pdf.Append(offset.ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        pdf.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return new PdfDocument(Guid.NewGuid(), [.. Encoding.ASCII.GetBytes(pdf.ToString())]);

        static string PdfStream(string instructions) => FormattableString.Invariant(
            $"<< /Length {instructions.Length} >>\nstream\n{instructions}\nendstream");
    }
}
