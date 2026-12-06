using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Desktop;

/// <summary>Arranges document tabs and makes room for a tab during a drag.</summary>
public sealed class DocumentTabPanel : Panel
{
    private readonly Dictionary<UIElement, double> _originalPositions = new();
    private int _source = -1;
    private int _destination = -1;
    private double _incomingWidth;

    internal void PreviewOrder(int source, int destination, double incomingWidth = 0)
    {
        if (_source == source && _destination == destination && _incomingWidth == incomingWidth) return;
        bool widthChanged = _incomingWidth != incomingWidth;
        _source = source;
        _destination = destination;
        _incomingWidth = incomingWidth;
        if (widthChanged) InvalidateMeasure();
        else InvalidateArrange();
    }

    // Slot detection stays in the original order, even before a pending arrange pass completes.
    internal double OriginalLeft(UIElement child, UIElement relativeTo) =>
        _originalPositions.TryGetValue(child, out double left)
            ? TranslatePoint(new Point(left, 0), relativeTo).X
            : child.TranslatePoint(default, relativeTo).X;

    protected override Size MeasureOverride(Size availableSize)
    {
        var constraints = new Size(double.PositiveInfinity, availableSize.Height);
        double width = _incomingWidth, height = 0;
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
        // Close a departing tab's gap without moving the scrollbar during the preview.
        bool removingSource = _source >= 0 && _destination < 0;
        double offset = 0;
        if (_source != _destination && _source >= 0 && _source < Children.Count)
        {
            double sourceWidth = Children[_source].DesiredSize.Width;
            offset = removingSource || _source < _destination ? -sourceWidth : sourceWidth;
        }

        int first = removingSource ? _source + 1 : Math.Min(_source, _destination);
        int last = removingSource ? Children.Count - 1 : Math.Max(_source, _destination);
        double x = 0;
        for (int index = 0; index < Children.Count; index++)
        {
            var child = Children[index];
            double width = child.DesiredSize.Width;
            double shift = 0;
            if (_incomingWidth > 0 && index >= _destination) shift = _incomingWidth;
            else if (index != _source && index >= first && index <= last) shift = offset;
            _originalPositions.Add(child, x);
            child.Arrange(new Rect(x + shift, 0, width, finalSize.Height));
            x += width;
        }
        return finalSize;
    }
}
