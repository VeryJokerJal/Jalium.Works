using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

/// <summary>A lookless view for an anchored worksheet drawing.</summary>
public sealed class WorksheetDrawingView : Control
{
    public static readonly DependencyProperty DrawingProperty = DependencyProperty.Register(nameof(Drawing),
        typeof(WorksheetDrawing), typeof(WorksheetDrawingView), new FrameworkPropertyMetadata(null));
    public static readonly DependencyProperty ImagesProperty = DependencyProperty.Register(nameof(Images),
        typeof(RasterImageStore), typeof(WorksheetDrawingView), new FrameworkPropertyMetadata(null));
    public static readonly DependencyProperty IsSelectedProperty = DependencyProperty.Register(nameof(IsSelected),
        typeof(bool), typeof(WorksheetDrawingView), new FrameworkPropertyMetadata(false));
    public static readonly DependencyProperty LayoutScaleProperty = DependencyProperty.Register(nameof(LayoutScale),
        typeof(double), typeof(WorksheetDrawingView), new FrameworkPropertyMetadata(1d));

    static WorksheetDrawingView() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WorksheetDrawingView),
        new FrameworkPropertyMetadata(typeof(WorksheetDrawingView)));

    public WorksheetDrawing? Drawing { get => (WorksheetDrawing?)GetValue(DrawingProperty); set => SetValue(DrawingProperty, value); }
    public RasterImageStore? Images { get => (RasterImageStore?)GetValue(ImagesProperty); set => SetValue(ImagesProperty, value); }
    public bool IsSelected { get => (bool)GetValue(IsSelectedProperty)!; set => SetValue(IsSelectedProperty, value); }
    public double LayoutScale { get => (double)GetValue(LayoutScaleProperty)!; set => SetValue(LayoutScaleProperty, value); }
}

public sealed class WorksheetDrawingSurface : FrameworkElement
{
    public static readonly DependencyProperty DrawingProperty = RenderProperty(nameof(Drawing), typeof(WorksheetDrawing), null);
    public static readonly DependencyProperty ImagesProperty = RenderProperty(nameof(Images), typeof(RasterImageStore), null);
    public static readonly DependencyProperty IsSelectedProperty = RenderProperty(nameof(IsSelected), typeof(bool), false);
    public static readonly DependencyProperty LayoutScaleProperty = RenderProperty(nameof(LayoutScale), typeof(double), 1d);
    public static readonly DependencyProperty AccentProperty = RenderProperty(nameof(Accent), typeof(Brush), UiState.Brush("#236349"));

    public WorksheetDrawing? Drawing { get => (WorksheetDrawing?)GetValue(DrawingProperty); set => SetValue(DrawingProperty, value); }
    public RasterImageStore? Images { get => (RasterImageStore?)GetValue(ImagesProperty); set => SetValue(ImagesProperty, value); }
    public bool IsSelected { get => (bool)GetValue(IsSelectedProperty)!; set => SetValue(IsSelectedProperty, value); }
    public double LayoutScale { get => (double)GetValue(LayoutScaleProperty)!; set => SetValue(LayoutScaleProperty, value); }
    public Brush Accent { get => (Brush)GetValue(AccentProperty)!; set => SetValue(AccentProperty, value); }

    private static DependencyProperty RenderProperty(string name, Type type, object? value) => DependencyProperty.Register(name, type,
        typeof(WorksheetDrawingSurface), new FrameworkPropertyMetadata(value, FrameworkPropertyMetadataOptions.AffectsRender));

    protected override void OnRender(DrawingContext context)
    {
        if (Drawing is not { } drawing || ActualWidth <= 0 || ActualHeight <= 0) return;
        var bounds = new Rect(0, 0, ActualWidth, ActualHeight);
        var center = new Point(bounds.Width / 2, bounds.Height / 2);
        if (drawing.Rotation != 0) context.PushTransform(new RotateTransform(drawing.Rotation, center.X, center.Y));
        if (drawing.FlipHorizontal || drawing.FlipVertical)
            context.PushTransform(new ScaleTransform(drawing.FlipHorizontal ? -1 : 1, drawing.FlipVertical ? -1 : 1, center.X, center.Y));
        double scale = LayoutScale > 0 && double.IsFinite(LayoutScale) ? LayoutScale : 1;
        var fill = drawing.Fill is { } background ? BrushOf(background) : null;
        var line = drawing.Stroke is { } stroke && drawing.StrokeWidth > 0 ? new Pen(BrushOf(stroke), drawing.StrokeWidth * scale) : null;
        switch (drawing.Kind)
        {
            case WorksheetDrawingKind.Picture when drawing.Picture is { } picture && Images?.Get(picture.Id) is { } image:
                if (drawing.Crop is { } crop)
                {
                    double width = bounds.Width / (1 - crop.Left - crop.Right), height = bounds.Height / (1 - crop.Top - crop.Bottom);
                    context.PushClip(new RectangleGeometry(bounds));
                    context.DrawImage(image, new Rect(-width * crop.Left, -height * crop.Top, width, height));
                    context.Pop();
                }
                else context.DrawImage(image, bounds);
                if (line is not null) DocumentDrawing.DrawRectangle(context, null, line, bounds);
                break;
            case WorksheetDrawingKind.Line:
                if (line is not null) context.DrawLine(line, new Point(0, 0), new Point(bounds.Right, bounds.Bottom));
                break;
            case WorksheetDrawingKind.Ellipse:
                DocumentDrawing.DrawEllipse(context, fill, line, center, center.X, center.Y);
                break;
            default:
                DocumentDrawing.DrawRectangle(context, fill, line, bounds);
                break;
        }
        if (drawing.Text.Length != 0 && bounds.Width > 15 * scale && bounds.Height > 10 * scale)
        {
            double inset = 8 * scale;
            var text = new FormattedText(drawing.Text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI"), drawing.FontSize * scale, BrushOf(drawing.TextColor))
            {
                MaxTextWidth = Math.Max(1, bounds.Width - inset * 2)
            };
            context.PushClip(new RectangleGeometry(bounds));
            context.DrawText(text, new Point(inset, inset));
            context.Pop();
        }
        if (drawing.FlipHorizontal || drawing.FlipVertical) context.Pop();
        if (IsSelected) DocumentDrawing.DrawRectangle(context, null, new Pen(Accent, 1.6), bounds);
        if (drawing.Rotation != 0) context.Pop();
    }

    private static SolidColorBrush BrushOf(uint argb) =>
        new(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
}
