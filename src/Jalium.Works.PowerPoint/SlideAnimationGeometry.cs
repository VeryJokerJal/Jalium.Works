using System.Numerics;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

internal static class SlideAnimationGeometry
{
    internal static Matrix3x2 Matrix(SlideObject item, SlideAnimationTransform pose)
    {
        var bounds = item.Bounds;
        var center = new Vector2((float)(bounds.X + bounds.Width / 2), (float)(bounds.Y + bounds.Height / 2));
        return Matrix3x2.CreateScale((float)pose.ScaleX, (float)pose.ScaleY, center) *
            Matrix3x2.CreateRotation((float)(pose.RotationDegrees % 360 * Math.PI / 180), center) *
            Matrix3x2.CreateTranslation((float)pose.OffsetX, (float)pose.OffsetY);
    }

    internal static SlideObject Project(SlideObject item, Matrix3x2 matrix)
    {
        if (matrix.IsIdentity) return item;
        var bounds = item.Bounds;
        var center = Vector2.Transform(new Vector2((float)(bounds.X + bounds.Width / 2), (float)(bounds.Y + bounds.Height / 2)), matrix);
        double radians = item.Rotation * Math.PI / 180;
        float cosine = (float)Math.Cos(radians), sine = (float)Math.Sin(radians);
        var horizontal = Vector2.TransformNormal(new Vector2(cosine, sine), matrix);
        var vertical = Vector2.TransformNormal(new Vector2(-sine, cosine), matrix);
        double width = bounds.Width * horizontal.Length(), height = bounds.Height * vertical.Length();
        return item with
        {
            Bounds = new(center.X - width / 2, center.Y - height / 2, width, height),
            Rotation = Math.Atan2(horizontal.Y, horizontal.X) * 180 / Math.PI
        };
    }
}
