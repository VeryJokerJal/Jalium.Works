using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public sealed partial class SlideArtwork
{
    private static SlideAnimationPartFrame PartAppearance(
        IReadOnlyDictionary<SlideAnimationPart, SlideAnimationPartFrame>? parts, SlideAnimationPartKind kind, int index = 0) =>
        parts?.GetValueOrDefault(new(kind, index), SlideAnimationPartFrame.Identity) ?? SlideAnimationPartFrame.Identity;

    private static PartDrawingScope BeginPart(DrawingContext context, SlideAnimationPartFrame appearance, Rect bounds,
        double horizontalScale, double verticalScale)
    {
        int pushed = 0;
        if (appearance.Opacity < 1)
        {
            context.PushOpacity(Math.Clamp(appearance.Opacity, 0, 1));
            pushed++;
        }
        var pose = appearance.Transform;
        if (pose != SlideAnimationTransform.Identity)
        {
            double radians = pose.RotationDegrees % 360 * Math.PI / 180;
            double c = Math.Cos(radians), s = Math.Sin(radians);
            double m11 = c * pose.ScaleX, m12 = s * pose.ScaleX, m21 = -s * pose.ScaleY, m22 = c * pose.ScaleY;
            double x = bounds.X + bounds.Width / 2, y = bounds.Y + bounds.Height / 2;
            context.PushTransform(new MatrixTransform(new Matrix(m11, m12, m21, m22,
                x + pose.OffsetX * horizontalScale - x * m11 - y * m21,
                y + pose.OffsetY * verticalScale - x * m12 - y * m22)));
            pushed++;
        }
        return new(context, pushed);
    }

    private static bool HasMotion(ImmutableDictionary<SlideAnimationPart, SlideAnimationPartFrame>? parts) =>
        parts?.Values.Any(frame => frame.Transform != SlideAnimationTransform.Identity) == true;

    private readonly struct PartDrawingScope(DrawingContext context, int count) : IDisposable
    {
        public void Dispose()
        {
            for (int i = 0; i < count; i++) context.Pop();
        }
    }
}
