using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Desktop;

/// <summary>Arranges the document strip and projects a provisional order during a drag.</summary>
public sealed class DocumentTabPanel : Panel
{
    private readonly Dictionary<UIElement, double> _originalPositions = new();
    private int _source = -1;
    private int _destination = -1;

    internal void PreviewOrder(int source, int destination)
    {
        if (_source == source && _destination == destination) return;
        _source = source;
        _destination = destination;
        InvalidateArrange();
    }

    // Slot detection stays in the original order, even before a pending arrange pass completes.
    internal double OriginalLeft(UIElement child, UIElement relativeTo) =>
        _originalPositions.TryGetValue(child, out double left)
            ? TranslatePoint(new Point(left, 0), relativeTo).X
            : child.TranslatePoint(default, relativeTo).X;

    protected override Size MeasureOverride(Size availableSize)
    {
        var constraints = new Size(double.PositiveInfinity, availableSize.Height);
        double width = 0, height = 0;
        foreach (UIElement child in Children)
        {
            child.Measure(constraints);
            width += child.DesiredSize.Width;
            height = Math.Max(height, child.DesiredSize.Height);
        }
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _originalPositions.Clear();
        double offset = 0;
        if (_source != _destination && _source >= 0 && _source < Children.Count)
        {
            double sourceWidth = Children[_source].DesiredSize.Width;
            offset = _source < _destination ? -sourceWidth : sourceWidth;
        }

        int first = Math.Min(_source, _destination);
        int last = Math.Max(_source, _destination);
        double x = 0;
        for (int index = 0; index < Children.Count; index++)
        {
            var child = Children[index];
            double width = child.DesiredSize.Width;
            double shift = index != _source && index >= first && index <= last ? offset : 0;
            _originalPositions.Add(child, x);
            child.Arrange(new Rect(x + shift, 0, width, finalSize.Height));
            x += width;
        }
        return finalSize;
    }
}
