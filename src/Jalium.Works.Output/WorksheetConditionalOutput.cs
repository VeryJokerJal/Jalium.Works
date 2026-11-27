using Jalium.Works.Engine;
using SkiaSharp;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private float DrawWorksheetDecorations(SKCanvas canvas, SKRect bounds, WorksheetCellAppearance appearance, bool monochrome = false)
        {
            const float padding = 2.25f;
            float width = bounds.Width - 2 * padding;
            if (appearance.DataBar is { } bar && width > 0)
            {
                float left = bounds.Left + padding, height = bounds.Height * .63f;
                float top = bounds.Top + (bounds.Height - height) / 2;
                if (bar.End > bar.Start)
                    Fill(canvas, SKRect.Create(left + width * (float)bar.Start, top, width * (float)(bar.End - bar.Start), height),
                        PrintColor(bar.Color));
                if (bar.Axis is { } axis)
                    Fill(canvas, SKRect.Create(left + width * (float)axis - .28f, top, .56f, height), new SKColor(98, 114, 106));
            }
            if (appearance.Icon is not { } icon) return 0;
            float iconWidth = Math.Min(bounds.Width, 16.5f);
            DrawSingle(canvas, icon.Glyph, bounds.Left, bounds.Top + 3, iconWidth,
                new TextPiece("", null, 9, PrintColor(icon.Color), true), ParagraphAlignment.Center);
            return Math.Max(0, iconWidth - padding);

            SKColor PrintColor(string rgb)
            {
                var color = Color(rgb, SKColors.Black);
                if (!monochrome) return color;
                byte gray = (byte)((299 * color.Red + 587 * color.Green + 114 * color.Blue) / 1000);
                return new SKColor(gray, gray, gray);
            }
        }
    }
}
