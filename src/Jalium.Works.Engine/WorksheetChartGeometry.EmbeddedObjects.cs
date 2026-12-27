using Align = Jalium.Works.Engine.WorksheetChartTextAlignment;

namespace Jalium.Works.Engine;

public sealed partial class WorksheetChartGeometry
{
    /// <summary>Passive preview shared by the worksheet, inspector, print and fixed-page export.</summary>
    public static void DrawEmbedded(IWorksheetChartDrawing context, WorksheetEmbeddedView view, double width, double height,
        Func<RasterAsset, ChartRect, bool>? drawImage = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(view);
        if (!double.IsFinite(width) || !double.IsFinite(height) || width < 2 || height < 2) return;
        var item = view.Object;
        var accent = new ChartBrush(WorksheetChartPaint.SeriesOne);
        var wash = accent with { Alpha = 24 };
        context.PushClip(new(0, 0, width, height));
        try
        {
            bool form = item.Kind == WorksheetEmbeddedKind.FormControl;
            bool scalar = form && item.Control is WorksheetFormKind.CheckBox or WorksheetFormKind.Spin or WorksheetFormKind.Scroll;
            // A stored screenshot of a writable control can disagree with its current linked value.
            if ((!scalar || !view.CanUpdateCell) && item.Picture is { } picture && drawImage is not null)
            {
                double factor = Math.Min(width / picture.PixelWidth, height / picture.PixelHeight);
                double w = picture.PixelWidth * factor, h = picture.PixelHeight * factor;
                if (drawImage(picture, new((width - w) / 2, (height - h) / 2, w, h))) return;
            }
            if (width < 9 || height < 9) return;
            double mid = height / 2, margin = width >= 110 ? 12 : 4;
            bool detail = height >= 48 && width >= 100;
            double labelSize = Math.Clamp(height * .55, 9, 13);
            if (form && item.Control is WorksheetFormKind.CheckBox or WorksheetFormKind.Radio)
            {
                double size = Math.Min(17, Math.Min(width - 4, height - 4));
                double x = Math.Min(margin, (width - size) / 2), y = mid - size / 2;
                var border = new ChartPen(view.Value == 0 ? Muted : accent, 1.35);
                if (item.Control == WorksheetFormKind.Radio)
                {
                    var center = new ChartPoint(x + size / 2, mid);
                    context.DrawEllipse(wash, border, center, size / 2, size / 2);
                    if (view.Value == 1) context.DrawEllipse(accent, null, center, size * .28, size * .28);
                }
                else
                {
                    context.DrawRoundedRectangle(wash, border, new(x, y, size, size), 3, 3);
                    var mark = new ChartPen(accent, Math.Clamp(size / 8, 1, 2));
                    if (view.Value == 1)
                    {
                        var corner = new ChartPoint(x + .42 * size, y + .72 * size);
                        context.DrawLine(mark, new(x + .19 * size, mid), corner);
                        context.DrawLine(mark, corner, new(x + .83 * size, y + .27 * size));
                    }
                    else if (view.Value is null)
                        context.DrawLine(mark, new(x + .22 * size, mid), new(x + .78 * size, mid));
                }
                Text(context, item.Caption, new(x + size + 9, 0, width - x - size - 13, height), labelSize, Ink, true);
                return;
            }
            if (scalar)
            {
                if (detail)
                    Text(context, item.Caption, new(margin, mid - 22, width - margin * 2, 20), 12, Ink, true);
                double cy = mid + (detail ? 10 : 0);
                double label = Math.Min(width - 4, 48);
                Text(context, view.ValueText.Length == 0 ? "—" : view.ValueText, new(width - margin - label, cy - 10, label, 20),
                    labelSize, accent, bold: true, alignment: Align.Right);
                double track = width - 2 * margin - label - 8;
                if (track < 18) return;
                double progress = view.Value is { } value && item.Maximum > item.Minimum ?
                    Math.Clamp(((double)value - item.Minimum) / ((double)item.Maximum - item.Minimum), 0, 1) : 0;
                context.DrawRoundedRectangle(Rule, null, new(margin, cy - 2, track, 4), 2, 2);
                if (progress > 0) context.DrawRoundedRectangle(accent, null, new(margin, cy - 2, track * progress, 4), 2, 2);
                context.DrawEllipse(accent, null, new(margin + track * progress, cy), 4.5, 4.5);
                return;
            }

            // Explicit placeholder for an object with no usable local bitmap.
            bool icon = width >= 114 && height >= 32;
            if (icon)
            {
                context.DrawRoundedRectangle(wash, null, new(margin, mid - 14, 28, 28), 7, 7);
                var pen = new ChartPen(accent, 1.35);
                context.DrawRoundedRectangle(wash, pen, new(margin + 7, mid - 8, 11, 12), 2, 2);
                context.DrawRoundedRectangle(wash, pen, new(margin + 11, mid - 4, 10, 12), 2, 2);
            }
            double left = margin + (icon ? 38 : 0), available = width - left - margin;
            Text(context, item.Caption, new(left, detail ? mid - 21 : 0, available, detail ? 22 : height),
                labelSize, Ink, bold: true);
            if (detail) Text(context, item.TypeName + (form ? " · 只读" : " · 无预览图"),
                new(left, mid + 2, available, 16), 11, Muted);
        }
        finally { context.PopClip(); }
    }
}
