using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private static float WorksheetIconTextInset(float width) => Math.Max(0, Math.Min(width, 16.5f) - 2.25f);

        private static float DrawWorksheetDecorations(WorksheetPageDrawing drawing, FixedPageRect bounds, WorksheetCellAppearance appearance, bool monochrome = false)
        {
            const float padding = 2.25f;
            float width = bounds.Width - 2 * padding;
            if (appearance.DataBar is { } bar && width > 0)
            {
                float left = bounds.Left + padding, height = bounds.Height * .63f;
                float top = bounds.Top + (bounds.Height - height) / 2;
                if (bar.End > bar.Start)
                {
                    var range = FixedPageRect.Create(left + width * (float)bar.Start, top, width * (float)(bar.End - bar.Start), height);
                    uint fill = PrintColor(bar.Color);
                    if (bar.Gradient)
                    {
                        uint background = appearance.Style?.Fill is { } cellFill ? PrintColor(cellFill) : FixedPageColor.White;
                        uint fade = FixedPageColor.Interpolate(background, fill, WorksheetDataBar.GradientEndOpacity / 255d);
                        drawing.HorizontalGradient(range, bar.OriginAtEnd ? fade : fill, bar.OriginAtEnd ? fill : fade);
                    }
                    else drawing.Fill(range, fill);
                    if (bar.BorderColor is { } edge)
                        drawing.Stroke(range, PrintColor(edge), Math.Min(.65f, Math.Min(range.Width, range.Height) / 2));
                }
                if (bar.Axis is { } axis)
                    drawing.Fill(FixedPageRect.Create(left + width * (float)axis - .32f, top, .64f, height), PrintColor(bar.AxisColor));
            }
            if (appearance.Icon is not { } icon) return 0;
            float iconWidth = Math.Min(bounds.Width, 16.5f);
            float size = Math.Min(9.75f, Math.Min(iconWidth, bounds.Height) - padding);
            if (size > 0)
            {
                float x = bounds.Left + (iconWidth - size) / 2, y = bounds.Top + (bounds.Height - size) / 2;
                foreach (var part in WorksheetIconArtwork.Draw(new(icon.Set, icon.Level)))
                    drawing.Polygon(part.Points.Select(point => new ChartPoint(x + point.X * size, y + point.Y * size)).ToArray(),
                        PrintColor(part.Color));
            }
            return WorksheetIconTextInset(bounds.Width);

            uint PrintColor(string rgb)
            {
                uint color = FixedPageColor.Parse(rgb, FixedPageColor.Black);
                return monochrome ? FixedPageColor.Grayscale(color | 0xff000000) : color;
            }
        }

    }
}
