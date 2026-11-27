using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Jalium.Works.Output;
using PdfSharp.Pdf.IO;
using SkiaSharp;
using ModelPdf = Jalium.Works.Engine.PdfDocument;

namespace Jalium.Works.Pdf;

/// <summary>A one-based PDF page and a rectangle in fractions of its rotated, visible crop box.</summary>
public readonly record struct PdfRedactionRegion(int PageNumber, PdfAnnotationBox Bounds);

/// <summary>The page, physical size in points, and exact PNG dimensions for the renderer.</summary>
public readonly record struct PdfRedactionRenderRequest(int PageNumber, double WidthPoints, double HeightPoints,
    int PixelWidth, int PixelHeight);

public readonly record struct PdfRedactionProgress(int RenderedPages, int TotalPages);

/// <summary>Renders the indicated revision's visible, rotated crop box on a white background as a top-left PNG.</summary>
public delegate ValueTask<ReadOnlyMemory<byte>> PdfRedactionRenderer(ModelPdf source, PdfRedactionRenderRequest page,
    CancellationToken cancellationToken);

internal static class PdfRedaction
{
    internal const int MaximumRegions = 1024;
    internal const int DefaultDpi = 216;
    private const int MaximumDimension = 4096;
    private const long MaximumTotalPixels = 750_000_000;

    internal static Task<ModelPdf> WriteAsync(ModelPdf source, ImmutableArray<PdfRedactionRegion> regions,
        PdfRedactionRenderer render, int dpi, IProgress<PdfRedactionProgress>? progress, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(render);
        if (dpi is < 96 or > 300)
            throw new ArgumentOutOfRangeException(nameof(dpi), "请选择 96 至 300 DPI 的脱敏画质。");
        if (regions.IsDefault || regions.Length > MaximumRegions ||
            regions.Any(region => region.PageNumber < 1 || !Valid(region.Bounds)))
            throw new ArgumentException("脱敏区域无效或数量过多。", nameof(regions));
        return Task.Run(() => WriteCoreAsync(source, regions, render, dpi, progress, token), token);
    }

    private static bool Valid(PdfAnnotationBox box) =>
        double.IsFinite(box.Left) && double.IsFinite(box.Top) && double.IsFinite(box.Right) && double.IsFinite(box.Bottom) &&
        box.Left >= 0 && box.Left < box.Right && box.Right <= 1 && box.Top >= 0 && box.Top < box.Bottom && box.Bottom <= 1;

    private static async Task<ModelPdf> WriteCoreAsync(ModelPdf source, ImmutableArray<PdfRedactionRegion> regions,
        PdfRedactionRenderer render, int dpi, IProgress<PdfRedactionProgress>? progress, CancellationToken token)
    {
        var plan = BuildPlan(source, regions, dpi, token);
        var masks = regions.ToLookup(region => region.PageNumber, region => region.Bounds);
        using var output = new MemoryStream();
        using var pdf = SKDocument.CreatePdf(output, new SKDocumentPdfMetadata { Creator = "Jalium Works", EncodingQuality = 101 })
            ?? throw new InvalidOperationException("无法创建脱敏 PDF。");
        try
        {
            foreach (var page in plan)
            {
                token.ThrowIfCancellationRequested();
                var encoded = await render(source, page, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                WritePage(pdf, page, encoded, masks[page.PageNumber]);
                if (output.Length > PdfPageComposer.MaximumBytes)
                    throw new InvalidDataException("脱敏副本超过文件预算，请降低画质或分批处理。");
                progress?.Report(new(page.PageNumber, plan.Length));
            }
            token.ThrowIfCancellationRequested();
            pdf.Close();
        }
        catch
        {
            pdf.Abort();
            throw;
        }
        token.ThrowIfCancellationRequested();
        if (output.Length == 0 || output.Length > PdfPageComposer.MaximumBytes)
            throw new InvalidDataException("脱敏副本为空或超过文件预算。");
        return new ModelPdf(Guid.NewGuid(), ImmutableCollectionsMarshal.AsImmutableArray(output.ToArray()));
    }

    private static ImmutableArray<PdfRedactionRenderRequest> BuildPlan(ModelPdf source, ImmutableArray<PdfRedactionRegion> regions,
        int dpi, CancellationToken token)
    {
        using var input = PdfEditableFile.Input(source);
        using var pdf = PdfEditableFile.Open(input, PdfDocumentOpenMode.Import);
        int pageCount = pdf.PageCount;
        if (pageCount is < 1 or > PdfPageComposer.MaximumPages || regions.Any(region => region.PageNumber > pageCount))
            throw new ArgumentOutOfRangeException(nameof(regions), "脱敏页码超出范围或文档超过页数预算。");
        var pages = ImmutableArray.CreateBuilder<PdfRedactionRenderRequest>(pageCount);
        long totalPixels = 0;
        for (int index = 0; index < pageCount; index++)
        {
            token.ThrowIfCancellationRequested();
            var page = pdf.Pages[index];
            var crop = page.EffectiveCropBoxReadOnly;
            var media = page.MediaBox;
            double unit = page.Elements.ContainsKey("/UserUnit") ? page.Elements.GetReal("/UserUnit") : 1;
            double width = (Math.Min(media.X2, crop.X2) - Math.Max(media.X1, crop.X1)) * unit;
            double height = (Math.Min(media.Y2, crop.Y2) - Math.Max(media.Y1, crop.Y1)) * unit;
            int rotation = (page.Rotate % 360 + 360) % 360;
            if (rotation is 90 or 270) (width, height) = (height, width);
            if (rotation % 90 != 0 || !double.IsFinite(width) || !double.IsFinite(height) ||
                width is < 1 or > 14_400 || height is < 1 or > 14_400 || unit <= 0)
                throw new InvalidDataException($"第 {index + 1} 页的裁剪框、比例或旋转无效。");
            double scale = Math.Min(dpi / 72d, MaximumDimension / Math.Max(width, height));
            int pixelWidth = Math.Clamp((int)Math.Ceiling(width * scale), 1, MaximumDimension);
            int pixelHeight = Math.Clamp((int)Math.Ceiling(height * scale), 1, MaximumDimension);
            totalPixels += (long)pixelWidth * pixelHeight;
            if (totalPixels > MaximumTotalPixels)
                throw new InvalidDataException("文档超过脱敏像素预算，请降低画质或分批处理。");
            pages.Add(new(index + 1, width, height, pixelWidth, pixelHeight));
        }
        return pages.MoveToImmutable();
    }

    private static void WritePage(SKDocument pdf, PdfRedactionRenderRequest page, ReadOnlyMemory<byte> encoded,
        IEnumerable<PdfAnnotationBox> masks)
    {
        if (encoded.IsEmpty || encoded.Length > 70_000_000)
            throw UnusableRaster(page);
        using var data = SKData.CreateCopy(encoded.Span);
        using var codec = SKCodec.Create(data);
        if (codec is null || codec.EncodedFormat != SKEncodedImageFormat.Png || codec.EncodedOrigin != SKEncodedOrigin.TopLeft ||
            codec.Info.Width != page.PixelWidth || codec.Info.Height != page.PixelHeight)
            throw UnusableRaster(page);

        using var rendered = new SKBitmap(page.PixelWidth, page.PixelHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
        if (codec.GetPixels(rendered.Info, rendered.GetPixels()) != SKCodecResult.Success)
            throw UnusableRaster(page);

        // Only new, opaque pixels enter the destination. Source images, layers, text and metadata
        // are never imported, even on pages without selected regions.
        using var sanitized = new SKBitmap(page.PixelWidth, page.PixelHeight, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using (var canvas = new SKCanvas(sanitized))
        {
            canvas.Clear(SKColors.White);
            canvas.DrawBitmap(rendered, 0, 0);
            using var ink = new SKPaint { Color = SKColors.Black, BlendMode = SKBlendMode.Src, IsAntialias = false };
            foreach (var box in masks)
            {
                // Include the complete edge pixels used by a renderer for anti-aliasing.
                var left = Math.Max(0, Math.Floor(box.Left * page.PixelWidth) - 1);
                var top = Math.Max(0, Math.Floor(box.Top * page.PixelHeight) - 1);
                var right = Math.Min(page.PixelWidth, Math.Ceiling(box.Right * page.PixelWidth) + 1);
                var bottom = Math.Min(page.PixelHeight, Math.Ceiling(box.Bottom * page.PixelHeight) + 1);
                canvas.DrawRect(new SKRect((float)left, (float)top, (float)right, (float)bottom), ink);
            }
        }
        using var image = SKImage.FromBitmap(sanitized);
        var surface = pdf.BeginPage((float)page.WidthPoints, (float)page.HeightPoints);
        surface.DrawImage(image, SKRect.Create((float)page.WidthPoints, (float)page.HeightPoints));
        pdf.EndPage();
    }

    private static InvalidDataException UnusableRaster(PdfRedactionRenderRequest page) =>
        new($"第 {page.PageNumber} 页的渲染结果不是完整的 {page.PixelWidth} × {page.PixelHeight} PNG。");
}
