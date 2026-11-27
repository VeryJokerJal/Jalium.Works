using System.Numerics;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private static float DrawWorksheetDecorations(WorksheetPageDrawing drawing, FixedPageRect bounds, WorksheetCellAppearance appearance, bool monochrome = false)
        {
            const float padding = 2.25f;
            float width = bounds.Width - 2 * padding;
            if (appearance.DataBar is { } bar && width > 0)
            {
                float left = bounds.Left + padding, height = bounds.Height * .63f;
                float top = bounds.Top + (bounds.Height - height) / 2;
                if (bar.End > bar.Start)
                    drawing.Fill(FixedPageRect.Create(left + width * (float)bar.Start, top, width * (float)(bar.End - bar.Start), height),
                        PrintColor(bar.Color));
                if (bar.Axis is { } axis)
                    drawing.Fill(FixedPageRect.Create(left + width * (float)axis - .28f, top, .56f, height), FixedPageColor.Rgb(98, 114, 106));
            }
            if (appearance.Icon is not { } icon) return 0;
            float iconWidth = Math.Min(bounds.Width, 16.5f);
            float radius = Math.Min(4.25f, Math.Min(iconWidth, bounds.Height) / 2 - padding);
            if (radius > 0)
                DrawConditionalIcon(drawing, icon, bounds.Left + iconWidth / 2, bounds.Top + bounds.Height / 2, radius, PrintColor(icon.Color));
            return Math.Max(0, iconWidth - padding);

            uint PrintColor(string rgb)
            {
                uint color = FixedPageColor.Parse(rgb, FixedPageColor.Black);
                return monochrome ? FixedPageColor.Grayscale(color | 0xff000000) : color;
            }
        }

        private static void DrawConditionalIcon(WorksheetPageDrawing drawing, WorksheetCellIcon icon,
            float x, float y, float radius, uint color)
        {
            var center = new Vector2(x, y);
            float thickness = radius * .30f;
            switch (icon.Set)
            {
                case WorksheetIconSet.Arrows:
                    float tail = radius * .28f;
                    drawing.Save();
                    drawing.Rotate(icon.Level switch { 0 => 90, 1 => 0, _ => -90 }, x, y);
                    drawing.Polygon(
                    [
                        new(x - radius, y - tail), new(x, y - tail), new(x, y - radius),
                        new(x + radius, y), new(x, y + radius), new(x, y + tail), new(x - radius, y + tail)
                    ], color);
                    drawing.Restore();
                    break;
                case WorksheetIconSet.Symbols:
                    float inset = radius * .76f;
                    if (icon.Level == 0)
                    {
                        drawing.Line(new(x - inset, y - inset), new(x + inset, y + inset), color, thickness);
                        drawing.Line(new(x - inset, y + inset), new(x + inset, y - inset), color, thickness);
                    }
                    else if (icon.Level == 1)
                    {
                        drawing.Line(new(x, y - radius), new(x, y + radius * .28f), color, thickness);
                        drawing.Ellipse(new(x, y + inset), thickness / 2, thickness / 2, color, null);
                    }
                    else
                    {
                        var knee = new Vector2(x - radius * .2f, y + inset);
                        drawing.Line(new(x - radius, y), knee, color, thickness);
                        drawing.Line(knee, new(x + radius, y - inset), color, thickness);
                    }
                    break;
                default:
                    drawing.Ellipse(center, radius, radius, color, icon.Level == 0 ? null : thickness);
                    if (icon.Level != 1) break;
                    drawing.Save();
                    drawing.ClipRect(FixedPageRect.Create(x - radius, y - radius, radius, radius * 2));
                    drawing.Ellipse(center, radius, radius, color, null);
                    drawing.Restore();
                    break;
            }
        }
    }
}
