using System.Globalization;
using Jalium.UI;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk.UI;

/// <summary>Draws a vector shape snapshot inside a themed review template.</summary>
public sealed class WorksShapeSurface : FrameworkElement
{
    public static readonly DependencyProperty ShapeProperty = DependencyProperty.Register(nameof(Shape), typeof(TextFigureNode),
        typeof(WorksShapeSurface), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public TextFigureNode? Shape { get => GetValue(ShapeProperty) as TextFigureNode; set => SetValue(ShapeProperty, value); }

    protected override void OnRender(DrawingContext drawing)
    {
        if (Shape is not { } shape || ActualWidth < 28 || ActualHeight < 28) return;
        var extent = TextFigureGeometry.Bounds(shape);
        double scale = Math.Min((ActualWidth - 24) / Math.Max(1, extent.Width), (ActualHeight - 24) / Math.Max(1, extent.Height));
        double x = (ActualWidth - extent.Width * scale) / 2 - extent.X * scale;
        double y = (ActualHeight - extent.Height * scale) / 2 - extent.Y * scale;
        drawing.PushTransform(new MatrixTransform(new Matrix(scale, 0, 0, scale, x, y)));
        foreach (var leaf in TextFigureGeometry.Flatten(shape))
        {
            var node = leaf.Node;
            var transform = leaf.Transform;
            var frame = new Rect(0, 0, node.Frame.Width, node.Frame.Height);
            drawing.PushTransform(new MatrixTransform(new Matrix(transform.M11, transform.M12, transform.M21, transform.M22,
                transform.M31, transform.M32)));
            var fill = node.Fill is { } color ? UiState.Brush(color) : null;
            var stroke = node.Stroke is { } line ? new Pen(UiState.Brush(line), node.StrokeWidth) : null;
            switch (node.Kind)
            {
                case TextFigureKind.Connector when stroke is not null:
                    drawing.DrawLine(stroke, new Point(0, 0), new Point(frame.Right, frame.Bottom));
                    break;
                case TextFigureKind.Ellipse:
                    DocumentDrawing.DrawEllipse(drawing, fill, stroke, new Point(frame.Width / 2, frame.Height / 2), frame.Width / 2, frame.Height / 2);
                    break;
                default:
                    DocumentDrawing.DrawRectangle(drawing, fill, stroke, frame);
                    break;
            }
            if (node.Text.Length != 0 && frame.Width >= 1 && frame.Height >= 1)
            {
                double inset = Math.Min(7.2, frame.Width * .15);
                var text = new FormattedText(node.Text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    new Typeface("Segoe UI"), node.TextSize, UiState.Brush(node.TextColor))
                {
                    MaxTextWidth = Math.Max(1, frame.Width - inset * 2)
                };
                if (node.TextAlignment is ParagraphAlignment.Center) text.TextAlignment = TextAlignment.Center;
                else if (node.TextAlignment is ParagraphAlignment.Right or ParagraphAlignment.End) text.TextAlignment = TextAlignment.Right;
                drawing.PushClip(new RectangleGeometry(frame));
                drawing.DrawText(text, new Point(inset, Math.Min(3.6, frame.Height * .15)));
                drawing.Pop();
            }
            drawing.Pop();
        }
        drawing.Pop();
    }
}
