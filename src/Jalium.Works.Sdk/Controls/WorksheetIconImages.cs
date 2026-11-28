using System.Collections.Concurrent;
using Jalium.UI;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk.UI;

internal static class WorksheetIconImages
{
    private static readonly ConcurrentDictionary<WorksheetIconReference, DrawingImage> Images = new();

    internal static DrawingImage Get(WorksheetIconReference icon) => Images.GetOrAdd(icon, Create);

    private static DrawingImage Create(WorksheetIconReference icon)
    {
        const double size = 20;
        var drawing = new DrawingGroup();
        drawing.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, size, size))));
        foreach (var part in WorksheetIconArtwork.Draw(icon))
        {
            var geometry = new StreamGeometry();
            using (var outline = geometry.Open())
            {
                outline.BeginFigure(PointAt(0), isFilled: true, isClosed: true);
                for (int index = 1; index < part.Points.Length; index++)
                    outline.LineTo(PointAt(index), isStroked: true, isSmoothJoin: false);
            }
            drawing.Children.Add(new GeometryDrawing(UiState.Brush(part.Color), null, geometry));

            Point PointAt(int index) => new(part.Points[index].X * size, part.Points[index].Y * size);
        }
        var image = new DrawingImage(drawing);
        if (image.CanFreeze) image.Freeze();
        return image;
    }
}
