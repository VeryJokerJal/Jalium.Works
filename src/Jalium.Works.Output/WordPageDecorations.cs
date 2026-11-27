using System.Collections.Immutable;
using Jalium.Works.Engine;
using SkiaSharp;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private void DrawWordPageDecorations(SKCanvas canvas, PageSetup page, TextPageDecorations decorations, PageHeaderFooter? bands,
            int pageNumber, bool firstInSection, ImmutableDictionary<Guid, RasterAsset> assets)
        {
            var variant = firstInSection && bands?.DifferentFirstPage == true ? TextPageVariant.First :
                pageNumber % 2 == 0 && bands?.DifferentEvenPages == true ? TextPageVariant.Even : TextPageVariant.Regular;
            if (decorations.ForVariant(variant) is { } watermark)
                DrawWatermark(canvas, page, watermark, assets);
            if (decorations.Border is { } border && (border.Pages == TextPageBorderPages.All ||
                    firstInSection == (border.Pages == TextPageBorderPages.First)))
                DrawPageBorder(canvas, page, border);
        }

        private void DrawWatermark(SKCanvas canvas, PageSetup page, TextPageWatermark watermark, ImmutableDictionary<Guid, RasterAsset> assets)
        {
            float centerX = (float)(page.Width / 2), centerY = (float)(page.Height / 2);
            float width = (float)watermark.Width, height = (float)watermark.Height;
            byte alpha = (byte)Math.Round(watermark.Opacity * byte.MaxValue);
            int save = canvas.Save();
            canvas.RotateDegrees((float)watermark.Rotation, centerX, centerY);
            if (watermark.AssetId is { } assetId)
            {
                using var paint = new SKPaint { Color = SKColors.White.WithAlpha(alpha), IsAntialias = true };
                DrawRaster(canvas, SKRect.Create(centerX - width / 2, centerY - height / 2, width, height), assets[assetId], null, paint);
            }
            else if (watermark.Text is { } text)
            {
                var color = Color(watermark.Color, SKColors.Gray).WithAlpha(alpha);
                var line = Lines([new TextPiece(text, watermark.Font, height, color)], float.PositiveInfinity, height).FirstOrDefault();
                if (line is { Width: > 0 })
                {
                    float scale = Math.Min(1, width / line.Width);
                    canvas.Scale(scale, scale, centerX, centerY);
                    DrawLine(canvas, line, centerX - line.Width / 2, centerY - line.Height / 2,
                        line.Width + 1, ParagraphAlignment.Left);
                }
            }
            canvas.RestoreToCount(save);
        }

        private static void DrawPageBorder(SKCanvas canvas, PageSetup page, TextPageBorder border)
        {
            float distance = border.Distance, line = (float)border.Width;
            float left = border.OffsetFromText ? (float)page.Left - distance : distance;
            float top = border.OffsetFromText ? (float)page.Top - distance : distance;
            float right = (float)(page.Width - (border.OffsetFromText ? page.Right - distance : distance));
            float bottom = (float)(page.Height - (border.OffsetFromText ? page.Bottom - distance : distance));
            if (right <= left || bottom <= top) return;
            using var effect = border.Style switch
            {
                TextPageBorderStyle.Dashed => SKPathEffect.CreateDash([3 * line, 2 * line], 0),
                TextPageBorderStyle.Dotted => SKPathEffect.CreateDash([line, 1.75f * line], 0), _ => null
            };
            using var paint = new SKPaint { Color = Color(border.Color, SKColors.Black), Style = SKPaintStyle.Stroke,
                IsAntialias = true, StrokeWidth = border.Style == TextPageBorderStyle.Double ? line / 3 : line, PathEffect = effect };
            if (border.Style == TextPageBorderStyle.Double)
            {
                float offset = line / 3;
                canvas.DrawRect(new SKRect(left - offset, top - offset, right + offset, bottom + offset), paint);
                if (right - left > offset * 2 && bottom - top > offset * 2)
                    canvas.DrawRect(new SKRect(left + offset, top + offset, right - offset, bottom - offset), paint);
            }
            else canvas.DrawRect(new SKRect(left, top, right, bottom), paint);
        }
    }
}
